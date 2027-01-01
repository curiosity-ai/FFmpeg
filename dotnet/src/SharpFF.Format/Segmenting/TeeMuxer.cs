// Port of libavformat/tee.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

/// <summary>The same packets into several files: "[f=mp4:select=v]a.mp4|b.mkv".</summary>
internal sealed class TeeMuxer : Muxer
{
    private sealed class Slave
    {
        public ChildMuxer? Child;
        public BitstreamFilterChain?[] Filters = [];
        public int[] Map = [];
        public bool Ignore, Fifo;
        public string FifoOptions = "";
    }

    private Slave[] _slaves = [];
    private int _alive;
    private readonly Packet _pkt = new();

    public override void WriteHeader()
    {
        var urls = new List<string>();
        for (int p = 0; p < Url.Length;)
        {
            urls.Add(OptionText.GetToken(Url, ref p, "|"));
            if (p < Url.Length) p++;
        }
        bool fifo = Options.Bool("use_fifo");
        string fifoOptions = Options.GetValueOrDefault("fifo_options", "");
        _slaves = [.. urls.Select(_ => new Slave { Fifo = fifo, FifoOptions = fifoOptions })];
        _alive = _slaves.Length;
        for (int i = 0; i < _slaves.Length; i++)
        {
            try { Open(_slaves[i], urls[i]); }
            catch (Exception e) when (e is SharpFFException or IOException or UnauthorizedAccessException) 
            {
                try { Fail(i, e); }
                catch
                {
                    CloseAll();
                    throw;
                }
            }
        }
        foreach (var st in Streams)
            if (Array.TrueForAll(_slaves, s => s.Child is null || s.Map[st.Index] < 0)) Log.Warn($"Input stream #{st.Index} is not mapped to any slave.");
    }

    private void Open(Slave s, string text)
    {
        s.Ignore = true; // as in C, where the policy is not set before the options are read
        var options = OptionText.Slave(text, out string url);
        s.Ignore = false;
        options.Remove("f", out var format);
        options.Remove("select", out var select);
        if (options.Remove("onfail", out var fail))
            s.Ignore = fail.ToLowerInvariant() switch { "abort" => false, "ignore" => true, _ => throw SharpFFException.InvalidArgument("Invalid onfail option value, valid options are 'abort' and 'ignore'") };
        if (options.ContainsKey("use_fifo")) s.Fifo = options.Bool("use_fifo");
        options.Remove("use_fifo");
        var fifo = OptionText.Dictionary(s.FifoOptions);
        if (options.Remove("fifo_options", out var more)) foreach (var (k, v) in OptionText.Dictionary(more)) fifo[k] = v;
        var filters = new List<(string Spec, string List)>();
        foreach (string key in options.Keys.Where(static k => k.StartsWith("bsfs")).ToArray())
        {
            string spec = key[4..];
            if (spec.Length > 0)
            {
                if (!spec.StartsWith('/')) throw SharpFFException.InvalidArgument($"Specifier separator in '{key}' is '{spec[0]}', but only characters '/' are allowed");
                spec = spec[1..];
            }
            options.Remove(key, out var list);
            filters.Add((spec, list!));
        }
        if (s.Fifo)
        {
            if (options.Count > 0) fifo["format_opts"] = string.Join(":", options.Select(static o => $"{Protect(o.Key)}={Protect(o.Value)}"));
            if (format is not null) fifo["fifo_format"] = format;
            (options, format) = (fifo, "fifo");
        }
        var given = ChildMuxer.Copy(options);
        options.TryAdd("max_delay", "0"); // not handed on
        var child = s.Child = new(this, (format is null ? FormatRegistry.GuessMuxer(url) : FormatRegistry.FindMuxer(format)) ?? throw SharpFFException.InvalidArgument($"Unable to choose an output format for '{url}'"), url, options);
        s.Map = new int[Streams.Count];
        var specs = select?.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(static x => StreamSpecifier.Parse(x)).ToArray();
        foreach (var st in Streams)
        {
            if (specs is not null && !Array.Exists(specs, x => x.Matches(Streams, st))) { s.Map[st.Index] = -1; continue; }
            s.Map[st.Index] = child.Mux.Streams.Count;
            child.Clone(st);
        }
        child.ClonePrograms(this);
        child.OpenFile();
        child.WriteHeader();
        s.Filters = new BitstreamFilterChain?[child.Mux.Streams.Count];
        foreach (var st in Streams)
        {
            int target = s.Map[st.Index];
            if (target < 0) continue;
            foreach (var (spec, list) in filters)
            {
                if (!StreamSpecifier.Parse(spec).Matches(child.Mux.Streams, child.Mux.Streams[target])) continue;
                (s.Filters[target] = BitstreamFilters.Create(list, st.Par, st.TimeBase)).Strict = true;
                break;
            }
        }
        child.CheckOptions(given, ErrorCode.OptionNotFound);
    }

    /// <summary>av_dict_get_string.</summary>
    private static string Protect(string s) => s.Replace("\\", "\\\\").Replace("'", "\\'").Replace(":", "\\:").Replace("=", "\\=");

    private static void Close(Slave s)
    {
        if (s.Child is not { } child) return;
        s.Child = null;
        try { if (child.HeaderWritten) child.WriteTrailer(); }
        finally
        {
            foreach (var f in s.Filters) f?.Dispose();
            child.Dispose();
        }
    }

    private void CloseAll()
    {
        foreach (var s in _slaves)
            try { Close(s); }
            catch (Exception e) when (e is SharpFFException or IOException) { }
    }

    /// <summary>The other outputs get the packet or the trailer as well before the first error is reported.</summary>
    private Exception? Fail(int i, Exception e, Exception? first)
    {
        try { Fail(i, e); }
        catch (Exception x) { return first ?? x; }
        return first;
    }

    private void Fail(int i, Exception e)
    {
        var s = _slaves[i];
        _alive--;
        try { Close(s); }
        catch (Exception x) when (x is SharpFFException or IOException) { }
        if (_alive == 0) Log.Error("All tee outputs failed.");
        else if (s.Ignore)
        {
            Log.Error($"Slave muxer #{i} failed: {e.Message}, continuing with {_alive}/{_slaves.Length} slaves.");
            return;
        }
        else Log.Error($"Slave muxer #{i} failed, aborting.");
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e);
    }

    public override void WritePacket(Packet pkt)
    {
        Exception? error = null;
        for (int i = 0; i < _slaves.Length; i++)
        {
            var s = _slaves[i];
            if (s.Child is not { } child || s.Map[pkt.StreamIndex] is not (>= 0 and var target)) continue;
            try
            {
                if (s.Filters[target] is not { } f)
                {
                    child.Writer.WriteChained(target, pkt, Streams[pkt.StreamIndex].TimeBase, true);
                    continue;
                }
                f.Send(pkt);
                Drain(child, f, target);
            }
            catch (Exception e) when (e is SharpFFException or IOException) { error = Fail(i, e, error); }
        }
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    private void Drain(ChildMuxer child, BitstreamFilterChain f, int target)
    {
        while (f.TryReceive(_pkt))
        {
            child.Writer.WriteChained(target, _pkt, f.OutputTimeBase, true);
            _pkt.Unref();
        }
    }

    internal override bool FlushPackets()
    {
        foreach (var s in _slaves) s.Child?.Flush();
        return true;
    }

    public override void WriteTrailer()
    {
        Exception? error = null;
        for (int i = 0; i < _slaves.Length; i++)
        {
            try { Close(_slaves[i]); }
            catch (Exception e) when (e is SharpFFException or IOException) { error = Fail(i, e, error); }
        }
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    public override void Dispose()
    {
        foreach (var s in _slaves) s.Child?.Dispose();
        _pkt.Dispose();
        base.Dispose();
    }
}
