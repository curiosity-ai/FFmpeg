// Port of libavformat/flvdec.c (AMF metadata) (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Flv;

internal sealed partial class FlvDemuxer
{
    private const int MaxDepth = 16;
    private const int TypeOnTextData = 1, TypeOnCaption = 2, TypeOnCaptionInfo = 3, TypeUnknown = 9;
    private const int ColorInfoNone = 0, ColorInfoGot = 1, ColorInfoParsing = 2;

    private long _videoBitRate, _audioBitRate;
    private Rational _frameRate = new(0, 1);
    private int _lastKeyframeStream = -1;
    private long[]? _keyframeTimes, _keyframePositions;

    private int _colorInfoState, _colorSpace = 3, _colorTransfer, _colorPrimaries, _maxCll, _maxFall;
    /// <summary>r.x r.y g.x g.y b.x b.y w.x w.y max min.</summary>
    private readonly double[] _mastering = new double[10];
    private static readonly string[] s_masteringKeys = ["redX", "redY", "greenX", "greenY", "blueX", "blueY", "whitePointX", "whitePointY", "maxLuminance", "minLuminance"];

    private string? GetMetadata(string key)
    {
        foreach (var (k, v) in Metadata) if (k.Equals(key, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    /// <summary>av_dict_set: keys are case insensitive.</summary>
    private void SetMetadata(string key, string value)
    {
        foreach (var k in Metadata.Keys)
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase)) { Metadata.Remove(k); break; }
        Meta.Set(Metadata, key, value);
    }

    private void AddKeyframesIndex()
    {
        if (_lastKeyframeStream < 0) return;
        var st = Streams[_lastKeyframeStream];
        if (st.PacketIndex.Count == 0)
        {
            if (_keyframeTimes is { } times)
                for (int i = 0; i < times.Length; i++) st.PacketIndex.Add(_keyframePositions![i], times[i], 0, 0, IndexFlags.Keyframe);
        }
        else Log.Warn("Skipping duplicate index");
        if (st.Par.CodecType == MediaType.Video) _keyframeTimes = _keyframePositions = null;
    }

    /// <summary>amf_get_string: the length, or an error. Strings that do not fit into the C buffer of bufferSize bytes are errors.</summary>
    private int GetString(int bufferSize, out string s)
    {
        s = "";
        int length = IO.ReadU16BE();
        if (length >= bufferSize)
        {
            IO.Skip(length);
            return Invalid;
        }
        Span<byte> buf = stackalloc byte[1024];
        buf = buf[..length];
        if (IO.ReadExact(buf) < length) return Invalid;
        int z = buf.IndexOf((byte)0);
        s = Encoding.UTF8.GetString(z < 0 ? buf : buf[..z]);
        return length;
    }

    private double ReadDouble() => BitConverter.UInt64BitsToDouble(IO.ReadU64BE());

    private int ParseKeyframesIndex(long maxPos)
    {
        long initial = IO.Position;
        if (_keyframeTimes is not null || (FormatFlags & FormatFlags.IgnoreIndex) != 0) return Ok;
        long[]? times = null, positions = null;
        int ret = Unsupported;
        bool valid = true;
        while (valid && IO.Position < maxPos - 2 && GetString(256, out var name) > 0)
        {
            if (IO.ReadByte() != Amf.Array) break;
            uint count = IO.ReadU32BE();
            if (count >> 28 != 0 || count > (maxPos - IO.Position) / 9) break;
            if (IO.Length >= 0 && count > IO.Length) break;
            long[] current;
            double factor = 1;
            if (name == "times" && times is null) (current, factor) = (times = new long[count], 1000);
            else if (name == "filepositions" && positions is null) current = positions = new long[count];
            else break;
            for (uint i = 0; valid && i < count && IO.Position < maxPos - 1; i++)
            {
                if (IO.ReadByte() != Amf.Number) { valid = false; break; }
                double d = ReadDouble() * factor;
                if (double.IsNaN(d) || d < int.MinValue || d >= long.MaxValue || IO.Eof) valid = false;
                else current[i] = (long)d;
            }
            if (valid && times is not null && positions is not null)
            {
                ret = Ok;
                break;
            }
        }
        if (valid && (times?.Length ?? 0) == (positions?.Length ?? 0) && positions is { Length: > 1 } && maxPos <= positions[0])
        {
            for (int i = 0; i < 2; i++) _validateIndex[i] = (times![i], positions[i]);
            _validateCount = 2;
            _keyframeTimes = times;
            _keyframePositions = positions;
        }
        else Log.Warn("Invalid keyframes object, skipping.");
        IO.Seek(initial);
        return ret;
    }

    private int SkipTag(int type, int depth)
    {
        if (depth > MaxDepth) return Unsupported;
        if (IO.Eof) return EndOfFile;
        long nb = -1;
        switch (type)
        {
            case Amf.Number: IO.Skip(8); break;
            case Amf.Bool: IO.Skip(1); break;
            case Amf.String: IO.Skip(IO.ReadU16BE()); break;
            case Amf.Array or Amf.MixedArray or Amf.Object:
                if (type != Amf.Object && (nb = (int)IO.ReadU32BE()) < 0) return Invalid;
                while (!IO.Eof && (nb-- > 0 || type != Amf.Array))
                {
                    if (type != Amf.Array)
                    {
                        int size = IO.ReadU16BE();
                        if (size == 0)
                        {
                            IO.Skip(1);
                            break;
                        }
                        IO.Skip(size);
                    }
                    int ret = SkipTag(IO.ReadByte(), depth + 1);
                    if (ret < 0) return ret;
                }
                break;
            case Amf.Null or Amf.ObjectEnd: break;
            default: return Invalid;
        }
        return Ok;
    }

    private static bool IsStreamKey(string key) => key is "duration" or "filesize" or "width" or "height" or "videodatarate" or "framerate" or "videocodecid" or
        "audiodatarate" or "audiosamplerate" or "audiosamplesize" or "stereo" or "audiocodecid" or "datastream";

    /// <summary>amf_parse_object.</summary>
    private int ParseObject(MediaStream? audio, MediaStream? video, string? key, long maxPos, int depth)
    {
        if (depth > MaxDepth) return Unsupported;
        if (IO.Eof) return EndOfFile;
        double num = 0;
        string str = "";
        int type = IO.ReadByte();
        switch (type)
        {
            case Amf.Number: num = ReadDouble(); break;
            case Amf.Bool: num = IO.ReadByte(); break;
            case Amf.String:
                if (GetString(1024, out str) < 0)
                {
                    Log.Error("AMF_DATA_TYPE_STRING parsing failed");
                    return Invalid;
                }
                break;
            case Amf.Object or Amf.MixedArray:
                if (type == Amf.MixedArray) IO.Skip(4); // max array index
                else if (key == "keyframes" && IO.CanSeek && depth == 1)
                {
                    if (ParseKeyframesIndex(maxPos) < 0) Log.Error("Keyframe index parsing failed");
                    else AddKeyframesIndex();
                }
                while (IO.Position < maxPos - 2 && GetString(1024, out var name) > 0)
                    if (ParseObject(audio, video, name, maxPos, depth + 1) < 0) return Invalid;
                if (IO.ReadByte() != Amf.ObjectEnd)
                {
                    Log.Error("Missing AMF_END_OF_OBJECT");
                    return Invalid;
                }
                break;
            case Amf.Null or Amf.Undefined or Amf.Unsupported: break;
            case Amf.Array:
                uint count = IO.ReadU32BE();
                for (uint i = 0; i < count && IO.Position < maxPos - 1; i++)
                    if (ParseObject(null, null, null, maxPos, depth + 1) < 0) return Invalid;
                break;
            case Amf.Date:
                num = ReadDouble();
                IO.ReadU16BE(); // time zone
                break;
            default:
                Log.Error($"unsupported amf type {type}");
                return Invalid;
        }
        return key is null ? Ok : HandleValue(audio, video, key, type, num, str, depth);
    }

    private int HandleValue(MediaStream? audio, MediaStream? video, string key, int type, double num, string str, int depth)
    {
        if (depth == 1)
        {
            if (type is Amf.Number or Amf.Bool)
            {
                int ret = StreamInfo(audio, video, key, num);
                if (ret < 0) return ret;
            }
            else if (type == Amf.String)
            {
                const string Obs = "Open Broadcaster Software v0.";
                if (key == "encoder" && str.StartsWith(Obs, StringComparison.Ordinal))
                {
                    int n = Obs.Length, version = 0;
                    while (n < str.Length && char.IsAsciiDigit(str[n]) && version < 1000) version = version * 10 + str[n++] - '0';
                    if (version is > 0 and <= 655) _brokenSizes = true;
                }
                else if (key == "metadatacreator" && (str == "MEGA" || str.StartsWith("FlixEngine", StringComparison.Ordinal))) _brokenSizes = true;
            }
        }
        if (type == Amf.Number && _colorInfoState == ColorInfoParsing) ColorValue(key, num);
        if (type == Amf.Object && Streams.Count == 1 && (audio is null && key == "audiocodecid" || video is null && key == "videocodecid"))
            _noHeader = false; // if there is either audio/video missing, codecid will be an empty object
        if (IsStreamKey(key) && !_dumpFullMetadata) return Ok;

        switch (type)
        {
            case Amf.Bool: SetMetadata(key, num > 0 ? "true" : "false"); break;
            case Amf.Number: SetMetadata(key, FormatNumber(num)); break;
            case Amf.String: SetMetadata(key, str); break;
            case Amf.Date when double.IsFinite(num) && num > long.MinValue / 1000 && num < long.MaxValue / 1000: SetTimestamp(key, 1000 * (long)num); break;
        }
        return Ok;
    }

    /// <summary>printf("%.f").</summary>
    private static string FormatNumber(double d) => double.IsNaN(d) ? double.IsNegative(d) ? "-nan" : "nan" : double.IsInfinity(d) ? d > 0 ? "inf" : "-inf"
        : Math.Round(d, MidpointRounding.ToEven).ToString("F0", CultureInfo.InvariantCulture);

    /// <summary>ff_dict_set_timestamp.</summary>
    private void SetTimestamp(string key, long us)
    {
        long ticks;
        try { ticks = checked(DateTime.UnixEpoch.Ticks + us * 10); }
        catch (OverflowException) { return; }
        if (ticks < 0 || ticks > DateTime.MaxValue.Ticks) return;
        SetMetadata(key, new DateTime(ticks, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture));
    }

    private static void SetValidated(ref int dst, double val, double min, double max, string key)
    {
        if (val >= min && val <= max) dst = (int)val;
        else Log.Warn($"Ignoring out of range value ({val}) for {key}");
    }

    private int StreamInfo(MediaStream? audio, MediaStream? video, string key, double num)
    {
        switch (key)
        {
            case "duration" when num >= 0 && num < long.MaxValue / 1000000: Duration = (long)(num * 1000000); return Ok;
            case "videodatarate" when 0 <= num && num < int.MaxValue / 1024.0: _videoBitRate = (long)(num * 1024.0); return Ok;
            case "audiodatarate" when 0 <= num && num < int.MaxValue / 1024.0: _audioBitRate = (long)(num * 1024.0); return Ok;
            case "framerate":
                _frameRate = Rational.FromDouble(num, 1000);
                if (video is not null) video.AvgFrameRate = _frameRate;
                return Ok;
        }
        if (!_trustMetadata) return Ok;
        var apar = audio?.Par;
        var vpar = video?.Par;
        switch (key)
        {
            case "videocodecid" when vpar is not null:
                return 0 <= num && num <= uint.MaxValue ? Math.Min(SetVideoCodec(video!, (uint)num, false), 0) : Ok;
            case "audiocodecid" when apar is not null:
                return 0 <= num && num <= int.MaxValue >> 4 ? SetAudioCodec(audio!, apar, (uint)((int)num << 4)) : Ok;
            case "audiosamplerate" when apar is not null: SetValidated(ref apar.SampleRate, num, 0, int.MaxValue, key); break;
            case "audiosamplesize" when apar is not null: SetValidated(ref apar.BitsPerCodedSample, num, 0, int.MaxValue, key); break;
            case "stereo" when apar is not null: apar.ChannelLayout = ChannelLayout.Default(num > 0 ? 2 : 1); break;
            case "width" when vpar is not null: SetValidated(ref vpar.Width, num, 0, int.MaxValue, key); break;
            case "height" when vpar is not null: SetValidated(ref vpar.Height, num, 0, int.MaxValue, key); break;
            case "datastream": CreateStream(MediaType.Subtitle, 0).Par.CodecId = CodecId.Text; break;
        }
        return Ok;
    }

    private void ColorValue(string key, double num)
    {
        switch (key)
        {
            case "colorPrimaries": SetValidated(ref _colorPrimaries, num, 0, 22, key); return;
            case "transferCharacteristics": SetValidated(ref _colorTransfer, num, 0, 18, key); return;
            case "matrixCoefficients": SetValidated(ref _colorSpace, num, 0, 17, key); return;
            case "maxFall": SetValidated(ref _maxFall, num, 0.0001, 10000, key); return;
            case "maxCLL": SetValidated(ref _maxCll, num, 0.0001, 10000, key); return;
        }
        int i = Array.IndexOf(s_masteringKeys, key);
        if (i < 0) return;
        double min = i == 8 ? 5 : 0.0001, max = i == 8 ? 10000 : i == 9 ? 5 : (i & 1) == 0 ? 0.74 : 0.84;
        const double Epsilon = 1.1920928955078125e-07; // older remuxes can contain end points rounded through float
        if (num >= min * (1.0 - Epsilon) && num <= max * (1.0 + Epsilon)) _mastering[i] = Math.Clamp(num, min, max);
        else Log.Warn($"Ignoring out of range value ({num}) for {key}");
    }

    /// <summary>flv_read_metabody.</summary>
    private int ReadMetaBody(long next)
    {
        if (IO.ReadByte() != Amf.String || GetString(32, out var name) < 0) return TypeUnknown;
        switch (name)
        {
            case "onTextData": return TypeOnTextData;
            case "onCaption": return TypeOnCaption;
            case "onCaptionInfo": return TypeOnCaptionInfo;
            case "onMetaData" or "onCuePoint" or "|RtmpSampleAccess": break;
            default: return TypeUnknown;
        }
        MediaStream? audio = null, video = null;
        foreach (var st in Streams)
        {
            if (st.Par.CodecType == MediaType.Video)
            {
                video = st;
                _lastKeyframeStream = st.Index;
            }
            else if (st.Par.CodecType == MediaType.Audio)
            {
                audio = st;
                if (_lastKeyframeStream == -1) _lastKeyframeStream = st.Index;
            }
        }
        return ParseObject(audio, video, name, next, 0) < 0 ? -1 : 0;
    }

    /// <summary>flv_parse_video_color_info.</summary>
    private int ParseColorInfo(long next)
    {
        if (IO.ReadByte() != Amf.String)
        {
            Log.Warn("Ignore invalid colorInfo");
            return Ok;
        }
        int ret = GetString(32, out var name);
        if (ret < 0) return ret;
        if (name != "colorInfo")
        {
            Log.Warn($"Ignore invalid colorInfo type {name}");
            return Ok;
        }
        (_colorSpace, _colorTransfer, _colorPrimaries, _maxCll, _maxFall) = (3, 0, 0, 0, 0);
        _mastering.AsSpan().Clear();
        _colorInfoState = ColorInfoParsing;
        ret = ParseObject(null, null, name, next, 0);
        _colorInfoState = ret < 0 ? ColorInfoNone : ColorInfoGot;
        return ret;
    }

    /// <summary>flv_update_video_color_info.</summary>
    private void UpdateColorInfo(CodecParameters par)
    {
        if (_colorSpace != 3) par.ColorSpace = _colorSpace;
        if (_colorPrimaries is not (0 or 3)) par.ColorPrimaries = _colorPrimaries;
        if (_colorTransfer is not (0 or 3)) par.ColorTransfer = _colorTransfer;
        if (_maxCll != 0 && _maxFall != 0)
        {
            var d = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(d, _maxCll);
            BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4), _maxFall);
            SetSideData(par, PacketSideDataType.ContentLightLevel, d);
        }
        var m = _mastering;
        bool primaries = !m.AsSpan(0, 8).ContainsAnyExceptInRange(double.Epsilon, double.MaxValue), luminance = m[8] > 0 && m[9] > 0;
        if (!primaries && !luminance) return;
        // AVMasteringDisplayMetadata: primaries[3][2], white point[2], min and max luminance, two flags
        var data = new byte[88];
        for (int i = 0; i < 8; i++) PutRational(data.AsSpan(i * 8), primaries ? Rational.FromDouble(m[i], int.MaxValue) : new Rational(0, 1));
        PutRational(data.AsSpan(64), luminance ? Rational.FromDouble(m[9], int.MaxValue) : new Rational(0, 1));
        PutRational(data.AsSpan(72), luminance ? Rational.FromDouble(m[8], int.MaxValue) : new Rational(0, 1));
        data[80] = primaries ? (byte)1 : (byte)0;
        data[84] = luminance ? (byte)1 : (byte)0;
        SetSideData(par, PacketSideDataType.MasteringDisplayMetadata, data);
    }

    private static void PutRational(Span<byte> d, Rational r)
    {
        BinaryPrimitives.WriteInt32LittleEndian(d, r.Num);
        BinaryPrimitives.WriteInt32LittleEndian(d[4..], r.Den);
    }

    private static void SetSideData(CodecParameters par, int type, byte[] data)
    {
        par.SideData.RemoveAll(s => s.Type == type);
        par.SideData.Add(new(type, data));
    }
}
