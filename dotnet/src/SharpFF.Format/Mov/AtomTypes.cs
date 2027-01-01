// Port of box types used by libavformat/mov.c (LGPL-2.1-or-later).
namespace SharpFF.Format.Mov;

/// <summary>Boxes of common encryption, HEIF items and uncompressed video.</summary>
internal static partial class A
{
    internal const uint iacb = 0x69616362;
    internal const uint dref = 0x64726566;
    internal const uint frma = 0x66726d61;
    internal const uint vmhd = 0x766d6864;
    internal const uint pssh = 0x70737368;
    internal const uint saio = 0x7361696f;
    internal const uint saiz = 0x7361697a;
    internal const uint schm = 0x7363686d;
    internal const uint senc = 0x73656e63;
    internal const uint tenc = 0x74656e63;
    internal const uint iloc = 0x696c6f63;
    internal const uint iinf = 0x69696e66;
    internal const uint iref = 0x69726566;
    internal const uint iprp = 0x69707270;
    internal const uint idat = 0x69646174;
    internal const uint pitm = 0x7069746d;
    internal const uint ipco = 0x6970636f;
    internal const uint ipma = 0x69706d61;
    internal const uint ispe = 0x69737065;
    internal const uint irot = 0x69726f74;
    internal const uint imir = 0x696d6972;
    internal const uint auxC = 0x61757843;
    internal const uint infe = 0x696e6665;
    internal const uint lvc1 = 0x6c766331;
    internal const uint cmpd = 0x636d7064;
    internal const uint uncC = 0x756e6343;
    internal const uint cmpC = 0x636d7043;
    internal const uint icef = 0x69636566;
    internal const uint grpl = 0x6772706c;
    internal const uint dimg = 0x64696d67;
}
