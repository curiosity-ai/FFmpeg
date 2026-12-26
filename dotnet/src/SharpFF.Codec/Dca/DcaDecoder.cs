// Port of libavcodec/dcadec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Dca;
using SharpFF.Util;
using static SharpFF.Codec.Dca.DcaConst;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SharpFF.Tests")]

namespace SharpFF.Codec.Dca
{
    /// <summary>
    /// DTS Coherent Acoustics with all extensions. CRCs are only checked with
    /// -err_detect crccheck or careful, as in C.
    /// </summary>
    internal sealed class DcaDecoder : Decoder
    {
        public const int PacketCore = 1, PacketExss = 2, PacketXll = 4, PacketLbr = 8, PacketMaskBits = 15, PacketRecovery = 16, PacketResidual = 32;
        private const int MinPacket = 16, MaxPacket = 0x104000, MatrixEncodingSideData = 3;

        public readonly DcaCore Core;
        public readonly DcaExss Exss = new();
        private readonly DcaXll _xll;
        private readonly DcaLbr _lbr;
        public int PacketMask, RequestLayout;
        public readonly bool CoreOnly, BedOnly, CodedOrder;
        public bool BitExact => Options.BitExact;
        private byte[] _buffer = [];
        private int _layoutMask;
        private readonly int[] _layoutRemap = new int[SpeakerCount];
        private ChannelLayout _layout;
        private ulong _fixedMask;
        private readonly SideData?[] _matrix = new SideData?[8];

        public DcaDecoder(CodecParameters par, CodecOptions options) : base(par, options)
        {
            (Core, _xll, _lbr) = (new(this), new(this), new(this));
            CoreOnly = options.GetInt("core_only", 0) != 0;
            CodedOrder = options.TryGetValue("channel_order", out var o) && o is "coded" or "1";
            if (options.TryGetValue("downmix", out var s) && ChannelLayout.TryParse(s, out var l))
            {
                ulong mask = l.Mask;
                RequestLayout = mask switch { 3 or 0x60000000 => LayoutStereo, 0x607 => Layout5Point0, 0x60f => Layout5Point1, _ => 0 };
                BedOnly = mask == 0x63f;
            }
        }

        public Frame CreateFrame() => NewFrame();
        internal ErrorDetection Detection => Detect;
        internal bool Exploding => Explode;

        /// <summary>ff_dca_export_downmix_matrix: AV_FRAME_DATA_DOWNMIX_MATRIX with the weights of the stereo downmix. The data of the last frame is used again when it is the same.</summary>
        public void SetDownmixMatrix(Frame f, int type, int mask, ReadOnlySpan<int> coeff, ReadOnlySpan<int> remap)
        {
            int n = System.Numerics.BitOperations.PopCount((uint)mask);
            Span<byte> d = stackalloc byte[24 + 16 * n];
            d.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(d, type);
            BinaryPrimitives.WriteInt32LittleEndian(d[4..], n);
            BinaryPrimitives.WriteInt32LittleEndian(d[8..], 2 * n);
            BinaryPrimitives.WriteInt64LittleEndian(d[16..], 24);
            int at = 0;
            for (int s = 0; s < 28; s++)
            {
                if ((mask & 1 << s) == 0) continue;
                int i = remap[..n].IndexOf(s);
                if (i >= 0)
                {
                    BinaryPrimitives.WriteDoubleLittleEndian(d[(24 + 8 * i)..], coeff[at] * (1.0 / 32768));
                    BinaryPrimitives.WriteDoubleLittleEndian(d[(24 + 8 * (n + i))..], coeff[n + at] * (1.0 / 32768));
                }
                at++;
            }
            if (_downmix is null || !d.SequenceEqual(_downmix.Data)) _downmix = new(DownmixMatrixSideData, d.ToArray());
            (f.SideData ??= new(2)).Add(_downmix);
        }
        private const int DownmixMatrixSideData = 37;
        private SideData? _downmix;

        /// <summary>ff_dca_set_channel_layout with the result cached.</summary>
        public ChannelLayout SetLayout(Span<int> remap, int mask)
        {
            if (mask != _layoutMask) (_layout, _layoutMask) = (DcaDsp.SetChannelLayout(_layoutRemap, mask, CodedOrder), mask);
            _layoutRemap.CopyTo(remap);
            return Par.ChannelLayout = _layout;
        }

        public ChannelLayout LayoutFromMask(ulong mask)
        {
            if (mask != _fixedMask) (_layout, _layoutMask, _fixedMask) = (ChannelLayout.FromMask(mask), 0, mask);
            return Par.ChannelLayout = _layout;
        }

        /// <summary>ff_side_data_update_matrix_encoding.</summary>
        public void SetMatrixEncoding(Frame f, int m) => (f.SideData ??= new(2)).Add(_matrix[m] ??= new(MatrixEncodingSideData, [(byte)m, 0, 0, 0]));

        protected override void Decode(Packet packet)
        {
            ReadOnlySpan<byte> input = packet.PaddedData;
            int size = packet.Size, prev = PacketMask;
            if (size is < MinPacket or > MaxPacket) throw Bad("packet size");
            uint mrk = BinaryPrimitives.ReadUInt32BigEndian(input);
            if (mrk is not (SyncCoreBe or SyncSubstream))
            {
                if (_buffer.Length < size + 2 * FFConst.InputPadding) _buffer = new byte[size + size / 16 + 2 * FFConst.InputPadding];
                int ret = -1;
                for (int i = 0; i < size - MinPacket + 1 && ret < 0; i++) ret = DcaCoreHeader.Convert(input[i..size], _buffer);
                if (ret < 0) throw Bad("sync word");
                _buffer.AsSpan(ret, FFConst.InputPadding).Clear();
                input = _buffer;
                size = ret;
            }
            PacketMask = 0;
            var core = input;
            int coreSize = size;
            if (BinaryPrimitives.ReadUInt32BigEndian(input) == SyncCoreBe)
            {
                Core.Parse(input, size);
                PacketMask |= PacketCore;
                int frame = MathUtil.Align(Core.FrameSize, 4);
                if (size - 4 > frame)
                {
                    input = input[frame..];
                    size -= frame;
                }
            }
            if (!CoreOnly)
            {
                bool asset = false;
                if (BinaryPrimitives.ReadUInt32BigEndian(input) == SyncSubstream)
                    try
                    {
                        Exss.Parse(input, size, this);
                        PacketMask |= PacketExss;
                        asset = true;
                    }
                    catch (SharpFFException e) when (!Explode) { Log.Warn(e.Message); }
                if (asset && (Exss.A.ExtensionMask & ExssXll) != 0)
                    try
                    {
                        if (_xll.Parse(input, Exss.A)) PacketMask |= PacketXll;
                        else if ((prev & PacketXll) != 0 && (PacketMask & PacketCore) != 0) PacketMask |= PacketXll | PacketRecovery;
                    }
                    catch (SharpFFException e) when (!Explode) { Log.Warn(e.Message); }
                if (asset && (Exss.A.ExtensionMask & ExssLbr) != 0)
                    try
                    {
                        _lbr.Parse(input, Exss.A);
                        PacketMask |= PacketLbr;
                    }
                    catch (SharpFFException e) when (!Explode) { Log.Warn(e.Message); }
                if ((PacketMask & PacketCore) != 0) Core.ParseExtensions(core, coreSize, input, Exss.A, asset);
            }

            Frame f;
            if ((PacketMask & PacketLbr) != 0) f = _lbr.FilterFrame();
            else if ((PacketMask & PacketXll) != 0)
            {
                if ((PacketMask & PacketCore) != 0)
                {
                    Core.FilterFixed(_xll.Set0Freq == 96000 && Core.SampleRate == 48000 ? 1 : -1);
                    if ((prev & PacketResidual) == 0 && _xll.HasResidualSets && _xll.SetCount > 1) PacketMask |= PacketRecovery;
                    PacketMask |= PacketResidual;
                }
                try { f = _xll.FilterFrame(); }
                catch (SharpFFException e) when (e.Code == ErrorCode.InvalidData && (PacketMask & PacketCore) != 0 && !Explode)
                {
                    Log.Warn(e.Message);
                    f = Core.FilterFrame();
                }
            }
            else if ((PacketMask & PacketCore) != 0)
            {
                f = Core.FilterFrame();
                if (Core.FixedMode) PacketMask |= PacketResidual;
            }
            else throw Bad("packet: no valid DCA sub-stream found");
            SetTiming(f, packet);
            Output(f);
        }

        protected override void ResetState()
        {
            Core.Flush();
            _xll.Flush();
            _lbr.Flush();
            PacketMask &= PacketMaskBits;
        }
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void RegisterDca()
        {
            CodecRegistry.Add(new DecoderInfo("dca", CodecId.Dts, static (p, o) => new DcaDecoder(p, o)));
            CodecRegistry.Add(new EncoderInfo("dca", CodecId.Dts, static (p, t, o) => new DcaEncoder(p, t, o),
                SampleFormats: [SampleFormat.S32], SampleRates: DcaEncoder.Rates, ChannelLayouts: DcaEncoder.Layouts));
        }

        static partial void ParseDca() => ParserRegistry.Add(CodecId.Dts, static () => new DcaParser());
    }
}
