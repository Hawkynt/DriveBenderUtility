using System.Collections.Concurrent;

namespace DivisonM.Vfs.Engine;

/// <summary>
/// Files damaged on every copy beyond what their parity repairs, each with how its copies looked then: as
/// long as they look the same, nothing was repaired.
/// </summary>
public sealed class DamagedFiles {

  private const int _MAX = 1000;
  private readonly ConcurrentDictionary<string, string> _files = new(PoolPaths.PathComparer);

  public IReadOnlyCollection<string> Paths => [.. this._files.Keys];
  public IReadOnlyDictionary<string, string> Snapshot() => new SortedDictionary<string, string>(this._files.ToDictionary(), StringComparer.Ordinal);

  /// <returns>Whether it was not known before.</returns>
  internal bool Add(string normalized, string look) {
    if (this._files.TryAdd(normalized, look) is var added && !added)
      this._files[normalized] = look;
    if (added && this._files.Count > _MAX)
      this._files.TryRemove(normalized, out _);

    return added;
  }

  internal void Remove(string normalized) => this._files.TryRemove(normalized, out _);

  /// <summary>A file, or everything in a folder, has another name now.</summary>
  internal void Rename(string from, string to) {
    foreach (var (path, look) in this._files)
      if (PoolPaths.PathComparer.Equals(path, from) || path.Length > from.Length && path[from.Length] == '/' && PoolPaths.PathComparer.Equals(path[..from.Length], from)) {
        this._files.TryRemove(path, out _);
        this._files[to + path[from.Length..]] = look;
      }
  }
}
