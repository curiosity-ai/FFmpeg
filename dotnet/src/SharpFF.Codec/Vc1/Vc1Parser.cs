// Port of libavcodec/vc1_parser.c (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vc1;

/// <summary>Splits VC-1 advanced profile streams into frames (both fields together) and reads their headers.</summary>
public sealed class Vc1Parser : Parser
{
    // the number of bytes of a header that are of interest
    private const int UnescapedThreshold = 37;
    private const int NoMatch = 0, OneZero = 1, TwoZeros = 2, One = 3;
    private const int Frame = 0x0D, Field = 0x0C, Slice = 0x0B, EndOfSeq = 0x0A, EntryPoint = 0x0E, SeqHeader = 0x0F;

    private readonly FrameCombiner _combiner = new();
    private readonly AvCtx _avctx = new();
    private readonly BitCtx _gb = new();
    private readonly byte[] _unescaped = new byte[144];
    private VC1Context _v;
    private byte[] _extradata = [];
    private bool _picFound, _extradataParsed;
    private int _prevStartCode, _bytesToSkip, _index, _searchState;

    public Vc1Parser()
    {
        PictureType = PictureType.None;
        Par = new() { CodecType = MediaType.Video, CodecId = CodecId.Vc1 };
        _avctx.CodecId = (int)CodecId.Vc1;
        _v = NewContext();
    }

    private VC1Context NewContext() => new() { S = new MpvCtx(_avctx, static _ => { }), FirstPicHeaderFlag = 1, ParseOnly = 1 };

    public override void Configure(CodecParameters par)
    {
        _extradata = par.ExtraData;
        if (par.Width > 0) (_avctx.Width, _avctx.Height, _avctx.CodedWidth, _avctx.CodedHeight) = (par.Width, par.Height, par.Width, par.Height);
        _avctx.SampleAspectRatio = par.SampleAspectRatio;
        _avctx.Framerate = par.FrameRate;
        Publish();
    }

    public override void Reset()
    {
        _combiner.Reset();
        _v = NewContext();
        PictureType = PictureType.None;
        _picFound = _extradataParsed = false;
        _prevStartCode = _bytesToSkip = _index = _searchState = 0;
    }

    private void Publish()
    {
        var p = Par!;
        (p.Width, p.Height) = (_avctx.Width, _avctx.Height);
        p.SampleAspectRatio = _avctx.SampleAspectRatio;
        p.FrameRate = _avctx.Framerate;
    }

    /// <summary>vc1_extract_header.</summary>
    private void ExtractHeader()
    {
        var v = _v;
        _unescaped.AsSpan(_index).Clear();
        _gb.Init(_unescaped, _index * 8);
        switch (_prevStartCode)
        {
            case SeqHeader:
                Vc1Dec.Vc1DecodeSequenceHeader(_avctx, v, _gb);
                break;
            case EntryPoint:
                Vc1Dec.Vc1DecodeEntryPoint(_avctx, v, _gb);
                break;
            case Frame:
                if ((v.Profile < Vc1Tables.PROFILE_ADVANCED ? Vc1Dec.Vc1ParseFrameHeader(v, _gb) : Vc1Dec.Vc1ParseFrameHeaderAdv(v, _gb)) < 0) break;
                PictureType = v.S.PictType == AV_PICTURE_TYPE_BI ? PictureType.B : (PictureType)v.S.PictType;
                RepeatPict = v.Broadcast == 0 ? 0 : v.Rff != 0 ? 2 : v.Rptfrm != 0 ? v.Rptfrm * 2 + 1 : 1;
                Par!.FieldOrder = v.Broadcast != 0 && v.Interlace != 0 && v.Psf == 0 ? v.Tff != 0 ? FieldOrder.TT : FieldOrder.BB : FieldOrder.Progressive;
                break;
        }
        Par!.PixelFormat = v.Chromaformat == 1 ? PixelFormat.Yuv420p : PixelFormat.None;
        Publish();
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        _index = _searchState = _prevStartCode = 0;
        Scan(frame, 0, true, out _);
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        Scan(input, _bytesToSkip, false, out int next);
        frame = _combiner.Combine(input, next, out int consumed);
        if (next == int.MaxValue)
        {
            _bytesToSkip = 0;
            return consumed;
        }
        _bytesToSkip = next < 0 ? 4 + next : 4;
        return consumed;
    }

    private void Scan(ReadOnlySpan<byte> buf, int i, bool complete, out int next)
    {
        next = int.MaxValue;
        if (!_extradataParsed)
        {
            _extradataParsed = true;
            if (_extradata.Length >= 16)
                try { Vc1Dec.DecodeExtradata(_avctx, _v, _extradata); }
                catch (SharpFFException) { }
        }
        if (_picFound && buf.IsEmpty)
        {
            ExtractHeader();
            next = 0;
        }
        var unescaped = _unescaped;
        int state = _searchState;
        while (i < buf.Length)
        {
            byte b = 0;
            bool found = false;
            while (i < buf.Length && _index < UnescapedThreshold)
            {
                b = buf[i++];
                unescaped[_index++] = b;
                if (state <= OneZero) state = b != 0 ? NoMatch : state + 1;
                else if (state == TwoZeros)
                {
                    if (b == 1) state = One;
                    else if (b > 1)
                    {
                        if (b == 3) _index--; // swallow the emulation prevention byte
                        state = NoMatch;
                    }
                }
                else
                {
                    state = NoMatch;
                    found = true;
                    break;
                }
            }
            if (complete && (_index >= UnescapedThreshold || i == buf.Length) && _prevStartCode == Frame)
            {
                ExtractHeader();
                _index = 0;
                break;
            }
            if (_index >= UnescapedThreshold && !found)
                while (i < buf.Length)
                {
                    if (state == NoMatch)
                    {
                        int n = buf[i..].IndexOf((byte)0);
                        i = n < 0 ? buf.Length : i + n;
                        if (i < buf.Length) state = OneZero;
                        i++;
                        continue;
                    }
                    b = buf[i++];
                    if (state == OneZero) state = b != 0 ? NoMatch : TwoZeros;
                    else if (state == TwoZeros)
                    {
                        if (b >= 1) state = b == 1 ? One : NoMatch;
                    }
                    else
                    {
                        state = NoMatch;
                        found = true;
                        break;
                    }
                }
            if (!found) continue;
            ExtractHeader();
            _prevStartCode = b;
            _index = 0;
            if (complete) continue;
            if (!_picFound && b is (Frame or Field)) _picFound = true;
            else if (_picFound && b is not (Field or Slice or EndOfSeq))
            {
                next = i - 4;
                _picFound = b == Frame;
                break;
            }
        }
        _searchState = state;
    }
}
