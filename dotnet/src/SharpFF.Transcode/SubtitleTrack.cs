// Port of the subtitle paths of fftools/ffmpeg_dec.c and ffmpeg_enc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>transcode_subtitles and process_subtitle: the decoder of an input stream.</summary>
internal sealed class SubtitleReader : IDisposable
{
    private readonly SubtitleDecoder _decoder;
    /// <summary>-fix_sub_duration: a subtitle is held back until the start of the next one is known.</summary>
    private readonly bool _fixDuration;
    private readonly Action<Subtitle> _output;
    private Subtitle _sub = new(), _previous = new();
    private bool _hasPrevious;

    /// <summary>The ASS script header, for the encoders.</summary>
    public byte[] Header => _decoder.Header;
    public long Errors { get; private set; }
    public long Decoded { get; private set; }

    /// <param name="output">Receives every subtitle, which is only valid during the call.</param>
    public SubtitleReader(SubtitleDecoderInfo info, CodecParameters par, Rational timeBase, CodecOptions options, bool fixDuration, Action<Subtitle> output)
    {
        if (info.Id == CodecId.Dvb_subtitle) options.TryAdd("compute_edt", "1");
        (_fixDuration, _output) = (fixDuration, output);
        _decoder = info.Create(par, options);
        _decoder.PacketTimeBase = timeBase;
    }

    /// <summary>With an empty packet at the end, everything that the decoder still holds comes out.</summary>
    public void Decode(Packet pkt, bool end, bool exitOnError)
    {
        do
        {
            bool got = false;
            try { got = _decoder.TryDecode(pkt, _sub); }
            catch (SharpFFException e)
            {
                Errors++;
                Log.Error($"Error decoding subtitles: {e.Message}");
                if (exitOnError) throw;
            }
            if (!got) return;
            Decoded++;
            if (!_fixDuration)
            {
                _output(_sub);
                continue;
            }
            // like in C, the last subtitle is never written
            int gap = 1;
            if (_hasPrevious)
            {
                gap = (int)MathUtil.Rescale(_sub.Pts - _previous.Pts, 1000, FFConst.TimeBase);
                if (gap < _previous.EndDisplayTime) _previous.EndDisplayTime = (uint)gap;
                if (gap > 0) _output(_previous);
            }
            (_sub, _previous, _hasPrevious) = (_previous, _sub, true);
        }
        while (end);
    }

    public void Flush()
    {
        _decoder.Flush();
    }

    public void Dispose() => _decoder.Dispose();
}

/// <summary>do_subtitle_out: the encoder of an output stream.</summary>
internal sealed class SubtitleWriter(SubtitleEncoder encoder, CodecId codec, long startTime, long recordingTime) : IDisposable
{
    private static readonly Rational s_ms = new(1, 1000);
    private readonly Subtitle _part = new();
    private readonly Packet _out = new();

    public CodecParameters Par => encoder.Par;

    /// <summary>False when the recording time is over.</summary>
    /// <param name="write">Must take the content of the packet.</param>
    public bool Encode(Subtitle sub, Action<Packet> write, bool exitOnError)
    {
        if (sub.Rects.Count == 0) return true; // only ends the previous one
        if (sub.Pts == FFConst.NoPts)
        {
            Log.Error("Subtitle packets must have a pts");
            return !exitOnError ? true : throw SharpFFException.InvalidArgument("Subtitle packets must have a pts");
        }
        if (startTime != FFConst.NoPts && sub.Pts < startTime) return true;
        long pts = startTime == FFConst.NoPts ? sub.Pts : sub.Pts - startTime;
        // DVB subtitles need one packet to draw them and one to clear them
        bool dvb = codec == CodecId.Dvb_subtitle, ass = codec == CodecId.Ass;
        int n = dvb ? 2 : ass ? sub.Rects.Count : 1;
        for (int i = 0; i < n; i++)
        {
            if (recordingTime != long.MaxValue && pts >= recordingTime) return false;
            _part.Clear();
            (_part.IsText, _part.EndDisplayTime) = (sub.IsText, sub.EndDisplayTime - sub.StartDisplayTime);
            _part.Pts = pts + MathUtil.RescaleQ(sub.StartDisplayTime, s_ms, Rational.TimeBaseQ);
            if (ass) _part.Rects.Add(sub.Rects[i]);
            else if (!dvb || i == 0) _part.Rects.AddRange(sub.Rects);
            _out.CopyFrom(encoder.Encode(_part));
            _out.Pts = pts;
            if (dvb) _out.Pts += MathUtil.RescaleQ(i == 0 ? sub.StartDisplayTime : sub.EndDisplayTime, s_ms, Rational.TimeBaseQ);
            (_out.Dts, _out.TimeBase, _out.Duration) = (_out.Pts, Rational.TimeBaseQ, MathUtil.RescaleQ(sub.EndDisplayTime, s_ms, Rational.TimeBaseQ));
            write(_out);
            _out.Unref();
        }
        return true;
    }

    public void Dispose()
    {
        encoder.Dispose();
        _out.Dispose();
    }
}
