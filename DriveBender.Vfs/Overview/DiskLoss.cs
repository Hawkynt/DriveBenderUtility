namespace DivisonM.Vfs.Overview;

/// <summary>What placement knows about a member, and how fast it was seen to be.</summary>
/// <param name="TakesCopies">Its role lets the healer put a copy there.</param>
/// <param name="ReadRate">Bytes per second of its fastest minute, capped by its limits; null when never measured.</param>
public sealed record MemberCapacity(Guid Id, bool TakesCopies, double? ReadRate, double? WriteRate);

/// <summary>The answer to "what if this disk fails" (FR-UI-LOSS).</summary>
/// <param name="Lost">Files that would have no copy left in reach.</param>
/// <param name="LeftOnOneDisk">Files the loss would leave on a single disk.</param>
/// <param name="ToCopy">Copies to make, and their bytes, until every file that is still there is protected again.</param>
/// <param name="WithoutRoom">Bytes of these that fit nowhere.</param>
/// <param name="NoOtherDisk">Some of them have no disk to go to at all, whatever its space.</param>
/// <param name="SecondsAtLeast">How long the copying takes at least; null when it does not fit or a disk's speed is not known.</param>
/// <param name="LostNames">The first of the files that would be lost.</param>
public sealed record LossAnswer(FileSum Lost, FileSum LeftOnOneDisk, FileSum ToCopy, long WithoutRoom, bool NoOtherDisk, double? SecondsAtLeast, IReadOnlyList<NamedFile> LostNames);

/// <summary>Works out what the loss of a disk would mean, from the last copy count and by the rules the healer places copies by.</summary>
public static class DiskLoss {

  /// <summary>The healer rests a second after this many files.</summary>
  private const int _FILES_PER_SECOND = 16;

  /// <summary>Into how many portions the files of a class are cut: the healer takes them in the order of the folders, mixed.</summary>
  private const int _PORTIONS = 128;

  private sealed record Owed(CopyClass Class, IReadOnlyList<Guid> Holders, int Copies);

  /// <param name="offline">Members already out of reach.</param>
  /// <param name="freeOnDisk">Free bytes of each disk less the reserves on it.</param>
  public static LossAnswer Of(string disk, CopyCount count, IReadOnlySet<Guid> offline, IReadOnlyList<MemberCapacity> members, IReadOnlyDictionary<string, long> freeOnDisk) {
    FileSum lost = default, left = default, toCopy = default;
    var owed = new List<Owed>();
    foreach (var c in count.Classes) {
      Guid[] before = [.. c.Members.Where(m => !offline.Contains(m))];
      Guid[] after = [.. before.Where(m => !Same(count.DiskOf(m), disk))];
      var sum = new FileSum(c.Files, c.Bytes);
      if (before.Length == 0)
        continue; // out of reach already

      if (after.Length == 0) {
        lost += sum;
        continue;
      }

      if (after.Length < before.Length && after.Select(count.DiskOf).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
        left += sum;

      var missing = c.Level - count.CopiesOn(after);
      if (missing <= 0)
        continue;

      toCopy += new FileSum(c.Files * missing, c.Bytes * missing);
      owed.Add(new(c, after, missing));
    }

    var candidates = members.Where(m => m.TakesCopies && !offline.Contains(m.Id) && !Same(count.DiskOf(m.Id), disk)).ToArray();
    var (withoutRoom, noOtherDisk, targets) = _Place(count, owed, candidates, freeOnDisk);
    return new(lost, left, toCopy, withoutRoom, noOtherDisk,
      withoutRoom > 0 || noOtherDisk ? null : _Seconds(toCopy, owed, targets, members),
      [.. count.OnOneDisk.Where(f => f.Members.Any(m => !offline.Contains(m)) && f.Members.All(m => offline.Contains(m) || Same(count.DiskOf(m), disk)))]);
  }

  private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

  private static double? _Seconds(FileSum toCopy, List<Owed> owed, IReadOnlySet<Guid> targets, IReadOnlyList<MemberCapacity> members) {
    if (toCopy.Files == 0)
      return 0;

    var sources = owed.SelectMany(o => o.Holders).ToHashSet();
    double?[] rates = [
      .. members.Where(m => sources.Contains(m.Id)).Select(m => m.ReadRate),
      .. members.Where(m => targets.Contains(m.Id)).Select(m => m.WriteRate),
    ];
    return rates.Length == 0 || rates.Any(r => r is not > 0)
      ? null
      : toCopy.Bytes / rates.Min()!.Value + toCopy.Files / _FILES_PER_SECOND;
  }

  /// <summary>Puts the copies where the healer would: on a disk without one, the one with the most room first.</summary>
  private static (long WithoutRoom, bool NoOtherDisk, IReadOnlySet<Guid> Targets) _Place(CopyCount count, List<Owed> owed, MemberCapacity[] candidates, IReadOnlyDictionary<string, long> freeOnDisk) {
    var free = new Dictionary<string, long>(freeOnDisk, StringComparer.OrdinalIgnoreCase);
    var targets = new HashSet<Guid>();
    var withoutRoom = 0L;
    var noOtherDisk = false;
    for (var portion = 0; portion < _PORTIONS; ++portion)
      foreach (var (c, holders, copies) in owed) {
        var (bytes, fileSize) = _Portion(c, portion);
        if (bytes < 0)
          continue;

        var occupied = new HashSet<Guid>(holders);
        for (var copy = 0; copy < copies; ++copy) {
          var taken = new List<Guid>();
          var rest = bytes;
          do {
            var target = _Target(count, candidates, occupied, free);
            if (target == null) {
              withoutRoom += rest;
              noOtherDisk = true;
              break;
            }

            var disk = count.DiskOf(target.Value);
            var room = free.GetValueOrDefault(disk);
            if (room < fileSize) {
              withoutRoom += rest;
              break;
            }

            var part = fileSize == 0 ? rest : Math.Min(rest, room / fileSize * fileSize);
            free[disk] = room - part;
            rest -= part;
            targets.Add(target.Value);
            taken.Add(target.Value);
          } while (rest > 0);

          occupied.UnionWith(taken);
        }
      }

    return (withoutRoom, noOtherDisk, targets);
  }

  /// <summary>The bytes of one portion and the size of a file in it: the largest file is one of its own, as it has to fit whole.</summary>
  private static (long Bytes, long FileSize) _Portion(CopyClass c, int portion) {
    if (portion == 0)
      return (c.Largest, c.Largest);

    var portions = Math.Min(c.Files, _PORTIONS) - 1;
    if (portion > portions)
      return (-1, 0);

    var others = Math.Max(0, c.Bytes - c.Largest);
    var bytes = others / portions + (portion == portions ? others % portions : 0);
    return (bytes, Math.Min(bytes, (others + c.Files - 2) / (c.Files - 1)));
  }

  private static Guid? _Target(CopyCount count, MemberCapacity[] candidates, HashSet<Guid> occupied, Dictionary<string, long> free) {
    var disks = occupied.Select(count.DiskOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var possible = candidates.Where(m => !disks.Contains(count.DiskOf(m.Id))).ToArray();
    if (possible.Length == 0 && count.AllowSameDisk)
      possible = [.. candidates.Where(m => !occupied.Contains(m.Id))];

    return possible.Length == 0 ? null : possible.MaxBy(m => free.GetValueOrDefault(count.DiskOf(m.Id)))!.Id;
  }
}
