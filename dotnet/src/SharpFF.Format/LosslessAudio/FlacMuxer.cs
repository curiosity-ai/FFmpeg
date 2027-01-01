// Port of libavformat/flacenc.c and flacenc_header.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.LosslessAudio;
using SharpFF.Util;

namespace SharpFF.Format.LosslessAudio;

public sealed class FlacMuxer : Muxer
{
    private readonly byte[] _streamInfo = new byte[Flac.StreamInfoSize];
    private readonly Queue<Packet> _queue = new();    // audio waiting for the attached pictures
    private readonly Dictionary<int, Packet> _pictures = [];
    private bool _updated, _writeHeader;
    private int _audio = -1, _waitingPics;

    public override void WriteHeader()
    {
        _writeHeader = Options.GetBool("write_header", 1) != 0;
        foreach (var st in Streams)
        {
            if (st.Par.CodecType == MediaType.Audio)
            {
                if (_audio >= 0 || st.Par.CodecId != CodecId.Flac) throw SharpFFException.InvalidArgument("Invalid audio stream. Exactly one FLAC audio stream is required.");
                _audio = st.Index;
            }
            else if (st.Par.CodecType == MediaType.Video)
            {
                if ((st.Disposition & Disposition.AttachedPic) == 0) { Log.Warn($"Video stream #{st.Index} is not an attached picture. Ignoring"); continue; }
                if (st.Par.CodecId == CodecId.Gif) throw SharpFFException.NotSupported("GIF image support is not implemented.");
                if (!_writeHeader) throw SharpFFException.InvalidArgument("Can't write attached pictures without a header.");
                _waitingPics++;
            }
            else throw SharpFFException.InvalidArgument("Only audio streams and pictures are allowed in FLAC.");
        }
        if (_audio < 0) throw SharpFFException.InvalidArgument("No audio stream present.");

        var par = Streams[_audio].Par;
        const string maskKey = "WAVEFORMATEXTENSIBLE_CHANNEL_MASK";
        var l = par.ChannelLayout;
        if (l.Order == ChannelOrder.Native && (l.Mask & ~0x3FFFFUL) == 0 && l.Mask is not (4 or 3 or 7 or 0x33 or 0x607 or 0x60F or 0x70F or 0x63F) &&
            VorbisComment.Get(Metadata, maskKey) is null)
            Metadata[maskKey] = $"0x{l.Mask:x}";

        if (!_writeHeader) return;
        if (par.ExtraData.Length < Flac.StreamInfoSize) throw SharpFFException.InvalidData("FLAC extradata too small");
        IO.WriteTag("fLaC");
        IO.WriteU32BE(Flac.StreamInfoSize);
        IO.Write(par.ExtraData.AsSpan(0, Flac.StreamInfoSize));
        if (_waitingPics == 0) FinishHeader();
    }

    private void FinishHeader()
    {
        int padding = Options.GetInt("metadata_header_padding", -1);
        if (padding < 0) padding = 8192;
        padding = Math.Min(padding, (1 << 24) - 1);
        uint types = 0;
        foreach (var st in Streams)
        {
            if (!_pictures.TryGetValue(st.Index, out var pic)) continue;
            try { if (pic.Size > 0) FlacPicture.Write(IO, st, pic, ref types); }
            catch (SharpFFException e) { Log.Error(e.Message); }
            pic.Dispose();
        }
        var c = VorbisComment.Write(Metadata, BitExact ? "ffmpeg" : "SharpFF");
        if (c.Length >= (1 << 24) - 4) throw SharpFFException.InvalidArgument("metadata too large");
        IO.WriteByte((byte)(padding == 0 ? 0x84 : 0x04));
        IO.WriteU24BE((uint)c.Length);
        IO.Write(c);
        if (padding == 0) return;
        IO.WriteByte(0x81);
        IO.WriteU24BE((uint)padding);
        Span<byte> zero = stackalloc byte[1024];
        zero.Clear();
        for (; padding > 0; padding -= Math.Min(padding, 1024)) IO.Write(zero[..Math.Min(padding, 1024)]);
    }

    private void WriteAudio(Packet pkt)
    {
        if (pkt.GetSideData(1) is { Length: Flac.StreamInfoSize } si)
        {
            si.CopyTo(_streamInfo, 0);
            _updated = true;
        }
        IO.Write(pkt.Data);
    }

    private void FlushQueue()
    {
        FinishHeader();
        while (_queue.TryDequeue(out var q)) using (q) WriteAudio(q);
    }

    public override void WritePacket(Packet pkt)
    {
        if (pkt.StreamIndex == _audio)
        {
            if (_waitingPics == 0) { WriteAudio(pkt); return; }
            var q = new Packet();
            q.Ref(pkt);
            _queue.Enqueue(q);
            return;
        }
        if (_waitingPics == 0 || (Streams[pkt.StreamIndex].Disposition & Disposition.AttachedPic) == 0 || _pictures.ContainsKey(pkt.StreamIndex)) return;
        var p = new Packet();
        p.Ref(pkt);
        _pictures[pkt.StreamIndex] = p;
        if (--_waitingPics == 0) FlushQueue();
    }

    public override void WriteTrailer()
    {
        if (_waitingPics > 0)
        {
            Log.Warn("No packets were sent for some of the attached pictures.");
            _waitingPics = 0;
            FlushQueue();
        }
        if (!_writeHeader || !_updated) return;
        if (!IO.CanSeek) { Log.Warn("unable to rewrite FLAC header."); return; }
        long end = IO.Position;
        IO.Seek(8);
        IO.Write(_streamInfo);
        IO.Seek(end);
    }
}
