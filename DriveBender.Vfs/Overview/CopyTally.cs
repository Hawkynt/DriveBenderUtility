namespace DivisonM.Vfs.Overview;

/// <summary>
/// Adds up a walk over a pool, file by file, into a <see cref="CopyCount"/>. Its memory grows with the
/// combinations of members and with the capped lists, not with the files.
/// </summary>
public sealed class CopyTally {

  private sealed class Sum {
    public long Files, Bytes, Largest;
  }

  private readonly record struct Key(string Members, int Level);

  private readonly CopyCount _frame; // answers what a set of members is worth
  private readonly Dictionary<Key, (Guid[] Members, Sum Sum)> _classes = [];
  private readonly List<NamedFile> _short = [], _onOneDisk = [];
  private readonly Dictionary<string, int> _namesOnDisk = new(StringComparer.OrdinalIgnoreCase);
  private readonly List<CopyClass> _unreachable = [];
  private readonly Dictionary<string, (int Class, NamedFile File)> _unreachableNames = new(PoolPaths.PathComparer);
  private FileSum _beingWritten;

  /// <param name="before">
  /// The count before this one. Files that were only on members now offline cannot be listed, so they are
  /// taken from it (FR-UI-PROTECT); a member that has left the pool takes its files out of the count.
  /// </param>
  public CopyTally(IReadOnlyList<CountedMember> members, bool allowSameDisk, CopyCount? before = null) {
    this._frame = new() { Utc = default, Members = members, Classes = [], AllowSameDisk = allowSameDisk };
    if (before == null)
      return;

    var offline = members.Where(m => !m.Online).Select(m => m.Id).ToHashSet();
    if (offline.Count == 0)
      return;

    foreach (var c in before.Classes) {
      var held = c.Members.Where(id => members.Any(m => m.Id == id)).ToArray();
      if (held.Length == 0 || !held.All(offline.Contains))
        continue;

      this._unreachable.Add(c with { Members = held });
    }

    foreach (var file in before.OnOneDisk.Concat(before.Short).DistinctBy(f => f.Path, PoolPaths.PathComparer)) {
      var index = this._unreachable.FindIndex(u => u.Level == file.Level && u.Members.SequenceEqual(file.Members.Where(id => members.Any(m => m.Id == id))));
      if (index >= 0)
        this._unreachableNames.TryAdd(file.Path, (index, file));
    }
  }

  /// <summary>Whether another file with too few copies would still be named.</summary>
  public bool HasRoomForNames => this._short.Count < CopyCount.MaxShortNames;

  public int CopiesOn(IEnumerable<Guid> members) => this._frame.CopiesOn(members);

  /// <summary>A file that is being written: its copies are not finished, so it is neither whole nor short.</summary>
  public void AddBeingWritten(string path, long bytes) {
    this._Found(path);
    this._beingWritten += new FileSum(1, bytes);
  }

  /// <param name="holders">The members with a current copy, at least one.</param>
  /// <param name="level">The copies its folder asks for.</param>
  public void Add(string path, long bytes, IEnumerable<Guid> holders, int level) {
    this._Found(path);
    Guid[] members = [.. holders.Distinct().Order()];
    var key = new Key(string.Join(',', members), level);
    if (!this._classes.TryGetValue(key, out var found))
      this._classes.Add(key, found = (members, new()));

    ++found.Sum.Files;
    found.Sum.Bytes += bytes;
    found.Sum.Largest = Math.Max(found.Sum.Largest, bytes);

    if (this._short.Count < CopyCount.MaxShortNames && this._frame.CopiesOn(members) < level)
      this._short.Add(new(path, bytes, found.Members, level));

    var disk = this._frame.DiskOf(members[0]);
    if (members.Any(m => !this._frame.DiskOf(m).Equals(disk, StringComparison.OrdinalIgnoreCase)))
      return;

    var names = this._namesOnDisk.GetValueOrDefault(disk);
    if (names >= CopyCount.MaxNamesPerDisk)
      return;

    this._namesOnDisk[disk] = names + 1;
    this._onOneDisk.Add(new(path, bytes, found.Members, level));
  }

  /// <summary>A file thought out of reach was written anew under its name.</summary>
  private void _Found(string path) {
    if (this._unreachableNames.Count == 0 || !this._unreachableNames.Remove(path, out var known))
      return;

    var c = this._unreachable[known.Class];
    this._unreachable[known.Class] = c with { Files = Math.Max(0, c.Files - 1), Bytes = Math.Max(0, c.Bytes - known.File.Bytes) };
  }

  public CopyCount Finish(DateTime utc, double seconds) {
    // those out of reach first: they are what cannot be repaired from what is here
    var lost = this._unreachableNames.Values.Select(f => f.File).ToArray();
    return this._frame with {
      Utc = utc,
      Seconds = seconds,
      Classes = [
        .. this._classes.Select(c => new CopyClass(c.Value.Members, c.Key.Level, c.Value.Sum.Files, c.Value.Sum.Bytes, c.Value.Sum.Largest)),
        .. this._unreachable.Where(c => c.Files > 0),
      ],
      BeingWritten = this._beingWritten,
      Short = [.. lost.Concat(this._short).Take(CopyCount.MaxShortNames)],
      OnOneDisk = [.. lost, .. this._onOneDisk],
    };
  }
}
