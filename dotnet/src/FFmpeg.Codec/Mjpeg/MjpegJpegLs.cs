// Port of the JPEG-LS parts of libavcodec/mjpegdec.c and of libavcodec/mxpegdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec.Images;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;

namespace FFmpeg.Codec.Mjpeg;

/// <summary>JPEG-LS runs in the translated jpeglsdec.c, on a context filled from the fields of this decoder.</summary>
internal sealed partial class MjpegDecoder
{
    private bool _ls;
    private ArraySegment<byte> _source;
    private int _forcePal8;
    private JpegLs? _jls;
    private JpegLs.MJpegDecodeContext? _jlsContext;

    private JpegLs.MJpegDecodeContext LsContext()
    {
        _jls ??= new();
        var s = _jlsContext ??= new() { avctx = new() { codec_id = (int)CodecId.Jpegls, codec = new() { name = "jpegls" } }, picture_ptr = new() };
        var a = _source;
        CLib.bytestream2_init(s.gB, new(a.Array!, a.Offset + _pos), a.Count - _pos);
        s.avctx.bits_per_raw_sample = Par.BitsPerRawSample;
        s.avctx.pix_fmt = (int)Par.PixelFormat;
        s.ls = 1;
        (s.width, s.height, s.bits, s.nb_components) = (_width, _height, _bits, _components);
        (s.Ss, s.Se, s.Ah, s.Al) = (_ss, _se, _ah, _al);
        (s.cur_scan, s.restart_interval, s.force_pal8) = (_curScan, _restartInterval, _forcePal8);
        var f = s.picture_ptr;
        f.format = -1;
        f.data[0] = f.data[1] = default;
        if (_pic is null || !_gotPicture) return s;
        f.format = (int)_pic.PixelFormat;
        for (int i = 0; i < _pic.PlaneCount; i++)
        {
            var p = _pic.Planes[i];
            (f.data[i], f.linesize[i]) = (new(p.Buffer!.Array, p.Offset), p.Stride);
        }
        return s;
    }

    /// <summary>True when the packet has to be decoded again for a palette.</summary>
    private bool DecodeLse()
    {
        var s = LsContext();
        int ret = _jls!.ff_jpegls_decode_lse(s);
        _pos += CLib.bytestream2_tell(s.gB);
        _forcePal8 = s.force_pal8;
        CDecoder.Check(ret, "jpegls");
        return ret == 1;
    }

    private void LsScan()
    {
        var s = LsContext();
        int ret = _jls!.ff_jpegls_decode_picture(s);
        _pos += CLib.bytestream2_tell(s.gB);
        CDecoder.Check(ret, "jpegls");
    }

    private PixelFormat LsFormat(int nb)
    {
        _ = ChooseFormat(nb); // the check of the sampling factors
        Array.Clear(_upscaleH);
        Array.Clear(_upscaleV);
        if (nb == 3) return PixelFormat.Rgb24;
        if (nb != 1) throw FFmpegException.NotSupported($"Unsupported number of components {nb}");
        if (_bits > 8) return PixelFormat.Gray16le;
        return (_jlsContext?.palette_index ?? 0) != 0 || _forcePal8 != 0 ? PixelFormat.Pal8 : PixelFormat.Gray;
    }

    // ---------------------------------------------------------------- MxPEG

    private Frame? _mxReference;
    private byte[] _mxMask = [], _mxComplete = [];
    private int _mxWidth, _mxHeight, _mxSof;
    private bool _mxPeg, _mxHasMask, _mxUseMask, _mxHasFrame;

    /// <summary>mxpeg_decode_frame; true when there is a picture to show.</summary>
    private bool DecodeMxPeg()
    {
        bool decoded = false;
        _gotPicture = _mxHasMask = false;
        _mxSof = _mxSof != 0 ? 1 : 0;
        _pos = 0;
        while (_pos < _packet.Length)
        {
            int code = FindMarker(_packet.Span, ref _pos);
            if (code < 0 || code == 0xD9 || code == 0xD8 && _gotPicture) break;
            var rest = Rest;
            int len = rest.Length < 2 ? 0 : Math.Min((int)BinaryPrimitives.ReadUInt16BigEndian(rest), rest.Length);
            switch (code)
            {
                case >= 0xE0 and <= 0xEF: _pos += len; break;
                case 0xDB: DecodeDqt(); break;
                case 0xC4: DecodeDht(); break;
                case 0xFE:
                    if (len > 14 && len == BinaryPrimitives.ReadUInt16BigEndian(rest) && Is(rest[2..], "MXM"u8)) DecodeMxm(rest[2..len]);
                    _pos += len;
                    break;
                case 0xC0:
                    if (_mxSof > 1) throw FFmpegException.InvalidData("Multiple SOF in a frame");
                    int had = _mxSof;
                    _mxSof = 0;
                    DecodeSof();
                    if (_interlaced) throw FFmpegException.InvalidData("Interlaced mode not supported in MxPEG");
                    _mxSof = had + 1;
                    break;
                case 0xDA:
                    if (_mxSof == 0) { Log.Warn("Can not process SOS without SOF data, skipping"); break; }
                    if (!_gotPicture)
                    {
                        if (_firstPicture || !_mxHasMask) { Log.Warn("First picture has no SOF or non-key frame has no MXM, skipping"); break; }
                        StartPicture();
                        _pic!.PictureType = PictureType.P;
                        _pic.Flags &= ~FrameFlags.Key;
                    }
                    else ImageUtil.SetIntra(_pic!);
                    if (_mxHasMask)
                    {
                        if ((_width + 15) >> 4 != _mxWidth || (_height + 15) >> 4 != _mxHeight) { Log.Error("Picture dimensions stored in SOF and MXM mismatch"); break; }
                        if (_mxReference is { PlaneCount: > 0 } r && (r.Width != _pic!.Width || r.Height != _pic.Height || r.PixelFormat != _pic.PixelFormat)) { Log.Error("Reference mismatching"); break; }
                    }
                    _mxUseMask = _mxHasMask;
                    try { DecodeSos(); }
                    catch (FFmpegException e) when (!Explode) { Log.Error(e.Message); }
                    decoded = true;
                    break;
            }
        }
        if (!_gotPicture || !decoded) return false;
        (_mxReference ??= new()).Unref();
        _mxReference.Ref(_pic!);
        if (_mxHasFrame) return true;
        _mxHasFrame = !_mxHasMask;
        return _mxHasFrame;
    }

    private void DecodeMxm(ReadOnlySpan<byte> d)
    {
        (_mxWidth, _mxHeight) = (BinaryPrimitives.ReadUInt16LittleEndian(d[4..]), BinaryPrimitives.ReadUInt16LittleEndian(d[6..]));
        long size = (uint)(_mxWidth * _mxHeight + 7) >> 3;
        if (size > d.Length - 12) throw FFmpegException.InvalidData("MXM bitmask is not complete");
        if (_mxMask.Length != size) (_mxMask, _mxComplete) = (new byte[size], new byte[size]);
        d.Slice(12, (int)size).CopyTo(_mxMask);
        _mxHasMask = true;
        if (_mxHasFrame) return;
        int all = 0xFF;
        for (int i = 0; i < _mxMask.Length; i++) all &= _mxComplete[i] |= _mxMask[i];
        _mxHasFrame = all == 0xFF;
    }

    private static void CopyBlock(Span<byte> dst, ReadOnlySpan<byte> src, int stride)
    {
        for (int y = 0; y < 8; y++) src.Slice(y * stride, 8).CopyTo(dst[(y * stride)..]);
    }
}
