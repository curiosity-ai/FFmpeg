// Port of the reading part of libavcodec/cbs_sei_syntax_template.c for VVC (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;

namespace SharpFF.Codec.Vvc;

/// <summary>
/// Reads SEI units without storing anything. In C a damaged message makes the whole packet invalid, so the syntax is checked before
/// <see cref="VvcSei"/> takes what it needs.
/// </summary>
internal static partial class VvcSyntax
{
    private const int MaxFragmentSeiMessages = 1024;

    /// <summary>cbs_h266_read_sei.</summary>
    internal static int H266ReadSei(VvcCbs ctx, BitCtx rw, H266RawNALUnitHeader header, int type, ref int messages)
    {
        int err = H266ReadNalUnitHeader(ctx, rw, header, type);
        if (err < 0) return err;
        int end = rw.SizeInBits;
        do
        {
            uint payload = MessageNumber(rw), size = MessageNumber(rw);
            if (size + 1 > (uint)((end - rw.Index) / 8)) throw SharpFFException.InvalidData("invalid SEI message: payload_size too large");
            if (messages++ >= MaxFragmentSeiMessages) return ErrPatchWelcome;
            int start = rw.Index, last = start + 8 * (int)size;
            rw.SizeInBits = last; // the fields of a message must not reach into the next one
            if (Message(rw, payload, size))
            {
                int left = last - rw.Index, n = Math.Min(left, 8);
                rw.Index = last - n;
                if (left > 0 && GetBits(rw, n) == 0) throw SharpFFException.InvalidData("invalid SEI message: no stop bit");
            }
            (rw.Index, rw.SizeInBits) = (last, end);
        }
        while (VvcPacket.MoreRbspData(rw));
        return H266ReadRbspTrailingBits(ctx, rw);
    }

    /// <summary>A payload type or size: bytes of 255 and a last one.</summary>
    private static uint MessageNumber(BitCtx rw)
    {
        uint v = 0, b;
        do v += b = CbsU(rw, 8, 0, 255);
        while (b == 255);
        return v;
    }

    /// <summary>The fields of a message; false for an unknown type, whose bytes are not looked at.</summary>
    private static bool Message(BitCtx rw, uint type, uint size)
    {
        switch (type)
        {
            case 3: // filler payload
                for (uint i = 0; i < size; i++) CbsU(rw, 8, 255, 255);
                return true;
            case 4: // user data registered
                if (size < (CbsU(rw, 8, 0, 255) == 255 ? 2u : 1)) throw SharpFFException.InvalidData("invalid SEI user data");
                rw.Index = rw.SizeInBits;
                return true;
            case 5: // user data unregistered
                if (size < 16) throw SharpFFException.InvalidData("invalid SEI user data");
                rw.Index = rw.SizeInBits;
                return true;
            case 19: FilmGrain(rw); return true;
            case 45: FramePacking(rw); return true;
            case 47: // display orientation
                if (CbsU(rw, 1, 0, 1) == 0) CbsU(rw, 7, 0, 127);
                return true;
            case 132: // decoded picture hash
                uint hash = CbsU(rw, 8, 0, 2), one = CbsU(rw, 1, 0, 1);
                CbsU(rw, 7, 0, 127);
                Skip(rw, (one != 0 ? 1 : 3) * (hash == 0 ? 128 : hash == 1 ? 16 : 32));
                return true;
            case 137: Skip(rw, 192); return true; // mastering display colour volume
            case 144: Skip(rw, 32); return true; // content light level
            case 147: Skip(rw, 8); return true; // alternative transfer characteristics
            case 148: // ambient viewing environment
                CbsU(rw, 32, 1, uint.MaxValue);
                CbsU(rw, 16, 0, 50000);
                CbsU(rw, 16, 0, 50000);
                return true;
            case 168: // frame field information
                if (CbsU(rw, 1, 0, 1) != 0)
                {
                    CbsU(rw, 1, 0, 1);
                    if (CbsU(rw, 1, 0, 1) != 0) CbsU(rw, 1, 0, 1);
                }
                else
                {
                    if (CbsU(rw, 1, 0, 1) != 0) CbsU(rw, 1, 0, 1);
                    CbsU(rw, 8, 0, 255);
                }
                CbsU(rw, 3, 0, 7);
                return true;
            default: return false;
        }
    }

    private static void Skip(BitCtx rw, int bits)
    {
        Need(rw, bits);
        rw.Move(bits);
    }

    private static void FramePacking(BitCtx rw)
    {
        CbsUe(rw, 0, int.MaxValue);
        if (CbsU(rw, 1, 0, 1) == 0)
        {
            uint type = CbsU(rw, 7, 3, 5), quincunx = CbsU(rw, 1, 0, 1);
            CbsU(rw, 6, 0, 2);
            CbsU(rw, 6, 0, 63);
            if (quincunx == 0 && type != 5) CbsU(rw, 16, 0, 65535);
            CbsU(rw, 8, 0, 0);
            CbsU(rw, 1, 0, 1);
        }
        CbsU(rw, 1, 0, 1);
    }

    private static void FilmGrain(BitCtx rw)
    {
        if (CbsU(rw, 1, 0, 1) != 0) return;
        uint model = CbsU(rw, 2, 0, 1);
        int luma = 8, chroma = 8;
        if (CbsU(rw, 1, 0, 1) != 0)
        {
            (luma, chroma) = ((int)CbsU(rw, 3, 0, 7) + 8, (int)CbsU(rw, 3, 0, 7) + 8);
            Skip(rw, 25);
        }
        CbsU(rw, 2, 0, 1);
        CbsU(rw, 4, 0, 15);
        uint present = CbsU(rw, 3, 0, 7);
        for (int c = 0; c < 3; c++)
        {
            if ((present >> (2 - c) & 1) == 0) continue;
            uint intervals = CbsU(rw, 8, 0, 255), values = CbsU(rw, 3, 0, 5);
            int depth = c == 0 ? luma : chroma, offset = model == 0 ? 0 : 1 << (depth - 1);
            for (uint i = 0; i <= intervals; i++)
            {
                CbsU(rw, 16, 0, 65535);
                for (uint j = 0; j <= values; j++) CbsSe(rw, -offset, (1 << depth) - 1 - offset);
            }
        }
        CbsU(rw, 1, 0, 1);
    }
}
