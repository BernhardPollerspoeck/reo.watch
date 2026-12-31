using System.Buffers.Binary;

namespace ReoWatch.Nvr;

/// <summary>Tonframes (AAC mit ADTS-Kopf) haben keine eigene Zeit; Microseconds ist die des letzten Videobilds.</summary>
public readonly record struct MediaFrame(byte[] Data, bool Audio, bool Key, uint Microseconds, bool H265, uint? UnixTime);

/// <summary>Zerlegt den Baichuan-Mediastrom in Videobilder (Annex B) und Tonframes.</summary>
public sealed class BcMediaParser
{
    private byte[] _buf = new byte[1 << 20];
    private int _start, _end;
    private bool? _h265;
    private bool _started;
    private uint _lastUs;

    public int Width { get; private set; }
    public int Height { get; private set; }

    public IEnumerable<MediaFrame> Push(byte[] chunk)
    {
        Append(chunk);
        while (TryNext(out var frame, out var progressed) || progressed)
            if (frame is { } f) yield return f;
    }

    private void Append(byte[] chunk)
    {
        var len = _end - _start;
        if (_end + chunk.Length > _buf.Length)
        {
            var target = len + chunk.Length > _buf.Length ? new byte[Math.Max(_buf.Length * 2, len + chunk.Length)] : _buf;
            Buffer.BlockCopy(_buf, _start, target, 0, len);
            (_buf, _start, _end) = (target, 0, len);
        }
        chunk.CopyTo(_buf, _end);
        _end += chunk.Length;
    }

    private bool TryNext(out MediaFrame? frame, out bool progressed)
    {
        frame = null;
        progressed = false;
        var d = _buf.AsSpan(_start, _end - _start);
        if (d.Length < 8) return false;
        var m = d[..4];
        if (m.SequenceEqual("1001"u8) || m.SequenceEqual("1002"u8))
        {
            if (d.Length < 32) return false;
            (Width, Height) = (BinaryPrimitives.ReadInt32LittleEndian(d[8..]), BinaryPrimitives.ReadInt32LittleEndian(d[12..]));
            _start += 32;
            return progressed = true;
        }
        if (IsAudio(m))
        {
            int len = BinaryPrimitives.ReadUInt16LittleEndian(d[4..]);
            var total = 8 + (len + 7) / 8 * 8;
            if (d.Length < total) return false;
            _start += total;
            if (_started && m[1] == '5' && len > 7) // ADPCM (x1wb) älterer Kameras wird nicht unterstützt
                frame = new MediaFrame(d.Slice(8, len).ToArray(), true, false, _lastUs, false, null);
            return progressed = true;
        }
        if (IsVideo(m))
        {
            var key = m[1] == '0';
            if (d.Length < 24) return false;
            long len = BinaryPrimitives.ReadUInt32LittleEndian(d[8..]), add = BinaryPrimitives.ReadUInt32LittleEndian(d[12..]);
            var us = BinaryPrimitives.ReadUInt32LittleEndian(d[16..]);
            if (len <= 32 * 1024 * 1024 && add <= 4096) // sonst: zufälliger Treffer im Datenmüll
            {
                var total = 24 + add + (len + 7) / 8 * 8;
                if (d.Length < total) return false;
                _start += (int)total;
                progressed = true;
                if (key)
                {
                    // Der Codec im Kopf ist bei manchen Kameras falsch, daher aus dem Keyframe lesen.
                    _h265 ??= DetectH265(d.Slice(24 + (int)add, (int)len)) ?? d.Slice(4, 4).SequenceEqual("H265"u8);
                }
                if (!key && !_started) return true;
                _started = true;
                _lastUs = us;
                uint? unix = add >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(d[24..]) : null;
                frame = new MediaFrame(d.Slice(24 + (int)add, (int)len).ToArray(), false, key, us, _h265 ?? false, unix);
                return true;
            }
        }
        // Unbekanntes überspringen bis zur nächsten Kennung.
        for (var i = 1; i + 4 <= d.Length; i++)
        {
            var c = d.Slice(i, 4);
            if (IsVideo(c) || IsAudio(c) || c.SequenceEqual("1001"u8) || c.SequenceEqual("1002"u8))
            {
                _start += i;
                return progressed = true;
            }
        }
        _start = _end - 3;
        return false;
    }

    // Erste Ziffer = Linse (0 Weitwinkel, 1 Tele), zweite = Keyframe (0) oder Folgebild (1): "00dc", "11dc" …
    private static bool IsVideo(ReadOnlySpan<byte> m) => m[2] == 'd' && m[3] == 'c' && m[0] is >= (byte)'0' and <= (byte)'9' && (m[1] == '0' || m[1] == '1');
    private static bool IsAudio(ReadOnlySpan<byte> m) => m[2] == 'w' && m[3] == 'b' && m[0] is >= (byte)'0' and <= (byte)'9' && (m[1] == '5' || m[1] == '1');

    private static bool? DetectH265(ReadOnlySpan<byte> f)
    {
        for (var i = 0; i + 3 < Math.Min(f.Length, 512); i++)
        {
            if (f[i] != 0 || f[i + 1] != 0 || f[i + 2] != 1) continue;
            var nal = f[i + 3];
            if ((nal >> 1 & 0x3F) is 32 or 33 or 34 && (nal & 0x81) == 0) return true;
            if ((nal & 0x1F) is 7 or 8) return false;
        }
        return null;
    }
}
