using System.Globalization;

namespace DivisonM.Vfs.History;

/// <summary>
/// The files of one level: append-only segments, the oldest deleted when a new one starts (SAFE-HISTORY).
/// One writer; readers may look at any time. After a failed <see cref="Append"/> make a new ring: opening
/// is what cuts off a torn end.
/// </summary>
public sealed class SegmentRing {

  private const byte _VERSION = 1;
  private static ReadOnlySpan<byte> _Header => [(byte)'D', (byte)'B', (byte)'H', (byte)'I', (byte)'S', (byte)'T', _VERSION, 0];
  public const int HeaderLength = 8;

  private readonly string _directory;
  private readonly HistoryLevel _level;
  private string? _path;
  private long _number, _length;
  private int _frames;

  public SegmentRing(string directory, HistoryLevel level) {
    (this._directory, this._level) = (directory, level);
    if (_Segments(directory, level) is not [.., var last])
      return;

    this._number = last.Number;
    var bytes = _ReadFile(last.Path);
    if (bytes == null || !_IsOurs(bytes))
      return; // damaged, or written by a later version: it stays, and a new one starts

    var end = HeaderLength;
    while (HistoryCodec.TryNext(bytes, ref end, out _, out var time)) {
      ++this._frames;
      this.LastTime = time;
    }

    if (end < bytes.Length)
      using (var stream = _OpenForWriting(last.Path))
        stream.SetLength(end);

    (this._path, this._length) = (last.Path, end);
  }

  /// <summary>The time of the newest frame in the segment being written.</summary>
  public long? LastTime { get; private set; }

  /// <param name="toDisk">Waits until the disk has it; otherwise a power cut can take it, though not the end of the process.</param>
  public void Append(HistoryFrame frame, bool toDisk) {
    var bytes = HistoryCodec.Encode(frame);
    var full = this._frames >= this._level.FramesPerSegment || this._length + bytes.Length > this._level.MaxBytes / this._level.Segments;
    if (this._path == null || full || frame.Time < this.LastTime || !this._IsAsLeft())
      this._StartSegment(bytes);
    else
      using (var stream = _OpenForWriting(this._path)) {
        stream.Seek(0, SeekOrigin.End);
        stream.Write(bytes);
        stream.Flush(toDisk);
        this._length += bytes.Length;
      }

    ++this._frames;
    this.LastTime = frame.Time;
  }

  private bool _IsAsLeft() => new FileInfo(this._path!) is { Exists: true } file && file.Length == this._length;

  private void _StartSegment(ReadOnlySpan<byte> firstFrame) {
    Directory.CreateDirectory(this._directory);
    var kept = _Segments(this._directory, this._level);
    foreach (var (_, path) in kept.Take(kept.Count - this._level.Segments + 1))
      File.Delete(path);

    this._path = null;
    var next = Path.Combine(this._directory, $"{++this._number:D8}.{this._level.Name}.hist");
    using (var stream = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) {
      stream.Write([.. _Header, .. firstFrame]);
      stream.Flush(true);
    }

    (this._path, this._length, this._frames) = (next, HeaderLength + firstFrame.Length, 0);
  }

  /// <summary>Every intact frame between the two times, in the order it was written.</summary>
  public static IEnumerable<HistoryFrame> ReadAll(string directory, HistoryLevel level, long from = long.MinValue, long to = long.MaxValue)
    => _Segments(directory, level).SelectMany(s => _Frames(s.Path, from, to));

  /// <summary>The time of the first intact frame that is kept.</summary>
  public static long? FirstTime(string directory, HistoryLevel level) {
    foreach (var (_, path) in _Segments(directory, level)) {
      var offset = HeaderLength;
      if (_ReadFile(path) is { } bytes && _IsOurs(bytes) && HistoryCodec.TryNext(bytes, ref offset, out _, out var time))
        return time;
    }

    return null;
  }

  /// <summary>The newest frames not older than <paramref name="since"/>, oldest first; a clock set back ends them.</summary>
  public static IReadOnlyList<HistoryFrame> ReadNewest(string directory, HistoryLevel level, long since) {
    var found = new List<HistoryFrame>();
    foreach (var (_, path) in _Segments(directory, level).AsEnumerable().Reverse())
      foreach (var frame in _Frames(path, long.MinValue, long.MaxValue).AsEnumerable().Reverse()) {
        if (frame.Time < since || (found.Count > 0 && frame.Time > found[^1].Time)) {
          found.Reverse();
          return found;
        }

        found.Add(frame);
      }

    found.Reverse();
    return found;
  }

  private static List<HistoryFrame> _Frames(string path, long from, long to) {
    var frames = new List<HistoryFrame>();
    var bytes = _ReadFile(path);
    if (bytes == null || !_IsOurs(bytes))
      return frames;

    var offset = HeaderLength;
    while (HistoryCodec.TryNext(bytes, ref offset, out var payload, out var time))
      if (time >= from && time <= to)
        frames.Add(HistoryCodec.Decode(payload));

    return frames;
  }

  private static bool _IsOurs(ReadOnlySpan<byte> bytes) => bytes.StartsWith(_Header);

  private static List<(long Number, string Path)> _Segments(string directory, HistoryLevel level) {
    var ending = $".{level.Name}.hist";
    if (!Directory.Exists(directory))
      return [];

    return [.. Directory.EnumerateFiles(directory, "*" + ending)
      .Select(path => (Number: long.TryParse(Path.GetFileName(path)[..^ending.Length], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1, path))
      .Where(s => s.Number >= 0)
      .OrderBy(s => s.Number)];
  }

  private static FileStream _OpenForWriting(string path) => new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

  /// <summary>The file as it is right now, or null when the ring has dropped it meanwhile.</summary>
  private static byte[]? _ReadFile(string path) {
    try {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      var bytes = new byte[stream.Length];
      return bytes[..stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)];
    } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) {
      return null;
    }
  }
}
