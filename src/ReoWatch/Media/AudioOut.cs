namespace ReoWatch.Media;

/// <summary>Spielt AAC-Frames sofort ab. Den richtigen Zeitpunkt bestimmt der Player.</summary>
internal sealed unsafe class AudioOut : IDisposable
{
    private const string Head = "appsrc name=src is-live=true format=time caps=audio/mpeg,mpegversion=4,stream-format=adts,framed=true ! aacparse ! decodebin ! audioconvert ! audioresample ! ";
    private readonly nint _pipe, _src, _bus;

    public AudioOut()
    {
        Gst.EnsureInit();
        // Kleiner Puffer für Lippensynchronität; ohne PulseAudio/PipeWire das Standardgerät.
        _pipe = Gst.Parse(Head + "pulsesink sync=false buffer-time=100000 latency-time=20000", Head + "autoaudiosink sync=false");
        _src = Gst.gst_bin_get_by_name(_pipe, "src");
        _bus = Gst.gst_element_get_bus(_pipe);
        Gst.gst_element_set_state(_pipe, 4);
    }

    public void Push(byte[] aac)
    {
        var msg = Gst.gst_bus_timed_pop_filtered(_bus, 0, 2 /* ERROR */);
        if (msg != 0)
        {
            Gst.gst_message_parse_error(msg, out var err, out var dbg);
            Gst.gst_mini_object_unref(msg);
            if (dbg != 0) Gst.g_free(dbg);
            throw new InvalidOperationException(Gst.TakeError(err));
        }
        // Ausgabe stockt oder läuft langsamer als die Uhr: lieber kurz aussetzen als hinterherhinken.
        if (Gst.gst_app_src_get_current_level_bytes(_src) > 6000) return;
        Gst.gst_app_src_push_buffer(_src, Gst.NewBuffer(Gst.AsMpeg4(aac), null));
    }

    public void Dispose()
    {
        Gst.gst_element_set_state(_pipe, 1);
        Gst.gst_object_unref(_src);
        Gst.gst_object_unref(_bus);
        Gst.gst_object_unref(_pipe);
    }
}
