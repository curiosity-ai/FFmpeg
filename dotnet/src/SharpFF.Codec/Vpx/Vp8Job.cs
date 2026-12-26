// Port of the frame threading of libavcodec/vp8.c (vp8_decode_update_thread_context, ff_thread_await_progress) (LGPL-2.1-or-later).
using SharpFF.Codec.Threading;

namespace SharpFF.Codec.Vpx;

// The calling thread parses the headers. As the probabilities do not depend on the macroblocks, all of these are left to the jobs.
internal sealed partial class Vp8Decoder
{
    private sealed class Job(Vp8Decoder owner) : FrameJob
    {
        private readonly Vp8Decoder _worker = new(owner.Par, new CodecOptions());
        private readonly Picture?[] _held = new Picture?[5];

        /// <summary>Takes over the frame whose headers have been parsed.</summary>
        public void Prepare()
        {
            _worker.CopyState(owner);
            _held[0] = _worker._cur;
            _held[1] = _worker._prev;
            for (int r = 1; r < 4; r++) _held[1 + r] = _worker._keyframe ? null : _worker._ref[r];
            foreach (var p in _held) p?.AddHold();
        }

        protected internal override void Run() => _worker.DecodeMacroblocks();

        protected internal override void Finish()
        {
            _held[0]!.Progress.Complete();
            foreach (ref var p in _held.AsSpan())
            {
                p?.ReleaseHold();
                p = null;
            }
        }
    }

    private Job[]? _jobs;
    private int _nextJob;
    /// <summary>This object belongs to a job.</summary>
    private bool _threaded;

    private void StartJobs(int count)
    {
        UseFrameThreads(count);
        _jobs = new Job[FrameThreadCount];
        for (int i = 0; i < _jobs.Length; i++) _jobs[i] = new(this);
    }

    private void CopyState(Vp8Decoder s)
    {
        _threaded = true;
        if (_mbWidth != s._mbWidth || _mbHeight != s._mbHeight)
        {
            (_mbWidth, _mbHeight) = (s._mbWidth, s._mbHeight);
            AllocContexts();
        }
        (_cur, _prev) = (s._cur, s._prev is { InUse: true } ? s._prev : null);
        s._ref.CopyTo(_ref, 0);
        (_keyframe, _deblock, _mbSkipEnabled, _profile) = (s._keyframe, s._deblock, s._mbSkipEnabled, s._profile);
        s._signBias.CopyTo(_signBias, 0);
        (_segEnabled, _segAbsolute, _segUpdateMap) = (s._segEnabled, s._segAbsolute, s._segUpdateMap);
        s._segQuant.CopyTo(_segQuant, 0);
        s._segFilter.CopyTo(_segFilter, 0);
        (_filterSimple, _filterLevel, _filterSharpness, _lfDeltaEnabled) = (s._filterSimple, s._filterLevel, s._filterSharpness, s._lfDeltaEnabled);
        s._lfDeltaMode.CopyTo(_lfDeltaMode, 0);
        s._lfDeltaRef.CopyTo(_lfDeltaRef, 0);
        s._qmat.CopyTo(_qmat, 0);
        _prob.CopyFrom(s._prob);
        // the partitions are in the buffer
        (_racBuffer, s._racBuffer) = (s._racBuffer, _racBuffer);
        (_c, _numPartitions) = (s._c, s._numPartitions);
        s._partitions.CopyTo(_partitions, 0);
    }
}
