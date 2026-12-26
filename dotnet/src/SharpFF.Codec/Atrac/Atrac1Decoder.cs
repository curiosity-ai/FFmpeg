// Port of libavcodec/atrac1.c (LGPL-2.1-or-later).
using SharpFF.Codec.Wma;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Atrac;

internal sealed class Atrac1Decoder : Decoder
{
    private const int UnitSize = 212, Samples = 512, MaxBfu = 52;

    private sealed class Unit
    {
        public readonly int[] Log2Blocks = new int[3];
        public float[] Spec0 = new float[Samples], Spec1 = new float[Samples];
        public readonly float[] Delay1 = new float[46], Delay2 = new float[46], Last = new float[256 + 39];
    }

    private static ReadOnlySpan<byte> Amount1 => [20, 28, 32, 36, 40, 44, 48, 52];
    private static ReadOnlySpan<byte> Amount2 => [0, 112, 176, 208];
    private static ReadOnlySpan<byte> Amount3 => [0, 24, 36, 48, 72, 108, 132, 156];
    private static ReadOnlySpan<byte> Bands => [0, 20, 36, 52];
    private static ReadOnlySpan<byte> SpecsPerBfu =>
    [
        8, 8, 8, 8, 4, 4, 4, 4, 8, 8, 8, 8, 6, 6, 6, 6, 6, 6, 6, 6,
        6, 6, 6, 6, 7, 7, 7, 7, 9, 9, 9, 9, 10, 10, 10, 10,
        12, 12, 12, 12, 12, 12, 12, 12, 20, 20, 20, 20, 20, 20, 20, 20,
    ];
    private static ReadOnlySpan<ushort> StartLong =>
    [
        0, 8, 16, 24, 32, 36, 40, 44, 48, 56, 64, 72, 80, 86, 92, 98, 104, 110, 116, 122,
        128, 134, 140, 146, 152, 159, 166, 173, 180, 189, 198, 207, 216, 226, 236, 246,
        256, 268, 280, 292, 304, 316, 328, 340, 352, 372, 392, 412, 432, 452, 472, 492,
    ];
    private static ReadOnlySpan<ushort> StartShort =>
    [
        0, 32, 64, 96, 8, 40, 72, 104, 12, 44, 76, 108, 20, 52, 84, 116, 26, 58, 90, 122,
        128, 160, 192, 224, 134, 166, 198, 230, 141, 173, 205, 237, 150, 182, 214, 246,
        256, 288, 320, 352, 384, 416, 448, 480, 268, 300, 332, 364, 396, 428, 460, 492,
    ];

    private readonly Unit[] _units;
    private readonly Mdct[] _mdct;
    private readonly float[] _spec = new float[Samples], _low = new float[128], _mid = new float[128], _high = new float[256];
    private readonly float[] _temp = new float[256], _iqmf = new float[512 + 46], _out = new float[Samples];

    public Atrac1Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        int channels = Par.ChannelLayout.Channels;
        if (channels is < 1 or > 8) throw SharpFFException.InvalidArgument($"Unsupported number of channels: {channels}");
        if (Par.BlockAlign <= 0) throw SharpFFException.NotSupported("Unsupported block align.");
        Par.SampleFormat = SampleFormat.FltP;
        const float scale = -1f / (1 << 15);
        _mdct = [new(32, true, scale), new(128, true, scale), new(256, true, scale)];
        _units = new Unit[channels];
        for (int i = 0; i < channels; i++) _units[i] = new();
    }

    private static bool BlockSizes(ref BitReader gb, int[] log2)
    {
        for (int i = 0; i < 2; i++)
        {
            int v = (int)gb.Read(2);
            if ((v & 1) != 0) return false;
            log2[i] = 2 - v;
        }
        int h = (int)gb.Read(2);
        if (h != 0 && h != 3) return false;
        log2[2] = 3 - h;
        gb.Skip(2);
        return true;
    }

    private bool Unpack(ref BitReader gb, Unit u)
    {
        Span<byte> wl = stackalloc byte[MaxBfu], sf = stackalloc byte[MaxBfu];
        wl.Clear();
        sf.Clear();
        int n = Amount1[(int)gb.Read(3)], used = n * 10 + 32 + Amount2[(int)gb.Read(2)] + (Amount3[(int)gb.Read(3)] << 1);
        for (int i = 0; i < n; i++) wl[i] = (byte)gb.Read(4);
        for (int i = 0; i < n; i++) sf[i] = (byte)gb.Read(6);
        for (int band = 0; band < 3; band++)
            for (int b = Bands[band]; b < Bands[band + 1]; b++)
            {
                int count = SpecsPerBfu[b], len = wl[b] == 0 ? 0 : wl[b] + 1;
                used += len * count;
                if (used > UnitSize * 8) return false;
                var d = _spec.AsSpan(u.Log2Blocks[band] != 0 ? StartShort[b] : StartLong[b], count);
                if (len == 0)
                {
                    d.Clear();
                    continue;
                }
                float scale = AtracDsp.SfTable[sf[b]], max = 1f / ((1 << (len - 1)) - 1);
                for (int i = 0; i < d.Length; i++) d[i] = gb.ReadSigned(len) * scale * max;
            }
        return true;
    }

    private void Transform(Unit u)
    {
        int reference = 0, pos = 0;
        for (int band = 0; band < 3; band++)
        {
            int samples = band == 2 ? 256 : 128, blocks = 1 << u.Log2Blocks[band], size = blocks == 1 ? samples : 32;
            float[] o = band == 0 ? _low : band == 1 ? _mid : _high, cur = u.Spec0;
            var mdct = _mdct[size == 32 ? 0 : band == 2 ? 2 : 1];
            Span<float> prev = u.Spec1.AsSpan(reference + samples - 16, 16);
            for (int j = 0; j < blocks; j++)
            {
                var s = _spec.AsSpan(pos, size);
                if (band != 0) s.Reverse();
                int start = j * size;
                var d = cur.AsSpan(reference + start, size);
                mdct.Transform(s, d);
                FloatDsp.MulWindow(o.AsSpan(start), prev, d, WmaCommon.SineWindow(5), 16);
                prev = d[16..];
                pos += size;
            }
            if (blocks == 1) cur.AsSpan(reference + 16, samples - 32).CopyTo(o.AsSpan(32));
            reference += samples;
        }
        (u.Spec0, u.Spec1) = (u.Spec1, u.Spec0);
    }

    protected override void Decode(Packet packet)
    {
        var data = (ReadOnlySpan<byte>)packet.Data;
        for (bool first = true; data.Length > 0; first = false)
        {
            if (data.Length < UnitSize * _units.Length) throw SharpFFException.InvalidData("Not enough data to decode!");
            var f = NewFrame();
            f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, Samples, Par.SampleRate);
            for (int c = 0; c < _units.Length; c++)
            {
                var u = _units[c];
                var gb = new BitReader(data.Slice(UnitSize * c, UnitSize));
                if (!BlockSizes(ref gb, u.Log2Blocks) || !Unpack(ref gb, u))
                {
                    Recycle(f);
                    throw SharpFFException.InvalidData("damaged ATRAC1 sound unit");
                }
                Transform(u);
                AtracDsp.Iqmf(_low, _mid, 128, _temp, u.Delay1, _iqmf);
                u.Last.AsSpan(256, 39).CopyTo(u.Last);
                _high.CopyTo(u.Last.AsSpan(39));
                AtracDsp.Iqmf(_temp, u.Last, 256, _out, u.Delay2, _iqmf);
                Bytes.Write(_out, f.AudioData(c));
            }
            data = data[Math.Min(Par.BlockAlign, data.Length)..];
            MoreInPacket = data.Length > 0;
            SetTiming(f, packet);
            if (!first) f.Pts = f.PktDts = f.BestEffortTimestamp = FFConst.NoPts;
            Output(f);
        }
    }
}
