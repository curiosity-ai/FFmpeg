// Port of the SMV video parts of libavformat/wavdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Wav;

/// <summary>SMV files are WAV files with JPEG video behind the header.</summary>
public sealed partial class WavDemuxer
{
    private MediaStream? _smv;
    private long _smvOffset;
    private int _smvBlockSize, _smvFrames, _smvBlock;
    private bool _smvLast, _smvEof, _smvGivenFirst, _audioEof;

    private void ReadSmvHeader()
    {
        var io = IO;
        var st = _smv = NewStream();
        io.ReadByte();
        st.Id = 1;
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Video, CodecId.Smvjpeg);
        (st.Par.Width, st.Par.Height) = ((int)io.ReadU24LE(), (int)io.ReadU24LE());
        int size = (int)io.ReadU24LE();
        _smvOffset = io.Position + (size - 5) * 3L;
        io.ReadU24LE();
        _smvBlockSize = (int)io.ReadU24LE();
        if (_smvBlockSize == 0) throw SharpFFException.InvalidData("SMV: no block size");
        st.SetTimeBase(1, (int)io.ReadU24LE(), 32);
        st.Duration = io.ReadU24LE();
        io.ReadU24LE();
        io.ReadU24LE();
        _smvFrames = (int)io.ReadU24LE();
        if (_smvFrames > 65536) throw SharpFFException.InvalidData("too many frames per jpeg");
        st.Par.ExtraData = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(st.Par.ExtraData, _smvFrames);
        if (_smvOffset <= 0) _smv = null;
    }

    /// <summary>Reads a video packet if it is its turn.</summary>
    private bool ReadSmv(Packet pkt)
    {
        var (a, v) = (Streams[0], _smv!);
        _smvLast = _smvGivenFirst && CompareTs((int)v.State.CurDts, v.TimeBase, (int)a.State.CurDts, a.TimeBase) > 0;
        _smvGivenFirst = true;
        _smvLast = (!_smvLast || _audioEof) && !_smvEof;
        if (!_smvLast) return false;
        long old = IO.Position;
        try
        {
            IO.Seek(_smvOffset + _smvBlock * (long)_smvBlockSize);
            int size = (int)IO.ReadU24LE();
            if (size <= _smvBlockSize && IO.ReadPacket(pkt, size))
            {
                pkt.Position -= 3;
                pkt.Pts = _smvBlock * (long)_smvFrames;
                pkt.Duration = _smvFrames;
                _smvBlock++;
                pkt.StreamIndex = v.Index;
                return true;
            }
        }
        catch (SharpFFException) { }
        finally { IO.Seek(old); }
        _smvEof = true;
        return false;
    }

    private static int CompareTs(long a, Rational ta, long b, Rational tb) => ((Int128)a * ta.Num * tb.Den).CompareTo((Int128)b * tb.Num * ta.Den);

    private long SeekSmv(int streamIndex, long ts)
    {
        var (a, v) = (Streams[0], _smv!);
        long smv = ts;
        if (streamIndex == 0) smv = MathUtil.RescaleQ(ts, a.TimeBase, v.TimeBase); else ts = MathUtil.RescaleQ(smv, v.TimeBase, a.TimeBase);
        if (_smvFrames > 0) _smvBlock = (int)(smv / _smvFrames);
        return ts;
    }
}
