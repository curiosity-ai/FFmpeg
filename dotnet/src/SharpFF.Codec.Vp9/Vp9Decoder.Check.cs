// Port of the header reading of libavcodec/cbs_vp9.c and cbs_vp9_syntax_template.c (LGPL-2.1-or-later).
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp9Decoder
{
    /// <summary>The picture sizes of cbs_vp9, which also take over those of pictures that the decoder fails to decode later.</summary>
    private readonly (int Width, int Height)[] _checkedSize = new (int, int)[8];

    /// <summary>
    /// libavcodec reads the whole header with cbs_vp9 before the decoder does it, so that a header that is damaged or cut short leaves the state of the decoder
    /// as it was.
    /// </summary>
    private void CheckHeader(ReadOnlySpan<byte> data, int size)
    {
        CheckSuperframeMarker(data, size);
        var b = new BitReader(data, size);
        b.Skip(2);
        int profile = (int)b.Read(1);
        profile |= (int)b.Read(1) << 1;
        if (profile == 3) Zero(ref b);
        if (b.ReadBit())
        {
            b.Skip(3);
            CheckEnd(ref b);
            return;
        }
        bool key = !b.ReadBit(), shown = b.ReadBit(), resilient = b.ReadBit();
        (int Width, int Height) picture = default;
        int refresh = 0xff;
        if (key)
        {
            SyncCodeAndColor(ref b, profile, true);
            picture = ReadSize(ref b);
            if (b.ReadBit()) b.Skip(32);
        }
        else
        {
            bool intra = !shown && b.ReadBit();
            if (!resilient) b.Skip(2);
            if (intra)
            {
                SyncCodeAndColor(ref b, profile, profile > 0);
                refresh = (int)b.Read(8);
                picture = ReadSize(ref b);
                if (b.ReadBit()) b.Skip(32);
            }
            else
            {
                refresh = (int)b.Read(8);
                Span<int> refs = stackalloc int[3];
                foreach (ref int r in refs)
                {
                    r = (int)b.Read(3);
                    b.Skip(1);
                }
                int i = 0;
                while (i < 3 && !b.ReadBit()) i++;
                picture = i < 3 ? _checkedSize[refs[i]] : ReadSize(ref b);
                if (b.ReadBit()) b.Skip(32);
                b.Skip(1);
                if (!b.ReadBit()) b.Skip(2);
            }
        }
        if (!resilient) b.Skip(2);
        b.Skip(2 + 6 + 3);
        if (b.ReadBit() && b.ReadBit())
            for (int i = 0; i < 6; i++)
                if (b.ReadBit()) b.Skip(7);
        b.Skip(8);
        for (int i = 0; i < 3; i++)
            if (b.ReadBit()) b.Skip(5);
        if (b.ReadBit())
        {
            if (b.ReadBit())
            {
                for (int i = 0; i < 7; i++)
                    if (b.ReadBit()) b.Skip(8);
                if (b.ReadBit())
                    for (int i = 0; i < 3; i++)
                        if (b.ReadBit()) b.Skip(8);
            }
            if (b.ReadBit())
            {
                b.Skip(1);
                for (int i = 0; i < 8; i++)
                {
                    if (b.ReadBit()) b.Skip(9);
                    if (b.ReadBit()) b.Skip(7);
                    if (b.ReadBit()) b.Skip(2);
                    b.Skip(1);
                }
            }
        }
        int columns = picture.Width + 63 >> 6, min = 0, max = 0;
        while (64 << min < columns) min++;
        while (columns >> max + 1 >= 4) max++;
        while (min < max && b.ReadBit()) min++;
        if (b.ReadBit()) b.Skip(1);
        b.Skip(16);
        // the sizes are stored before the padding is looked at
        if (b.BitsLeft >= 0)
            for (int i = 0; i < 8; i++)
                if ((refresh >> i & 1) != 0) _checkedSize[i] = picture;
        CheckEnd(ref b);

        static (int, int) ReadSize(ref BitReader b)
        {
            int w = (int)b.Read(16) + 1;
            return (w, (int)b.Read(16) + 1);
        }

        static void Zero(ref BitReader b)
        {
            if (b.ReadBit()) throw SharpFFException.InvalidData("reserved_zero out of range");
        }

        static void SyncCodeAndColor(ref BitReader b, int profile, bool color)
        {
            if (b.Read(24) != SyncCode) throw SharpFFException.InvalidData("Invalid sync code");
            if (!color) return;
            if (profile >= 2) b.Skip(1);
            bool rgb = b.Read(3) == 7;
            if (!rgb) b.Skip(1);
            if ((profile & 1) == 0) return;
            if (!rgb) b.Skip(2);
            Zero(ref b);
        }

        // The header must be complete and padded with zero bits.
        static void CheckEnd(ref BitReader b)
        {
            if (b.BitsLeft < 0 || b.Read(-b.Position & 7) != 0) throw SharpFFException.InvalidData("Failed to read frame header");
        }
    }
}
