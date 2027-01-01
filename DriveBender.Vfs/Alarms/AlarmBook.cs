namespace DivisonM.Vfs.Alarms;

/// <summary>What an alarm is about (FR-UI-ALARMS). The names are in the files: add, never rename.</summary>
public enum AlarmKind {
  Unreachable,
  MemberOffline,
  TooFewCopies,
  DiskHealth,
  DiskGetsWorse,
  NearlyFull,
  RepairFailed,
  Stopped,
}

public enum AlarmLevel {
  Warning = 1,
  Critical = 2,
}

/// <summary>What is behind an alarm, as far as it has numbers.</summary>
public sealed record AlarmFacts(long Files = 0, long Bytes = 0, DateTime? Date = null, string? Detail = null);

/// <summary>The state of one thing right now. What is not known has no finding.</summary>
/// <param name="Subject">Tells apart alarms of one kind: a member's id, or empty for the pool.</param>
/// <param name="Level">Null when all is well.</param>
/// <param name="Since">When it began, if that was before it was noticed.</param>
public sealed record Finding(AlarmKind Kind, string Subject, AlarmLevel? Level, string? Name = null, DateTime? Since = null, AlarmFacts? Facts = null);

public sealed record Alarm {
  public required long Id { get; init; }
  public required AlarmKind Kind { get; init; }
  public required string Subject { get; init; }
  public string? Name { get; init; }

  /// <summary>How bad it is, or was when it ended.</summary>
  public required AlarmLevel Level { get; init; }

  /// <summary>The first beginning.</summary>
  public required DateTime Began { get; init; }

  /// <summary>The latest beginning.</summary>
  public required DateTime BeganLast { get; init; }

  public DateTime? Ended { get; init; }
  public int Count { get; init; } = 1;
  public AlarmFacts Facts { get; init; } = new();
  public DateTime? Acknowledged { get; init; }
  public AlarmLevel? AcknowledgedLevel { get; init; }

  public bool IsOpen => this.Ended == null;

  /// <summary>Somebody has seen it at this level.</summary>
  public bool IsQuiet => this.Level <= this.AcknowledgedLevel;
}

/// <summary>The alarms of one pool: the open ones and the last ones that ended.</summary>
public sealed record AlarmBook {

  public const int MaxEnded = 1000;
  private static readonly TimeSpan _SAME = TimeSpan.FromHours(24);
  private static readonly TimeSpan _FACTS_PACE = TimeSpan.FromMinutes(1);

  /// <summary>The oldest first.</summary>
  public IReadOnlyList<Alarm> Alarms { get; init; } = [];

  public long LastId { get; init; }
  public DateTime FactsUtc { get; init; }

  /// <summary>
  /// Damaged files that could not be repaired, and how their copies looked then: what "repair failed" waits
  /// for. Kept here, as a mount begins without that knowledge.
  /// </summary>
  public IReadOnlyDictionary<string, string> Damaged { get; init; } = new Dictionary<string, string>();

  public Alarm? Open(AlarmKind kind, string subject) => this.Alarms.FirstOrDefault(a => a.IsOpen && a.Kind == kind && a.Subject == subject);

  /// <summary>The book after what was found; the same one when nothing changed. Numbers that merely move are taken over once a minute.</summary>
  public AlarmBook With(IEnumerable<Finding> findings, DateTime now) {
    var alarms = this.Alarms.ToList();
    var (lastId, changed, moved) = (this.LastId, false, false);
    foreach (var finding in findings) {
      var at = alarms.FindLastIndex(a => a.Kind == finding.Kind && a.Subject == finding.Subject);
      var last = at < 0 ? null : alarms[at];
      if (finding.Level is not { } level) {
        if (last is { IsOpen: true }) {
          alarms[at] = last with { Ended = now };
          changed = true;
        }

        continue;
      }

      var (facts, since) = (finding.Facts ?? new(), finding.Since ?? now);
      if (last is { IsOpen: true }) {
        var risen = last with { Level = level, Name = finding.Name ?? last.Name, Facts = facts };
        if (risen == last)
          continue;

        alarms[at] = risen;
        changed |= risen.Level != last.Level || risen.Name != last.Name;
        moved = true;
        continue;
      }

      changed = true;
      if (last != null && now - last.Ended < _SAME)
        alarms[at] = last with { Ended = null, Count = last.Count + 1, BeganLast = since, Level = level, Name = finding.Name ?? last.Name, Facts = facts };
      else
        alarms.Add(new() { Id = ++lastId, Kind = finding.Kind, Subject = finding.Subject, Name = finding.Name, Level = level, Began = since, BeganLast = since, Facts = facts });
    }

    if (!changed && !(moved && (now - this.FactsUtc).Duration() >= _FACTS_PACE))
      return this;

    if (alarms.Count(a => !a.IsOpen) - MaxEnded is > 0 and var tooMany)
      foreach (var old in alarms.Where(a => !a.IsOpen).OrderBy(a => a.Ended).Take(tooMany).ToArray())
        alarms.Remove(old);

    return this with { Alarms = alarms, LastId = lastId, FactsUtc = now };
  }

  /// <summary>Makes an open alarm quiet until it gets worse; the same book when there is none of that number.</summary>
  public AlarmBook Acknowledge(long id, DateTime now)
    => this.Alarms.Any(a => a.Id == id && a is { IsOpen: true, IsQuiet: false })
      ? this with { Alarms = [.. this.Alarms.Select(a => a.Id == id ? a with { Acknowledged = now, AcknowledgedLevel = a.Level } : a)] }
      : this;
}
