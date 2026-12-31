namespace DivisonM.Vfs.Engine;

/// <summary>
/// Which copies missed a write (SAFE-OFFLINE): while a member is away the pool goes on writing to the
/// others, so the copy it comes back with is an older version of the file — known to be, because the
/// engine watched it miss the write. Until that copy is replaced it is not a copy of the file.
///
/// Nothing else can tell. The stale copy exists, so a count of copies finds the file whole; and the
/// first write after the return gives a copy that missed an earlier one the newest timestamp, so
/// "newest wins" may crown the copy that lacks an acknowledged write.
///
/// In memory only: a stale copy is never written to, so after a remount its age does tell.
/// </summary>
public sealed class MissedWrites {

  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Guid[]> _byPath = new(PoolPaths.PathComparer);
  private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _away = new();

  /// <summary>The members seen offline whose return has not been dealt with yet.</summary>
  public IEnumerable<Guid> Away => this._away.IsEmpty ? [] : this._away.Keys;

  public bool IsEmpty => this._byPath.IsEmpty;

  public bool IsAway(Guid memberId) => !this._away.IsEmpty && this._away.ContainsKey(memberId);

  /// <summary>From here until <see cref="Returned"/> every write counts as missed by this member.</summary>
  public void WentAway(Guid memberId) => this._away.TryAdd(memberId, 0);

  /// <summary>The member is back and every cached copy list that left it out is gone.</summary>
  public void Returned(Guid memberId) => this._away.TryRemove(memberId, out _);

  /// <summary>Records that the member's copy of the file, if it has one, lacks a write.</summary>
  public void Add(string path, Guid memberId)
    => this._byPath.AddOrUpdate(path, static (_, id) => [id], static (_, known, id) => known.Contains(id) ? known : [.. known, id], memberId);

  /// <summary>The members whose copy of the file is stale.</summary>
  public IReadOnlyList<Guid> Of(string path) => this._byPath.TryGetValue(path, out var members) ? members : [];

  public bool Contains(string path, Guid memberId) => !this._byPath.IsEmpty && this._byPath.TryGetValue(path, out var members) && members.Contains(memberId);

  /// <summary>The member's stale copy is gone, or was replaced whole.</summary>
  public void Remove(string path, Guid memberId) {
    while (this._byPath.TryGetValue(path, out var members)) {
      var left = Array.FindAll(members, m => m != memberId);
      if (left.Length == members.Length)
        return;

      if (left.Length == 0
        ? this._byPath.TryRemove(new KeyValuePair<string, Guid[]>(path, members))
        : this._byPath.TryUpdate(path, left, members))
        return;
    }
  }

  /// <summary>A file took another name; what its stale copies missed follows it.</summary>
  public void Rename(string from, string to) {
    if (this._byPath.TryRemove(from, out var members))
      foreach (var member in members)
        this.Add(to, member);
  }

  /// <summary>A folder took another name, and every file below it with it.</summary>
  public void RenameSubtree(string from, string to) {
    var prefix = from + "/";
    foreach (var path in this._byPath.Keys.Where(k => k.StartsWith(prefix, PoolPaths.PathComparison)).ToArray())
      this.Rename(path, to + "/" + path[prefix.Length..]);
  }

}
