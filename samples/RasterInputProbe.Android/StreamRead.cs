using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using SkiaSharp;

internal static class StreamRead
{
    public static void Main(string[] args)
    {
// Hands Skia a font stream without a memory base and records what it reads from it.
var files = args.Length > 0 ? args : Defaults();

Console.WriteLine($"{Environment.OSVersion.Platform} SkiaSharp {typeof(SKTypeface).Assembly.GetName().Version} manager families {SKFontManager.Default.FontFamilyCount}");
Console.WriteLine("font | size KB | unique KB read after: create, tables, 40 widths, 40 outlines, 40 drawn, 4 threads | bytes requested KB | reads | duplicates | alive streams | OpenStream base | us create stream/data | us draw stream/data | same pixels");

foreach (var spec in files)
{
    var parts = spec.Split('|');
    var path = parts[0];
    var index = parts.Length > 1 ? int.Parse(parts[1]) : 0;

    if (!File.Exists(path)) { Console.WriteLine($"{path}: missing"); continue; }

    try { Run(path, index); }
    catch (Exception ex) { Console.WriteLine($"{Path.GetFileName(path)}: {ex.GetType().Name} {ex.Message}"); }
}

    }

static void Run(string path, int index)
{
    var log = new ReadLog(path);
    var watch = Stopwatch.StartNew();
    var typeface = SKFontManager.Default.CreateTypeface(new RecordingStream(log), index);
    var createStream = watch.Elapsed.TotalMicroseconds;

    if (typeface is null) { Console.WriteLine($"{Path.GetFileName(path)}: not created, read {log.UniqueKb} KB"); return; }

    var steps = new List<long> { log.UniqueKb };

    foreach (var tag in new[] { "head", "hhea", "OS/2", "maxp", "post" })
        typeface.TryGetTableData(BitConverter.IsLittleEndian ? (uint)(tag[0] << 24 | tag[1] << 16 | tag[2] << 8 | tag[3]) : 0, out _);

    steps.Add(log.UniqueKb);

    var glyphs = Enumerable.Range(0, 40).Select(i => (ushort)(3 + i * Math.Max(1, (typeface.GlyphCount - 4) / 40))).Where(g => g < typeface.GlyphCount).ToArray();

    using (var font = new SKFont(typeface, 32)) { font.GetGlyphWidths(glyphs); steps.Add(log.UniqueKb); foreach (var g in glyphs) font.GetGlyphPath(g)?.Dispose(); steps.Add(log.UniqueKb); }

    var (drawStream, first) = Draw(typeface, glyphs);
    steps.Add(log.UniqueKb);

    Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => Draw(typeface, glyphs, 20 + i));
    steps.Add(log.UniqueKb);

    string opened;
    using (var stream = typeface.OpenStream(out _)) opened = stream is null ? "none" : stream.GetMemoryBase() != IntPtr.Zero ? "memory" : "stream";

    using var data = SKData.Create(path);
    watch.Restart();
    var other = SKFontManager.Default.CreateTypeface(data, index);
    var createData = watch.Elapsed.TotalMicroseconds;
    var (drawData, second) = Draw(other, glyphs);

    Console.WriteLine($"{Path.GetFileName(path)}#{index} | {log.Length / 1024} | {string.Join(", ", steps)} | {log.Requested / 1024} | {log.Reads} | {log.Duplicates} | {log.Alive} | {opened} | {createStream:F0}/{createData:F0} | {drawStream:F0}/{drawData:F0} | {first.AsSpan().SequenceEqual(second)}");
    GC.KeepAlive(typeface);
}

static (double, byte[]) Draw(SKTypeface typeface, ushort[] glyphs, float size = 32)
{
    using var bitmap = new SKBitmap(new SKImageInfo(1600, 80, SKColorType.Bgra8888, SKAlphaType.Premul));
    using var canvas = new SKCanvas(bitmap);
    using var font = new SKFont(typeface, size) { Edging = SKFontEdging.Antialias, Subpixel = true };
    using var paint = new SKPaint { Color = SKColors.Black };
    using var builder = new SKTextBlobBuilder();
    builder.AddPositionedRun(glyphs, font, glyphs.Select((_, i) => new SKPoint(4 + i * 38, 50)).ToArray());
    using var blob = builder.Build();
    canvas.Clear(SKColors.White);
    var watch = Stopwatch.StartNew();
    canvas.DrawText(blob, 0, 0, paint);
    canvas.Flush();
    return (watch.Elapsed.TotalMicroseconds, bitmap.Bytes);
}

static string[] Defaults() => OperatingSystem.IsWindows()
    ? [@"C:\Windows\Fonts\arial.ttf", @"C:\Windows\Fonts\msyh.ttc", @"C:\Windows\Fonts\msyh.ttc|1", @"C:\Windows\Fonts\seguiemj.ttf", @"C:\Windows\Fonts\bahnschrift.ttf"]
    : OperatingSystem.IsMacOS()
        ? ["/System/Library/Fonts/Supplemental/Arial.ttf", "/System/Library/Fonts/PingFang.ttc", "/System/Library/Fonts/Hiragino Sans GB.ttc", "/System/Library/Fonts/Apple Color Emoji.ttc", "/System/Library/Fonts/SFNS.ttf", "/System/Library/Fonts/Helvetica.ttc|1"]
        : Directory.Exists("/usr/share/fonts") ? Directory.GetFiles("/usr/share/fonts", "*.?t?", SearchOption.AllDirectories).OrderByDescending(x => new FileInfo(x).Length).Take(6).ToArray() : [];

}

sealed class ReadLog(string path)
{
    private readonly byte[] _pages = new byte[(new FileInfo(path).Length + 1023) / 1024];
    public readonly byte[] Bytes = File.ReadAllBytes(path);
    public long Length => Bytes.Length;
    public long Requested; public int Reads, Duplicates, Alive;
    public long UniqueKb => _pages.Count(x => x != 0);

    public void Record(long offset, long count)
    {
        if (count <= 0) return;
        Interlocked.Add(ref Requested, count); Interlocked.Increment(ref Reads);
        for (var i = offset / 1024; i <= (offset + count - 1) / 1024; i++) _pages[i] = 1;
    }
}

sealed class RecordingStream : SKAbstractManagedStream
{
    private readonly ReadLog _log;
    private long _position;

    public RecordingStream(ReadLog log, long position = 0) : base(true) { _log = log; _position = position; Interlocked.Increment(ref log.Alive); }

    protected override void DisposeNative() { Interlocked.Decrement(ref _log.Alive); base.DisposeNative(); }

    protected override IntPtr OnRead(IntPtr buffer, IntPtr size)
    {
        var count = Math.Min((long)size, _log.Length - _position);
        if (count <= 0) return 0;
        if (buffer != IntPtr.Zero) { System.Runtime.InteropServices.Marshal.Copy(_log.Bytes, (int)_position, buffer, (int)count); _log.Record(_position, count); }
        _position += count;
        return (IntPtr)count;
    }

    protected override IntPtr OnPeek(IntPtr buffer, IntPtr size)
    {
        var position = _position; var read = OnRead(buffer, size); _position = position; return read;
    }

    protected override bool OnIsAtEnd() => _position >= _log.Length;
    protected override bool OnHasPosition() => true;
    protected override bool OnHasLength() => true;
    protected override bool OnRewind() { _position = 0; return true; }
    protected override IntPtr OnGetPosition() => (IntPtr)_position;
    protected override IntPtr OnGetLength() => (IntPtr)_log.Length;
    protected override bool OnSeek(IntPtr position) { _position = Math.Clamp((long)position, 0, _log.Length); return true; }
    protected override bool OnMove(int offset) => OnSeek((IntPtr)(_position + offset));
    protected override IntPtr OnCreateNew() { Interlocked.Increment(ref _log.Duplicates); return Hand(new RecordingStream(_log)); }
    protected override IntPtr OnDuplicate() { Interlocked.Increment(ref _log.Duplicates); return Hand(new RecordingStream(_log)); }
    protected override IntPtr OnFork() { Interlocked.Increment(ref _log.Duplicates); return Hand(new RecordingStream(_log, _position)); }

    private static IntPtr Hand(RecordingStream stream) { stream.OwnsHandleFalse(); return stream.Handle; }
    private void OwnsHandleFalse() { s_keep.Add(this); GC.SuppressFinalize(this); }
    private static readonly System.Collections.Concurrent.ConcurrentBag<object> s_keep = new();
}
