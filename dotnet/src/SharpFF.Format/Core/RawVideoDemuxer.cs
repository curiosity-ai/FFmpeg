// Port of libavformat/rawvideodec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Core;

/// <summary>The rawvideo, bitpacked, v210 and v210x demuxers. Options: pixel_format, video_size, framerate, stride (a|b|c, rawvideo only).</summary>
public sealed class RawVideoDemuxer(CodecId codec) : Demuxer
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    private int _packetSize, _frameSize;
    private int[]? _stride;
    private int[] _raw = [];
    private PixFmtDescriptor _desc = null!;

    public static void Register()
    {
        FormatRegistry.Add(new DemuxerInfo("rawvideo", "yuv,cif,qcif,rgb", null, static () => new RawVideoDemuxer(CodecId.Rawvideo)));
        FormatRegistry.Add(new DemuxerInfo("bitpacked", "bitpacked", null, static () => new RawVideoDemuxer(CodecId.Bitpacked)));
        FormatRegistry.Add(new DemuxerInfo("v210", "v210", null, static () => new RawVideoDemuxer(CodecId.V210)));
        FormatRegistry.Add(new DemuxerInfo("v210x", "yuv10", null, static () => new RawVideoDemuxer(CodecId.V210x)));
    }

    public override void ReadHeader()
    {
        bool v210 = codec is CodecId.V210 or CodecId.V210x;
        var fmt = !v210 && Options.GetValueOrDefault("pixel_format") is { } pf ? PixelFormats.FromName(pf) : PixelFormat.Yuv420p;
        if (fmt == PixelFormat.None) throw SharpFFException.InvalidArgument("Unknown pixel format");
        var (w, h) = Options.GetValueOrDefault("video_size") is { } size ? ParseUtils.VideoSize(size) : (0, 0);
        var rate = ParseUtils.VideoRate(Options.GetValueOrDefault("framerate") ?? "25");
        if (w <= 0 || h <= 0 || (w + 128L) * (h + 128L) >= int.MaxValue / 8) throw SharpFFException.InvalidArgument($"Picture size {w}x{h} is invalid");
        _desc = PixelFormats.Get(fmt);

        var st = NewStream();
        var par = st.Par;
        (par.CodecType, par.CodecId, par.Width, par.Height) = (MediaType.Video, codec, w, h);
        st.SetTimeBase(rate.Den, rate.Num);

        if (codec == CodecId.Rawvideo && Options.GetValueOrDefault("stride") is { } stride)
        {
            var parts = stride.Split('|', ',');
            if (parts.Length != _desc.PlaneCount) throw SharpFFException.InvalidArgument("Invalid number of strides");
            _stride = new int[parts.Length];
            _raw = new int[parts.Length];
            bool padding = false;
            long total = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                _raw[i] = _desc.LineSize(i, w);
                if (!int.TryParse(parts[i], out _stride[i]) || _stride[i] < _raw[i]) throw SharpFFException.InvalidArgument("Invalid stride");
                padding |= _stride[i] > _raw[i];
                total += (long)_stride[i] * _desc.PlaneHeight(i, h);
            }
            _frameSize = checked((int)Math.Min(total, int.MaxValue));
            if (!padding) _stride = null;
        }

        if (codec == CodecId.Bitpacked)
        {
            par.BitsPerCodedSample = _desc.BitsPerPixel;
            (int group, int inc) = fmt switch
            {
                PixelFormat.Yuv422p10le => (5, 2),
                PixelFormat.Uyvy422 => (4, 2),
                _ => throw SharpFFException.InvalidArgument($"unsupported format: {_desc.Name} for bitpacked."),
            };
            if (fmt == PixelFormat.Uyvy422) par.CodecId = CodecId.Rawvideo;
            par.CodecTag = 'U' | 'Y' << 8 | 'V' << 16 | (uint)'Y' << 24;
            _packetSize = (int)((uint)(w * h * group) / (uint)inc);
        }
        else if (v210)
        {
            fmt = codec == CodecId.V210 ? PixelFormat.Yuv422p10le : PixelFormat.Yuv422p16le;
            _packetSize = (w + 47) / 48 * 48 * h * 8 / 3; // the width is padded to multiples of 48
        }
        else _packetSize = PixelFormats.GetBufferSize(fmt, w, h);
        if (_packetSize <= 0) throw SharpFFException.InvalidArgument("Invalid packet size");
        par.PixelFormat = fmt;
        par.BitRate = MathUtil.Rescale(_packetSize, 8L * st.TimeBase.Den, st.TimeBase.Num);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_stride is null)
        {
            if (!IO.ReadPacket(pkt, _packetSize)) return false;
            pkt.Pts = pkt.Dts = pkt.Position / _packetSize;
            return true;
        }
        long pos = IO.Position;
        var p = pkt.Alloc(_packetSize);
        for (int i = 0, o = 0; i < _stride.Length; i++)
        {
            for (int y = _desc.PlaneHeight(i, Streams[0].Par.Height); y > 0; y--, o += _raw[i])
            {
                if (IO.ReadExact(p.Slice(o, _raw[i])) != _raw[i])
                {
                    if (IO.Eof && o == 0) return false;
                    p[o..].Clear();
                    pkt.Flags |= PacketFlags.Corrupt;
                    goto done;
                }
                IO.Skip(_stride[i] - _raw[i]);
            }
        }
    done:
        pkt.Position = pos;
        pkt.Pts = pkt.Dts = pos / _frameSize;
        return true;
    }
}
