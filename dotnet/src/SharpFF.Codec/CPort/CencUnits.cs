// Port of mov_cenc_write_units and get_tiles_info of libavformat/movenccenc.c (LGPL-2.1-or-later).
#nullable disable
using System;
using System.Collections.Generic;
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal partial class Cbs
{
    /// <summary>
    /// Finds the parts of a packet that common encryption leaves in the clear (headers) and those that it encrypts (slice data).
    /// The result refers to memory that stays valid until the next packet.
    /// </summary>
    public sealed class CencUnits : IDisposable
    {
        /// <summary>A piece of the output. Without an array it is a 32-bit big-endian length.</summary>
        public readonly record struct Piece(byte[] Array, int Offset, int Length, bool Encrypt)
        {
            public ReadOnlySpan<byte> Span => Array.AsSpan(Offset, Length);
        }

        private record struct Tile(uint Encrypted, uint Clear, PU8 Data);

        public readonly List<Piece> Pieces = [];
        public readonly List<(uint Clear, uint Encrypted)> Subsamples = [];

        private readonly CodedBitstreamFragment _td = new();
        private readonly CodecId _id;
        private readonly bool _ctr;
        private readonly CodedBitstreamH2645Context _h2645;
        private CodedBitstreamContext _cbc;
        private Tile[] _tiles = [];
        private int _tileCols, _tileRows, _tileSizeBytes, _tgStart, _tgEnd, _attached;
        private uint _sliceId;
        private bool _colourPlane, _redundantPicCount;

        public CencUnits(CodecParameters par, bool ctr)
        {
            (_id, _ctr) = (par.CodecId, ctr);
            Check(ff_cbs_init(ref _cbc, (int)_id, null));
            if (_id == CodecId.Av1)
            {
                _cbc.decompose_unit_types = PU32.Of([AV1_OBU_TEMPORAL_DELIMITER, AV1_OBU_SEQUENCE_HEADER, AV1_OBU_METADATA, AV1_OBU_FRAME_HEADER, AV1_OBU_TILE_GROUP, AV1_OBU_FRAME]);
                _cbc.nb_decompose_unit_types = 6;
            }
            if (_id == CodecId.H264) _h2645 = As<CodedBitstreamH264Context>(_cbc.priv_data).common;
            if (_id == CodecId.Hevc) _h2645 = As<CodedBitstreamH265Context>(_cbc.priv_data).common;
            // C reads the headers of the stream for cbcs only
            if (!ctr && _id != CodecId.Vp9) Read(par.ExtraData, 1);
        }

        private static void Check(int ret)
        {
            if (ret < 0) throw new SharpFFException(ret == -1163346256 ? ErrorCode.NotSupported : ret == -22 ? ErrorCode.InvalidArgument : ErrorCode.InvalidData, "Unable to read the units of the packet");
        }

        private void Read(ReadOnlySpan<byte> d, int header)
        {
            ff_cbs_fragment_reset(_td);
            var b = RefBuffer.Rent(d.Length + 64);
            try
            {
                d.CopyTo(b.Array);
                b.Array.AsSpan(d.Length, 64).Clear();
                Check(ReadData(_cbc, _td, b, new(b.Array), d.Length, header));
            }
            catch (Exception e) when (e is IndexOutOfRangeException or NullReferenceException or ArgumentException or OverflowException) { throw SharpFFException.InvalidData("Unable to read the units of the packet"); }
            finally { b.Release(); }
        }

        private void Tiles(AV1RawTileGroup g)
        {
            int count = _tileCols * _tileRows;
            if (g.tg_end >= count) throw SharpFFException.InvalidData("damaged tile group");
            if (_tiles.Length < count) _tiles = new Tile[count];
            (_tgStart, _tgEnd) = (g.tg_start, g.tg_end);
            var d = g.tile_data.data;
            int left = (int)g.tile_data.data_size;
            for (int i = _tgStart; i <= _tgEnd; i++)
            {
                if (i == _tgEnd)
                {
                    _tiles[i] = _ctr ? new((uint)left & ~15u, (uint)left & 15, d) : new((uint)left, 0, d);
                    return;
                }
                int bytes = _tileSizeBytes + 1;
                if (left < bytes) throw SharpFFException.InvalidData("damaged tile group");
                uint size = 0;
                for (int k = 0; k < bytes; k++) size |= (uint)d[k] << 8 * k;
                left -= bytes;
                if ((uint)left <= size) throw SharpFFException.InvalidData("damaged tile group");
                size++;
                _tiles[i] = _ctr ? new(size & ~15u, (size & 15) + (uint)bytes, d) : new(size, (uint)bytes, d);
                d += bytes + (int)size;
                left -= (int)size;
            }
        }

        private void Write(PU8 d, long size, bool encrypt = false)
        {
            if (size > 0) Pieces.Add(new(d.A, d.O, (int)size, encrypt));
        }

        /// <summary>The escape bytes in the first bytes of a unit, which the header size does not count.</summary>
        private static int Escapes(ReadOnlySpan<byte> raw, int header)
        {
            int n = 0, zeros = 0, pos = 0;
            foreach (byte b in raw)
            {
                if (zeros >= 2 && b == 3)
                {
                    if (pos - 1 >= header) break;
                    n++;
                    zeros = 0;
                    continue;
                }
                zeros = b == 0 ? zeros + 1 : 0;
                pos++;
                if (pos > header + 1) break;
            }
            return n;
        }

        /// <summary>Returns the size of the output.</summary>
        public int Split(Packet pkt, bool filterPs)
        {
            Pieces.Clear();
            Subsamples.Clear();
            if (pkt.GetSideData(PacketSideDataType.NewExtradata) is { } extra)
            {
                if (_h2645 is not null) _h2645.mp4 = _h2645.nal_length_size = 0;
                Read(extra, 1);
            }
            Read(pkt.Data, 0);
            if (_td.nb_units == 0) throw SharpFFException.InvalidArgument("No bitstream unit detected in this packet");
            try { return Units(filterPs); }
            catch (Exception e) when (e is IndexOutOfRangeException or NullReferenceException or ArgumentException or OverflowException) { throw SharpFFException.InvalidData("Unable to read the units of the packet"); }
        }

        private int Units(bool filterPs)
        {
            _attached = -1;
            int header = _id == CodecId.H264 ? 1 : _id == CodecId.Hevc ? 2 : 0, offset = 0;
            long clear = 0, written = 0, sliceHeader = 0;
            if (_h2645 is not null && _td.nb_units != _h2645.read_packet.nb_nals)
                throw SharpFFException.InvalidArgument("Number of units must match the number of NALU in the packet. Please check the input is not layered HEVC which is not supported.");
            var cur = _td.data;
            for (int i = 0; i < _td.nb_units; i++)
            {
                var unit = _td.units[i];
                long size = (long)unit.data_size;
                if (_h2645 is null) cur = unit.data;
                else
                {
                    if (filterPs && _id == CodecId.Hevc && unit.type is >= 32 and <= 34) continue;
                    var nal = _h2645.read_packet.nals[i];
                    int prefix = _h2645.nal_length_size;
                    size = nal.raw_size;
                    cur = nal.raw_data;
                    if (prefix == 0)
                    {
                        while (size > 0 && cur[(int)size - 1] == 0) size--;
                        Pieces.Add(new(null, 0, (int)size, false));
                        prefix = 4;
                        Write(cur, header);
                    }
                    else
                    {
                        cur.O -= prefix;
                        Write(cur, prefix + header);
                        cur.O += prefix;
                    }
                    offset = prefix + header;
                    cur.O += header;
                    written += offset;
                }

                bool vcl = true;
                switch (_id)
                {
                    case CodecId.Hevc:
                        if (unit.type is <= 9 or >= 16 and <= 21)
                        {
                            var s = As<H265RawSlice>(unit.content);
                            sliceHeader = (long)unit.data_size - (long)s.data_size - header + (s.data_bit_start + 7 >> 3);
                        }
                        else vcl = false;
                        break;
                    case CodecId.H264:
                        sliceHeader = 0;
                        if (unit.type is 1 or 5 or 19 or 2)
                        {
                            var s = As<H264RawSlice>(unit.content);
                            int bits = s.data_bit_start;
                            if (unit.type == 2)
                            {
                                var g = new GetBitContext();
                                Check(init_get_bits(g, s.data, 8 * (int)s.data_size));
                                skip_bits_long(g, bits);
                                _sliceId = get_ue_golomb_long(g);
                                var c = As<CodedBitstreamH264Context>(_cbc.priv_data);
                                var pps = c.pps[s.header.pic_parameter_set_id];
                                _redundantPicCount = pps.redundant_pic_cnt_present_flag != 0;
                                _colourPlane = c.sps[pps.seq_parameter_set_id].separate_colour_plane_flag != 0;
                                bits = get_bits_count(g);
                                _attached = i;
                                while (_attached + 1 < _td.nb_units && _h2645.read_packet.nals[_attached + 1].type is 3 or 4) _attached++;
                            }
                            sliceHeader = (long)unit.data_size - (long)s.data_size - header + (bits + 7 >> 3);
                        }
                        else if (unit.type is 3 or 4)
                        {
                            var g = new GetBitContext();
                            g.CopyFrom(_h2645.read_packet.nals[i].gb);
                            if (i > _attached || _sliceId != get_ue_golomb_long(g)) throw SharpFFException.InvalidData("B/C partition does not match A partition");
                            if (_colourPlane) skip_bits_long(g, 2);
                            if (_redundantPicCount && get_ue_golomb(g) < 0) throw SharpFFException.InvalidData("damaged data partition");
                            if (get_bits_left(g) < 0) throw SharpFFException.InvalidData("Truncated slice data partition");
                            sliceHeader = (get_bits_count(g) + 7 >> 3) - header;
                        }
                        else vcl = false;
                        break;
                    case CodecId.Av1:
                        var obu = As<AV1RawOBU>(unit.content);
                        if (unit.type is AV1_OBU_TILE_GROUP or AV1_OBU_FRAME)
                        {
                            var g = unit.type == AV1_OBU_FRAME ? obu.obu.frame.tile_group : obu.obu.tile_group;
                            if (unit.type == AV1_OBU_FRAME) Layout(obu.obu.frame.header);
                            Tiles(g);
                            sliceHeader = (long)unit.data_size - (long)g.tile_data.data_size;
                        }
                        else
                        {
                            vcl = false;
                            if (unit.type == AV1_OBU_FRAME_HEADER) Layout(obu.obu.frame_header);
                            else if (unit.type is not (AV1_OBU_SEQUENCE_HEADER or AV1_OBU_METADATA))
                            {
                                cur.O += (int)size;
                                continue;
                            }
                        }
                        break;
                    default:
                        long data = (long)As<VP9RawFrame>(unit.content).data_size;
                        sliceHeader = (long)unit.data_size - data + (data & 15);
                        break;
                }

                if (!vcl)
                {
                    long rest = size - header;
                    Write(cur, rest);
                    cur.O += (int)rest;
                    clear += rest + offset;
                    written += rest;
                    continue;
                }
                if (_id == CodecId.Av1)
                {
                    Write(cur, sliceHeader);
                    written += sliceHeader;
                    clear += sliceHeader;
                    for (int j = _tgStart; j <= _tgEnd; j++)
                    {
                        var t = _tiles[j];
                        cur = t.Data;
                        Write(cur, t.Clear);
                        clear += t.Clear;
                        cur.O += (int)t.Clear;
                        written += t.Clear + t.Encrypted;
                        if (t.Encrypted == 0) continue;
                        Subsamples.Add(((uint)clear, t.Encrypted));
                        Write(cur, t.Encrypted, true);
                        clear = 0;
                    }
                    continue;
                }
                if (_h2645 is not null)
                {
                    var nal = _h2645.read_packet.nals[i];
                    sliceHeader += Escapes(nal.raw_data.Bytes(nal.raw_size), (int)(header + sliceHeader));
                }
                long body = size - sliceHeader - header;
                if (body < 0) throw SharpFFException.InvalidData("damaged slice header");
                Write(cur, sliceHeader);
                cur.O += (int)sliceHeader;
                Subsamples.Add(((uint)(sliceHeader + offset + clear), (uint)body));
                Write(cur, body, true);
                clear = 0;
                cur.O += (int)body;
                written += sliceHeader + body;
            }
            if (_id == CodecId.Vp9 && (long)_td.data_size - (cur.O - _td.data.O) is > 0 and var index)
            {
                Subsamples.Add(((uint)(clear + index), 0));
                Write(cur, index);
                written += index;
                clear = 0;
            }
            if (clear != 0) Subsamples.Add(((uint)clear, 0));
            return (int)written;
        }

        private void Layout(AV1RawFrameHeader h) => (_tileCols, _tileRows, _tileSizeBytes) = (h.tile_cols, h.tile_rows, h.tile_size_bytes_minus1);

        public void Dispose()
        {
            ff_cbs_fragment_free(_td);
            ff_cbs_close(ref _cbc);
        }
    }
}
