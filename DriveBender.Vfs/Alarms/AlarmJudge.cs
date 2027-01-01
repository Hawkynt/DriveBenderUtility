using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Overview;

namespace DivisonM.Vfs.Alarms;

/// <param name="Silence">How long ago it last answered.</param>
public sealed record SeenMember(Guid Id, string Name, TimeSpan Silence);

/// <param name="Id">Stays the same while the disk does: the first of its members.</param>
/// <param name="Reading">The last reading, null when there is none. A new reading is a new object.</param>
/// <param name="Trend">Null when it is not known.</param>
public sealed record SeenDisk(Guid Id, string Name, SmartStatus? Reading, TrendAnswer? Trend);

/// <summary>What the process of a mounted pool knows at one moment; null is "not known".</summary>
public sealed record Seen {
  public IReadOnlyList<SeenMember> Members { get; init; } = [];
  public IReadOnlyList<SeenDisk> Disks { get; init; } = [];

  /// <summary>As last counted in this mount.</summary>
  public Protection? Copies { get; init; }

  /// <summary>Copies are being made, or were since the last count.</summary>
  public bool RepairUnderWay { get; init; }

  public FillAnswer? Fill { get; init; }

  /// <summary>Damaged files that could not be repaired.</summary>
  public IReadOnlyCollection<string>? Damaged { get; init; }
}

/// <summary>Decides when an alarm begins and ends (the table of FR-UI-ALARMS). One for each mount: it remembers what it saw before.</summary>
public sealed class AlarmJudge {

  private static readonly TimeSpan _SILENT = TimeSpan.FromSeconds(10), _BACK = TimeSpan.FromSeconds(60), _HEARTBEAT = TimeSpan.FromSeconds(3);
  private const int _COOL = 50; // 5 °C below the limit of a warning
  private const int _SOON_DAYS = 30;
  private const double _NEARLY_FULL = 0.05, _FULL = 0.01, _MARGIN = 0.01;

  private readonly Dictionary<Guid, TimeSpan> _answersSince = [];
  private readonly Dictionary<Guid, (SmartStatus Last, int Better)> _readings = [];

  /// <param name="book">The alarms as they are: what ends one is often less than what begins it.</param>
  /// <param name="utc">The time for the entries.</param>
  /// <param name="elapsed">A steady clock for the waiting times.</param>
  public IReadOnlyList<Finding> Judge(Seen seen, AlarmBook book, DateTime utc, TimeSpan elapsed) {
    var found = new List<Finding>();
    foreach (var member in seen.Members)
      if (this._Silence(member, utc, elapsed) is { } finding)
        found.Add(finding);

    foreach (var disk in seen.Disks) {
      var subject = disk.Id.ToString();
      if (this._Health(disk, book.Open(AlarmKind.DiskHealth, subject)?.Level) is { } health)
        found.Add(health);
      if (disk.Trend is { Known: true } or { GetsWorse: true })
        found.Add(new(AlarmKind.DiskGetsWorse, subject, disk.Trend.GetsWorse ? AlarmLevel.Warning : null, disk.Name));
    }

    // a member that is no part of the pool any more, or a disk now known by another of its members
    var ids = seen.Members.Select(m => m.Id.ToString()).ToHashSet();
    var disks = seen.Disks.Select(d => d.Id.ToString()).ToHashSet();
    foreach (var alarm in book.Alarms.Where(a => a.IsOpen))
      if (alarm.Kind == AlarmKind.MemberOffline && !ids.Contains(alarm.Subject)
          || alarm.Kind is AlarmKind.DiskHealth or AlarmKind.DiskGetsWorse && !disks.Contains(alarm.Subject))
        found.Add(new(alarm.Kind, alarm.Subject, null));

    if (seen.Copies is { } copies) {
      found.Add(new(AlarmKind.Unreachable, "", copies.Unreachable.Files > 0 ? AlarmLevel.Critical : null, Facts: new(copies.Unreachable.Files, copies.Unreachable.Bytes)));
      if (copies.TooFew.Files == 0 || !seen.RepairUnderWay)
        found.Add(new(AlarmKind.TooFewCopies, "", copies.TooFew.Files > 0 ? AlarmLevel.Warning : null, Facts: new(copies.TooFew.Files, copies.TooFew.Bytes)));
    }

    if (seen.Fill is { Capacity: > 0 } fill)
      found.Add(new(AlarmKind.NearlyFull, "", _Fullness(fill, book.Open(AlarmKind.NearlyFull, "")?.Level, utc), Facts: new(Bytes: fill.Room, Date: fill.Full)));

    if (seen.Damaged is { } damaged)
      found.Add(new(AlarmKind.RepairFailed, "", damaged.Count > 0 ? AlarmLevel.Critical : null, Facts: new(damaged.Count, Detail: damaged.Order(StringComparer.Ordinal).FirstOrDefault())));

    return found;
  }

  private Finding? _Silence(SeenMember member, DateTime utc, TimeSpan elapsed) {
    var subject = member.Id.ToString();
    if (member.Silence >= _HEARTBEAT) {
      this._answersSince.Remove(member.Id);
      return member.Silence >= _SILENT ? new(AlarmKind.MemberOffline, subject, AlarmLevel.Warning, member.Name, utc - member.Silence) : null;
    }

    this._answersSince.TryAdd(member.Id, elapsed);
    return elapsed - this._answersSince[member.Id] >= _BACK ? new(AlarmKind.MemberOffline, subject, null) : null;
  }

  private Finding? _Health(SeenDisk disk, AlarmLevel? open) {
    if (disk.Reading is not { Health: not DiskHealth.Unknown } reading)
      return null;

    var level = reading.Health switch { DiskHealth.Failing => AlarmLevel.Critical, DiskHealth.Warning => AlarmLevel.Warning, _ => (AlarmLevel?)null };
    var better = (level ?? 0) < (open ?? 0);
    var (last, count) = this._readings.GetValueOrDefault(disk.Id);
    if (!ReferenceEquals(last, reading))
      this._readings[disk.Id] = (reading, count = better && !(reading.TemperatureCelsius > _COOL) ? count + 1 : 0);

    return better && count < 2 ? null : new(AlarmKind.DiskHealth, disk.Id.ToString(), level, disk.Name, Facts: new(Detail: reading.Detail));
  }

  private static AlarmLevel? _Fullness(FillAnswer fill, AlarmLevel? open, DateTime utc) {
    var share = (double)fill.Room / fill.Capacity;
    return share < _FULL + (open == AlarmLevel.Critical ? _MARGIN : 0) ? AlarmLevel.Critical
      : share < _NEARLY_FULL + (open != null ? _MARGIN : 0) || fill.Full < utc.AddDays(_SOON_DAYS) ? AlarmLevel.Warning
      : null;
  }
}
