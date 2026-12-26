// Port of openh264 codec/encoder/core/src/au_set.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
namespace SharpFF.Codec.OpenH264;

/// <summary>Writes the sequence and the picture parameter set, both with id 0.</summary>
internal static class ParameterSets
{
    public const int FrameNumBits = 15;

    public static void WriteSequence(ref BitWriter w, Settings s)
    {
        var p = s.Parameters;
        w.Put(8, (uint)p.Profile);
        w.PutFlag(p.Profile == 66);
        w.PutFlag(p.Profile <= 77);
        w.PutFlag(false);
        w.PutFlag(s.Constraint3);
        // constraint_set4 and 5: frames only, no B slices.
        w.Put(4, p.Profile >= 77 ? 0b1100u : 0);
        w.Put(8, (uint)s.Level);
        w.PutUe(0);
        if (p.Profile == 100)
        {
            w.PutUe(1); // 4:2:0
            w.PutUe(0);
            w.PutUe(0);
            w.PutFlag(false);
            w.PutFlag(false);
        }
        w.PutUe(FrameNumBits - 4);
        w.PutUe(2); // picture order is coding order
        w.PutUe(1); // reference pictures
        w.PutFlag(false);
        w.PutUe(s.MbWidth - 1);
        w.PutUe(s.MbHeight - 1);
        w.PutFlag(true); // frames only
        w.PutFlag(s.Level >= 30); // direct_8x8_inference
        int right = s.MbWidth * 8 - (p.Width >> 1), bottom = s.MbHeight * 8 - (p.Height >> 1);
        w.PutFlag((right | bottom) != 0);
        if ((right | bottom) != 0)
        {
            w.PutUe(0);
            w.PutUe(right);
            w.PutUe(0);
            w.PutUe(bottom);
        }
        w.PutFlag(true);
        WriteVui(ref w, p);
        w.PutTrailing();
    }

    private static void WriteVui(ref BitWriter w, Parameters p)
    {
        w.PutFlag(p.AspectRatio != 0);
        if (p.AspectRatio != 0)
        {
            w.Put(8, (uint)p.AspectRatio);
            if (p.AspectRatio == 255)
            {
                w.Put(16, (ushort)p.AspectWidth);
                w.Put(16, (ushort)p.AspectHeight);
            }
        }
        w.PutFlag(false); // overscan
        w.PutFlag(p.FullRange || p.HasColour);
        if (p.FullRange || p.HasColour)
        {
            w.Put(3, 5); // video format is not specified
            w.PutFlag(p.FullRange);
            w.PutFlag(p.HasColour);
            if (p.HasColour)
            {
                w.Put(8, (byte)p.Primaries);
                w.Put(8, (byte)p.Transfer);
                w.Put(8, (byte)p.Matrix);
            }
        }
        w.Put(5, 0); // chroma location, timing, two HRDs, picture structure
        w.PutFlag(true); // bitstream restrictions
        w.PutFlag(true);
        w.PutUe(0);
        w.PutUe(0);
        w.PutUe(16);
        w.PutUe(16);
        w.PutUe(0); // no reordering
        w.PutUe(1);
    }

    public static void WritePicture(ref BitWriter w, Settings s)
    {
        w.PutUe(0);
        w.PutUe(0);
        w.PutFlag(s.Parameters.Cabac);
        w.PutFlag(false);
        w.PutUe(0); // slice groups
        w.PutUe(0); // reference pictures
        w.PutUe(0);
        w.Put(3, 0); // weighted prediction
        w.PutSe(0); // QPs relative to 26
        w.PutSe(0);
        w.PutSe(0);
        w.PutFlag(true); // slice headers control the loop filter
        w.PutFlag(false);
        w.PutFlag(false);
        w.PutTrailing();
    }
}
