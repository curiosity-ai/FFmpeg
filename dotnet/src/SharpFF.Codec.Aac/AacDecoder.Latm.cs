// Port of libavcodec/aac/aacdec_latm.h (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

/// <summary>AAC in LATM multiplexing with LOAS framing, as found in MPEG transport streams.</summary>
internal sealed partial class AacDecoder
{
    private sealed class LatmState
    {
        public bool Initialized;
        public bool VersionA;
        public int FrameLengthType, FrameLength;
        public readonly OutputConfiguration Next = new();
        public byte[] Config = [];
    }

    private LatmState? _latm;

    /// <summary>ff_aac_latm_decoder</summary>
    public static AacDecoder CreateLatm(CodecParameters par, CodecOptions options) =>
        new(par, WithoutPrivate(options)) { _latm = new() { Initialized = par.ExtraData.Length > 0, Config = par.ExtraData } };

    /// <summary>The LATM decoder of C has no private options: they stay zero, so that it always outputs both channels of dual mono.</summary>
    private static CodecOptions WithoutPrivate(CodecOptions options)
    {
        var r = new CodecOptions();
        foreach (var (k, v) in options) r[k] = v;
        r.Remove("channel_order");
        r.Remove("target_level");
        r["dual_mono_mode"] = "0";
        return r;
    }

    /// <summary>latm_decode_frame</summary>
    private void DecodeLatm(LatmState l, Packet packet)
    {
        if (packet.Size == 0) return;
        var br = new BitReader(packet.PaddedData, packet.Size);
        if (br.Read(11) != 0x2b7) throw SharpFFException.InvalidData("no LOAS sync word");
        if (br.Read(13) + 3 > packet.Size) throw SharpFFException.InvalidData("truncated LOAS frame");
        if (!ReadMuxElement(l, ref br)) return;
        if (!l.Initialized)
        {
            if (l.Config.Length == 0) return;
            if (_heldDelay != 0) DrainHeld(true);
            PushConfig();
            try
            {
                var cfg = new BitReader(l.Config);
                DecodeSpecificConfig(true, _oc, ref cfg, 0, true);
            }
            catch (SharpFFException)
            {
                PopConfig();
                throw;
            }
            l.Initialized = true;
        }
        if (br.Peek(12) == 0xfff) throw SharpFFException.InvalidData("ADTS header detected, probably as result of configuration misparsing");
        if (DecodeFrame(ref br)) OutputAccessUnit(packet, true);
    }

    private static uint LatmValue(ref BitReader br)
    {
        int length = (int)br.Read(2);
        return br.Read((length + 1) * 8);
    }

    /// <summary>read_audio_mux_element; false when no configuration is known yet.</summary>
    private bool ReadMuxElement(LatmState l, ref BitReader br)
    {
        if (!br.ReadBit()) ReadMuxConfig(l, ref br);
        else if (l.Config.Length == 0) return false;
        if (l.VersionA) return true;
        long length = 0;
        switch (l.FrameLengthType)
        {
            case 0:
                uint b;
                do
                {
                    if (br.BitsLeft < 8) throw Overread();
                    length += b = br.Read(8);
                }
                while (b == 255);
                break;
            case 1: length = l.FrameLength; break;
            case 3 or 5 or 7: br.Skip(2); break;
        }
        if (length * 8 > br.BitsLeft) throw SharpFFException.InvalidData("incomplete frame");
        if (length * 8 + 256 < br.BitsLeft) throw SharpFFException.InvalidData("frame length mismatch");
        return true;
    }

    /// <summary>read_stream_mux_config</summary>
    private void ReadMuxConfig(LatmState l, ref BitReader br)
    {
        bool version = br.ReadBit();
        l.VersionA = version && br.ReadBit();
        if (l.VersionA) return;
        if (version) LatmValue(ref br); // taraFullness
        br.Skip(1 + 6); // allStreamsSameTimeFraming, numSubFrames
        if (br.Read(4) != 0) throw SharpFFException.NotSupported("Multiple programs");
        if (br.Read(3) != 0) throw SharpFFException.NotSupported("Multiple layers");
        ReadLatmConfig(l, ref br, version ? LatmValue(ref br) : 0);

        l.FrameLengthType = (int)br.Read(3);
        switch (l.FrameLengthType)
        {
            case 0: br.Skip(8); break; // latmBufferFullness
            case 1: l.FrameLength = (int)br.Read(9); break;
            case 3 or 4 or 5: br.Skip(6); break; // CELP frame length table index
            case 6 or 7: br.Skip(1); break; // HVXC frame length table index
        }
        if (br.ReadBit())
        {   // other data
            if (version) LatmValue(ref br);
            else
                while (true)
                {
                    if (br.BitsLeft < 9) throw Overread();
                    bool esc = br.ReadBit();
                    br.Skip(8);
                    if (!esc) break;
                }
        }
        if (br.ReadBit()) br.Skip(8); // config_crc
    }

    /// <summary>latm_decode_audio_specific_config; length is in bits, 0 = not given.</summary>
    private void ReadLatmConfig(LatmState l, ref BitReader br, uint length)
    {
        if (length > int.MaxValue) throw SharpFFException.InvalidData("invalid AudioSpecificConfig length");
        int bits = Math.Min((int)length, br.BitsLeft), start = br.Position;
        if (br.BitsLeft <= 0) throw Overread();
        var next = l.Next;
        next.M4 = default;
        next.TagCount = 0;
        next.Status = ConfigStatus.None;
        if (length != 0)
        {
            // a copy ends where the configuration does, which bounds the search for the SBR extension
            Span<byte> copy = stackalloc byte[1024];
            copy = copy[..Math.Min((bits + 7) / 8, copy.Length)];
            CopyBits(br, copy, bits);
            var cfg = new BitReader(copy);
            DecodeSpecificConfig(false, next, ref cfg, 0, true);
        }
        else
        {
            var cfg = br;
            DecodeSpecificConfig(false, next, ref cfg, start, false);
            bits = cfg.Position - start;
        }
        if (!l.Initialized || ConfigChanged(next))
        {
            l.Initialized = false;
            l.Config = new byte[(bits + 7) / 8];
            CopyBits(br, l.Config, l.Config.Length * 8);
            Par.ExtraData = l.Config;
        }
        br.Skip(bits);
    }

    /// <summary>Copies bits from the reader (not advanced) and zero-pads the last byte.</summary>
    private static void CopyBits(BitReader br, Span<byte> dst, int bits)
    {
        for (int i = 0; i < dst.Length; i++, bits -= 8)
            dst[i] = bits >= 8 ? (byte)br.Read(8) : (byte)(br.Read(bits) << (8 - bits));
    }
}
