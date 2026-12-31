using System.Buffers.Binary;
using System.Text;

namespace ReoWatch.Media;

/// <summary>
/// Verpackt den Originalstrom als MP4. Bild- und Tondaten werden nur kopiert, nichts wird dekodiert; daher braucht
/// der Export keine installierten Codecs. Aufbau: ftyp, mdat (fortlaufend geschrieben), am Ende moov mit dem Index.
/// </summary>
internal sealed class Mp4Writer : IDisposable
{
    private const int VideoScale = 90000, MovieScale = 1000;
    private static readonly int[] SampleRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    private sealed class Track
    {
        public readonly List<uint> Sizes = [];
        public readonly List<long> Starts = [];
        public readonly List<(long Offset, int Samples)> Chunks = [];
        public long End; // Ende des letzten Samples in Track-Zeiteinheiten
    }

    private readonly FileStream _file;
    private readonly long _mdat;
    private readonly bool _h265;
    private readonly int _width, _height;
    private readonly Track _video = new(), _audio = new();
    private readonly List<uint> _keyframes = [];
    private readonly SortedDictionary<int, byte[]> _parameterSets = []; // NAL-Typ → VPS/SPS/PPS
    private Track? _last;
    private byte[]? _audioConfig;
    private int _audioRate, _audioChannels;

    public Mp4Writer(string path, bool h265, int width, int height)
    {
        (_h265, _width, _height) = (h265, width, height);
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20);
        _file.Write(Box("ftyp", b => b.Text("isom").U32(512).Text("isom").Text("iso2").Text(h265 ? "hvc1" : "avc1").Text("mp41")));
        _mdat = _file.Position;
        _file.Write([0, 0, 0, 1, (byte)'m', (byte)'d', (byte)'a', (byte)'t', 0, 0, 0, 0, 0, 0, 0, 0]); // 64-Bit-Länge folgt am Ende
    }

    public void Video(byte[] annexB, TimeSpan time, bool key)
    {
        var start = _file.Position;
        Span<byte> length = stackalloc byte[4];
        foreach (var range in Nals(annexB))
        {
            var nal = annexB.AsSpan(range);
            var type = _h265 ? nal[0] >> 1 & 0x3F : nal[0] & 0x1F;
            if (_h265 ? type is >= 32 and <= 34 : type is 7 or 8)
            {
                // Gehört in den Dateikopf; nur eine spätere Änderung bleibt im Strom.
                if (_parameterSets.TryAdd(type, nal.ToArray()) || nal.SequenceEqual(_parameterSets[type])) continue;
            }
            BinaryPrimitives.WriteInt32BigEndian(length, nal.Length);
            _file.Write(length);
            _file.Write(nal);
        }
        if (_file.Position == start) return;
        var t = (long)Math.Round(time.TotalSeconds * VideoScale);
        if (_video.Starts.Count > 0 && t <= _video.Starts[^1]) t = _video.Starts[^1] + 1;
        var step = _video.Starts.Count > 0 ? t - _video.Starts[^1] : VideoScale / 15;
        Add(_video, start, t, step);
        if (key) _keyframes.Add((uint)_video.Sizes.Count);
    }

    public void Audio(byte[] adts, TimeSpan time)
    {
        var header = (adts[1] & 1) == 1 ? 7 : 9;
        var rate = adts[2] >> 2 & 0xF;
        if (adts.Length <= header || rate >= SampleRates.Length) return;
        if (_audioConfig is null)
        {
            _audioRate = SampleRates[rate];
            _audioChannels = (adts[2] & 1) << 2 | adts[3] >> 6;
            var config = (adts[2] >> 6) + 1 << 11 | rate << 7 | _audioChannels << 3;
            _audioConfig = [(byte)(config >> 8), (byte)config];
        }
        // Frames schließen lückenlos an; nur bei echten Aussetzern springt die Zeit.
        var t = (long)Math.Round(time.TotalSeconds * _audioRate);
        if (_audio.Starts.Count > 0 && t - _audio.End < _audioRate / 4) t = _audio.End;
        var start = _file.Position;
        _file.Write(adts.AsSpan(header));
        Add(_audio, start, t, 1024);
    }

    private void Add(Track track, long offset, long time, long duration)
    {
        if (_last == track) track.Chunks[^1] = (track.Chunks[^1].Offset, track.Chunks[^1].Samples + 1);
        else track.Chunks.Add((offset, 1));
        _last = track;
        track.Sizes.Add((uint)(_file.Position - offset));
        track.Starts.Add(time);
        track.End = time + duration;
    }

    public void Finish()
    {
        if (_parameterSets.Count < (_h265 ? 3 : 2)) throw new InvalidDataException("Im Videostrom fehlen die Decoderdaten (SPS/PPS).");
        var end = _file.Position;
        _file.Write(Box("moov", b =>
        {
            var duration = Math.Max(_video.End * MovieScale / VideoScale, _audioConfig is null ? 0 : _audio.End * MovieScale / _audioRate);
            b.Add(Box("mvhd", m => Matrix(m.U32(0).U32(0).U32(0).U32(MovieScale).U32(duration).U32(0x10000).U16(0x100).Zero(10)).Zero(24).U32(3)));
            b.Add(TrackBox(1, _video, VideoScale, "vide"));
            if (_audioConfig is not null) b.Add(TrackBox(2, _audio, _audioRate, "soun"));
        }));
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(size, end - _mdat);
        _file.Position = _mdat + 8;
        _file.Write(size);
        _file.Flush(true);
    }

    private byte[] TrackBox(int id, Track t, int scale, string kind) => Box("trak", b =>
    {
        var video = kind == "vide";
        var delay = t.Starts[0]; // Ton, der später beginnt als das Bild
        var length = (t.End - delay) * MovieScale / scale;
        b.Add(Box("tkhd", h => Matrix(h.U32(3).U32(0).U32(0).U32(id).U32(0).U32(length + delay * MovieScale / scale).Zero(8).U32(0).U16(video ? 0 : 0x100).U16(0))
            .U32((long)(video ? _width : 0) << 16).U32((long)(video ? _height : 0) << 16)));
        if (delay > 0)
            b.Add(Box("edts", e => e.Add(Box("elst", l => l.U32(0).U32(2)
                .U32(delay * MovieScale / scale).U32(0xFFFFFFFF).U32(0x10000)
                .U32(length).U32(0).U32(0x10000)))));
        b.Add(Box("mdia", m =>
        {
            m.Add(Box("mdhd", h => h.U32(0).U32(0).U32(0).U32(scale).U32(t.End - delay).U16(0x55C4).U16(0)));
            m.Add(Box("hdlr", h => h.U32(0).U32(0).Text(kind).Zero(12).Text("ReoWatch\0")));
            m.Add(Box("minf", i =>
            {
                i.Add(video ? Box("vmhd", v => v.U32(1).Zero(8)) : Box("smhd", v => v.U32(0).U32(0)));
                i.Add(Box("dinf", d => d.Add(Box("dref", r => r.U32(0).U32(1).Add(Box("url ", u => u.U32(1)))))));
                i.Add(Box("stbl", s => SampleTable(s, t, video)));
            }));
        }));
    });

    private void SampleTable(Bytes s, Track t, bool video)
    {
        s.Add(Box("stsd", d => d.U32(0).U32(1).Add(video ? VideoEntry() : AudioEntry())));

        var durations = new List<(uint Count, uint Delta)>();
        for (var i = 0; i < t.Starts.Count; i++)
        {
            var delta = (uint)((i + 1 < t.Starts.Count ? t.Starts[i + 1] : t.End) - t.Starts[i]);
            if (durations.Count > 0 && durations[^1].Delta == delta) durations[^1] = (durations[^1].Count + 1, delta);
            else durations.Add((1, delta));
        }
        s.Add(Box("stts", b => { b.U32(0).U32(durations.Count); foreach (var (c, d) in durations) b.U32(c).U32(d); }));
        if (video) s.Add(Box("stss", b => { b.U32(0).U32(_keyframes.Count); foreach (var k in _keyframes) b.U32(k); }));

        var runs = new List<(int First, int Samples)>();
        for (var i = 0; i < t.Chunks.Count; i++)
            if (runs.Count == 0 || runs[^1].Samples != t.Chunks[i].Samples) runs.Add((i + 1, t.Chunks[i].Samples));
        s.Add(Box("stsc", b => { b.U32(0).U32(runs.Count); foreach (var (f, n) in runs) b.U32(f).U32(n).U32(1); }));
        s.Add(Box("stsz", b => { b.U32(0).U32(0).U32(t.Sizes.Count); foreach (var z in t.Sizes) b.U32(z); }));
        s.Add(Box("co64", b => { b.U32(0).U32(t.Chunks.Count); foreach (var c in t.Chunks) b.U32(c.Offset >> 32).U32(c.Offset & 0xFFFFFFFF); }));
    }

    private byte[] VideoEntry() => Box(_h265 ? "hvc1" : "avc1", b =>
    {
        b.Zero(6).U16(1).Zero(16).U16(_width).U16(_height).U32(0x480000).U32(0x480000).U32(0).U16(1).Zero(32).U16(24).U16(0xFFFF);
        b.Add(_h265 ? Box("hvcC", HevcConfig) : Box("avcC", AvcConfig));
    });

    private void AvcConfig(Bytes b)
    {
        byte[] sps = _parameterSets[7], pps = _parameterSets[8];
        b.Raw([1, sps[1], sps[2], sps[3], 0xFF, 0xE1]).U16(sps.Length).Raw(sps).Raw([1]).U16(pps.Length).Raw(pps);
        if (sps[1] is 100 or 110 or 122 or 144) b.Raw([0xFD, 0xF8, 0xF8, 0]); // 4:2:0, 8 Bit
    }

    private void HevcConfig(Bytes b)
    {
        var bits = new BitReader(_parameterSets[33].AsSpan(2));
        bits.Read(4);
        var subLayers = bits.Read(3);
        var nested = bits.Read(1);
        var profile = new byte[12];
        for (var i = 0; i < 12; i++) profile[i] = (byte)bits.Read(8);
        int profiles = 0, levels = 0;
        for (var i = 0; i < subLayers; i++) { profiles += bits.Read(1); levels += bits.Read(1); }
        if (subLayers > 0) bits.Skip((8 - subLayers) * 2);
        bits.Skip(profiles * 88 + levels * 8);
        bits.Exp();
        var chroma = bits.Exp();
        if (chroma == 3) bits.Read(1);
        bits.Exp();
        bits.Exp();
        if (bits.Read(1) == 1) for (var i = 0; i < 4; i++) bits.Exp();
        int luma = bits.Exp(), chromaDepth = bits.Exp();

        b.Raw([1]).Raw(profile).U16(0xF000).Raw([0xFC, (byte)(0xFC | chroma), (byte)(0xF8 | luma), (byte)(0xF8 | chromaDepth), 0, 0,
            (byte)(subLayers + 1 << 3 | nested << 2 | 3), (byte)_parameterSets.Count]);
        foreach (var (type, nal) in _parameterSets) b.Raw([(byte)(0x80 | type)]).U16(1).U16(nal.Length).Raw(nal);
    }

    private byte[] AudioEntry() => Box("mp4a", b =>
    {
        b.Zero(6).U16(1).Zero(8).U16(_audioChannels).U16(16).U32(0).U32((long)_audioRate << 16);
        b.Add(Box("esds", e => e.U32(0)
            .Raw([3, 25]).U16(2).Raw([0, 4, 17, 0x40, 0x15, 0, 0, 0]).U32(0).U32(0)
            .Raw([5, 2]).Raw(_audioConfig!).Raw([6, 1, 2])));
    });

    private static Bytes Matrix(Bytes b) => b.U32(0x10000).Zero(12).U32(0x10000).Zero(12).U32(0x40000000);

    private static List<Range> Nals(byte[] d)
    {
        var list = new List<Range>();
        var start = -1;
        for (var i = 0; ; i++)
        {
            var next = d.AsSpan(i).IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
            var end = next < 0 ? d.Length : i + next;
            i = end + 2;
            var stop = end;
            while (stop > start && start >= 0 && d[stop - 1] == 0) stop--; // Nullen gehören zum Startcode
            if (start >= 0 && stop > start) list.Add(start..stop);
            if (next < 0) return list;
            start = end + 3;
        }
    }

    private static byte[] Box(string type, Action<Bytes> fill)
    {
        var b = new Bytes().U32(0).Text(type);
        fill(b);
        var a = b.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(a, a.Length);
        return a;
    }

    private sealed class Bytes
    {
        private readonly MemoryStream _s = new();
        public Bytes U16(int v) { _s.WriteByte((byte)(v >> 8)); _s.WriteByte((byte)v); return this; }
        public Bytes U32(long v) => U16((int)(v >> 16)).U16((int)v);
        public Bytes Text(string v) => Raw(Encoding.ASCII.GetBytes(v));
        public Bytes Zero(int n) => Raw(new byte[n]);
        public Bytes Raw(byte[] v) { _s.Write(v); return this; }
        public Bytes Add(byte[] box) => Raw(box);
        public byte[] ToArray() => _s.ToArray();
    }

    /// <summary>Liest Bits aus einem NAL und überspringt dabei die Emulation-Prevention-Bytes (00 00 03).</summary>
    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _d = data;
        private int _byte, _bit, _zeros;

        private int Next()
        {
            if (_bit == 0 && _zeros >= 2 && _d[_byte] == 3) { _byte++; _zeros = 0; }
            var v = _d[_byte] >> 7 - _bit & 1;
            if (++_bit == 8)
            {
                _zeros = _d[_byte] == 0 ? _zeros + 1 : 0;
                (_bit, _byte) = (0, _byte + 1);
            }
            return v;
        }

        public int Read(int n) { var v = 0; while (n-- > 0) v = v << 1 | Next(); return v; }
        public void Skip(int n) { while (n-- > 0) Next(); }
        public int Exp() { var n = 0; while (Next() == 0 && n < 31) n++; return (1 << n) - 1 + Read(n); }
    }

    public void Dispose() => _file.Dispose();
}
