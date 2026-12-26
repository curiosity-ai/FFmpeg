// Port of libavcodec/mlp_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Mlp;

internal sealed class MlpParser : Parser
{
    private readonly FrameCombiner _pc = new();
    private uint _state;
    private int _left, _substreams;
    private bool _sync;

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        IsKey = false;
        frame = default;
        if (input.IsEmpty) return 0;
        int consumed;
        if (!_sync)
        {
            int pending = _pc.Pending.Length;
            for (int i = 0; i < input.Length; i++)
            {
                _state = _state << 8 | input[i];
                if ((_state & 0xfffffffe) != 0xf8726fba || pending + i < 7) continue;
                (_sync, _left) = (true, 0);
                _pc.Combine(input, i - 7, out consumed);
                return consumed;
            }
            _pc.Combine(input, int.MaxValue, out consumed);
            return consumed;
        }
        if (_left == 0)
        {
            var p = _pc.Pending;
            if (p.Length + input.Length < 2)
            {
                _pc.Combine(input, int.MaxValue, out consumed);
                return consumed;
            }
            _left = (((p.Length > 0 ? p[0] : input[0]) << 8 | (p.Length > 1 ? p[1] : input[1 - p.Length])) & 0xfff) * 2;
            if (_left <= 0)
            {
                _sync = false;
                return 1;
            }
            _left -= p.Length;
        }
        if (_left > input.Length)
        {
            _pc.Combine(input, int.MaxValue, out consumed);
            _left -= input.Length;
            return consumed;
        }
        frame = _pc.Combine(input, _left, out consumed);
        _left = 0;
        if (Inspect(frame)) return consumed;
        frame = default;
        _sync = false;
        return 1;
    }

    /// <summary>The second half of mlp_parse; false when the sync was lost.</summary>
    private bool Inspect(ReadOnlySpan<byte> d)
    {
        if (d.Length < 8 || (BinaryPrimitives.ReadUInt32BigEndian(d[4..]) & 0xfffffffe) != 0xf8726fba)
        {
            int p = 0;
            byte parity = 0;
            for (int i = -1; i < _substreams; i++)
            {
                int n = i < 0 || (p < d.Length && (d[p] & 0x80) != 0) ? 4 : 2;
                if (p + n > d.Length) return false;
                for (int k = 0; k < n; k++) parity ^= d[p++];
            }
            return ((parity >> 4 ^ parity) & 15) == 15;
        }
        if (!MlpHeader.TryParse(d[4..], out var h)) return false;
        IsKey = true;
        var par = Par ??= new CodecParameters { CodecType = MediaType.Audio };
        par.BitsPerRawSample = h.Bits1;
        par.SampleFormat = h.Bits1 > 16 ? SampleFormat.S32 : SampleFormat.S16;
        par.SampleRate = h.SampleRate1;
        par.FrameSize = Duration = h.AccessUnitSize;
        ulong mask = h.StreamType == MlpCommon.SyncMlp ? h.LayoutMlp : h.Channels2 == 0 ? h.Layout1 : h.Layout2;
        if (mask != 0) par.ChannelLayout = ChannelLayout.FromMask(mask);
        if (!h.IsVbr) par.BitRate = h.PeakBitRate;
        _substreams = h.Substreams;
        return true;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        IsKey = false;
        Inspect(frame);
    }

    public override void Reset()
    {
        _pc.Reset();
        (_state, _left, _sync) = (0, 0, false);
    }
}
