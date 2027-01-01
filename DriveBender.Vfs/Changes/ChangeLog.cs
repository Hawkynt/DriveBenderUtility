using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using DivisonM.Vfs.History;

namespace DivisonM.Vfs.Changes;

/// <summary>
/// The newest changes of one pool, a line each, in files beside its history. Any process may append, one at
/// a time; a line torn by a crash costs that entry only.
/// </summary>
public sealed class ChangeLog(string directory, int bytesPerFile = 1 << 20, int files = 8) {

  private const string _ENDING = ".changes.jsonl";
  private const int _MAX_TEXT = 1000;
  private const byte _NEWLINE = (byte)'\n';

  private static readonly JsonSerializerOptions _JSON = new() {
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    Converters = { new JsonStringEnumConverter() },
  };

  // short names: they are in every line
  private sealed record Line(DateTime T, ChangeKind K, string? W, string? O, string? N, string? M, Guid? I, ChangedBy B, string? A);

  public static ChangeLog Of(string configRoot, Guid poolId) => new(PoolHistory.DirectoryOf(configRoot, poolId));

  public void Append(IEnumerable<PoolChange> changes) {
    using var gate = WriterGate.Enter(directory);
    foreach (var change in changes)
      this._Append([.. JsonSerializer.SerializeToUtf8Bytes(_ToLine(change), _JSON), _NEWLINE]);
  }

  private void _Append(byte[] line) {
    var kept = this._Files();
    var path = kept.Count > 0 ? kept[^1].Path : null;
    if (path == null || new FileInfo(path).Length + line.Length > bytesPerFile) {
      foreach (var (_, old) in kept.Take(kept.Count - files + 1))
        File.Delete(old);

      path = Path.Combine(directory, $"{(kept.Count > 0 ? kept[^1].Number + 1 : 1):D8}{_ENDING}");
    }

    using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
    var end = stream.Length;
    if (end > 0) {
      stream.Seek(-1, SeekOrigin.End);
      if (stream.ReadByte() != _NEWLINE)
        line = [_NEWLINE, .. line]; // a torn end must not take this entry along
    }

    try {
      stream.Write(line);
      stream.Flush(true);
    } catch (IOException) {
      stream.SetLength(end);
      throw;
    }
  }

  /// <summary>Every intact entry, the newest first.</summary>
  public IEnumerable<PoolChange> Newest() {
    foreach (var (_, path) in this._Files().AsEnumerable().Reverse()) {
      string[] lines;
      try {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        lines = reader.ReadToEnd().Split('\n');
      } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) {
        continue; // dropped meanwhile
      }

      foreach (var line in lines.AsEnumerable().Reverse())
        if (_Parse(line) is { } change)
          yield return change;
    }
  }

  private static PoolChange? _Parse(string line) {
    if (line.Length == 0)
      return null;

    try {
      return JsonSerializer.Deserialize<Line>(line, _JSON) is { } l && l.T != default ? new(l.T, new(l.K, l.W, l.O, l.N, l.M, l.I), new(l.B, l.A)) : null;
    } catch (JsonException) {
      return null; // torn, or a kind of a later version
    }
  }

  private static Line _ToLine(PoolChange change) {
    var (kind, what, old, now, member, id) = change.Note;
    return new(change.Utc, kind, Short(what), Short(old), Short(now), Short(member), id, change.Actor.By, Short(change.Actor.Account));

    static string? Short(string? text) => text?.Length > _MAX_TEXT ? text[..(char.IsHighSurrogate(text[_MAX_TEXT - 1]) ? _MAX_TEXT - 1 : _MAX_TEXT)] + "…" : text;
  }

  private List<(long Number, string Path)> _Files() => !Directory.Exists(directory) ? [] : [.. Directory.EnumerateFiles(directory, "*" + _ENDING)
    .Select(path => (Number: long.TryParse(Path.GetFileName(path)[..^_ENDING.Length], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1, path))
    .Where(f => f.Number >= 0)
    .OrderBy(f => f.Number)];
}

/// <summary>Writes what one actor changes into the logs of the pools. Never throws: a log that cannot be written costs only its entry.</summary>
public sealed class ChangeRecorder(string configRoot, Actor actor, Func<DateTime>? clock = null) {

  public ChangeRecorder By(Actor other) => new(configRoot, other, clock);

  public void Record(Guid poolId, params IReadOnlyCollection<ChangeNote> notes) {
    if (notes.Count == 0)
      return;

    try {
      var now = clock?.Invoke() ?? DateTime.UtcNow;
      ChangeLog.Of(configRoot, poolId).Append(notes.Select(n => new PoolChange(now, n, actor)));
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]a change of pool {poolId} could not be logged: {e.Message}");
    }
  }
}
