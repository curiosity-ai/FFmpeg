// Port of the frame contexts of libavcodec/vvc/dec.c (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using static SharpFF.Codec.Vvc.Vvc;

namespace SharpFF.Codec.Vvc;

internal sealed partial class VvcFrameCtx
{
    private readonly Stack<VvcFrame> _freeFrames = new();
    public readonly VvcFrame NoFrame = new();

    /// <summary>An empty picture for an entry of the DPB.</summary>
    public VvcFrame NewFrame()
    {
        var f = _freeFrames.TryPop(out var free) ? free : new() { Frame = new() };
        (f.InUse, f.Holders, f.Flags) = (1, 1, 0);
        return f;
    }

    public void Release(VvcFrame f)
    {
        if (f.InUse == 0 || --f.Holders > 0) return;
        f.Frame.Frame.Unref();
        f.GrainFrame.Unref();
        f.Grain = null;
        f.InUse = 0;
        f.CollocatedRef = null!;
        _freeFrames.Push(f);
    }
}

/// <summary>
/// C has a frame context with a picture buffer of its own for each picture that is decoded at the same time, and starts every picture
/// with a copy of the buffer after the picture before. So a packet that fails before its picture is submitted leaves no trace in the
/// buffer, and pictures live a few packets longer, which decides what a new picture contains where it is not decoded.
/// </summary>
internal sealed partial class VvcDecoder
{
    private VvcFrame[][] _dpbs = [];
    private byte[][] _dpbFlags = [];
    /// <summary>nb_frames: the pictures that have been submitted.</summary>
    private int _frames;

    private void InitContexts()
    {
        (_dpbs, _dpbFlags) = (new VvcFrame[_delay][], new byte[_delay][]);
        for (int i = 0; i < _delay; i++)
        {
            (_dpbs[i], _dpbFlags[i]) = (new VvcFrame[VVC_MAX_DPB_SIZE + 1], new byte[VVC_MAX_DPB_SIZE + 1]);
            _dpbs[i].AsSpan().Fill(_fc.NoFrame);
        }
        _fc.DPB = _dpbs[0];
    }

    private void FlushContexts()
    {
        foreach (var dpb in _dpbs)
            foreach (ref var f in dpb.AsSpan())
            {
                _fc.Release(f);
                f = _fc.NoFrame;
            }
    }

    /// <summary>The part of frame_context_setup that copies the picture buffer of the last picture.</summary>
    private void NextContext()
    {
        if (_frames == 0 || _delay == 1) return;
        VvcFrame[] dpb = _dpbs[_frames % _delay], last = _dpbs[(_frames - 1) % _delay];
        var flags = _dpbFlags[(_frames - 1) % _delay];
        for (int i = 0; i < dpb.Length; i++)
        {
            _fc.Release(dpb[i]);
            dpb[i] = last[i];
            if (dpb[i].InUse == 0) continue;
            dpb[i].Holders++;
            dpb[i].Flags = flags[i];
        }
        _fc.DPB = dpb;
    }

    /// <summary>The picture has been submitted: the next one starts with this state.</summary>
    private void KeepContext()
    {
        var flags = _dpbFlags[_frames++ % _delay];
        for (int i = 0; i < flags.Length; i++) flags[i] = _fc.DPB[i].Flags;
    }

    /// <summary>At the end the remaining pictures come from the context of the last picture that was submitted.</summary>
    private void UseLastContext()
    {
        if (_frames == 0 || _delay == 1) return;
        int last = (_frames - 1) % _delay;
        if (_fc.DPB == _dpbs[last]) return;
        _fc.DPB = _dpbs[last];
        for (int i = 0; i < _fc.DPB.Length; i++)
            if (_fc.DPB[i].InUse != 0) _fc.DPB[i].Flags = _dpbFlags[last][i];
    }
}
