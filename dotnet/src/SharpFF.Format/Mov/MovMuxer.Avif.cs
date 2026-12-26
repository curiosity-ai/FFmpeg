// Port of the AVIF muxer of libavformat/movenc.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovMuxer
{
    /// <summary>avif_extent_pos: where the offsets of the items go.</summary>
    private readonly long[] _itemOffsetPos = new long[2];
    /// <summary>avif_extent_length: sizes of the first pictures.</summary>
    private readonly uint[] _itemSizes = new uint[2];
    private int _loop;
    private bool _animated;

    private void InitAvif()
    {
        (_flags, _useEditList, _writeBtrt) = (MovFlags.DelayMoov, 0, 0);
        _movieTimescale = Options.GetInt("movie_timescale", 1000);
        _loop = Options.GetInt("loop", 0);
        if (Streams.Count > 2 || Streams.Exists(static s => s.Par.CodecType != MediaType.Video)) throw SharpFFException.InvalidArgument("AVIF output requires exactly one or two video streams");
        if (Streams[0].Par.PixelFormat == PixelFormat.None) throw SharpFFException.InvalidArgument("could not determine the pixel format");
        if (Streams.Count > 1 && (Streams[1].Par.PixelFormat == PixelFormat.None || PixelFormats.Get(Streams[1].Par.PixelFormat).NbComponents != 1))
            throw SharpFFException.InvalidArgument("Second stream for AVIF (alpha) output must have exactly one plane");
        Streams[0].Disposition |= Disposition.Default;
    }

    private void WriteAvifBrands(IOWriter pb)
    {
        var d = PixelFormats.Get(Streams[0].Par.PixelFormat);
        if (_animated) pb.Write("avifmsf1iso8"u8);
        pb.Write("mif1miaf"u8);
        if (d.Comp[0].Depth is not (8 or 10)) return;
        if (d.Log2ChromaW == 0 && d.Log2ChromaH == 0) pb.WriteTag("MA1A");
        else if (d.Log2ChromaW == 1 && d.Log2ChromaH == 1) pb.WriteTag("MA1B");
    }

    /// <summary>avif_write_trailer: the pictures are kept in memory until here.</summary>
    private void WriteAvifTrailer()
    {
        _animated = _tracks[0].Entry > 1;
        if (_animated && Streams.Count > 1) AddReference(_tracks[1], Fcc("auxl"), 1);
        WriteIdentification(_box.IO);
        FlushBox();
        WriteItems(IO);
        if (_animated)
        {
            int size = MoovSize();
            foreach (var t in _tracks) t.DataOffset = IO.Position + size + 8;
            WriteMoovTo(IO);
        }
        ReadOnlySpan<byte> data = _mdat is null ? default : _mdat.Data;
        IO.WriteU32BE((uint)data.Length + 8);
        IO.WriteTag("mdat");
        long pos = IO.Position;
        IO.Write(data);
        long end = IO.Position;
        for (int i = 0; i < Streams.Count; i++)
        {
            if (pos != (uint)pos) throw SharpFFException.InvalidData("the item offset does not fit in 32 bits");
            IO.Seek(_itemOffsetPos[i]);
            IO.WriteU32BE((uint)pos);
            pos += _itemSizes[i];
        }
        IO.Seek(end);
    }

    private static void WriteAuxType(IOWriter pb, string box)
    {
        long pos = Begin(pb, box);
        pb.WriteU32BE(0);
        pb.Write("urn:mpeg:mpegB:cicp:systems:auxiliary:alpha\0"u8);
        End(pb, pos);
    }

    private static void WriteCcst(IOWriter pb)
    {
        pb.WriteU32BE(16);
        pb.WriteTag("ccst");
        pb.WriteU32BE(0);
        pb.WriteU32BE((1 << 6 | 15 << 2) << 24);
    }

    private void WriteItems(IOWriter pb)
    {
        int count = Streams.Count;
        long meta = Box("meta");
        WriteHdlr(pb, _tracks[0]);
        long p = Box("pitm");
        pb.WriteU16BE(1);
        End(pb, p);

        p = Box("iloc");
        pb.WriteU16BE(0x4400);
        pb.WriteU16BE((ushort)count);
        for (int i = 0; i < count; i++)
        {
            pb.WriteU16BE((ushort)(i + 1));
            pb.WriteU16BE(0);
            pb.WriteU16BE(1);
            _itemOffsetPos[i] = pb.Position;
            pb.WriteU32BE(0);
            pb.WriteU32BE(_itemSizes[i]);
        }
        End(pb, p);

        p = Box("iinf");
        pb.WriteU16BE((ushort)count);
        for (int i = 0; i < count; i++)
        {
            long q = Begin(pb, "infe");
            pb.WriteU32BE(0x02000000u | (i != 0 ? 1u : 0));
            pb.WriteU16BE((ushort)(i + 1));
            pb.WriteU16BE(0);
            pb.Write(i == 0 ? "av01Color\0"u8 : "av01Alpha\0"u8);
            End(pb, q);
        }
        End(pb, p);

        if (count > 1)
        {
            p = Box("iref");
            long q = Begin(pb, "auxl");
            pb.WriteU16BE(2);
            pb.WriteU16BE(1);
            pb.WriteU16BE(1);
            End(pb, q);
            End(pb, p);
        }

        p = Begin(pb, "iprp");
        long ipco = Begin(pb, "ipco");
        for (int i = 0; i < count; i++)
        {
            var t = _tracks[i];
            long q = Box("ispe");
            pb.WriteU32BE((uint)t.Par.Width);
            pb.WriteU32BE((uint)t.Par.Height);
            End(pb, q);
            q = Box("pixi");
            var d = PixelFormats.Get(t.Par.PixelFormat);
            pb.WriteByte((byte)d.NbComponents);
            for (int j = 0; j < d.NbComponents; j++) pb.WriteByte((byte)d.Comp[0].Depth);
            End(pb, q);
            WriteAv1C(pb, t);
            if (i == 0) WriteColr(pb, t, false);
            else WriteAuxType(pb, "auxC");
        }
        End(pb, ipco);
        long ipma = Box("ipma");
        pb.WriteU32BE((uint)count);
        for (int i = 0; i < count; i++)
        {
            pb.WriteU16BE((ushort)(i + 1));
            pb.WriteByte(4);
            for (int j = 1; j <= 4; j++) pb.WriteByte((byte)(i * 4 + j | (j == 3 ? 0x80 : 0)));
        }
        End(pb, ipma);
        End(pb, p);
        End(pb, meta);

        long Box(string name)
        {
            long pos = Begin(pb, name);
            pb.WriteU32BE(0);
            return pos;
        }
    }

    private static void WriteAv1C(IOWriter pb, Track t)
    {
        long p = Begin(pb, "av1C");
        Attempt(() => Av1Obus.WriteAv1C(pb, t.Vos, t.Mode != Mode.Avif));
        End(pb, p);
    }
}
