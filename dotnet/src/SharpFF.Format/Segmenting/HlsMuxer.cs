// Port of libavformat/hlsenc.c (LGPL-2.1-or-later). Local files only.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Images;
using SharpFF.Format.Mov;
using SharpFF.Format.Mpeg;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

internal sealed partial class HlsMuxer : Muxer
{
    [Flags]
    private enum HlsFlags
    {
        SingleFile = 1, DeleteSegments = 1 << 1, RoundDurations = 1 << 2, DiscontStart = 1 << 3, OmitEndlist = 1 << 4, SplitByTime = 1 << 5, AppendList = 1 << 6, ProgramDateTime = 1 << 7,
        LevelIndex = 1 << 8, LevelDuration = 1 << 9, LevelSize = 1 << 10, TempFile = 1 << 11, PeriodicRekey = 1 << 12, IndependentSegments = 1 << 13, IFramesOnly = 1 << 14,
    }

    private sealed class Segment
    {
        public string File = "", SubFile = "", KeyUri = "", Iv = "";
        public double Duration, Date;
        public bool Discontinuity;
        public long Pos, Size;
    }

    private sealed class Variant
    {
        public int Index, VideoStreams, InitLength, NbEntries, Reference;
        public long Number, PacketsWritten, Sequence, StartPts = NoPts, EndPts = NoPts, StartPos, Size, TotalSize, AvgBitrate, MaxBitrate, DiscontinuitySequence;
        public double Duration, Dpp, TotalDuration, InitialDate;
        public bool HasSubtitle, NewStart, StartFromAudio, DiscontinuitySet, Discontinuity, DiscontinuitySequenceSet, DiscontInPlaylist, KeyReady, Created, Default, AttributeLost;
        public ChildMuxer? Mux, Vtt;
        public DynBuffer? Buffer;
        public Stream? Out;
        public List<Segment> Segments = [];
        /// <summary>Newest first.</summary>
        public readonly List<Segment> Old = [];
        public string Name = "", List = "", FinalFormat = "", Attributes = "", KeyFile = "", KeyUri = "", Key = "", Iv = "";
        public string? VttName, VttList, Init, InitPath, Language, AudioGroup, SubtitleGroup, CaptionGroup, VarName, SubtitleName;
        public byte[]? InitData;
        public List<MediaStream> Streams = [];
        // fMP4 with a single audio track
        public bool AudioOnly;
        public MovMuxer.FragmentBounds Bounds = new();
        public long FmpSamples, FmpStart = NoPts, FmpEnd = NoPts;

        public bool Video => VideoStreams > 0;
        public bool IsAudioRendition => !Video && !HasSubtitle && AudioGroup is not null;
    }

    private const long NoPts = FFConst.NoPts;
    private static readonly Rational s_us = Rational.TimeBaseQ;

    private long _startSequence, _time, _initTime, _recordingTime, _maxSegmentSize;
    private int _maxSegments, _deleteThreshold, _allowCache, _version, _playlistType, _masterRate;
    private HlsFlags _flags;
    private bool _fmp4, _localTime, _mkdir, _encrypt, _keyReady, _masterCreated, _hasDefault, _hasVideoList, _ignoreIo, _resendInit;
    private string? _segmentName, _baseUrl, _keyText, _keyUrl, _ivText, _keyInfo, _subtitlePath, _masterName, _masterUrl;
    private string _initName = "init.mp4", _keyFile = "", _keyUri = "", _key = "", _iv = "";
    private CodecOptions _formatOptions = [];
    private List<Variant> _variants = [];
    private readonly List<(string Group, string Id, string? Language)> _captions = [];

    public override bool TsNegative => false;
    public override bool NoDimensions => true;
    private bool Has(HlsFlags f) => (_flags & f) != 0;
    private bool ByteRanges => Has(HlsFlags.SingleFile) || _maxSegmentSize > 0;
    private bool Encrypted => _encrypt || _keyInfo is not null;

    private static SharpFFException Invalid(string s) => SharpFFException.InvalidArgument(s);

    private void ReadOptions()
    {
        var o = Options;
        (_startSequence, _time, _initTime) = (o.Long("start_number", 0, 0), o.Duration("hls_time", 2000000), o.Duration("hls_init_time", 0));
        (_maxSegments, _deleteThreshold, _allowCache, _maxSegmentSize) = (o.Int("hls_list_size", 5, 0), o.Int("hls_delete_threshold", 1, 1), o.Int("hls_allow_cache", -1), o.Int("hls_segment_size", 0, 0));
        (_segmentName, _baseUrl, _keyInfo, _keyText, _keyUrl, _ivText) =
            (o.Text("hls_segment_filename"), o.Text("hls_base_url"), o.Text("hls_key_info_file"), o.Text("hls_enc_key"), o.Text("hls_enc_key_url"), o.Text("hls_enc_iv"));
        (_subtitlePath, _masterName, _masterRate) = (o.Text("hls_subtitle_path"), o.Text("master_pl_name"), o.Int("master_pl_publish_rate", 0, 0));
        (_encrypt, _localTime, _mkdir, _initName) = (o.Bool("hls_enc"), o.Bool("strftime"), o.Bool("strftime_mkdir"), o.GetValueOrDefault("hls_fmp4_init_filename", "init.mp4"));
        _fmp4 = o.Enum("hls_segment_type", 0, ("mpegts", 0), ("fmp4", 1)) == 1;
        _playlistType = o.Enum("hls_playlist_type", 0, ("event", 1), ("vod", 2));
        _formatOptions = OptionText.Dictionary(o.Text("hls_segment_options"));
        (_ignoreIo, _resendInit) = (o.Bool("ignore_io_errors"), o.Bool("hls_fmp4_init_resend"));
        _flags = (HlsFlags)o.Flags("hls_flags", 0, ("single_file", 1), ("delete_segments", 2), ("round_durations", 4), ("discont_start", 8), ("omit_endlist", 16), ("split_by_time", 32), ("append_list", 64),
            ("program_date_time", 128), ("second_level_segment_index", 256), ("second_level_segment_duration", 512), ("second_level_segment_size", 1024), ("temp_file", 2048), ("periodic_rekey", 4096),
            ("independent_segments", 8192), ("iframes_only", 16384));
        _startSequence = o.Enum("hls_start_number_source", 0, ("generic", 0), ("epoch", 1), ("epoch_us", 3), ("datetime", 2)) switch
        {
            1 => DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            2 => long.Parse(DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)),
            3 => (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10,
            _ => _startSequence,
        };
        _recordingTime = _initTime != 0 && _maxSegments > 0 ? _initTime : _time;
        if (Has(HlsFlags.SplitByTime) && Has(HlsFlags.IndependentSegments))
        {
            _flags &= ~HlsFlags.IndependentSegments;
            Log.Warn("'split_by_time' and 'independent_segments' cannot be enabled together. Disabling 'independent_segments' flag");
        }
    }

    // ----- names -----

    private static string DirName(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? "." : slash == 0 ? "/" : path[..slash];
    }

    private static bool HasV(string s) => s.Contains("%v", StringComparison.OrdinalIgnoreCase);

    /// <summary>replace_int_data_in_filename and replace_str_data_in_filename.</summary>
    private static string Replace(string name, char placeholder, long number, string? text = null, bool required = true)
    {
        var s = new StringBuilder();
        int found = 0;
        for (int p = 0; p < name.Length;)
        {
            if (name[p] == '%' && p + 1 < name.Length)
            {
                int e = p + 1, width = 0;
                if (name[e] == '%')
                {
                    s.Append("%%");
                    p += 2;
                    continue;
                }
                if (text is null) for (; e < name.Length && char.IsAsciiDigit(name[e]) && width < 100000; e++) width = width * 10 + name[e] - '0';
                if (e < name.Length && name[e] == placeholder)
                {
                    if (text is not null) s.Append(text);
                    else s.Append(number < 0 ? "-" + (-(Int128)number).ToString().PadLeft(Math.Max(width - 1, 0), '0') : number.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0'));
                    found++;
                    p = e + 1;
                    continue;
                }
                s.Append(name, p, e - p);
                p = e;
                continue;
            }
            s.Append(name[p++]);
        }
        return found > 0 || !required ? s.ToString() : throw Invalid($"Invalid segment filename template '{name}'");
    }

    /// <summary>format_name.</summary>
    private static string Format(string name, Variant v)
    {
        if (!HasV(name)) return name;
        string s = Replace(name, 'v', v.Index, v.VarName);
        if (HasV(DirName(name))) Directory.CreateDirectory(DirName(s));
        return s;
    }

    private void Validate(string? name)
    {
        if (name is null) return;
        bool file = HasV(OptionText.BaseName(name)), dir = HasV(DirName(name));
        if (_variants.Count > 1 && !file && !dir) throw Invalid($"More than 1 variant streams are present, %v is expected in the filename {name}");
        if (file && dir) throw Invalid("%v is expected either in the filename or in the sub-directory name of file " + name);
    }

    /// <summary>hls_append_segment_pattern: the pattern replaces the extension.</summary>
    private static string Append(string name, string pattern) => (name.LastIndexOf('.') is >= 0 and var dot ? name[..dot] : name) + pattern;

    // ----- variants -----

    private void ParseVariants(string map)
    {
        foreach (string item in map.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var v = new Variant { Index = _variants.Count };
            foreach (string kv in item.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = kv.IndexOf(':');
                string key = colon < 0 ? "" : kv[..colon], val = kv[(colon + 1)..];
                MediaType type;
                switch (key)
                {
                    case "language": v.Language = val; continue;
                    case "default":
                        v.Default = val.StartsWith("YES", StringComparison.OrdinalIgnoreCase) || val.StartsWith('1');
                        _hasDefault = true;
                        continue;
                    case "name": v.VarName = val; continue;
                    case "sname": v.SubtitleName = val; continue;
                    case "agroup": v.AudioGroup = val; continue;
                    case "sgroup": v.SubtitleGroup = val; continue;
                    case "ccgroup": v.CaptionGroup = val; continue;
                    case "v":
                        type = MediaType.Video;
                        _hasVideoList = true;
                        break;
                    case "a": type = MediaType.Audio; break;
                    case "s": type = MediaType.Subtitle; break;
                    default: throw Invalid($"Invalid keyval {kv}");
                }
                if (val.Length == 0 || !val.All(char.IsAsciiDigit) || !long.TryParse(val, out long n)) throw Invalid($"Invalid stream number: '{val}'");
                var st = Streams.Where(s => s.Par.CodecType == type).Skip((int)Math.Min(n, int.MaxValue)).FirstOrDefault();
                if (st is null || n >= Streams.Count) throw Invalid($"Unable to map stream at {kv}");
                if (v.Streams.Contains(st) || _variants.Exists(x => x.Streams.Contains(st))) throw Invalid($"Same elementary stream found more than once: {kv}");
                v.Streams.Add(st);
            }
            _variants.Add(v);
        }
    }

    private void ParseCaptions(string map)
    {
        foreach (string item in map.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            string? group = null, id = null, language = null;
            foreach (string kv in item.Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (kv.StartsWith("ccgroup:")) group = kv[8..];
                else if (kv.StartsWith("instreamid:")) id = kv[11..];
                else if (kv.StartsWith("language:")) language = kv[9..];
                else throw Invalid($"Invalid keyval {kv}");
            if (group is null || id is null) throw Invalid("Insufficient parameters in cc stream map string");
            int n = id.StartsWith("CC") ? Number(id[2..], 4) : id.StartsWith("SERVICE") ? Number(id[7..], 63) : 0;
            if (n == 0) throw Invalid($"Invalid instream ID {id}");
            _captions.Add((group, id, language));
        }

        static int Number(string s, int max)
        {
            int e = 0;
            while (e < s.Length && char.IsAsciiDigit(s[e])) e++;
            return int.TryParse(s.AsSpan(0, e), out int n) && n >= 1 && n <= max ? n : 0;
        }
    }

    private void Init()
    {
        ReadOptions();
        string pattern = _localTime ? "-%s" : Has(HlsFlags.SingleFile) ? "" : "%d";
        pattern += _fmp4 ? ".m4s" : ".ts";
        if (Options.Text("cc_stream_map") is { } captions) ParseCaptions(captions);
        if (Options.Text("var_stream_map") is { } map) ParseVariants(map);
        else _variants = [new() { Streams = [.. Streams], CaptionGroup = _captions.Count > 0 ? _captions[0].Group : null }];
        Validate(Url);
        Validate(_segmentName);
        if (!_initName.Equals("init.mp4", StringComparison.OrdinalIgnoreCase)) Validate(_initName);
        Validate(_subtitlePath);
        if (_masterName is not null)
        {
            string dir = DirName(Url);
            if (HasV(OptionText.BaseName(dir))) dir = DirName(dir);
            _masterUrl = dir == "." ? _masterName : dir.TrimEnd('/') + "/" + _masterName.TrimStart('/');
        }
        double now = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10 / 1000000.0;
        foreach (var v in _variants)
        {
            (v.List, v.Sequence, v.InitialDate) = (Format(Url, v), _startSequence, now);
            v.VideoStreams = v.Streams.Count(static s => s.Par.CodecType == MediaType.Video);
            if (v.Video) v.Reference = v.Streams.Find(static s => s.Par.CodecType == MediaType.Video)!.Index;
            v.HasSubtitle = v.Streams.Exists(static s => s.Par.CodecType == MediaType.Subtitle);
            v.Name = _segmentName is not null ? Format(_segmentName, v) : Append(v.List, pattern);
            if (_fmp4) NameInit(v);
            if (_localTime ? false : Has(HlsFlags.LevelIndex | HlsFlags.LevelDuration | HlsFlags.LevelSize)) throw Invalid("second_level_segment flags require strftime to be true");
            if (v.HasSubtitle)
            {
                v.VttName = Append(v.List, Has(HlsFlags.SingleFile) ? ".vtt" : "%d.vtt");
                v.VttList = _subtitlePath is not null ? Format(_subtitlePath, v) : Append(v.List, "_vtt.m3u8");
            }
            CreateMuxers(v);
            if (Has(HlsFlags.AppendList))
            {
                try { ReadPlaylist(v); }
                catch (Exception e) when (e is IOException or SharpFFException) { }
                v.Discontinuity = true;
                if (_initTime > 0)
                {
                    Log.Warn("append_list mode does not support hls_init_time, hls_init_time value will have no effect");
                    (_initTime, _recordingTime) = (0, _time);
                }
            }
            Start(v);
            v.Number++;
        }
    }

    private void NameInit(Variant v)
    {
        if (Has(HlsFlags.SingleFile))
        {
            v.Init = v.Name;
            return;
        }
        v.Init = _initName;
        if (_variants.Count > 1)
        {
            if (HasV(_initName)) v.Init = Format(_initName, v);
            else
            {
                int dot = _initName.LastIndexOf('.');
                string ext = dot < 0 ? "" : _initName[dot..];
                v.Init = (dot < 0 ? _initName : _initName[..dot]) + "_" + v.Index + (ext.Length > 9 ? ext[..9] : ext);
            }
        }
        if (_localTime) v.Init = Image2Muxer.Strftime(v.Init, DateTime.Now);
        v.InitPath = v.List[..(v.List.LastIndexOf('/') + 1)] + v.Init;
    }

    private static Stream Create(string path) => new FileStream(path.StartsWith("file:") ? path[5..] : path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);

    /// <summary>hls_mux_init.</summary>
    private void CreateMuxers(Variant v)
    {
        var options = ChildMuxer.Copy(_formatOptions);
        if (_fmp4) options["movflags"] = options.GetValueOrDefault("movflags", "") + "+frag_custom+dash+delay_moov+skip_trailer";
        else
        {
            options.TryAdd("sdt_period", "1073741822");
            options.TryAdd("pat_period", "1073741822");
        }
        if (_fmp4 && _maxSegmentSize > 0) throw SharpFFException.NotSupported("Multi-file byterange mode is currently unsupported in the HLS muxer.");
        v.Mux = new(this, FormatRegistry.FindMuxer(_fmp4 ? "mp4" : "mpegts")!, "", options) { Filters = !_fmp4 };
        if (v.HasSubtitle) v.Vtt = new(this, FormatRegistry.FindMuxer("webvtt")!, "");
        foreach (var s in v.Streams)
        {
            var st = (s.Par.CodecType == MediaType.Subtitle ? v.Vtt! : v.Mux).Clone(s);
            (st.AvgFrameRate, st.RealFrameRate, st.Disposition, st.StartTime, st.Duration) = (default, default, 0, NoPts, NoPts);
        }
        v.Mux.DropForeignTags();
        v.Mux.ClonePrograms(this);
        if (v.Mux.Mux is MovMuxer mov) mov.Segmented = true;
        (v.StartPos, v.NewStart, v.Buffer) = (0, true, new());
        v.Mux.SetOutput(v.Buffer.IO);
        if (_fmp4) v.Out = Create(ByteRanges ? v.Name : v.InitPath!);
    }

    public override void WriteHeader()
    {
        Init();
        foreach (var v in _variants)
        {
            var oc = v.Mux!;
            oc.WriteHeader();
            oc.CheckOptions(_formatOptions);
            (oc.Mux as MpegTsMuxer)?.OnlyResendHeaders();
            v.AudioOnly = _fmp4 && oc.Mux.Streams.Count == 1 && oc.Mux.Streams[0].Par.CodecType == MediaType.Audio;
            if (v.AudioOnly) v.Bounds = ((MovMuxer)oc.Mux).TrackAudioBounds(0);
            int media = 0;
            foreach (var st in v.Streams)
            {
                var inner = st.Par.CodecType == MediaType.Subtitle ? v.Vtt!.Mux.Streams[0] : oc.Mux.Streams[media++];
                st.SetTimeBase(inner.TimeBase.Num, inner.TimeBase.Den);
                WriteAttribute(st, v);
            }
            if (!v.Video || v.AudioGroup is null) continue;
            foreach (var a in _variants) if (a.IsAudioRendition && a.AudioGroup!.Equals(v.AudioGroup, StringComparison.OrdinalIgnoreCase)) WriteAttribute(a.Streams[0], v);
        }
    }

    /// <summary>write_codec_attr.</summary>
    private static void WriteAttribute(MediaStream st, Variant v)
    {
        if (st.Par.CodecType == MediaType.Subtitle || v.AttributeLost) return;
        if (CodecString.Make(st.Par, st.AvgFrameRate) is not { Length: < 64 } s)
        {
            (v.Attributes, v.AttributeLost) = ("", true);
            return;
        }
        if (v.Attributes.Contains(s, StringComparison.OrdinalIgnoreCase)) return;
        s = v.Attributes + (v.Attributes.Length > 0 ? "," : "") + s;
        v.Attributes = s.Length > 127 ? s[..127] : s;
    }

    // ----- keys -----

    /// <summary>do_encrypt.</summary>
    private void MakeKey(Variant v)
    {
        string name = _keyUrl ?? (_masterUrl ?? Url) + ".key";
        (_keyFile, _keyUri) = (name, name);
        if (_iv.Length == 0)
        {
            var iv = new byte[16];
            if (_ivText is null) System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), v.Sequence);
            else iv = Raw(_ivText);
            _iv = Convert.ToHexString(iv);
        }
        if (_keyUri.Length == 0) throw Invalid("no key URI specified in key info file");
        if (_key.Length != 0) return;
        var key = _keyText is null ? RandomNumberGenerator.GetBytes(16) : Raw(_keyText);
        _key = Convert.ToHexString(key);
        using var f = Create(_keyFile);
        f.Write(key);

        static byte[] Raw(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            return b.Length < 16 ? throw Invalid("the key and the initialization vector need 16 bytes") : b[..16];
        }
    }

    /// <summary>hls_encryption_start.</summary>
    private void ReadKeyInfo(Variant v)
    {
        var lines = File.ReadAllText(_keyInfo!).Split('\n');
        string Line(int i) => i < lines.Length ? lines[i].Split('\r')[0] : "";
        (v.KeyUri, v.KeyFile, v.Iv) = (Line(0), Line(1), Line(2));
        if (v.Iv.Length > 32) v.Iv = v.Iv[..32];
        if (v.KeyUri.Length == 0) throw Invalid("no key URI specified in key info file");
        if (v.KeyFile.Length == 0) throw Invalid("no key file specified in key info file");
        using var f = IOReader.OpenFile(v.KeyFile);
        var key = f.ReadBytes((int)Math.Min(16, f.Length));
        if (key.Length != 16) throw Invalid($"error reading key file {v.KeyFile}");
        v.Key = Convert.ToHexString(key);
    }

    private void StartEncryption(Variant v)
    {
        if (_fmp4) throw SharpFFException.NotSupported("Encrypted fmp4 not yet supported");
        if (!v.KeyReady || Has(HlsFlags.PeriodicRekey))
        {
            if (_keyInfo is not null) ReadKeyInfo(v);
            else
            {
                if (!_keyReady) MakeKey(v);
                _keyReady = true;
                (v.KeyUri, v.Key, v.Iv) = (_keyUri, _key, _iv);
            }
            v.KeyReady = true;
        }
        if (v.Iv.Length == 0) v.Iv = v.Sequence.ToString("x32");
    }

    private byte[] _cipher = [];

    /// <summary>The result is valid until the next call.</summary>
    private ReadOnlySpan<byte> Encrypt(Variant v, ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString(v.Key);
        byte[] iv;
        try { iv = Convert.FromHexString(v.Iv); }
        catch (FormatException) { throw Invalid($"invalid initialization vector {v.Iv}"); }
        if (iv.Length != 16) throw Invalid($"invalid initialization vector {v.Iv}");
        if (_cipher.Length < data.Length + 16) _cipher = new byte[data.Length + data.Length / 4 + 16];
        return _cipher.AsSpan(0, aes.EncryptCbc(data, iv, _cipher));
    }

    // ----- segments -----

    /// <summary>hls_start.</summary>
    private void Start(Variant v)
    {
        var oc = v.Mux!;
        if (Has(HlsFlags.SingleFile))
        {
            oc.Mux.Url = v.Name + (Has(HlsFlags.TempFile) ? ".tmp" : "");
            if (v.VttName is not null) v.Vtt!.Mux.Url = v.VttName;
        }
        else
        {
            if (_maxSegmentSize > 0 || !_localTime) oc.Mux.Url = Replace(v.Name, 'd', v.Sequence);
            else
            {
                string url = Image2Muxer.Strftime(v.Name, DateTime.Now, keepUnknown: true);
                if (Has(HlsFlags.LevelIndex)) url = Replace(url, 'd', v.Sequence);
                if (Has(HlsFlags.LevelSize | HlsFlags.LevelDuration))
                {
                    v.FinalFormat = url;
                    if (Has(HlsFlags.LevelSize)) url = Replace(url, 's', 0);
                    if (Has(HlsFlags.LevelDuration)) url = Replace(url, 't', 0);
                }
                oc.Mux.Url = url;
                if (_mkdir) Directory.CreateDirectory(DirName(url));
            }
            if (v.VttName is not null) v.Vtt!.Mux.Url = Replace(v.VttName, 'd', v.Sequence);
        }
        if (Encrypted) StartEncryption(v);
        if (!_fmp4)
        {
            if (oc.HeaderWritten) (oc.Mux as MpegTsMuxer)?.OnlyResendHeaders();
            if (Has(HlsFlags.SingleFile)) v.Out ??= Create(v.Name);
        }
        if (v.Vtt is not { } vtt) return;
        vtt.OpenFile();
        vtt.WriteHeader();
    }

    private void RenameSegment(Variant v, string old)
    {
        if (!Has(HlsFlags.LevelSize | HlsFlags.LevelDuration) || v.FinalFormat.Length == 0) return;
        try { File.Move(old, v.Mux!.Mux.Url, true); }
        catch (Exception e) when (IsIo(e)) { Log.Error($"failed to rename file {old}: {e.Message}"); }
    }

    /// <summary>hls_append_segment.</summary>
    private void AppendSegment(Variant v, double duration, long pos, long size)
    {
        v.TotalSize += size;
        v.TotalDuration += duration;
        if (duration > 0.5) v.MaxBitrate = Math.Max(v.MaxBitrate, (int)(8 * size / duration));
        if (v.TotalDuration > 0) v.AvgBitrate = (int)(8 * v.TotalSize / v.TotalDuration);
        var mux = v.Mux!.Mux;
        if (Has(HlsFlags.LevelSize | HlsFlags.LevelDuration) && v.FinalFormat.Length > 0)
        {
            mux.Url = v.FinalFormat;
            if (Has(HlsFlags.LevelSize)) mux.Url = Replace(mux.Url, 's', pos + size);
            if (Has(HlsFlags.LevelDuration)) mux.Url = Replace(mux.Url, 't', (long)Math.Round(duration * 1000000, MidpointRounding.AwayFromZero));
        }
        v.Segments.Add(new()
        {
            File = _mkdir ? mux.Url : OptionText.BaseName(mux.Url), SubFile = v.HasSubtitle ? OptionText.BaseName(v.Vtt!.Mux.Url) : "", Duration = duration, Pos = pos, Size = size,
            Discontinuity = v.Discontinuity, KeyUri = Encrypted ? v.KeyUri : "", Iv = Encrypted ? v.Iv : "",
        });
        v.Discontinuity = false;
        if (_playlistType != 0) _maxSegments = 0;
        if (_maxSegments != 0 && v.NbEntries >= _maxSegments)
        {
            var e = v.Segments[0];
            if (v.Segments[1].Date == 0 && e.Date == 0) v.InitialDate += e.Duration;
            if (v.DiscontInPlaylist && v.DiscontinuitySequence < long.MaxValue) v.DiscontinuitySequence++;
            v.DiscontInPlaylist = false;
            if (e.Discontinuity && v.DiscontinuitySequence < long.MaxValue) v.DiscontinuitySequence++;
            v.Segments.RemoveAt(0);
            if (Has(HlsFlags.DeleteSegments) && !Has(HlsFlags.SingleFile))
            {
                v.Old.Insert(0, e);
                DeleteOld(v);
            }
        }
        else v.NbEntries++;
        if (_maxSegmentSize <= 0) v.Sequence++;
    }

    /// <summary>hls_delete_old_segments.</summary>
    private void DeleteOld(Variant v)
    {
        float duration = 0;
        foreach (var s in v.Segments) duration = (float)(duration + s.Duration);
        int keep = 0;
        while (keep < v.Old.Count)
        {
            var s = v.Old[keep++];
            duration = (float)(duration - s.Duration);
            if (duration <= -s.Duration || keep >= _deleteThreshold) break;
        }
        for (int i = keep; i < v.Old.Count; i++)
        {
            var s = v.Old[i];
            string dir = DirName(_segmentName ?? v.Mux!.Mux.Url);
            if (HasV(dir)) dir = Replace(dir, 'v', v.Index, v.VarName);
            Delete(_mkdir ? s.File : dir + "/" + s.File);
            if (s.SubFile.Length > 0) Delete(DirName(v.Vtt!.Mux.Url) + "/" + s.SubFile);
        }
        v.Old.RemoveRange(keep, v.Old.Count - keep);

        static void Delete(string path)
        {
            try { File.Delete(path); }
            catch (Exception e) when (IsIo(e)) { Log.Error($"failed to delete old segment {path}: {e.Message}"); }
        }
    }

    /// <summary>parse_playlist of append_list.</summary>
    private void ReadPlaylist(Variant v)
    {
        var lines = File.ReadAllText(v.List).Split('\n');
        if (lines[0].TrimEnd() != "#EXTM3U") throw SharpFFException.InvalidData("not a playlist");
        bool segment = false;
        double date = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd();
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:")) v.Sequence = Math.Max(v.Sequence, Leading(line[22..]));
            else if (line.StartsWith("#EXT-X-DISCONTINUITY-SEQUENCE:"))
            {
                if (Leading(line[30..]) is >= 0 and var n) (v.DiscontinuitySequence, v.DiscontinuitySequenceSet) = (n, true);
            }
            else if (line.StartsWith("#EXT-X-DISCONTINUITY")) segment = v.Discontinuity = true;
            else if (line.StartsWith("#EXTINF:"))
            {
                segment = true;
                int end = line.AsSpan(8).IndexOfAnyExcept("0123456789.+-eE");
                _ = double.TryParse(line.AsSpan(8, end < 0 ? line.Length - 8 : end), NumberStyles.Float, CultureInfo.InvariantCulture, out v.Duration);
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                int p = line.IndexOf("URI=\"", StringComparison.OrdinalIgnoreCase);
                if (p >= 0)
                {
                    int end = line.IndexOf('"', p + 5);
                    v.KeyUri = end < 0 ? throw SharpFFException.InvalidData("invalid key URI") : line[(p + 5)..end];
                }
                p = line.IndexOf("IV=0x", StringComparison.OrdinalIgnoreCase);
                if (p >= 0) v.Iv = line[(p + 5)..].Split(',')[0] is var iv && iv.Length > 32 ? iv[..32] : iv;
            }
            else if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:"))
            {
                if (!DateTime.TryParseExact(line.AsSpan(25, Math.Min(19, line.Length - 25)), "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t))
                    throw SharpFFException.InvalidData("invalid program date");
                date = new DateTimeOffset(t).ToUnixTimeSeconds();
                if (line.Length > 45 && line[44] == '.') date += Leading(line[45..]) / 1000.0;
            }
            else if (line.StartsWith('#')) continue;
            else if (line.Length > 0 && segment)
            {
                v.Mux!.Mux.Url = line;
                if (v.HasSubtitle)
                {
                    string stem = line.LastIndexOf('.') is > 0 and var dot ? line[..dot] : "";
                    int s = stem.Length;
                    while (s > 0 && char.IsAsciiDigit(stem[s - 1])) s--;
                    v.Vtt!.Mux.Url = Replace(OptionText.BaseName(v.VttName!), 'd', int.TryParse(stem.AsSpan(s), out int n) ? n : -1, required: false);
                }
                segment = false;
                v.Size = 0 - v.StartPos;
                AppendSegment(v, v.Duration, v.StartPos, v.Size);
                if (date != 0)
                {
                    v.Segments[^1].Date = date;
                    date += v.Duration;
                }
                v.StartPos = 0;
            }
        }

        static long Leading(string s)
        {
            int e = s.StartsWith('-') ? 1 : 0;
            while (e < s.Length && char.IsAsciiDigit(s[e])) e++;
            return long.TryParse(s.AsSpan(0, e), out long n) ? n : 0;
        }
    }

    // ----- playlists -----

    private static void WriteText(string path, StringBuilder s, bool viaTemp)
    {
        string p = path.StartsWith("file:") ? path[5..] : path, temp = viaTemp ? p + ".tmp" : p;
        File.WriteAllBytes(temp, Utf8Text.Encode(s.ToString()));
        if (viaTemp) File.Move(temp, p, true);
    }

    private static string? Relative(string master, string media)
    {
        int slash = master.LastIndexOf('/');
        if (slash < 0) return media;
        return media.Length > slash && string.Compare(master, 0, media, 0, slash, StringComparison.OrdinalIgnoreCase) == 0 ? media[(slash + 1)..] : null;
    }

    /// <summary>create_master_playlist.</summary>
    private void WriteMaster(Variant input, bool final)
    {
        input.Created = true;
        if (!_masterCreated)
        {
            if (_variants.Exists(static v => !v.Created)) return;
        }
        else if ((_variants[0] != input || _masterRate == 0 || input.Number % _masterRate != 0) && !final) return;
        var s = new StringBuilder();
        s.Version(_version);
        foreach (var (group, id, language) in _captions)
            s.Append($"#EXT-X-MEDIA:TYPE=CLOSED-CAPTIONS,GROUP-ID=\"{group}\",NAME=\"{id}\"{(language is null ? "" : $",LANGUAGE=\"{language}\"")},INSTREAM-ID=\"{id}\"\n");
        foreach (var v in _variants)
        {
            if (!v.IsAudioRendition) continue;
            if (Relative(_masterUrl!, v.List) is not { } rel) goto done;
            int channels = v.Streams.Where(static x => x.Par.CodecType == MediaType.Audio).Select(static x => x.Par.ChannelLayout.Channels).DefaultIfEmpty(0).Max();
            s.AudioRendition(v.AudioGroup, rel, v.Language, v.Index, !_hasDefault || v.Default, channels);
        }
        string? subtitles = null;
        foreach (var v in _variants)
        {
            if (Relative(_masterUrl!, v.List) is not { } rel) break;
            MediaStream? video = v.Streams.FindLast(static x => x.Par.CodecType == MediaType.Video), audio = v.Streams.FindLast(static x => x.Par.CodecType == MediaType.Audio);
            if (video is null && audio is null) continue;
            if (v.AudioGroup is not null)
                foreach (var a in _variants)
                    if (a.IsAudioRendition && a.AudioGroup!.Equals(v.AudioGroup, StringComparison.OrdinalIgnoreCase) && (audio is null || a.Streams[0].Par.BitRate > audio.Par.BitRate)) audio = a.Streams[0];
            long bandwidth = v.MaxBitrate, average = v.AvgBitrate;
            if (!final)
            {
                bandwidth = (int)((video is null ? 0 : BitRate(video)) + (audio is null ? 0 : BitRate(audio)));
                (bandwidth, average) = (bandwidth + bandwidth / 10, 0);
            }
            string? captions = video is not null && v.CaptionGroup is not null && _captions.Exists(c => c.Group.Equals(v.CaptionGroup, StringComparison.OrdinalIgnoreCase)) ? v.CaptionGroup : null;
            if (video is not null && v.SubtitleGroup is not null)
            {
                subtitles = v.SubtitleGroup;
                if (v.VttList is null || Relative(_masterUrl!, v.VttList) is not { } vtt) break;
                s.SubtitleRendition(subtitles, vtt, v.Language, v.SubtitleName, v.Index, !_hasDefault || v.Default);
            }
            if (!_hasDefault || !_hasVideoList || video is not null)
                s.StreamInfo(video, (int)bandwidth, (int)average, rel, audio is null ? null : v.AudioGroup, v.Attributes, captions, subtitles);
        }
    done:
        _masterCreated = true;
        WriteText(_masterUrl!, s, Has(HlsFlags.TempFile) || _masterRate != 0);

        static long BitRate(MediaStream st) => st.Par.BitRate != 0 ? st.Par.BitRate : Matroska.MatroskaMuxer.Side(st.Par, PacketSideDataType.CpbProperties) is { Length: >= 8 } d ? BitConverter.ToInt64(d, 0) : 0;
    }

    /// <summary>hls_window.</summary>
    private void WritePlaylist(Variant v, bool last)
    {
        long sequence = Math.Max(_startSequence, v.Sequence - v.NbEntries);
        bool temp = Has(HlsFlags.TempFile) || _playlistType != 2, discontinuities = Has(HlsFlags.AppendList | HlsFlags.DiscontStart) || v.DiscontinuitySequenceSet, start = false;
        _version = _fmp4 ? 7 : Has(HlsFlags.IndependentSegments) ? 6 : ByteRanges || Has(HlsFlags.IFramesOnly) ? 4 : Has(HlsFlags.RoundDurations) ? 2 : 3;
        if (ByteRanges) sequence = 0;
        int target = 0;
        foreach (var e in v.Segments) if (target <= e.Duration) target = (int)HlsPlaylistWriter.Round(e.Duration);
        v.DiscontinuitySet = false;
        var s = new StringBuilder();
        s.Header(_version, _allowCache, target, sequence, _playlistType, Has(HlsFlags.IFramesOnly));
        if (discontinuities) s.Append($"#EXT-X-DISCONTINUITY-SEQUENCE:{v.DiscontinuitySequence}\n");
        if (Has(HlsFlags.DiscontStart) && sequence == _startSequence)
        {
            s.Append("#EXT-X-DISCONTINUITY\n");
            v.DiscontinuitySet = v.DiscontInPlaylist = start = true;
        }
        if (v.Video && Has(HlsFlags.IndependentSegments)) s.Append("#EXT-X-INDEPENDENT-SEGMENTS\n");
        string? key = null, iv = null;
        double date = Has(HlsFlags.ProgramDateTime) ? v.InitialDate : double.NaN;
        for (int i = 0; i < v.Segments.Count; i++)
        {
            var e = v.Segments[i];
            if (Encrypted && (e.KeyUri != key || !e.Iv.Equals(iv, StringComparison.OrdinalIgnoreCase)))
            {
                s.Append($"#EXT-X-KEY:METHOD=AES-128,URI=\"{e.KeyUri}\"{(e.Iv.Length > 0 ? ",IV=0x" + e.Iv : "")}\n");
                (key, iv) = (e.KeyUri, e.Iv);
            }
            if (_fmp4 && i == 0) s.Init(Has(HlsFlags.SingleFile) ? e.File : v.Init!, Has(HlsFlags.SingleFile), v.InitLength, 0);
            double own = e.Date;
            if (own != 0) s.Entry(e.Discontinuity, ByteRanges, e.Duration, Has(HlsFlags.RoundDurations), e.Size, e.Pos, _baseUrl, e.File, ref own);
            else s.Entry(e.Discontinuity, ByteRanges, e.Duration, Has(HlsFlags.RoundDurations), e.Size, e.Pos, _baseUrl, e.File, ref date);
        }
        bool end = last && !Has(HlsFlags.OmitEndlist);
        if (end) s.Append("#EXT-X-ENDLIST\n");
        if (Try(v.List) && v.VttList is not null)
        {
            s.Clear();
            s.Header(_version, _allowCache, target, sequence, 0, false);
            if (discontinuities) s.Append($"#EXT-X-DISCONTINUITY-SEQUENCE:{v.DiscontinuitySequence}\n");
            if (start) s.Append("#EXT-X-DISCONTINUITY\n");
            double none = double.NaN;
            foreach (var e in v.Segments) s.Entry(e.Discontinuity, ByteRanges, e.Duration, false, e.Size, e.Pos, _baseUrl, e.SubFile, ref none);
            if (end) s.Append("#EXT-X-ENDLIST\n");
            Try(v.VttList);
        }
        if (_masterName is null) return;
        try { WriteMaster(v, last); }
        catch (Exception e) when (IsIo(e)) { Log.Warn($"Master playlist creation failed: {e.Message}"); }

        // as in C a playlist that cannot be written is no reason to stop
        bool Try(string path)
        {
            try { WriteText(path, s, temp); }
            catch (Exception e) when (IsIo(e))
            {
                Log.Error($"failed to write {path}: {e.Message}");
                return false;
            }
            return true;
        }
    }

    private static bool IsIo(Exception e) => e is IOException or UnauthorizedAccessException;

    // ----- packets -----

    /// <summary>hls_write_init_file.</summary>
    private void WriteInit(Variant v)
    {
        long size = ((MovMuxer)v.Mux!.Mux).MoovEnd;
        var data = v.Buffer!.Data;
        if (size <= 0 || size > data.Length) throw SharpFFException.InvalidData("no initialization section");
        v.Out!.Write(data[..(int)size]);
        if (_resendInit) v.InitData = data[..(int)size].ToArray();
        var rest = data[(int)size..].ToArray();
        v.Buffer.Reset();
        v.Buffer.IO.Write(rest);
        (v.InitLength, v.StartPos) = ((int)size, size);
    }

    /// <summary>fmp4_audio_duration.</summary>
    private static double AudioDuration(Variant v, double duration, long cut, bool last)
    {
        if (!v.AudioOnly) return duration;
        long start = v.Bounds.Start, end = v.Bounds.End, next = NoPts;
        v.Bounds.Reset();
        if (end > start)
        {
            v.FmpEnd = Math.Max(v.FmpEnd, end);
            if (last) end = v.FmpEnd;
            if (v.FmpStart > start && v.FmpStart < end) start = v.FmpStart;
            if (cut > start) end = next = cut;
            duration = SatSub(end, start) * v.Mux!.Mux.Streams[0].TimeBase.ToDouble();
        }
        v.FmpStart = next;
        return duration;
    }

    private static long SatSub(long a, long b) => (long)Int128.Clamp((Int128)a - b, long.MinValue, long.MaxValue);

    /// <summary>flush_dynbuf: what the muxer has written since the last call goes to a file.</summary>
    private void Emit(Variant v, bool final)
    {
        if (!final) v.Mux!.Flush();
        var data = v.Buffer!.Data;
        if (Has(HlsFlags.SingleFile))
        {
            if (Encrypted)
            {
                data = Encrypt(v, data);
                File.WriteAllBytes(v.Name + ".tmp", data);
            }
            v.Out!.Write(data);
        }
        else
        {
            using var f = Create(v.Mux!.Mux.Url);
            if (_fmp4) f.Write([0, 0, 0, 24, .. "stypmsdh"u8, 0, 0, 0, 0, .. "msdhmsix"u8]);
            f.Write(Encrypted ? Encrypt(v, data) : data);
        }
        v.Size = data.Length;
        if (Encrypted && !Has(HlsFlags.SingleFile)) v.Size = v.Buffer.Data.Length;
        v.Buffer.Reset();
    }

    public override void WritePacket(Packet pkt)
    {
        var st = Streams[pkt.StreamIndex];
        var v = _variants.Find(x => x.Streams.Contains(st)) ?? throw Invalid("Unable to find mapping variant stream");
        bool subtitle = st.Par.CodecType == MediaType.Subtitle, video = st.Par.CodecType == MediaType.Video;
        var oc = subtitle ? v.Vtt! : v.Mux!;
        int index = 0;
        if (!subtitle) foreach (var x in v.Streams)
        {
            if (x == st) break;
            if (x.Par.CodecType != MediaType.Subtitle) index++;
        }
        if (!(_fmp4 && st.Par.CodecType == MediaType.Audio && pkt.Size == 0))
        {
            if (!Advance(v, st, pkt, index, subtitle, video)) return;
            v.PacketsWritten++;
        }
        try { oc.Writer.WriteChained(index, pkt, st.TimeBase, false); }
        catch (SharpFFException) when (_ignoreIo) { }
    }

    /// <summary>False if the segment cannot be opened and ignore_io_errors is set: as in C the packet is lost then.</summary>
    private bool Advance(Variant v, MediaStream st, Packet pkt, int index, bool subtitle, bool video)
    {
        var tb = st.TimeBase;
        long endPts = _recordingTime * v.Number;
        if (v.Sequence - v.NbEntries > _startSequence && _initTime > 0)
        {
            _recordingTime = _time;
            endPts = _initTime * v.NbEntries + (v.Sequence - _startSequence - v.NbEntries) * _time;
        }
        long us = MathUtil.RescaleQ(pkt.Pts, tb, s_us);
        if (v.StartPts == NoPts) (v.StartPts, v.StartFromAudio) = (us, st.Par.CodecType == MediaType.Audio);
        if (v.StartFromAudio && video && v.StartPts > us) (v.StartPts, v.StartFromAudio) = (us, false);
        bool split = true, reference = true;
        if (v.Video)
        {
            split = video && (pkt.IsKey || Has(HlsFlags.SplitByTime));
            reference = video && pkt.StreamIndex == v.Reference;
        }
        if (subtitle || pkt.Pts == NoPts) split = reference = false;
        double Seconds(long ticks) => (double)ticks * tb.Num / tb.Den;
        if (reference)
        {
            if (v.EndPts == NoPts) v.EndPts = pkt.Pts;
            if (v.NewStart)
            {
                v.NewStart = false;
                (v.Duration, v.Dpp) = (Seconds(pkt.Pts - v.EndPts), Seconds(pkt.Duration));
            }
            else if (pkt.Duration != 0) v.Duration += Seconds(pkt.Duration);
            else
            {
                Log.Warn("Stream HLS: packet duration is zero, segment duration may not be precise");
                v.Duration = Seconds(pkt.Pts - v.EndPts);
            }
        }
        split = split && pkt.Pts - v.EndPts > 0;
        if (v.AudioOnly) split = split && ((MovMuxer)v.Mux!.Mux).SamplesOf(0) != v.FmpSamples;
        if (v.PacketsWritten == 0 || !split || us - v.StartPts < endPts) return true;
        return Cut(v, st, pkt, index, reference, Seconds(pkt.Pts - v.EndPts));
    }

    private bool Cut(Variant v, MediaStream st, Packet pkt, int index, bool reference, double duration)
    {
        var oc = v.Mux!;
        long cut = NoPts;
        if (_fmp4 && reference && pkt.Dts != NoPts) ((MovMuxer)oc.Mux).SetFragmentEnd(index, pkt, st.TimeBase, oc.Writer.TsOffset(index), v.AudioOnly, ref cut);
        oc.Flush();
        long newStart = oc.Mux.IO.Position;
        v.Size = newStart - v.StartPos;
        if (_fmp4 && v.InitLength == 0)
        {
            WriteInit(v);
            if (!ByteRanges)
            {
                v.Out!.Dispose();
                v.Out = null;
            }
        }
        if (!ByteRanges) v.Vtt?.Close();
        if (Has(HlsFlags.SingleFile) || !ByteRanges || v.Size + v.StartPos >= _maxSegmentSize)
            try { Emit(v, false); }
            catch (Exception e) when (_ignoreIo && !Has(HlsFlags.SingleFile) && IsIo(e))
            {
                Log.Warn($"Failed to open file '{oc.Mux.Url}'");
                return false;
            }
        string old = oc.Mux.Url;
        duration = AudioDuration(v, duration, cut, false);
        if (v.AudioOnly) v.FmpSamples = ((MovMuxer)oc.Mux).SamplesOf(0);
        AppendSegment(v, duration, v.StartPos, v.Size);
        (v.EndPts, v.Duration) = (pkt.Pts, 0);
        if (_playlistType != 2) WritePlaylist(v, false);
        if (v.InitData is not null && v.InitPath is not null)
        {
            using var init = Create(v.InitPath);
            init.Write(v.InitData);
        }
        if (Has(HlsFlags.SingleFile))
        {
            v.StartPos += v.Size;
            if (Encrypted) Start(v);
            (oc.Mux as MpegTsMuxer)?.OnlyResendHeaders();
        }
        else if (_maxSegmentSize > 0)
        {
            if (v.Size + v.StartPos >= _maxSegmentSize)
            {
                v.Sequence++;
                RenameSegment(v, old);
                Start(v);
                v.StartPos = 0;
            }
            else v.StartPos = newStart;
        }
        else
        {
            v.StartPos = 0;
            RenameSegment(v, old);
            Start(v);
        }
        v.Number++;
        return true;
    }

    public override void WriteTrailer()
    {
        SharpFFException? error = null;
        foreach (var v in _variants)
        {
            var oc = v.Mux!;
            string old = oc.Mux.Url;
            bool failed = false;
            try
            {
                oc.WriteTrailer();
                if (_fmp4 && v.InitLength == 0)
                {
                    WriteInit(v);
                    if (!ByteRanges)
                    {
                        v.Out!.Dispose();
                        v.Out = null;
                    }
                }
                v.Duration = AudioDuration(v, v.Duration + v.Dpp, NoPts, true);
                try { Emit(v, true); }
                catch (Exception e) when (!Has(HlsFlags.SingleFile) && IsIo(e)) { Log.Error($"Failed to open file '{old}': {e.Message}"); }
                AppendSegment(v, v.Duration, v.StartPos, v.Size);
                RenameSegment(v, old);
            }
            catch (SharpFFException e)
            {
                failed = true;
                error ??= e;
            }
            v.Out?.Dispose();
            v.Out = null;
            if (v.Vtt is { HeaderWritten: true } vtt)
            {
                vtt.WriteTrailer();
                v.Size = vtt.Mux.IO.Position - v.StartPos;
                vtt.Close();
            }
            if (!failed || v.Segments.Count > 0) WritePlaylist(v, true);
        }
        if (error is not null) throw error;
    }

    public override void Dispose()
    {
        foreach (var v in _variants)
        {
            v.Out?.Dispose();
            v.Vtt?.Dispose();
            v.Mux?.Dispose();
            v.Buffer?.Dispose();
        }
        base.Dispose();
    }
}
