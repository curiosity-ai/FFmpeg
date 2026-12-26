// Port of libavcodec/ccaption_dec.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

/// <summary>EIA-608 closed captions to ASS.</summary>
internal sealed class ClosedCaptionDecoder : TextToAssDecoder
{
    private const int Rows = 15, Columns = 32, Stride = Columns + 1;
    /// <summary>Cell attributes: flashing, background opacity, written by an attribute code, inherits from the code before it.</summary>
    private const byte Flash = 1, BgMask = 6, BgSemi = 1 << 1, BgTransparent = 2 << 1, Cell = 8, Run = 16, Mark = Cell | Run;
    private const int White = 0, Black = 8;
    private const int Regular = 0, Italics = 1, Underlined = 2, UnderlinedItalics = 3;
    private const byte Gap = 1;
    private const int MinDurationUs = 500000, FlashHalfPeriodMs = 500, FlashCycles = 30;
    /// <summary>Loss of data after 45 bad pairs; back to normal after 15 good ones.</summary>
    private const int LossPairs = 45, EnablePairs = 15;
    private static ReadOnlySpan<byte> NbspText => "\u00a0"u8;
    private static readonly Rational s_us = new(1, FFConst.TimeBase), s_ms = new(1, 1000);

    private enum Mode { PopOn, PaintOn, RollUp, Text }

    private struct Attributes
    {
        public byte Color, Bg, Font, Attr;
        public static Attributes Default => new() { Bg = Black };
    }

    private sealed class Screen
    {
        public readonly byte[] Chars = new byte[Rows * Stride], Charsets = new byte[Rows * Stride];
        public readonly Attributes[] Attrs = new Attributes[Rows * Stride];
        /// <summary>When the cell started to flash.</summary>
        public readonly long[] FlashStart = new long[Rows * Stride];
        public int RowUsed;

        public bool Used(int row) => (RowUsed >> row & 1) != 0;
        public Span<byte> Row(int row) => Chars.AsSpan(row * Stride, Stride);
        public bool Visible(int row, int col) => Chars[row * Stride + col] > Gap;

        public void Clear(int row, int from)
        {
            int i = row * Stride + from, n = Stride - from;
            Chars.AsSpan(i, n).Clear();
            Charsets.AsSpan(i, n).Clear();
            Attrs.AsSpan(i, n).Clear();
            FlashStart.AsSpan(i, n).Fill(FFConst.NoPts);
        }

        public void Touch(int row)
        {
            if (!Used(row)) Clear(row, 0);
            RowUsed |= 1 << row;
        }

        public void CopyRowTo(int src, Screen to, int dst)
        {
            (src, dst) = (src * Stride, dst * Stride);
            Chars.AsSpan(src, Stride).CopyTo(to.Chars.AsSpan(dst));
            Charsets.AsSpan(src, Stride).CopyTo(to.Charsets.AsSpan(dst));
            Attrs.AsSpan(src, Stride).CopyTo(to.Attrs.AsSpan(dst));
            FlashStart.AsSpan(src, Stride).CopyTo(to.FlashStart.AsSpan(dst));
        }

        public bool RowVisible(int row) => Used(row) && Row(row)[..Columns].IndexOfAnyExcept((byte)0, Gap) >= 0;

        public bool AnyVisible()
        {
            for (int i = 0; i < Rows; i++) if (RowVisible(i)) return true;
            return false;
        }
    }

    private static string? Basic(int c) => c switch
    {
        0x27 => "\u2019", 0x2a => "\u00e1", 0x5c => "\u00e9", 0x5e => "\u00ed", 0x5f => "\u00f3", 0x60 => "\u00fa", 0x7b => "\u00e7", 0x7c => "\u00f7", 0x7d => "\u00d1", 0x7e => "\u00f1", 0x7f => "\u2588", _ => null,
    };

    /// <summary>From 0x30.</summary>
    private static readonly string[] s_special = ["\u00ae", "\u00b0", "\u00bd", "\u00bf", "\u2122", "\u00a2", "\u00a3", "\u266a", "\u00e0", "\u00A0", "\u00e8", "\u00e2", "\u00ea", "\u00ee", "\u00f4", "\u00fb"];
    /// <summary>From 0x20: Spanish, French, miscellaneous.</summary>
    private static readonly string[] s_spanish = ["\u00c1", "\u00c9", "\u00d3", "\u00da", "\u00dc", "\u00fc", "\u2018", "\u00a1", "*", "'", "\u2014", "\u00a9", "\u2120", "\u2022", "\u201c", "\u201d",
        "\u00c0", "\u00c2", "\u00c7", "\u00c8", "\u00ca", "\u00cb", "\u00eb", "\u00ce", "\u00cf", "\u00ef", "\u00d4", "\u00d9", "\u00f9", "\u00db", "\u00ab", "\u00bb"];
    /// <summary>From 0x20: Portuguese, German, Danish.</summary>
    private static readonly string[] s_portuguese = ["\u00c3", "\u00e3", "\u00cd", "\u00cc", "\u00ec", "\u00d2", "\u00f2", "\u00d5", "\u00f5", "\\{", "\\}", "\\", "^", "_", "|", "~",
        "\u00c4", "\u00e4", "\u00d6", "\u00f6", "\u00df", "\u00a5", "\u00a4", "\u2502", "\u00c5", "\u00e5", "\u00d8", "\u00f8", "\u250c", "\u2510", "\u2514", "\u2518"];

    private static string? Override(int charset, int c) => charset switch
    {
        0 => Basic(c),
        1 => c is >= 0x30 and < 0x40 ? s_special[c - 0x30] : null,
        2 => c is >= 0x20 and < 0x40 ? s_spanish[c - 0x20] : null,
        _ => c is >= 0x20 and < 0x40 ? s_portuguese[c - 0x20] : null,
    };

    private static ReadOnlySpan<byte> AssColor(int c) => c switch
    {
        1 => "00FF00"u8, 2 => "FF0000"u8, 3 => "FFFF00"u8, 4 => "0000FF"u8, 5 => "00FFFF"u8, 6 => "FF00FF"u8, Black => "000000"u8, _ => "FFFFFF"u8,
    };

    /// <summary>pac2_attribs: colour, font and indent of the low 5 bits of a preamble address code.</summary>
    private static (byte Color, byte Font, int Indent) Pac(int i) =>
        ((byte)(i < 14 ? i >> 1 : White), (byte)(i is 14 or 15 ? Italics + (i & 1) * 2 : (i & 1) * Underlined), i < 16 ? 0 : (i - 16 >> 1) * 4);

    private readonly bool _realTime;
    private readonly int _latencyMs, _channel;
    private int _field;
    private readonly Screen[] _screens = [new(), new()];
    private readonly Screen _saved = new();
    private int _active, _row, _col, _charset;
    private Attributes _cur;
    private bool _inherit, _writingCell, _keepAttr;
    private byte _pacColor, _pacFont;
    private int _pacRow, _pacCol;
    private int _visibleChars;
    private long _lastDuration, _lastPts, _time0, _time1, _lastRealTime, _now;
    private bool _timeReset, _changed, _touched, _displayEmpty, _showNow, _disabled, _margin, _marginBefore;
    private int _rollup, _curChannel, _badPairs, _goodPairs;
    /// <summary>State of roll-up mode while another mode is active.</summary>
    private bool _rollupShown;
    private int _rollupRow, _rollupCol;
    private Attributes _rollupAttr;
    private Mode _mode, _modeBeforeText;
    private byte _prevHi, _prevLo;

    public override bool HasDelay => true;

    public ClosedCaptionDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        _realTime = o.GetInt("real_time", 0) != 0;
        _latencyMs = o.GetInt("real_time_latency_msec", 200);
        _channel = o.GetInt("data_channel", 1);
        if (_latencyMs is < 0 or > 500 || _channel is < 1 or > 2) throw SharpFFException.InvalidArgument("cc_dec: option value out of range");
        _field = o.GetValueOrDefault("data_field", "auto") switch
        {
            "auto" or "-1" => -1, "first" or "0" => 0, "second" or "1" => 1, var f => throw SharpFFException.InvalidArgument($"cc_dec: invalid data_field '{f}'"),
        };
        Header = AssDefaults.Header(o, font: "Monospace"u8, borderStyle: 3);
        Reset();
        _pacRow = 0;
    }

    private void Reset()
    {
        foreach (var s in _screens)
        {
            s.RowUsed = 0;
            s.FlashStart.AsSpan().Fill(FFConst.NoPts);
        }
        (_prevHi, _prevLo, _mode, _modeBeforeText, _rollup, _rollupShown) = (0, 0, Mode.RollUp, Mode.RollUp, 2, false);
        (_row, _col, _charset, _curChannel, _margin, _marginBefore, _active) = (10, 0, 0, 1, false, false, 0);
        _cur = _rollupAttr = Attributes.Default;
        (_rollupRow, _rollupCol, _lastDuration, _lastRealTime, _now) = (0, 0, 0, 0, 0);
        (_showNow, _touched, _changed, _displayEmpty, _timeReset, _disabled) = (false, false, false, true, true, false);
        (_badPairs, _goodPairs, _inherit, _writingCell, _keepAttr, _pacColor, _pacFont, _pacRow) = (0, 0, false, false, false, White, Regular, -1);
        _lastPts = _time0 = _time1 = FFConst.NoPts;
        Buf.Clear();
    }

    public override void Flush()
    {
        base.Flush();
        Reset();
    }

    protected override bool Convert(ReadOnlySpan<byte> s, Packet pkt) => throw new System.Diagnostics.UnreachableException();

    private static long SatSub(long a, long b) => long.CreateSaturating((Int128)a - b);
    private static long SatAdd(long a, long b) => long.CreateSaturating((Int128)a + b);
    private static bool Parity(byte b) => (BitOperations.PopCount(b) & 1) != 0;
    private static uint Ms(long us) => (uint)Math.Min(MathUtil.RescaleQ(us, s_us, s_ms), uint.MaxValue);

    /// <summary>The screen that the current mode writes to.</summary>
    private Screen Writing => _screens[_mode == Mode.PopOn ? 1 - _active : _active];
    private Screen Displayed => _screens[_active];

    private static long StartOfFlash(Screen s, int row, int col, long now)
    {
        const long period = 2 * FlashHalfPeriodMs * 1000;
        int r = row * Stride;
        if (col > 0 && s.Visible(row, col - 1) && (s.Attrs[r + col - 1].Attr & Flash) != 0 && s.FlashStart[r + col - 1] != FFConst.NoPts) return s.FlashStart[r + col - 1];
        if (now == FFConst.NoPts) return now;
        for (int k = 0; k < Columns; k++)
        {
            long t0 = s.FlashStart[r + k];
            if (k != col && t0 != FFConst.NoPts && t0 <= now && s.Visible(row, k) && (s.Attrs[r + k].Attr & Flash) != 0)
                return t0 + SatSub(now, t0) / period * period; // flash together with the rest of the row
        }
        return now;
    }

    /// <summary>write_char, with ch != 0.</summary>
    private void WriteChar(Screen s, byte ch)
    {
        int col = _col, r = _row * Stride;
        var row = s.Row(_row);
        var attrs = s.Attrs.AsSpan(r, Stride);
        byte run = 0;
        long flash = FFConst.NoPts;
        System.MemoryExtensions.Replace(row[..col], (byte)0, Gap);
        if (!_writingCell && !_keepAttr)
        {
            if (col > 0 && row[col - 1] > Gap)
            {
                _cur = attrs[col - 1];
                _cur.Attr &= unchecked((byte)~Mark);
            }
            else if (_row == _pacRow && col < _pacCol) _cur = Attributes.Default;
            else if (_inherit) run = Run;
        }
        _inherit = _keepAttr = false;
        if (ch != Gap && (_cur.Attr & Flash) != 0) flash = StartOfFlash(s, _row, col, _now);
        if (ch != Gap && row[col] != 0 && (attrs[col].Attr & Mark) != 0)
            for (int k = col + 1; k < Columns && row[k] != 0 && (attrs[k].Attr & Mark) == 0; k++)
            {   // the overwritten attribute was valid up to the next one
                attrs[k] = _cur;
                s.FlashStart[r + k] = row[k] != Gap && (_cur.Attr & Flash) != 0 ? flash : FFConst.NoPts;
            }
        row[col] = ch;
        attrs[col] = _cur;
        attrs[col].Attr |= run;
        s.Charsets[r + col] = (byte)_charset;
        s.FlashStart[r + col] = flash;
        _charset = 0;
        _col = Math.Min(col + 1, Columns - 1);
        _margin = col == Columns - 1;
    }

    private void RollUp()
    {
        var s = Displayed;
        int keep = Math.Min(_row + 1, _rollup);
        for (int i = 0; i < Rows; i++) if (i <= _row - keep || i > _row) s.RowUsed &= ~(1 << i);
        for (int dst = _row - keep + 1; dst < _row; dst++)
        {
            if (s.Used(dst + 1))
            {
                s.CopyRowTo(dst + 1, s, dst);
                s.RowUsed |= 1 << dst;
            }
            else s.RowUsed &= ~(1 << dst);
        }
        s.RowUsed &= ~(1 << _row);
    }

    private void FlashTag(long elapsedUs)
    {
        const int steps = 2 * FlashCycles - 2;
        long elapsed = Math.Max(elapsedUs, 0) / 1000;
        int k = (int)Math.Min(elapsed / FlashHalfPeriodMs, steps);
        Buf.Append($"{{\\1a&H{(k < steps && (k & 1) != 0 ? "FF" : "00")}&");
        for (int i = k + 1; i <= steps; i++)
        {
            long t = i * FlashHalfPeriodMs - elapsed;
            Buf.Append($"\\t({t},{t + 1},\\1a&H{((i & 1) != 0 ? "FF" : "00")}&)");
        }
        Buf.Append((byte)'}');
    }

    /// <summary>capture_screen: the displayed screen as ASS lines, separated by line feeds.</summary>
    private void Capture()
    {
        var s = Displayed;
        _visibleChars = 0;
        Buf.Clear();
        for (int i = 0; i < Rows; i++) if (s.RowVisible(i)) CaptureRow(s, i);
        if (s.RowUsed != 0 && Buf.Length > 0) Buf.Truncate(Buf.Length - 1);
        _changed = true;
    }

    private static bool IsUnderlined(int font) => (font & Underlined) != 0;
    private static bool IsItalic(int font) => (font & Italics) != 0;

    private void CaptureRow(Screen s, int i)
    {
        int r = i * Stride, prevFont = Regular, prevColor = White, prevBg = Black, prevAlpha = 0;
        bool prevFlash = false, seen = false;
        long prevT0 = FFConst.NoPts, start = _realTime ? _now : _time1;
        var row = s.Row(i);
        Buf.Append($"{{\\an7}}{{\\pos({(int)(AssDefaults.PlayResX * 0.1)},{(int)(AssDefaults.PlayResY * (0.1 + 0.0533 * i))})}}");
        for (int j = 0; j < Columns && row[j] != 0; j++)
        {
            if (row[j] == Gap)
            {
                if (prevAlpha != 2) Buf.Append("{\\3a&HFF&}"u8);
                prevAlpha = 2;
                if (IsUnderlined(prevFont))
                {
                    Buf.Append("{\\u0}"u8);
                    prevFont &= ~Underlined;
                }
                Buf.Append(NbspText);
                continue;
            }
            var a = s.Attrs[r + j];
            int alpha = (a.Attr & BgMask) >> 1;
            bool flash = (a.Attr & Flash) != 0;
            long t0 = s.FlashStart[r + j];
            if (prevFont != a.Font)
            {
                if (IsUnderlined(prevFont)) Buf.Append("{\\u0}"u8);
                if (IsItalic(prevFont)) Buf.Append("{\\i0}"u8);
                if (IsUnderlined(a.Font)) Buf.Append("{\\u1}"u8);
                if (IsItalic(a.Font)) Buf.Append("{\\i1}"u8);
            }
            if (prevColor != a.Color) Buf.Append($"{{\\c&H{AssColor(a.Color)}&}}");
            if (prevBg != a.Bg) Buf.Append($"{{\\3c&H{AssColor(a.Bg)}&}}");
            if (prevAlpha != alpha) Buf.Append($"{{\\3a&H{(alpha == 0 ? "00" : alpha == 1 ? "80" : "FF")}&}}");
            if (flash && (!prevFlash || t0 != prevT0)) FlashTag(start == FFConst.NoPts || t0 == FFConst.NoPts ? 0 : SatSub(start, t0));
            else if (!flash && prevFlash) Buf.Append("{\\1a&H00&}"u8);
            (prevFont, prevColor, prevBg, prevAlpha, prevFlash, prevT0) = (a.Font, a.Color, a.Bg, alpha, flash, t0);
            if (Override(s.Charsets[r + j], row[j]) is { } text)
            {
                Buf.Append(text);
                if (text == "\\") Buf.Append("\u2060"u8);
                seen = true;
            }
            else if (row[j] == ' ' && !seen) Buf.Append(NbspText);
            else
            {
                Buf.Append(row[j]);
                seen = true;
            }
            _visibleChars++;
        }
        Buf.Append((byte)'\n');
    }

    private void ResetAttributes()
    {
        _cur = Attributes.Default;
        (_pacColor, _pacFont, _pacRow) = (White, Regular, -1);
    }

    private void DisplayWillChange()
    {
        if (_realTime) _touched = true;
        else Capture();
    }

    private void PaintOnChange()
    {
        if (_mode != Mode.PaintOn) return;
        _rollupShown = false;
        if (!_realTime) DisplayWillChange();
        _touched = true;
    }

    private void RollupFirstWrite(Screen s, bool visible)
    {
        if (_mode == Mode.RollUp && visible && !s.RowVisible(_row)) DisplayWillChange();
    }

    private void WriteAttributeCell(bool backspace)
    {
        var s = Writing;
        _inherit = false;
        PaintOnChange();
        RollupFirstWrite(s, true);
        s.Touch(_row);
        if (backspace && _col > 0 && !_marginBefore) _col--;
        int col = _col;
        _writingCell = true;
        WriteChar(s, (byte)' ');
        _writingCell = false;
        s.Attrs[_row * Stride + col].Attr |= Cell;
        if (_mode != Mode.PopOn) _touched = true;
    }

    private void SetBackground(int opacity) => _cur.Attr = (byte)(_cur.Attr & ~BgMask | opacity);

    private void HandleTextAttribute(int hi, int lo)
    {
        if (hi == 0x17)
        {
            if (lo == 0x2d) SetBackground(BgTransparent);
            else
            {
                (_cur.Color, _cur.Font) = (Black, (byte)(lo == 0x2f ? Underlined : Regular));
                _cur.Attr &= unchecked((byte)~Flash);
            }
            WriteAttributeCell(true);
            return;
        }
        int i = lo - 0x20;
        var (color, font, _) = Pac(i);
        if (i < 14) _cur.Color = color; // italics keep the colour
        _cur.Font = font;
        _cur.Attr &= unchecked((byte)~Flash);
        WriteAttributeCell(false);
    }

    private void SetRollupBase(int @base)
    {
        if (@base == _row) return;
        var s = Displayed;
        int top = _row - _rollup + 1, used = 0;
        if (s.RowUsed != 0)
        {
            DisplayWillChange();
            for (int i = 0; i < Rows; i++) s.CopyRowTo(i, _saved, i);
            used = s.RowUsed;
            s.RowUsed = 0;
            for (int i = 0; i < _rollup; i++)
            {
                int src = top + i, dst = @base - _rollup + 1 + i;
                if ((uint)src >= Rows || (uint)dst >= Rows || (used >> src & 1) == 0) continue;
                _saved.CopyRowTo(src, s, dst);
                s.RowUsed |= 1 << dst;
            }
        }
        _row = @base;
    }

    private void LeaveRollup()
    {
        if (_mode != Mode.RollUp) return;
        (_rollupShown, _rollupRow, _rollupCol, _rollupAttr) = (true, _row, _col, _cur);
    }

    private void HandleRollUp(int depth)
    {
        var s = Displayed;
        if (_mode == Mode.Text && _modeBeforeText == Mode.RollUp) _mode = Mode.RollUp;
        if (_mode != Mode.RollUp && _rollupShown && s.AnyVisible())
            (_mode, _row, _col, _cur) = (Mode.RollUp, _rollupRow, _rollupCol, _rollupAttr);
        if (_mode != Mode.RollUp)
        {
            if (s.RowUsed != 0 || _realTime && !_displayEmpty)
            {
                DisplayWillChange();
                if (_realTime) _showNow = true;
            }
            _screens[0].RowUsed = _screens[1].RowUsed = 0;
            (_row, _col) = (Rows - 1, 0);
            ResetAttributes();
        }
        else
        {
            _screens[1 - _active].RowUsed = 0;
            if (!s.AnyVisible())
            {
                (_row, _col) = (Rows - 1, 0);
                ResetAttributes();
            }
            else if (depth < _rollup)
            {
                DisplayWillChange();
                for (int i = 0; i <= _row - depth; i++) s.RowUsed &= ~(1 << i);
            }
            else if (depth > _row + 1) SetRollupBase(depth - 1);
        }
        _rollup = depth;
        _row = Math.Max(_row, depth - 1);
        _mode = Mode.RollUp;
        _rollupShown = true;
    }

    private void HandlePac(int hi, int lo)
    {
        ReadOnlySpan<sbyte> rows = [11, -1, 1, 2, 3, 4, 12, 13, 14, 15, 5, 6, 7, 8, 9, 10];
        int mapped = rows[hi << 1 & 0x0e | lo >> 5 & 1];
        if (mapped <= 0) return;
        int row = (_mode == Mode.RollUp ? Math.Max(mapped, _rollup) : mapped) - 1;
        bool keepBg = row == _row && Writing.Used(row);
        var before = _cur;
        if (_mode == Mode.RollUp) SetRollupBase(row);
        else _row = row;
        ResetAttributes();
        if (keepBg)
        {
            _cur.Bg = before.Bg;
            _cur.Attr |= (byte)(before.Attr & BgMask);
        }
        (_cur.Color, _cur.Font, _col) = Pac(lo & 0x1f);
        (_pacColor, _pacFont, _inherit, _keepAttr, _charset) = (_cur.Color, _cur.Font, true, false, 0);
        var s = Writing;
        if (!keepBg && s.Used(row))
            for (int col = _col - 1; col >= 0; col--)
                if (s.Visible(row, col))
                {
                    var a = s.Attrs[row * Stride + col];
                    _cur.Bg = a.Bg;
                    _cur.Attr |= (byte)(a.Attr & BgMask);
                    break;
                }
        (_pacRow, _pacCol) = (_row, _col);
    }

    private void OpaqueBlackBackground()
    {
        _cur.Bg = Black;
        SetBackground(0);
    }

    /// <summary>Erase displayed memory.</summary>
    private void HandleErase()
    {
        if (!_realTime) Capture();
        Displayed.RowUsed = 0;
        OpaqueBlackBackground();
        if (_realTime) _showNow = true;
    }

    private void StartDisplayedFlash()
    {
        var s = Displayed;
        for (int i = 0; i < s.Chars.Length; i++) if (i % Stride < Columns && s.Chars[i] > Gap && (s.Attrs[i].Attr & Flash) != 0) s.FlashStart[i] = _now;
    }

    /// <summary>End of caption: flips the screens.</summary>
    private void HandleEndOfCaption()
    {
        if (!_realTime) Capture();
        _active = 1 - _active;
        _rollupShown = false;
        OpaqueBlackBackground();
        _col = 0;
        StartDisplayedFlash();
        if (_realTime) _showNow = true;
    }

    /// <summary>Removes the row from col on, and the gap before it.</summary>
    private void Cut(Screen s, int col)
    {
        s.Clear(_row, col);
        while (col > 0 && s.Row(_row)[col - 1] == Gap) s.Clear(_row, --col);
        if (col == 0) s.RowUsed &= ~(1 << _row);
    }

    private void HandleBackspace()
    {
        var s = Writing;
        if (_col > 0) _col--;
        var row = s.Row(_row);
        if (row[_col] == 0) return;
        if (_col + 1 >= Columns || row[_col + 1] == 0)
        {
            Cut(s, _col);
            return;
        }
        row[_col] = Gap;
        s.FlashStart[_row * Stride + _col] = FFConst.NoPts;
        s.Attrs[_row * Stride + _col].Attr &= unchecked((byte)~Mark);
    }

    private bool EraseChangesRow(int first, int last)
    {
        var s = Writing;
        return s.Used(_row) && s.Row(_row)[Math.Max(first, 0)..(last + 1)].IndexOfAnyExcept((byte)0, Gap) >= 0;
    }

    private void HandleDeleteToEnd()
    {
        var s = Writing;
        bool left = s.Used(_row) && _col > 0 && s.Visible(_row, _col - 1);
        if (left && s.Visible(_row, _col))
        {
            _cur = s.Attrs[_row * Stride + _col];
            _cur.Attr &= unchecked((byte)~Mark);
            (_inherit, _keepAttr) = (false, true);
        }
        else if (!left) _cur = new() { Color = _pacColor, Font = _pacFont, Bg = Black };
        Cut(s, _col);
    }

    private void HandleChar(int hi, int lo)
    {
        var s = Writing;
        bool transparent = hi == 0x11 && lo == 0x39, erases = transparent && EraseChangesRow(_col, _col);
        if (!transparent || erases) PaintOnChange();
        if (erases && _mode == Mode.RollUp) DisplayWillChange();
        else RollupFirstWrite(s, !transparent && (hi >= 0x20 || lo >= 0x20));
        s.Touch(_row);
        if (hi is 0x12 or 0x13)
        {   // extended characters replace the simple one before them
            if (_col > 0 && !_marginBefore) _col--;
            _charset = hi - 0x10;
        }
        else if (hi == 0x11) _charset = 1;
        else
        {
            _charset = 0;
            WriteChar(s, (byte)hi);
        }
        if (transparent) WriteChar(s, Gap);
        else if (lo >= 0x20) WriteChar(s, (byte)lo);
        if (_mode != Mode.PopOn) _touched = true;
    }

    private void Process608(byte hi, byte lo)
    {
        if (hi == _prevHi && lo == _prevLo)
        {   // control codes are sent twice
            if (hi is >= 0x10 and <= 0x1f) _prevHi = _prevLo = 0;
            return;
        }
        (_prevHi, _prevLo) = (hi, lo);
        if (hi is >= 0x10 and <= 0x1f)
        {
            _curChannel = (hi & 8) != 0 ? 2 : 1;
            hi &= 0xf7;
        }
        if (_curChannel != _channel) return;
        bool misc = hi is 0x14 or 0x15;
        if (_mode == Mode.Text && !(misc && lo is (0x20 or >= 0x25 and <= 0x27 or 0x29 or 0x2c or 0x2e or 0x2f))) return;
        (_marginBefore, _margin) = (_margin, false);
        if (hi == 0x10 && lo is >= 0x40 and <= 0x5f || hi is >= 0x11 and <= 0x17 && lo >= 0x40) HandlePac(hi, lo);
        else if (hi == 0x11 && lo is >= 0x20 and <= 0x2f || hi == 0x17 && lo is >= 0x2d and <= 0x2f) HandleTextAttribute(hi, lo);
        else if (hi == 0x10 && lo is >= 0x20 and <= 0x2f)
        {
            int c = (lo & 0xf) >> 1;
            _cur.Bg = (byte)(c == 7 ? Black : c);
            SetBackground((lo & 1) != 0 ? BgSemi : 0);
            WriteAttributeCell(true);
        }
        else if (misc) HandleMisc(lo);
        else if (hi is >= 0x11 and <= 0x13) HandleChar(hi, lo);
        else if (hi >= 0x20)
        {
            HandleChar(hi, lo);
            _prevHi = _prevLo = 0;
        }
        else if (hi == 0x17 && lo is >= 0x21 and <= 0x23) _col = Math.Min(_col + lo - 0x20, Columns - 1); // tab offsets
    }

    private void HandleMisc(int lo)
    {
        _inherit = _keepAttr = false;
        switch (lo)
        {
            case 0x20: // resume caption loading
                LeaveRollup();
                _mode = Mode.PopOn;
                break;
            case 0x21:
                if (_col == 0) break;
                if (_mode != Mode.PopOn && EraseChangesRow(_col - 1, _col - 1)) DisplayWillChange();
                HandleBackspace();
                break;
            case 0x24:
                if (_mode != Mode.PopOn && EraseChangesRow(_col, Columns - 1)) DisplayWillChange();
                HandleDeleteToEnd();
                break;
            case 0x25 or 0x26 or 0x27: HandleRollUp(lo - 0x23); break;
            case 0x29: // resume direct captioning
                LeaveRollup();
                _mode = Mode.PaintOn;
                break;
            case 0x28:
                if (_mode != Mode.PopOn) DisplayWillChange();
                _cur.Attr |= Flash;
                WriteAttributeCell(false);
                break;
            case 0x2a or 0x2b: // text restart, resume text display
                if (_mode != Mode.Text)
                {
                    LeaveRollup();
                    _modeBeforeText = _mode;
                }
                _mode = Mode.Text;
                break;
            case 0x2c: HandleErase(); break;
            case 0x2d: // carriage return
                if (_mode != Mode.RollUp) break;
                if (!_realTime) Capture();
                RollUp();
                ResetAttributes();
                if (_realTime) _touched = true;
                _col = 0;
                break;
            case 0x2e: _screens[1 - _active].RowUsed = 0; break;
            case 0x2f:
                _mode = Mode.PopOn;
                HandleEndOfCaption();
                break;
        }
    }

    private void AddRows(Subtitle sub, ReadOnlySpan<byte> text)
    {
        while (text.IndexOf((byte)'\n') is >= 0 and var n)
        {
            AddEvent(sub, [.. text[..n], .. "\\N"u8]);
            text = text[(n + 1)..];
        }
        AddEvent(sub, text);
    }

    private void HandleLossOfData()
    {
        if (!_disabled)
        {
            if (_realTime) _showNow = true;
            else Capture();
        }
        _screens[0].RowUsed = _screens[1].RowUsed = 0;
        OpaqueBlackBackground();
        (_disabled, _goodPairs) = (true, 0);
    }

    /// <summary>validate_cc_data_pair: false for pairs without usable 608 data.</summary>
    private static bool Validate(byte flags, byte b1, byte b2, out byte hi)
    {
        hi = b1;
        if ((flags & 4) == 0) return false;
        int type = flags & 3;
        if (type < 2)
        {
            if (!Parity(b2)) return false;
            if (!Parity(b1)) hi = 0x7f; // solid block
        }
        if (flags is 0xFA or 0xFC or 0xFD && (b1 & 0x7f) == 0 && (b2 & 0x7f) == 0) return false;
        return type < 2;
    }

    protected override bool Decode(Packet pkt, Subtitle sub)
    {
        long time = sub.Pts;
        ReadOnlySpan<byte> d = pkt.Data;
        if (time != FFConst.NoPts) _lastPts = time;
        _now = _lastPts;
        if (_timeReset && time != FFConst.NoPts)
        {
            _time1 = time;
            StartDisplayedFlash();
            _timeReset = false;
        }
        bool in608 = true;
        for (; d.Length >= 3; d = d[3..])
        {
            byte flags = d[0], b1 = d[1], b2 = d[2];
            int type = flags & 1;
            bool lost = false, lossNow = false;
            if ((flags & 3) >= 2) in608 = false;
            else if (!in608 && (flags & 4) == 0) continue;
            if (_field < 0) _field = type;
            bool valid = Validate(flags, b1, b2, out byte hi);
            if ((flags & 3) < 2 && type == _field)
            {
                if (!valid && (flags & 4) != 0) _prevHi = _prevLo = 0;
                if ((flags & 4) == 0 || !Parity(b1) || !Parity(b2))
                {
                    _goodPairs = 0;
                    if (_badPairs < LossPairs && ++_badPairs == LossPairs)
                    {
                        HandleLossOfData();
                        lossNow = true;
                    }
                }
                else
                {
                    _badPairs = 0;
                    if (_disabled && ++_goodPairs >= EnablePairs)
                    {
                        _disabled = false;
                        StartDisplayedFlash();
                        if (_realTime) _showNow = true;
                        else if (_lastPts != FFConst.NoPts) _time1 = _lastPts;
                    }
                }
                lost = _badPairs >= LossPairs;
            }
            if (!lost && valid && type == _field)
            {   // a damaged repetition of a control code is ignored
                if (!Parity(b1) && _prevHi is >= 0x10 and <= 0x1f && (b2 & 0x7f) == _prevLo) _prevHi = _prevLo = 0;
                else Process608((byte)(hi & 0x7f), (byte)(b2 & 0x7f));
            }
            if (!_changed) continue;
            _changed = false;
            if (_disabled && !lossNow) continue;
            if (_lastPts != FFConst.NoPts) (_time0, _time1) = (_time1, _lastPts);
            if (Buf.Length == 0 || _time1 <= _time0) continue;
            long duration = SatSub(_time1, _time0);
            if (duration >= MinDurationUs) _lastDuration = duration;
            (sub.Pts, sub.EndDisplayTime) = (_time0, Ms(duration));
            AddRows(sub, Buf.Span);
        }
        bool end = pkt.Size == 0;
        if (end && !_realTime && !_disabled) DrainScreen(sub);
        if (_realTime) ShowRealTime(sub, time, end);
        return sub.Rects.Count > 0;
    }

    private void DrainScreen(Subtitle sub)
    {
        Capture();
        _changed = false;
        if (Buf.Length == 0) return;
        AddRows(sub, Buf.Span);
        sub.Pts = _time1;
        sub.EndDisplayTime = _lastDuration != 0 ? Ms(_lastDuration) : _time0 != FFConst.NoPts && _time1 > _time0 ? Ms(SatSub(_time1, _time0)) : (uint)(_visibleChars * 20);
        Buf.Clear();
        _screens[0].RowUsed = _screens[1].RowUsed = 0;
    }

    private void ShowRealTime(Subtitle sub, long time, bool end)
    {
        bool drain = end && _touched && _lastPts != FFConst.NoPts;
        if (time == FFConst.NoPts) _now = time = _lastPts;
        if (time == FFConst.NoPts || !_showNow && (_disabled || !_touched || !drain && time < SatAdd(_lastRealTime, _latencyMs * 1000L))) return;
        _showNow = _touched = false;
        bool shown = false;
        if (!_disabled)
        {
            Capture();
            _changed = false;
            shown = Buf.Length > 0;
        }
        if (!shown && _displayEmpty) return;
        _displayEmpty = !shown;
        AddRows(sub, shown ? Buf.Span : default);
        (sub.Pts, sub.EndDisplayTime, _lastRealTime) = (time, uint.MaxValue, time);
    }
}
