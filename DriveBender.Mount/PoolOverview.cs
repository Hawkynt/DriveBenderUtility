using DivisonM.Vfs;
using DivisonM.Vfs.Changes;
using DivisonM.Vfs.History;
using DivisonM.Vfs.Overview;

namespace DivisonM.Mount;

/// <summary>A member as it is right now: from the mounted pool's statistics, or from the last look at the drives.</summary>
/// <param name="Disk">Its physical disk, where the drives were looked at; null when it was never seen.</param>
/// <param name="Health">SMART's verdict in lower case; "unknown" when it could not be read, with the reason in <paramref name="HealthDetail"/>.</param>
public sealed record MemberNow(Guid Id, string? Disk, bool Online, long BytesFree, long BytesTotal, string Health, string? HealthDetail);

/// <summary>What the history says; reading it takes a moment, so it is kept for a few minutes.</summary>
public sealed record MeasuredPast(HistoryAnswer Month, IReadOnlyDictionary<Guid, TrendAnswer> Trends, IReadOnlyDictionary<Guid, (double Read, double Write)> Speeds) {

  /// <param name="speeds">Whether the fastest minutes are wanted as well; they take the longest.</param>
  public static MeasuredPast Read(string historyDirectory, DateTimeOffset now, bool speeds = true) {
    var month = _Hours(FillForecast.Days + 1, [HistoryMetric.BytesFree, HistoryMetric.BytesTotal, HistoryMetric.Online]);
    var health = _Hours(DiskTrend.WearDays, [HistoryMetric.Temperature, HistoryMetric.WearUsedPercent, HistoryMetric.SparePercent,
      HistoryMetric.ReallocatedSectors, HistoryMetric.PendingSectors, HistoryMetric.MediaErrors, .. Enumerable.Range(0, LatencyClasses.Count).Select(LatencyClasses.MetricOf)]);
    return new(month, health.Series.GroupBy(s => s.Subject).ToDictionary(s => s.Key, s => DiskTrend.Of(s, now)),
      speeds ? MeasuredSpeed.FastestMinutes(historyDirectory, now.AddDays(-30).ToUnixTimeSeconds()) : new Dictionary<Guid, (double Read, double Write)>());

    HistoryAnswer _Hours(int days, HistoryMetric[] metrics)
      => HistoryReader.Read(historyDirectory, new(now.AddDays(-days).ToUnixTimeSeconds(), now.ToUnixTimeSeconds(), days * 24) { Metrics = metrics });
  }
}

/// <summary>
/// The administrator's overview of one pool (FR-UI-PROTECT, FR-UI-LOSS, FR-UI-TREND, FR-UI-FORECAST): whether
/// anything has to be done, and what the answer rests on. Works on what was measured already; no drive is asked.
/// </summary>
public static class PoolOverview {

  /// <summary>How many of the files a disk's loss would cost are in the answer; the rest is asked for by itself.</summary>
  private const int _NAMES = 20;

  private const int _SOON_DAYS = 30;
  private const double _NEARLY_FULL = 0.05, _FULL = 0.01;

  public sealed record Attention(string Level, string What, string? Disk = null, long Count = 0, long Bytes = 0, DateTime? Date = null, string? Detail = null);

  public static object Build(PoolManifest manifest, PoolConfig config, IReadOnlyList<MemberNow> members, CopyCount? count, MeasuredPast past, bool mounted, DateTimeOffset now) {
    var offline = manifest.Members.Where(m => members.FirstOrDefault(n => n.Id == m.MemberId) is not { Online: true }).Select(m => m.MemberId).ToHashSet();
    var disks = DisksOf(manifest, members, count);
    var free = disks.ToDictionary(d => d.Key, d => _Space(d, members, m => m.BytesFree), StringComparer.OrdinalIgnoreCase);
    var forecast = FillOf(disks, config, members, past, now);

    MemberCapacity[] capacities = [.. manifest.Members.Select(m => {
      var known = past.Speeds.TryGetValue(m.MemberId, out var speed);
      var limit = m.EffectiveLimits.ThroughputFor(IoKind.Background);
      return new MemberCapacity(m.MemberId, _TakesFiles(m), known ? Capped(speed.Read, limit) : null, known ? Capped(speed.Write, limit) : null);
    })];
    var losses = count == null ? [] : disks.Where(d => d.Any(m => !offline.Contains(m.MemberId)))
      .ToDictionary(d => d.Key, d => DiskLoss.Of(d.Key, count, offline, capacities, free), StringComparer.OrdinalIgnoreCase);
    var protection = count?.Protection(offline);
    var attention = Judge();

    return new {
      mounted,
      verdict = attention.Any(a => a.Level == "critical") ? "critical" : attention.Any(a => a.Level == "warning") ? "warning" : attention.Count > 0 ? "unknown" : "good",
      attention,
      copies = Math.Max(1, config.Duplication ?? 1),
      protection = protection is not { } p ? null : new {
        countedUtc = count!.Utc,
        whole = Sum(p.Protected),
        tooFew = Sum(p.TooFew),
        unreachable = Sum(p.Unreachable),
        beingWritten = Sum(p.BeingWritten),
      },
      forecast = new {
        why = forecast.Why == NoForecast.None ? null : System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(forecast.Why.ToString()),
        forecast.Room, forecast.Capacity, forecast.Copies, forecast.MeasuredDays, neededDays = FillForecast.MinDays, forecast.GrowthPerDay,
        forecast.Full, forecast.Earliest, forecast.Latest,
        approximate = config.Folders?.Values.Any(f => f.ValueKind == System.Text.Json.JsonValueKind.Object && f.TryGetProperty("duplication", out _)) == true,
      },
      disks = disks.Select(d => {
        var loss = losses.GetValueOrDefault(d.Key);
        return new {
          id = d.Key,
          members = d.Select(m => new {
            id = m.MemberId, name = Secrets.NameOf(m), role = m.Role.ToString().ToLowerInvariant(), online = !offline.Contains(m.MemberId),
            health = Now(m.MemberId)?.Health ?? "unknown", healthDetail = Now(m.MemberId)?.HealthDetail,
          }),
          trend = Trend(d),
          loss = loss == null ? null : new {
            lost = Sum(loss.Lost),
            leftOnOneDisk = Sum(loss.LeftOnOneDisk),
            toCopy = Sum(loss.ToCopy),
            loss.WithoutRoom,
            loss.NoOtherDisk,
            loss.SecondsAtLeast,
            lostNames = loss.LostNames.Take(_NAMES).Select(f => f.Path),
          },
        };
      }),
    };

    MemberNow? Now(Guid member) => members.FirstOrDefault(m => m.Id == member);
    static double Capped(double rate, long limit) => limit > 0 ? Math.Min(rate, limit) : rate;
    static object Sum(FileSum sum) => new { files = sum.Files, bytes = sum.Bytes };

    // what cannot be read now is not known, however good it was last week; that it got worse stays true
    (string State, TrendAnswer? Answer, string? Detail) Judged(IEnumerable<PoolMemberDefinition> disk) {
      var answer = TrendOf(disk, past);
      var unreadable = mounted ? disk.Select(m => Now(m.MemberId)).FirstOrDefault(m => m is { Online: true, Health: "unknown" }) : null;
      return (answer is { GetsWorse: true } ? "worse" : answer is { Known: true } && unreadable == null && disk.Any(m => !offline.Contains(m.MemberId)) ? "steady" : "unknown", answer, unreadable?.HealthDetail);
    }

    object Trend(IEnumerable<PoolMemberDefinition> disk) {
      var (state, answer, detail) = Judged(disk);
      return new {
        state,
        detail,
        reasons = answer?.Reasons.Select(r => new { metric = System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(r.Metric.ToString()), r.From, r.To }) ?? [],
        wornOut = answer?.WornOut,
      };
    }

    List<Attention> Judge() {
      var found = new List<Attention>();
      if (protection is not { } sums)
        found.Add(new("unknown", "neverCounted"));
      else {
        if (sums.Unreachable.Files > 0)
          found.Add(new("critical", "unreachable", Count: sums.Unreachable.Files, Bytes: sums.Unreachable.Bytes));
        if (sums.TooFew.Files > 0)
          found.Add(new("warning", "tooFew", Count: sums.TooFew.Files, Bytes: sums.TooFew.Bytes));
      }

      foreach (var disk in disks) {
        var name = string.Join(", ", disk.Select(Secrets.NameOf));
        foreach (var gone in disk.Where(m => offline.Contains(m.MemberId)))
          found.Add(new("warning", "offline", Secrets.NameOf(gone)));

        if (disk.Select(m => Now(m.MemberId)).Where(m => m is { Online: true, Health: "warning" or "failing" }).MaxBy(m => m!.Health == "failing") is { } ill)
          found.Add(new(ill.Health == "failing" ? "critical" : "warning", ill.Health == "failing" ? "failing" : "degraded", name, Detail: ill.HealthDetail));

        var (state, _, detail) = Judged(disk);
        if (state == "worse")
          found.Add(new("warning", "getsWorse", name));
        else if (state == "unknown" && disk.Any(m => !offline.Contains(m.MemberId)))
          found.Add(new("unknown", "healthUnknown", name, Detail: detail));
      }

      if (forecast.Capacity > 0) {
        var share = (double)forecast.Room / forecast.Capacity;
        if (share < _FULL)
          found.Add(new("critical", "full", Bytes: forecast.Room));
        else if (share < _NEARLY_FULL || forecast.Full < now.UtcDateTime.AddDays(_SOON_DAYS))
          found.Add(new("warning", "nearlyFull", Bytes: forecast.Room, Date: forecast.Full));
      }

      return [.. found.OrderBy(a => a.Level switch { "critical" => 0, "warning" => 1, _ => 2 })];
    }
  }

  /// <summary>The names behind the numbers: the files with too few copies or none in reach, or with a disk those that are on it only.</summary>
  public static object Files(CopyCount? count, string? disk) {
    if (count == null)
      throw new ManifestException("the copies of this pool have not been counted yet");

    var named = disk == null ? count.Short : [.. count.OnOneDisk.Where(f => f.Members.All(m => count.DiskOf(m).Equals(disk, StringComparison.OrdinalIgnoreCase)))];
    var offline = count.Members.Where(m => !m.Online).Select(m => m.Id).ToHashSet();
    var all = disk == null
      ? count.Protection() is var p ? p.TooFew.Files + p.Unreachable.Files : 0
      : count.Classes.Where(c => c.Members.All(m => count.DiskOf(m).Equals(disk, StringComparison.OrdinalIgnoreCase))).Sum(c => c.Files);
    return new {
      countedUtc = count.Utc,
      files = named.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(f => new { path = f.Path, bytes = f.Bytes, copies = count.CopiesOn(f.Members.Where(m => !offline.Contains(m))), asked = f.Level }),
      others = Math.Max(0, all - named.Count),
    };
  }

  /// <summary>The members by the physical disk they are on.</summary>
  public static IReadOnlyList<IGrouping<string, PoolMemberDefinition>> DisksOf(PoolManifest manifest, IReadOnlyList<MemberNow> members, CopyCount? count)
    => [.. manifest.Members.GroupBy(
      m => count?.Members.Any(c => c.Id == m.MemberId) == true ? count.DiskOf(m.MemberId) : members.FirstOrDefault(n => n.Id == m.MemberId)?.Disk ?? m.MemberId.ToString(),
      StringComparer.OrdinalIgnoreCase)];

  /// <summary>How much room there is and until when.</summary>
  public static FillAnswer FillOf(IReadOnlyList<IGrouping<string, PoolMemberDefinition>> disks, PoolConfig config, IReadOnlyList<MemberNow> members, MeasuredPast past, DateTimeOffset now) {
    var allowSameDisk = config.Placement?.ShadowNeverSamePhysical == false;
    return FillForecast.Of(past.Month,
      [.. disks.Select(d => (Disk: d, Taking: d.Count(m => _TakesFiles(m) && members.Any(n => n.Id == m.MemberId && n.Online)))).Where(d => d.Taking > 0)
        .Select(d => new DiskRoom(_Space(d.Disk, members, m => m.BytesFree), _Space(d.Disk, members, m => m.BytesTotal), allowSameDisk ? d.Taking : 1))],
      Math.Max(1, config.Duplication ?? 1), now);
  }

  /// <summary>The members of a disk report the same device; where one could not be read, another may have been.</summary>
  public static TrendAnswer? TrendOf(IEnumerable<PoolMemberDefinition> disk, MeasuredPast past)
    => disk.Select(m => past.Trends.TryGetValue(m.MemberId, out var trend) ? trend : null).Where(t => t != null).OrderByDescending(t => t!.GetsWorse).ThenByDescending(t => t!.Known).FirstOrDefault();

  private static bool _TakesFiles(PoolMemberDefinition member) => member.Role is not (MemberRole.ReadOnly or MemberRole.Idle);

  /// <summary>Members on one disk report the same space, and each may have set some of it aside.</summary>
  private static long _Space(IEnumerable<PoolMemberDefinition> disk, IReadOnlyList<MemberNow> members, Func<MemberNow, long> of)
    => Math.Max(0, disk.Select(m => members.FirstOrDefault(n => n.Id == m.MemberId)).Where(m => m is { Online: true }).Select(m => of(m!)).DefaultIfEmpty(0).Max() - disk.Sum(m => m.ReserveBytes));
}
