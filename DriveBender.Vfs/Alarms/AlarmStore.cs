using System.Text.Json;
using System.Text.Json.Serialization;
using DivisonM.Vfs.History;

namespace DivisonM.Vfs.Alarms;

/// <summary>Keeps the alarms of one pool beside its history. Several processes may change them: each change starts from what is on disk.</summary>
public sealed class AlarmStore(IHostEnvironment host, string directory) {

  public static AlarmStore Of(IHostEnvironment host, Guid poolId) => new(host, PoolHistory.DirectoryOf(host.ConfigRoot, poolId));

  private const int _VERSION = 1;

  private static readonly JsonSerializerOptions _JSON = new() {
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    IgnoreReadOnlyProperties = true,
    Converters = { new JsonStringEnumConverter() },
  };

  private sealed record Content(int Version, AlarmBook? Book);

  private readonly Lock _lock = new();
  private (DateTime Written, long Length) _stamp;
  private AlarmBook _known = new();

  private string _Path => Path.Combine(directory, "alarms.json");

  /// <summary>The book as it is on disk; read again only when the file is another one.</summary>
  public AlarmBook Read() {
    lock (this._lock) {
      var file = new FileInfo(this._Path);
      if (!file.Exists)
        return this._known = new();

      var stamp = (file.LastWriteTimeUtc, file.Length);
      if (stamp == this._stamp)
        return this._known;

      this._known = this._Load();
      this._stamp = stamp;
      return this._known;
    }
  }

  /// <exception cref="IOException">It could not be written.</exception>
  /// <returns>Whether anything changed.</returns>
  public bool Update(Func<AlarmBook, AlarmBook> change) {
    using var gate = WriterGate.Enter(directory);
    var before = this._Load();
    var after = change(before);
    if (ReferenceEquals(before, after))
      return false;

    host.WriteAllTextAtomic(this._Path, JsonSerializer.Serialize(new Content(_VERSION, after), _JSON));
    lock (this._lock)
      this._stamp = default; // two writes can fall into one tick of the clock
    return true;
  }

  private AlarmBook _Load() {
    if (!File.Exists(this._Path))
      return new();

    Content? content;
    try {
      content = JsonSerializer.Deserialize<Content>(host.ReadAllText(this._Path), _JSON);
    } catch (JsonException e) {
      DriveBender.Logger($"[Warning]the alarms in {directory} are damaged and begin anew: {e.Message}");
      return new();
    }

    return content is { Version: > _VERSION }
      ? throw new IOException("the alarms were written by a later version")
      : content?.Book ?? new();
  }
}
