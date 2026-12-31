using System.Runtime.InteropServices;

namespace ReoWatch.Media;

/// <summary>Schmale Anbindung an das GStreamer des Systems. Dekodiert H.264/H.265 nach BGRA.</summary>
internal static unsafe partial class Gst
{
    private const string L = "libgstreamer-1.0.so.0", A = "libgstapp-1.0.so.0", O = "libgobject-2.0.so.0", G = "libglib-2.0.so.0";

    [LibraryImport(L)] private static partial int gst_init_check(nint argc, nint argv, out nint error);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_parse_launch(string s, out nint error);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_bin_get_by_name(nint bin, string name);
    [LibraryImport(L)] internal static partial int gst_element_set_state(nint e, int state);
    [LibraryImport(L)] internal static partial nint gst_element_get_bus(nint e);
    [LibraryImport(L)] internal static partial nint gst_bus_timed_pop_filtered(nint bus, ulong timeout, uint types);
    [LibraryImport(L)] internal static partial void gst_message_parse_error(nint msg, out nint error, out nint debug);
    [LibraryImport(L)] internal static partial void gst_object_unref(nint o);
    [LibraryImport(L)] internal static partial void gst_mini_object_unref(nint o);
    [LibraryImport(L)] internal static partial nint gst_buffer_new_allocate(nint alloc, nuint size, nint pars);
    [LibraryImport(L)] internal static partial nuint gst_buffer_fill(nint buf, nuint offset, byte* src, nuint size);
    [LibraryImport(L)] internal static partial int gst_buffer_map(nint buf, MapInfo* info, int flags);
    [LibraryImport(L)] internal static partial void gst_buffer_unmap(nint buf, MapInfo* info);
    [LibraryImport(L)] internal static partial nint gst_sample_get_buffer(nint sample);
    [LibraryImport(L)] internal static partial nint gst_sample_get_caps(nint sample);
    [LibraryImport(L)] internal static partial nint gst_caps_get_structure(nint caps, uint i);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gst_structure_get_int(nint s, string name, out int v);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] private static partial nint gst_caps_from_string(string s);
    [LibraryImport(L)] private static partial nint gst_element_factory_list_get_elements(ulong type, int minRank);
    [LibraryImport(L)] private static partial nint gst_element_factory_list_filter(nint list, nint caps, int direction, int subsetOnly);
    [LibraryImport(L)] private static partial void gst_plugin_feature_list_free(nint list);
    [LibraryImport(A)] internal static partial int gst_app_src_push_buffer(nint src, nint buf);
    [LibraryImport(A)] internal static partial int gst_app_src_end_of_stream(nint src);
    [LibraryImport(A)] internal static partial nint gst_app_sink_try_pull_sample(nint sink, ulong timeout);
    [LibraryImport(A)] internal static partial int gst_app_sink_is_eos(nint sink);
    [LibraryImport(A)] internal static partial ulong gst_app_src_get_current_level_bytes(nint src);
    [LibraryImport(G)] internal static partial void g_error_free(nint e);
    [LibraryImport(G)] internal static partial void g_free(nint p);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MapInfo
    {
        public nint Memory; public int Flags; public byte* Data; public nuint Size, MaxSize;
        private fixed long _reserved[8];
    }

    // GstMiniObject (64 Byte) + pool-Zeiger; Teil der stabilen 1.x-ABI.
    internal static ulong* Pts(nint buffer) => (ulong*)(buffer + 72);

    internal static nint NewBuffer(byte[] data, TimeSpan? time)
    {
        var buf = gst_buffer_new_allocate(0, (nuint)data.Length, 0);
        fixed (byte* p = data) gst_buffer_fill(buf, 0, p, (nuint)data.Length);
        if (time is { } t) *Pts(buf) = (ulong)t.Ticks * 100;
        return buf;
    }

    /// <summary>Reolink kennzeichnet AAC-LC als MPEG-2; die Tondaten sind identisch, die Pipeline erwartet MPEG-4.</summary>
    internal static byte[] AsMpeg4(byte[] adts)
    {
        adts[1] &= 0xF7;
        return adts;
    }

    /// <summary>Nimmt die erste Beschreibung, deren Elemente installiert sind.</summary>
    internal static nint Parse(params string[] pipelines)
    {
        var message = "";
        foreach (var s in pipelines)
        {
            var pipe = gst_parse_launch(s, out var err);
            if (err == 0) return pipe;
            message = TakeError(err);
            if (pipe != 0) gst_object_unref(pipe);
        }
        throw new InvalidOperationException("GStreamer: " + message);
    }

    private static readonly Lazy<string?> Init = new(() =>
    {
        try { return gst_init_check(0, 0, out var e) != 0 ? null : TakeError(e); }
        catch (DllNotFoundException) { return "GStreamer fehlt. Installieren mit: sudo apt install gstreamer1.0-plugins-base gstreamer1.0-plugins-good"; }
    });

    internal static string TakeError(nint error)
    {
        if (error == 0) return "unbekannter Fehler";
        var s = Marshal.PtrToStringUTF8(*(nint*)(error + 8)) ?? ""; // GError { quark, code, message }
        g_error_free(error);
        return s;
    }

    internal static void EnsureInit()
    {
        if (Init.Value is { } e) throw new InvalidOperationException(e);
    }

    internal static bool HasDecoder(bool h265)
    {
        const ulong decoder = 1, video = 1UL << 49;
        const int rankMarginal = 64, sinkPad = 2;
        var all = gst_element_factory_list_get_elements(decoder | video, rankMarginal);
        var caps = gst_caps_from_string(h265 ? "video/x-h265" : "video/x-h264");
        var fit = gst_element_factory_list_filter(all, caps, sinkPad, 0);
        gst_mini_object_unref(caps);
        gst_plugin_feature_list_free(all);
        if (fit == 0) return false;
        gst_plugin_feature_list_free(fit);
        return true;
    }
}

internal sealed unsafe class Decoder : IDisposable
{
    private readonly nint _pipe, _src, _sink, _bus;
    private int _users = 1; // hält die Pipeline am Leben, solange noch ein Thread darin arbeitet
    private volatile bool _stopped;
    private int _disposed;

    public Decoder(bool h265)
    {
        Gst.EnsureInit();
        var codec = h265 ? "h265" : "h264";
        if (!Gst.HasDecoder(h265))
            throw new InvalidOperationException($"Im System fehlt der Codec {(h265 ? "H.265 (HEVC)" : "H.264 (AVC)")}. Installieren mit: sudo apt install gstreamer1.0-libav gstreamer1.0-plugins-bad");
        _pipe = Gst.Parse(
            $"appsrc name=src is-live=false format=time block=true max-bytes=4000000 caps=video/x-{codec},stream-format=byte-stream,alignment=au " +
            $"! {codec}parse ! decodebin ! videoconvert n-threads=4 ! videoscale ! video/x-raw,format=BGRA,width=[1,1920],height=[1,1080],pixel-aspect-ratio=1/1 " +
            "! appsink name=sink sync=false max-buffers=4");
        _src = Gst.gst_bin_get_by_name(_pipe, "src");
        _sink = Gst.gst_bin_get_by_name(_pipe, "sink");
        _bus = Gst.gst_element_get_bus(_pipe);
        Gst.gst_element_set_state(_pipe, 4);
    }

    private bool Enter()
    {
        for (var u = Volatile.Read(ref _users); u > 0; u = Volatile.Read(ref _users))
            if (Interlocked.CompareExchange(ref _users, u + 1, u) == u) return true;
        return false;
    }

    private void Leave()
    {
        if (Interlocked.Decrement(ref _users) != 0) return;
        foreach (var o in new[] { _src, _sink, _bus, _pipe }) Gst.gst_object_unref(o);
    }

    /// <summary>Blockiert, wenn der Decoder genug Vorrat hat.</summary>
    public bool Push(byte[] data, TimeSpan pts)
    {
        if (_stopped || !Enter()) return false;
        try
        {
            return Gst.gst_app_src_push_buffer(_src, Gst.NewBuffer(data, pts)) == 0; // übernimmt den Puffer
        }
        finally { Leave(); }
    }

    public void EndOfStream()
    {
        if (_stopped || !Enter()) return;
        try { Gst.gst_app_src_end_of_stream(_src); } finally { Leave(); }
    }

    public DecodedFrame? Pull(out bool ended)
    {
        ended = true;
        if (_stopped || !Enter()) return null;
        try
        {
            var s = Gst.gst_app_sink_try_pull_sample(_sink, 50_000_000);
            if (s != 0)
            {
                ended = false;
                var st = Gst.gst_caps_get_structure(Gst.gst_sample_get_caps(s), 0);
                Gst.gst_structure_get_int(st, "width", out var w);
                Gst.gst_structure_get_int(st, "height", out var h);
                return new DecodedFrame(s, w, h, TimeSpan.FromTicks((long)(*Gst.Pts(Gst.gst_sample_get_buffer(s)) / 100)));
            }
            var msg = Gst.gst_bus_timed_pop_filtered(_bus, 0, 2 /* ERROR */);
            if (msg != 0)
            {
                Gst.gst_message_parse_error(msg, out var err, out var dbg);
                Gst.gst_mini_object_unref(msg);
                if (dbg != 0) Gst.g_free(dbg);
                throw new InvalidOperationException("Dekodierung fehlgeschlagen: " + Gst.TakeError(err));
            }
            ended = _stopped || Gst.gst_app_sink_is_eos(_sink) != 0;
            return null;
        }
        finally { Leave(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopped = true;
        Gst.gst_element_set_state(_pipe, 1); // NULL: löst auch blockierte Aufrufe
        Leave();
    }
}

internal sealed unsafe class DecodedFrame(nint sample, int width, int height, TimeSpan pts) : IDisposable
{
    private nint _sample = sample;
    public int Width => width;
    public int Height => height;
    public TimeSpan Pts => pts;

    public void CopyTo(nint dest, int destStride)
    {
        var buf = Gst.gst_sample_get_buffer(_sample);
        Gst.MapInfo map;
        if (Gst.gst_buffer_map(buf, &map, 1) == 0) return;
        try
        {
            var stride = width * 4;
            if (map.Size < (nuint)((long)stride * height)) return;
            for (var y = 0; y < height; y++)
                Buffer.MemoryCopy(map.Data + (long)y * stride, (byte*)dest + (long)y * destStride, destStride, stride);
        }
        finally { Gst.gst_buffer_unmap(buf, &map); }
    }

    public void Dispose()
    {
        if (_sample == 0) return;
        Gst.gst_mini_object_unref(_sample);
        _sample = 0;
    }
}
