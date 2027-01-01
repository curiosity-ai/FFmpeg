// Port of libavcodec/h2645_sei.c, itut35.c and atsc_a53.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.HdrMetadata;
using SharpFF.Util;

namespace SharpFF.Codec.H264;

/// <summary>H2645SEI: messages shared by H.264, HEVC and VVC that only become frame side data, and film grain.</summary>
public sealed class CommonSei(bool hevc)
{
    private const int A53Cc = 1, Stereo3d = 2, Afd = 7, Mastering = 11, ContentLight = 14, Unregistered = 20, Ambient = 26, HdrPlusType = 17, VividType = 25, LcevcType = 28, App5Type = 32;

    public DisplayOrientation Orientation;
    /// <summary>-strict strict or higher.</summary>
    public bool Strict;
    private readonly List<SideData> _unregistered = [];
    private SideData? _ambient, _mastering, _light, _stereo;
    private int _masteringPresent, _lightPresent;
    private byte[]? _cc, _afd, _lcevc;
    private SideData? _hdrPlus, _app5, _vivid;
    /// <summary>Payloads of the last dynamic HDR metadata: often they are repeated for each picture.</summary>
    private byte[]? _hdrPlusSource, _app5Source, _vividSource;
    /// <summary>See <see cref="SideDataPreference"/>.</summary>
    public ulong PreferPacket;

    private FilmGrain? _grainMessage;
    /// <summary>The film grain of the next picture.</summary>
    public FilmGrain? Grain { get; private set; }

    /// <summary>The film grain of a picture; it stays valid only if the message says so.</summary>
    public FilmGrain? TakeGrain()
    {
        var g = Grain;
        if (g is { Persistent: false }) Grain = null;
        return g;
    }

    private readonly AomFilmGrain?[] _aom = new AomFilmGrain?[8];
    private byte[] _aomPayload = [];
    /// <summary>The AOM film grain parameter sets of the last message are valid; they are until the next one.</summary>
    public bool HasAomGrain { get; private set; }
    public ReadOnlySpan<AomFilmGrain?> AomGrain => HasAomGrain ? _aom : default;

    /// <summary>ff_aom_attach_film_grain_sets.</summary>
    internal void AttachAomGrain(Frame f)
    {
        foreach (var g in AomGrain)
            if (g is not null) Add(f, g.ToSideData());
    }

    private bool DecodeAomGrain(ReadOnlySpan<byte> payload)
    {
        if (HasAomGrain && _aomPayload.AsSpan().SequenceEqual(payload)) return true;
        bool ok = AomFilmGrain.Parse(payload, _aom, out bool enable);
        (HasAomGrain, _aomPayload) = (enable, enable ? payload.ToArray() : []);
        return ok;
    }

    /// <summary>ff_h2645_sei_reset.</summary>
    public void Reset()
    {
        _unregistered.Clear();
        (_ambient, _cc, _afd, _masteringPresent, _lightPresent) = (null, null, null, 0, 0);
        (_hdrPlus, _app5, _vivid, _lcevc) = (null, null, null, null);
        (Grain, HasAomGrain) = (null, false);
    }

    /// <summary>What ff_h264_sei_uninit clears, but not ff_h2645_sei_reset.</summary>
    internal void ResetOrientation()
    {
        _stereo = null;
        Orientation.Reset();
    }

    /// <summary>ff_h2645_sei_message_decode; false on invalid data.</summary>
    internal bool Decode(int type, H264Bits gb, ReadOnlySpan<byte> d)
    {
        switch (type)
        {
            case 4: return DecodeRegistered(d);
            case 5:
                if (d.Length < 16) return false;
                _unregistered.Add(new(Unregistered, d.ToArray()));
                return true;
            case 19:
                bool ok = FilmGrain.Decode(gb, d, !hevc, ref _grainMessage);
                Grain = _grainMessage;
                return ok;
            case 45: DecodeFramePacking(gb); return true;
            case 47: Orientation.Decode(ref gb); return true;
            case 137:
                if (d.Length < 24) return false;
                _mastering = CreateMastering(d, _mastering);
                _masteringPresent = 2;
                return true;
            case 144:
                if (d.Length < 4) return false;
                Span<byte> light = stackalloc byte[8];
                Put(light, 0, BinaryPrimitives.ReadUInt16BigEndian(d));
                Put(light, 1, BinaryPrimitives.ReadUInt16BigEndian(d[2..]));
                _light = Same(_light, ContentLight, light);
                _lightPresent = 2;
                return true;
            case 148:
                if (d.Length < 8) return false;
                uint illuminance = BinaryPrimitives.ReadUInt32BigEndian(d), x = BinaryPrimitives.ReadUInt16BigEndian(d[4..]), y = BinaryPrimitives.ReadUInt16BigEndian(d[6..]);
                if (illuminance == 0 || x > 50000 || y > 50000) return false;
                Span<byte> env = stackalloc byte[24];
                Put(env, 0, illuminance); Put(env, 1, 10000);
                Put(env, 2, x); Put(env, 3, 50000);
                Put(env, 4, y); Put(env, 5, 50000);
                _ambient = Same(_ambient, Ambient, env);
                return true;
            default: return true;
        }
    }

    private static void Put(Span<byte> d, int index, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d[(4 * index)..], v);

    /// <summary>The old object if its data is unchanged, so repeated messages make no garbage.</summary>
    private static SideData Same(SideData? old, int type, ReadOnlySpan<byte> d) => old is not null && old.Data.AsSpan().SequenceEqual(d) ? old : new(type, d.ToArray());

    /// <summary>AVMasteringDisplayMetadata; HEVC orders the primaries green, blue, red.</summary>
    private SideData CreateMastering(ReadOnlySpan<byte> d, SideData? old)
    {
        Span<byte> m = stackalloc byte[88];
        ReadOnlySpan<byte> mapping = [2, 0, 1, 3];
        bool primaries = true;
        for (int i = 0; i < 4; i++)
        {
            for (int c = 0; c < 2; c++)
            {
                int v = BinaryPrimitives.ReadUInt16BigEndian(d[(4 * mapping[i] + 2 * c)..]);
                Put(m, 4 * i + 2 * c, (uint)v);
                Put(m, 4 * i + 2 * c + 1, 50000);
                primaries &= v >= 5 && v <= (c == 0 ? 37000 : 42000);
            }
        }
        uint max = BinaryPrimitives.ReadUInt32BigEndian(d[16..]), min = BinaryPrimitives.ReadUInt32BigEndian(d[20..]);
        Put(m, 16, min); Put(m, 17, 10000);
        Put(m, 18, max); Put(m, 19, 10000);
        Put(m, 20, primaries ? 1u : 0);
        Put(m, 21, max is >= 50000 and <= 100000000 && min <= 50000 && min < max && (!Strict || min > 0) ? 1u : 0);
        return Same(old, Mastering, m);
    }

    /// <summary>ff_itut_t35_parse_buffer and ff_itut_t35_parse_payload_to_struct. Dolby Vision messages are not read.</summary>
    private bool DecodeRegistered(ReadOnlySpan<byte> d)
    {
        if (d.Length > 0 && d[0] == 0xFF) return d.Length > 1;
        if (d.Length == 0) return true;
        if (d[0] == 0xB4)
        {
            if (d.Length < 4) return false;
            if (BinaryPrimitives.ReadUInt16BigEndian(d[2..]) != 0x5000) return true;
            if (d.Length == 4) return false;
            _lcevc = d[4..].ToArray();
            return true;
        }
        if (d[0] == 0x26)
        {
            if (d.Length < 3) return false;
            if (BinaryPrimitives.ReadUInt16BigEndian(d[1..]) != 4) return true;
            if (d.Length < 5) return false;
            return BinaryPrimitives.ReadUInt16BigEndian(d[3..]) != 5 || Dynamic(ref _vivid, ref _vividSource, VividType, d[5..], HdrVivid.Parse);
        }
        if (d[0] != 0xB5) return true;
        if (d.Length < 3) return false;
        int provider = BinaryPrimitives.ReadUInt16BigEndian(d[1..]);
        if (provider == 0x5890) return d.Length > 3 && (d[3] != 1 || d.Length > 4 && DecodeAomGrain(d[4..]));
        if (provider == 0x3C)
        {
            if (d.Length < 6) return false;
            return BinaryPrimitives.ReadUInt16BigEndian(d[3..]) != 1 || d[5] != 4 || Dynamic(ref _hdrPlus, ref _hdrPlusSource, HdrPlusType, d[6..], HdrPlus.Parse);
        }
        if (provider == 0x90)
        {
            if (d.Length < 5) return false;
            return BinaryPrimitives.ReadUInt16BigEndian(d[3..]) != 1 || Dynamic(ref _app5, ref _app5Source, App5Type, d[5..], HdrApp5.Parse);
        }
        if (provider == 0x3B) // Dolby Vision, used for AV1 only
            return d.Length >= 7 && (BinaryPrimitives.ReadUInt32BigEndian(d[3..]) != 0x800 || d.Length > 7);
        if (provider != 0x31) return true;
        if (d.Length < 7) return false;
        var payload = d[7..];
        if (d.Slice(3, 4).SequenceEqual("DTG1"u8))
        {
            if (payload.Length < 2) return false;
            if ((payload[0] & 0x40) != 0) _afd = [(byte)(payload[1] & 15)];
        }
        else if (d.Slice(3, 4).SequenceEqual("GA94"u8))
        {
            if (payload.Length < 3) return false;
            int count = 3 * (payload[1] & 0x1f);
            if (payload[0] != 3 || (payload[1] & 0x40) == 0 || count == 0) return true;
            if (count >= payload.Length - 3) return false;
            int old = _cc?.Length ?? 0; // the data of two fields is merged
            Array.Resize(ref _cc, old + count);
            payload.Slice(3, count).CopyTo(_cc.AsSpan(old));
        }
        return true;
    }

    private delegate byte[] PayloadParser(ReadOnlySpan<byte> d);

    private static bool Dynamic(ref SideData? data, ref byte[]? source, int type, ReadOnlySpan<byte> d, PayloadParser parse)
    {
        if (d.Length == 0) return false;
        if (data is not null && source is not null && d.SequenceEqual(source)) return true;
        try { data = new(type, parse(d)); }
        catch (SharpFFException) { return false; }
        source = d.ToArray();
        return true;
    }

    private void DecodeFramePacking(H264Bits gb)
    {
        gb.UeLong();
        _stereo = null;
        if (gb.Get1() != 0) return;
        int type = gb.Get(7), quincunx = gb.Get1(), interpretation = gb.Get(6);
        gb.Get(3);
        bool first = gb.Get1() != 0;
        if (type > 6 || hevc && type is < 3 or > 5 || interpretation is < 1 or > 2) return;
        var s = new byte[36];
        ReadOnlySpan<byte> map = [4, 7, 6, 1, 2, 3, 0];
        Put(s, 0, type == 3 && quincunx != 0 ? 5u : map[type]);
        Put(s, 1, interpretation == 2 ? 1u : 0);
        if (type == 5) Put(s, 2, first ? 1u : 2u);
        _stereo = new(Stereo3d, s);
    }

    /// <summary>The decoders add this before the side data of the packet.</summary>
    public void AttachLcevc(Frame f)
    {
        if (_lcevc is not null) Replace(f, new(LcevcType, _lcevc));
        _lcevc = null;
    }

    /// <summary>The end of set_side_data in hevcdec.c, before Dolby Vision.</summary>
    public void AttachDynamicHdr(Frame f)
    {
        if (_hdrPlus is not null) Replace(f, _hdrPlus);
        if (_app5 is not null) Replace(f, _app5);
    }

    public void AttachVivid(Frame f)
    {
        if (_vivid is not null) Add(f, _vivid);
    }

    /// <summary>ff_h2645_sei_to_frame. A new sequence ends the life of mastering and light data that was not repeated (HEVC).</summary>
    public void Attach(Frame f, bool newSequence = false)
    {
        if (newSequence)
        {
            if (_masteringPresent > 0) _masteringPresent--;
            if (_lightPresent > 0) _lightPresent--;
        }
        if (_stereo is not null) Add(f, _stereo);
        Orientation.Attach(f);
        if (_cc is not null) Add(f, new(A53Cc, _cc));
        foreach (var u in _unregistered) Add(f, u);
        _unregistered.Clear();
        if (_ambient is not null) Replace(f, _ambient);
        if (_masteringPresent > 0) Replace(f, _mastering!);
        if (_lightPresent > 0) Replace(f, _light!);
        if (_afd is not null) Add(f, new(Afd, _afd));
        (_cc, _afd) = (null, null);
        AttachLcevc(f);
    }

    /// <summary>h2645_sei_to_side_data: what of the extradata holds for the whole stream.</summary>
    internal void AddTo(List<SideData> list)
    {
        if (_ambient is not null) list.Add(_ambient);
        if (_masteringPresent > 0) list.Add(_mastering!);
        if (_lightPresent > 0) list.Add(_light!);
    }

    private void Replace(Frame f, SideData d) => SideDataPreference.Add(f, d, PreferPacket);

    private static void Add(Frame f, SideData d) => (f.SideData ??= new(2)).Add(d);
}
