// Port of kvazaar src/input_frame_buffer.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
namespace SharpFF.Codec.Kvazaar;

/// <summary>Holds source pictures until it is their turn in the order of the GOP, and works out decoding timestamps.</summary>
internal sealed class InputBuffer(Config cfg)
{
    // Three GOPs. The first picture has the index -1.
    private readonly Picture?[] _pictures = new Picture?[3 * cfg.GopLength];
    private readonly long[] _pts = new long[3 * cfg.GopLength];
    private long _in, _out, _delay;
    private int _skipped;

    /// <summary>
    /// kvz_encoder_feed_frame: takes a picture, or null at the end, and returns the next one to encode with its place in the GOP, if there is one.
    /// </summary>
    public Picture? Feed(Picture? picture, bool firstDone, ref int gopOffset)
    {
        int length = cfg.GopLength, size = _pictures.Length;
        if (length == 0 || cfg.LowDelay)
        {
            if (picture == null) return null;
            picture.Dts = picture.Pts;
            gopOffset = length == 0 ? 0 : (int)(((cfg.IntraPeriod != 0 ? _out % cfg.IntraPeriod : _out) + length - 1) % length);
            _in++;
            _out++;
            return picture;
        }

        // A closed GOP needs one more picture.
        bool closed = !cfg.OpenGop && cfg.IntraPeriod > 0;
        int needed = length + (closed ? 1 : 0);
        if (picture != null)
        {
            int index = (int)((_in - 1 + size) % size);
            _pictures[index] = picture;
            _pts[index] = picture.Pts;
            _in++;
            if (_in < needed) return null;
            if (_in == needed) _delay = _pts[size - 1] - picture.Pts;
        }
        if (_out == _in) return null;
        // The end comes before the first GOP is complete.
        if (picture == null && _in < needed) _delay = _pts[size - 1] - _pts[(int)((_in - 2 + size) % size)];

        long next, dts;
        int offset = 0;
        if (_out == 0) (next, dts) = (-1, _pts[size - 1] + _delay);
        else if (firstDone)
        {
            // Closed GOPs have an extra intra picture between them.
            long extra = closed ? (_out - 1) / (cfg.IntraPeriod + 1) : 0;
            offset = (int)((_out - 1 - extra) % length);
            long start = _out - 1 - offset;
            offset += _skipped;
            if (closed && (_out - 1) % (cfg.IntraPeriod + 1) == cfg.IntraPeriod) next = start;
            else
            {
                while (true)
                {
                    next = start + cfg.Gop[offset].PocOffset - 1;
                    if (next < _in - 1) break;
                    _skipped++;
                    offset++;
                }
            }
            dts = _out < length - 1 ? _pts[(int)((_out - 1) % size)] + _delay : _pts[(int)((_out - (length - 1)) % size)] - 1;
        }
        else return null;

        ref Picture? slot = ref _pictures[(int)((next + size) % size)];
        Picture result = slot!;
        slot = null;
        result.Dts = dts;
        gopOffset = offset;
        _out++;
        return result;
    }
}
