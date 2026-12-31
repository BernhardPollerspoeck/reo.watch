using System.Threading.Channels;

namespace ReoWatch.Nvr;

public sealed class VideoLink(Func<CancellationToken, Task<BaichuanClient>> connect) : IDisposable
{
    private readonly SemaphoreSlim _streamLock = new(1, 1);
    private BaichuanClient? _stream;

    /// <summary>Video ab <paramref name="start"/>. Es läuft immer nur ein Strom; der Aufrufer beendet den vorigen über sein Token.</summary>
    public async Task<ChannelReader<byte[]>> OpenAsync(CameraInfo cam, Lens lens, bool highQuality, DateTime start, DateTime end, CancellationToken ct)
    {
        await _streamLock.WaitAsync(ct);
        try
        {
            var xml = NvrSession.Xml($"""
                <FileInfoList version="1.1">
                <FileInfo>{NvrSession.Uid(cam)}
                <logicChnBitmap>255</logicChnBitmap>
                <channelId>{cam.Channel}</channelId>
                <supportSub>{(highQuality ? 0 : 1)}</supportSub>
                <streamType>{(lens, highQuality) switch { (Lens.Wide, true) => "mainStream", (Lens.Wide, false) => "subStream", (_, true) => "externStream", _ => "mobileStream" }}</streamType>
                {NvrSession.Range(start, end)}
                </FileInfo>
                </FileInfoList>
                """);
            for (var attempt = 0; ; attempt++)
            {
                if (_stream is not { IsOpen: true }) _stream = await connect(ct);
                try { return await _stream.OpenStreamAsync(143, cam.Channel, xml, ct); }
                catch (Exception e) when (e is NvrException or BaichuanStatusException && attempt < 2)
                {
                    _stream.Dispose();
                    await Task.Delay(400, ct);
                }
                catch (BaichuanStatusException e)
                { throw new NvrException(NvrErrorKind.Protocol, $"Der NVR liefert kein Video für diese Zeit (Status {e.Status}).", e); }
            }
        }
        finally { _streamLock.Release(); }
    }

    /// <summary>Sagt dem NVR, dass er den laufenden Strom beenden soll. Klappt das nicht, wird die Verbindung verworfen.</summary>
    public async Task StopAsync(CameraInfo cam)
    {
        await _streamLock.WaitAsync();
        try
        {
            if (_stream is not { IsOpen: true } s) return;
            using var cts = new CancellationTokenSource(1500);
            try { await s.SendAsync(144, cam.Channel, "", cts.Token); }
            catch (Exception e) when (e is NvrException or BaichuanStatusException or OperationCanceledException) { s.Dispose(); }
        }
        finally { _streamLock.Release(); }
    }

    public void Dispose() => _stream?.Dispose();
}
