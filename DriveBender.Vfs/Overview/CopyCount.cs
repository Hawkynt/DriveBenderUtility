namespace DivisonM.Vfs.Overview;

/// <summary>A member as the overview sees it, and the physical disk it lives on (its failure domain, SAFE-PHYS).</summary>
public sealed record CountedMember(Guid Id, string Disk, bool Online);

/// <summary>Files that share the members holding their current copies and the number of copies their folder asks for.</summary>
/// <param name="Members">Sorted, so equal sets are equal keys; empty when only a former count knew the files.</param>
/// <param name="Largest">Bytes of the largest file: it has to fit somewhere whole.</param>
public sealed record CopyClass(IReadOnlyList<Guid> Members, int Level, long Files, long Bytes, long Largest);

/// <summary>One file by name, for the lists.</summary>
public sealed record NamedFile(string Path, long Bytes, IReadOnlyList<Guid> Members, int Level);

/// <summary>Files and their bytes.</summary>
public readonly record struct FileSum(long Files, long Bytes) {
  public static FileSum operator +(FileSum a, FileSum b) => new(a.Files + b.Files, a.Bytes + b.Bytes);
}

/// <summary>How many files have the copies their folder asks for (FR-UI-PROTECT).</summary>
public readonly record struct Protection(FileSum Protected, FileSum TooFew, FileSum Unreachable, FileSum BeingWritten);

/// <summary>
/// What one walk over a pool found out about its copies: the base of the protection and of the answer to
/// "what if this disk fails". A class whose members are all offline was taken over from the count before.
/// </summary>
public sealed record CopyCount {

  /// <summary>Names kept of the files with too few copies or none in reach.</summary>
  public const int MaxShortNames = 10_000;

  /// <summary>Names kept per disk of the files that are on that disk only.</summary>
  public const int MaxNamesPerDisk = 1_000;

  public required DateTime Utc { get; init; }
  public double Seconds { get; init; }

  /// <summary>Copies on one disk count as several (<c>placement.shadowNeverSamePhysical</c> is off).</summary>
  public bool AllowSameDisk { get; init; }

  public required IReadOnlyList<CountedMember> Members { get; init; }
  public required IReadOnlyList<CopyClass> Classes { get; init; }
  public FileSum BeingWritten { get; init; }

  /// <summary>The first files with too few copies or none in reach.</summary>
  public IReadOnlyList<NamedFile> Short { get; init; } = [];

  /// <summary>The first files of each disk that are on no other.</summary>
  public IReadOnlyList<NamedFile> OnOneDisk { get; init; } = [];

  public string DiskOf(Guid member) => this.Members.FirstOrDefault(m => m.Id == member)?.Disk ?? member.ToString();

  /// <summary>How many copies a set of members is worth.</summary>
  public int CopiesOn(IEnumerable<Guid> members)
    => this.AllowSameDisk ? members.Distinct().Count() : members.Select(this.DiskOf).Distinct(StringComparer.OrdinalIgnoreCase).Count();

  /// <param name="offline">Members known to have gone since the count; null for those it saw offline itself.</param>
  public Protection Protection(IReadOnlySet<Guid>? offline = null) {
    offline ??= this.Members.Where(m => !m.Online).Select(m => m.Id).ToHashSet();
    FileSum whole = default, few = default, unreachable = default;
    foreach (var c in this.Classes) {
      var sum = new FileSum(c.Files, c.Bytes);
      var copies = this.CopiesOn(c.Members.Where(m => !offline.Contains(m)));
      if (copies == 0)
        unreachable += sum;
      else if (copies < c.Level)
        few += sum;
      else
        whole += sum;
    }

    return new(whole, few, unreachable, this.BeingWritten);
  }
}
