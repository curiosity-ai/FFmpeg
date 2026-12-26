// Port of libavcodec/vorbisdec.c and vorbisdsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Vorbis
{
    /// <summary>The "vorbis" decoder.</summary>
    internal sealed class VorbisDecoder : Decoder
    {
        private VorbisSetup? _s;
        private readonly Mdct[] _mdct = new Mdct[2];
        private readonly float[][] _window = new float[2][];
        private float[] _residues = [], _saved = [], _floors = [], _output = [];
        private byte[] _noResidue = [], _doNotDecode = [], _resChan = [];
        private int _previousWindow = -1;
        private bool _firstDone;
        /// <summary>Tags of the first packet, whose samples are dropped; they go to the next frame.</summary>
        private Dictionary<string, string>? _pendingMetadata;

        public VorbisDecoder(CodecParameters par, CodecOptions options) : base(par, options)
        {
            Par.SampleFormat = SampleFormat.FltP;
            if (par.ExtraData.Length == 0) throw SharpFFException.InvalidData("Extradata missing.");
            ParseHeaders(par.ExtraData);
        }

        private void ParseHeaders(ReadOnlySpan<byte> headers)
        {
            Span<Range> h = stackalloc Range[3];
            if (!Xiph.SplitHeaders(headers, 30, h)) throw SharpFFException.InvalidData("Extradata corrupt.");
            var id = headers[h[0]];
            if (id.IsEmpty || id[0] != 1) throw SharpFFException.InvalidData("First header is not the id header.");
            var s = VorbisSetup.ParseIdentification(id);
            var setup = headers[h[2]];
            if (setup.IsEmpty || setup[0] != 5) throw SharpFFException.InvalidData("Third header is not the setup header.");
            s.ParseSetup(setup);
            Configure(s);
        }

        private void Configure(VorbisSetup s)
        {
            _s = s;
            Par.ChannelLayout = Layout(s.Channels);
            Par.SampleRate = s.SampleRate;
            int n = s.BlockSize[1] / 2, ch = s.Channels;
            (_residues, _floors, _output) = (new float[n * ch], new float[n * ch], new float[n]);
            _saved = new float[n / 2 * ch];
            (_noResidue, _doNotDecode, _resChan) = (new byte[ch], new byte[ch], new byte[ch]);
            for (int i = 0; i < 2; i++)
            {
                int len = s.BlockSize[i] / 2;
                _mdct[i] = new(len, true, -1f);
                var w = _window[i] = new float[len];
                for (int j = 0; j < len; j++)
                {
                    double x = Math.Sin((j + 0.5) / (2 * len) * Math.PI);
                    w[j] = (float)Math.Sin(0.5 * Math.PI * x * x);
                }
            }
            _previousWindow = -1;
        }

        /// <summary>ff_vorbis_ch_layouts.</summary>
        internal static ChannelLayout Layout(int channels) => channels switch
        {
            1 => ChannelLayout.Mono, 2 => ChannelLayout.Stereo, 3 => ChannelLayout.FromMask(0x7), 4 => ChannelLayout.FromMask(0x33), 5 => ChannelLayout.FromMask(0x37),
            6 => ChannelLayout.FromMask(0x3f), 7 => ChannelLayout.FromMask(0x70f), 8 => ChannelLayout.FromMask(0x63f), _ => ChannelLayout.Unspecified(channels),
        };

        protected override void ResetState()
        {
            _saved.AsSpan().Clear();
            _previousWindow = -1;
            _firstDone = false;
            _pendingMetadata = null;
        }

        protected override void Decode(Packet packet)
        {
            if (packet.GetSideData(PacketSideDataType.NewExtradata) is { } extra)
            {
                _s = null;
                _firstDone = false;
                ParseHeaders(extra);
            }
            var d = packet.Data;
            if (d.IsEmpty) return;
            if (d.Length > 7)
                switch (d[0])
                {
                    case 1:
                        _s = null;
                        Configure(VorbisSetup.ParseIdentification(d));
                        return;
                    case 3: return;
                    case 5 when _s is { HasSetup: false }:
                        try { _s.ParseSetup(d); }
                        catch (SharpFFException)
                        {
                            _s = null;
                            throw;
                        }
                        return;
                }
            if (_s is not { HasSetup: true } s) throw SharpFFException.InvalidData("Data packet before valid headers");

            var gb = new BitReaderLE(packet.PaddedData, d.Length);
            int blockFlag = ParseAudioPacket(s, ref gb, out int previous);
            int len = (s.BlockSize[blockFlag] + s.BlockSize[previous]) / 4;
            var f = NewFrame();
            f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, len, s.SampleRate);
            SetTiming(f, packet);
            for (int i = 0; i < s.Channels; i++)
            {
                int ch = s.Channels > 8 ? i : VorbisTables.ChannelOffsets[(s.Channels - 1) * 8 + i];
                Overlap(s, ch, blockFlag, previous, _output.AsSpan(0, len));
                Bytes.Write(_output.AsSpan(0, len), f.AudioData(i));
            }
            if (!_firstDone)
            {
                _firstDone = true;
                SkipNextSamples(len);
                (_pendingMetadata, f.Metadata) = (f.Metadata, null);
            }
            else if (_pendingMetadata is { } pending)
            {
                if (f.Metadata is { } own) foreach (var (k, v) in own) pending[k] = v;
                (f.Metadata, _pendingMetadata) = (pending, null);
            }
            Output(f);
        }

        // ---------------------------------------------------------------- floors

        /// <summary>vorbis_floor0_decode; false for an unused channel.</summary>
        private static bool Floor0(VorbisSetup s, VorbisFloor f, int blockFlag, ref BitReaderLE gb, Span<float> vec)
        {
            if (f.AmplitudeBits == 0) return false;
            ulong amplitude = gb.ReadLong(f.AmplitudeBits);
            if (amplitude == 0) return false;
            int idx = (int)gb.Read(VorbisSetup.Ilog((uint)f.BookList.Length));
            if (idx >= f.BookList.Length)
            {
                Log.Error("floor0 dec: booknumber too high!");
                idx = 0;
            }
            var book = s.Codebooks[f.BookList[idx]];
            if (book.Vectors is not { } vectors) throw SharpFFException.InvalidData("Invalid codebook in vorbis_floor_decode.");
            var lsp = f.Lsp;
            float last = 0;
            for (int len = 0; len < f.Order; len += book.Dimensions)
            {
                int code = gb.ReadVlc(book.Vlc);
                if (code < 0) throw SharpFFException.InvalidData("Invalid codebook in vorbis_floor_decode.");
                for (int i = 0; i < book.Dimensions; i++) lsp[len + i] = vectors[code * book.Dimensions + i] + last;
                last = lsp[len + book.Dimensions - 1];
            }
            int order = f.Order;
            float wstep = (float)(Math.PI / f.BarkMapSize);
            for (int i = 0; i < order; i++) lsp[i] = (float)(2.0f * Math.Cos(lsp[i]));
            var map = f.Map[blockFlag];
            for (int i = 0; i < map.Length - 1;)
            {
                int cond = map[i], j = 0;
                float p = 0.5f, q = 0.5f, twoCosW = (float)(2.0f * Math.Cos(wstep * cond));
                for (; j + 1 < order; j += 2)
                {
                    q *= lsp[j] - twoCosW;
                    p *= lsp[j + 1] - twoCosW;
                }
                if (j == order)
                {
                    p *= p * (2.0f - twoCosW);
                    q *= q * (2.0f + twoCosW);
                }
                else
                {
                    q *= twoCosW - lsp[j];
                    p *= p * (4f - twoCosW * twoCosW);
                    q *= q;
                }
                if (p + q == 0.0) throw SharpFFException.InvalidData("Invalid codebook in vorbis_floor_decode.");
                q = (float)Math.Exp((amplitude * (ulong)f.AmplitudeOffset / (((1UL << f.AmplitudeBits) - 1) * Math.Sqrt(p + q)) - f.AmplitudeOffset) * .11512925f);
                do vec[i++] = q; while (map[i] == cond);
            }
            return true;
        }

        /// <summary>vorbis_floor1_decode; false for an unused channel.</summary>
        private static bool Floor1(VorbisSetup s, VorbisFloor f, ref BitReaderLE gb, Span<float> vec)
        {
            if (!gb.ReadBit()) return false;
            int range = f.Multiplier switch { 1 => 256, 2 => 128, 3 => 86, _ => 64 };
            Span<ushort> y = stackalloc ushort[258];
            Span<bool> flag = stackalloc bool[258];
            int bits = VorbisSetup.Ilog((uint)range - 1), offset = 2;
            y[0] = (ushort)gb.Read(bits);
            y[1] = (ushort)gb.Read(bits);
            foreach (byte c in f.PartitionClass)
            {
                int dim = f.ClassDimensions[c], cbits = f.ClassSubclasses[c], csub = (1 << cbits) - 1;
                uint cval = cbits == 0 ? 0 : (uint)gb.ReadVlc(s.Codebooks[f.ClassMasterbook[c]].Vlc);
                for (int j = 0; j < dim; j++)
                {
                    int book = f.SubclassBooks[c * 8 + ((int)cval & csub)], v = 0;
                    cval >>= cbits;
                    if (book >= 0 && (v = gb.ReadVlc(s.Codebooks[book].Vlc)) < 0) throw SharpFFException.InvalidData("Invalid codebook in vorbis_floor_decode.");
                    y[offset + j] = (ushort)v;
                }
                offset += dim;
            }

            // Amplitudes from the differences; y is replaced by the final values in place
            ReadOnlySpan<Floor1Entry> list = f.List;
            flag[0] = flag[1] = true;
            for (int i = 2; i < list.Length; i++)
            {
                ref readonly var e = ref list[i];
                int low = e.Low, high = e.High, dy = y[high] - y[low], adx = list[high].X - list[low].X;
                int off = Math.Abs(dy) * (e.X - list[low].X) / adx, predicted = dy < 0 ? y[low] - off : y[low] + off;
                int val = y[i];
                uint highRoom = (uint)(range - predicted), lowRoom = (uint)predicted, room = Math.Min(highRoom, lowRoom) * 2;
                if (val != 0)
                {
                    flag[low] = flag[high] = flag[i] = true;
                    if ((uint)val >= room) predicted = highRoom > lowRoom ? val : range - val - 1;
                    else predicted = (val & 1) != 0 ? predicted - (val + 1) / 2 : predicted + val / 2;
                }
                else flag[i] = false;
                y[i] = (ushort)Math.Clamp(predicted, 0, 65535);
            }

            // ff_vorbis_floor1_render_list
            int samples = Math.Min(list[1].X, vec.Length), lx = 0, ly = y[0] * f.Multiplier;
            for (int i = 1; i < list.Length && lx < samples; i++)
            {
                int pos = list[i].Sort;
                if (!flag[pos]) continue;
                int x1 = list[pos].X, y1 = y[pos] * f.Multiplier;
                RenderLine(lx, ly, Math.Min(x1, samples), y1, vec);
                (lx, ly) = (x1, y1);
            }
            if (lx < samples) RenderLine(lx, ly, samples, ly, vec);
            return true;
        }

        private static void RenderLine(int x0, int y0, int x1, int y1, Span<float> buf)
        {
            int dy = y1 - y0, adx = x1 - x0, ady = Math.Abs(dy), sy = dy < 0 ? -1 : 1, bas = dy / adx, err = -adx, y = y0;
            ReadOnlySpan<float> db = VorbisTables.Floor1InverseDb;
            buf = buf[x0..x1];
            if (dy == 0)
            {
                buf.Fill(db[Math.Min(y0, 255)]);
                return;
            }
            ady -= Math.Abs(bas) * adx;
            buf[0] = db[Math.Clamp(y, 0, 255)];
            for (int x = 1; x < buf.Length; x++)
            {
                y += bas;
                err += ady;
                int mask = ~(err >> 31); // err >= 0
                err -= adx & mask;
                y += sy & mask;
                buf[x] = db[Math.Clamp(y, 0, 255)];
            }
        }

        // ---------------------------------------------------------------- residues

        private static void Classify(VorbisCodebook book, VorbisResidue r, ref BitReaderLE gb, ReadOnlySpan<byte> skip, Span<byte> classifs, int partition, int partitions)
        {
            uint n = (uint)r.Classifications;
            for (int j = 0; j < skip.Length; j++)
            {
                if (skip[j] != 0) continue;
                int code = gb.ReadVlc(book.Vlc);
                if (code < 0) throw SharpFFException.InvalidData($"Invalid vlc code decoding {j} channel.");
                uint v = (uint)code;
                for (int i = partition + book.Dimensions - 1; i >= partition; i--)
                {
                    uint q = v / n;
                    if (i < partitions) classifs[j * partitions + i] = (byte)(v - q * n);
                    v = q;
                }
            }
        }

        /// <summary>vorbis_residue_decode; skip has one entry for each of the ch channels, which start at every vlen values of vec.</summary>
        private static void Residue(VorbisSetup s, VorbisResidue r, ref BitReaderLE reader, int ch, Span<byte> skip, Span<float> vec, int vlen, int chLeft)
        {
            if (r.Type > 2) throw SharpFFException.InvalidData("Invalid residue type while residue decode?!");
            var classBook = s.Codebooks[r.ClassBook];
            int partitions = r.Partitions, size = r.PartitionSize, used = ch;
            long maxOutput = (long)(ch - 1) * vlen;
            if (r.Type == 2)
            {
                for (int j = 1; j < ch; j++) skip[0] &= skip[j];
                if (skip[0] != 0) return;
                used = 1;
                maxOutput += r.End / ch;
            }
            else maxOutput += r.End;
            skip = skip[..used];
            bool libvorbisBug = false;
            if (maxOutput > (long)chLeft * vlen)
            {
                if (maxOutput > (long)chLeft * vlen + (uint)(size * used) / (uint)ch) throw SharpFFException.InvalidData("Insufficient output buffer");
                partitions--;
                libvorbisBug = true;
            }
            if (r.Classifs.Length < r.Partitions * used) r.Classifs = new byte[r.Partitions * used];
            var classifs = r.Classifs.AsSpan();
            var gb = reader;
            for (int pass = 0; pass <= r.MaxPass; pass++)
            {
                int offset = r.Begin;
                for (int p = 0; p < partitions;)
                {
                    if (pass == 0) Classify(classBook, r, ref gb, skip, classifs, p, partitions);
                    for (int i = 0; i < classBook.Dimensions && p < partitions; i++, p++, offset += size)
                        for (int j = 0; j < skip.Length; j++)
                        {
                            if (skip[j] != 0) continue;
                            int index = r.Books[classifs[j * partitions + p] * 8 + pass];
                            if (index < 0) continue;
                            var book = s.Codebooks[index];
                            if (book.Vectors is not { } vectors) continue;
                            if (gb.BitsLeft < 0)
                            {
                                Log.Error($"Overread {-gb.BitsLeft} bits");
                                reader = gb;
                                return;
                            }
                            int dim = book.Dimensions, step = size / dim;
                            if (r.Type == 2 && ch == 2 && (offset & 1) == 0 && (dim & 1) == 0)
                                Stereo(ref gb, book.Vlc, vectors, dim, step, vec.Slice(offset >> 1, step * dim / 2), vec.Slice((offset >> 1) + vlen, step * dim / 2));
                            else if (r.Type == 2) Interleaved(ref gb, book.Vlc, vectors, dim, step, vec, vlen, ch, offset);
                            else if (r.Type == 1) Linear(ref gb, book.Vlc, vectors, dim, step, vec.Slice(offset + j * vlen, step * dim));
                            else Scattered(ref gb, book.Vlc, vectors, dim, step, vec.Slice(offset + j * vlen, step * dim));
                        }
                }
                if (libvorbisBug && pass == 0) foreach (byte b in skip) if (b == 0) gb.ReadVlc(classBook.Vlc);
            }
            reader = gb;
        }

        private static void BadCode() => throw SharpFFException.InvalidData("invalid residue code");

        private static void Stereo(ref BitReaderLE reader, Vlc vlc, float[] vectors, int dim, int step, Span<float> l, Span<float> r)
        {
            var gb = reader;
            r = r[..l.Length];
            ReadOnlySpan<float> cv = vectors;
            if (dim == 2)
                for (int k = 0; k < l.Length; k++)
                {
                    int c = gb.ReadVlc(vlc);
                    if (c < 0) BadCode();
                    var v = cv.Slice(c * 2, 2);
                    l[k] += v[0];
                    r[k] += v[1];
                }
            else if (dim == 4)
                for (int k = 0; k < l.Length; k += 2)
                {
                    int c = gb.ReadVlc(vlc);
                    if (c < 0) BadCode();
                    var v = cv.Slice(c * 4, 4);
                    Span<float> a = l.Slice(k, 2), b = r.Slice(k, 2);
                    a[0] += v[0];
                    a[1] += v[2];
                    b[0] += v[1];
                    b[1] += v[3];
                }
            else
                for (int k = 0; k < step; k++)
                {
                    int c = gb.ReadVlc(vlc);
                    if (c < 0) BadCode();
                    var v = cv.Slice(c * dim, dim);
                    for (int i = 0; i + 1 < v.Length; i += 2)
                    {
                        l[i >> 1] += v[i];
                        r[i >> 1] += v[i + 1];
                    }
                    l = l[(dim >> 1)..];
                    r = r[(dim >> 1)..];
                }
            reader = gb;
        }

        private static void Interleaved(ref BitReaderLE reader, Vlc vlc, float[] vectors, int dim, int step, Span<float> vec, int vlen, int ch, int offset)
        {
            var gb = reader;
            int div = offset / ch, mod = offset - div * ch;
            for (int k = 0; k < step; k++)
            {
                int c = gb.ReadVlc(vlc);
                if (c < 0) BadCode();
                foreach (float v in vectors.AsSpan(c * dim, dim))
                {
                    vec[div + mod * vlen] += v;
                    if (++mod == ch)
                    {
                        div++;
                        mod = 0;
                    }
                }
            }
            reader = gb;
        }

        private static void Linear(ref BitReaderLE reader, Vlc vlc, float[] vectors, int dim, int step, Span<float> d)
        {
            var gb = reader;
            for (int k = 0; k < step; k++, d = d[dim..])
            {
                int c = gb.ReadVlc(vlc);
                if (c < 0) BadCode();
                ReadOnlySpan<float> v = vectors.AsSpan(c * dim, dim);
                if (v.Length == 2)
                {
                    d[1] += v[1];
                    d[0] += v[0];
                }
                else if (v.Length == 4) (Vector128.Create(v) + Vector128.Create((ReadOnlySpan<float>)d)).CopyTo(d);
                else for (int i = 0; i < v.Length; i++) d[i] += v[i];
            }
            reader = gb;
        }

        private static void Scattered(ref BitReaderLE reader, Vlc vlc, float[] vectors, int dim, int step, Span<float> d)
        {
            var gb = reader;
            for (int k = 0; k < step; k++)
            {
                int c = gb.ReadVlc(vlc);
                if (c < 0) BadCode();
                var v = vectors.AsSpan(c * dim, dim);
                for (int i = 0; i < v.Length; i++) d[k + i * step] += v[i];
            }
            reader = gb;
        }

        // ---------------------------------------------------------------- packets

        /// <summary>vorbis_parse_audio_packet up to the transform: returns the block flag of the packet.</summary>
        private int ParseAudioPacket(VorbisSetup s, ref BitReaderLE gb, out int previous)
        {
            if (gb.ReadBit()) throw SharpFFException.InvalidData("Not a Vorbis I audio packet.");
            int mode = 0;
            if (s.Modes.Length > 1 && (mode = (int)gb.Read(VorbisSetup.Ilog((uint)s.Modes.Length - 1))) >= s.Modes.Length) throw SharpFFException.InvalidData("invalid mode");
            var (blockFlag, mappingIndex) = s.Modes[mode];
            var mapping = s.Mappings[mappingIndex];
            previous = _previousWindow;
            int vlen = s.BlockSize[blockFlag] / 2, channels = s.Channels;
            if (blockFlag != 0)
            {
                int code = (int)gb.Read(2);
                if (previous < 0) previous = code >> 1;
            }
            else if (previous < 0) previous = 0;

            Span<float> residues = _residues.AsSpan(0, channels * vlen), floors = _floors.AsSpan(0, channels * vlen);
            residues.Clear();
            for (int i = 0; i < channels; i++)
            {
                var floor = s.Floors[mapping.SubmapFloor[mapping.Mux[i]]];
                var vec = floors.Slice(i * vlen, vlen);
                bool used = floor.Type == 1 ? Floor1(s, floor, ref gb, vec) : Floor0(s, floor, blockFlag, ref gb, vec);
                if (used && floor.Type == 1 && floor.List[1].X < vlen) vec[floor.List[1].X..].Clear();
                _noResidue[i] = used ? (byte)0 : (byte)1;
            }

            // Nonzero vector propagate
            for (int i = mapping.Magnitude.Length - 1; i >= 0; i--)
            {
                ref byte m = ref _noResidue[mapping.Magnitude[i]];
                ref byte a = ref _noResidue[mapping.Angle[i]];
                if ((m & a) != 0) continue;
                // a channel without a floor stays silent: C multiplies by its cleared floor
                if (m != 0) floors.Slice(mapping.Magnitude[i] * vlen, vlen).Clear();
                if (a != 0) floors.Slice(mapping.Angle[i] * vlen, vlen).Clear();
                m = a = 0;
            }

            int resNum = 0, left = channels, start = 0;
            for (int i = 0; i < mapping.Submaps; i++)
            {
                int ch = 0;
                for (int j = 0; j < channels; j++)
                    if (mapping.Mux[j] == i)
                    {
                        _resChan[j] = (byte)resNum++;
                        _doNotDecode[ch++] = _noResidue[j];
                    }
                if (ch == 0) continue;
                Residue(s, s.Residues[mapping.SubmapResidue[i]], ref gb, ch, _doNotDecode.AsSpan(0, ch), residues[start..], vlen, left);
                start += ch * vlen;
                left -= ch;
            }
            if (left > 0) throw SharpFFException.InvalidData("channels without a submap");

            for (int i = mapping.Magnitude.Length - 1; i >= 0; i--)
            {
                int m = _resChan[mapping.Magnitude[i]], a = _resChan[mapping.Angle[i]];
                if (m != a) InverseCoupling(residues.Slice(m * vlen, vlen), residues.Slice(a * vlen, vlen));
            }
            for (int j = 0; j < channels; j++)
            {
                var res = residues.Slice(_resChan[j] * vlen, vlen);
                if (_noResidue[j] != 0) res.Clear();
                else
                {
                    var floor = floors.Slice(j * vlen, vlen);
                    FloatDsp.Mul(floor, floor, res);
                    _mdct[blockFlag].Transform(floor, res);
                }
            }
            _previousWindow = blockFlag;
            return blockFlag;
        }

        /// <summary>vorbis_inverse_coupling.</summary>
        private static void InverseCoupling(Span<float> mag, Span<float> ang)
        {
            ang = ang[..mag.Length];
            var sign = Vector256.Create(-0f);
            while (mag.Length >= 8)
            {
                Vector256<float> m = Vector256.Create((ReadOnlySpan<float>)mag), a = Vector256.Create((ReadOnlySpan<float>)ang);
                // d = the angle with the sign of the magnitude: m - d and m, or m and m + d
                var positive = Vector256.GreaterThan(a, Vector256<float>.Zero);
                var d = a ^ Vector256.AndNot(sign, Vector256.GreaterThan(m, Vector256<float>.Zero));
                (m + Vector256.AndNot(d, positive)).CopyTo(mag);
                (m - (d & positive)).CopyTo(ang);
                mag = mag[8..];
                ang = ang[8..];
            }
        }

        /// <summary>Overlap/add with the previous block, and save the second half of this one.</summary>
        private void Overlap(VorbisSetup s, int ch, int blockFlag, int previous, Span<float> ret)
        {
            int bs0 = s.BlockSize[0], bs1 = s.BlockSize[1], size = s.BlockSize[blockFlag], quarter = size / 4;
            var buf = _residues.AsSpan(_resChan[ch] * (size / 2), size / 2);
            var saved = _saved.AsSpan(ch * (bs1 / 4), bs1 / 4);
            var win = _window[blockFlag & previous];
            int gap = (bs1 - bs0) / 4;
            if (blockFlag == previous) FloatDsp.MulWindow(ret, saved, buf, win, quarter);
            else if (blockFlag > previous)
            {
                FloatDsp.MulWindow(ret, saved, buf, win, bs0 / 4);
                buf.Slice(bs0 / 4, gap).CopyTo(ret[(bs0 / 2)..]);
            }
            else
            {
                saved[..gap].CopyTo(ret);
                FloatDsp.MulWindow(ret[gap..], saved[gap..], buf, win, bs0 / 4);
            }
            buf[quarter..].CopyTo(saved);
        }
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void RegisterVorbis() => CodecRegistry.Add(new DecoderInfo("vorbis", CodecId.Vorbis, static (p, o) => new Vorbis.VorbisDecoder(p, o)));
    }
}
