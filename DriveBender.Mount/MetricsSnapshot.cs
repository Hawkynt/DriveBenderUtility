using System.Text.Json;
using DivisonM.Vfs;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Overview;

namespace DivisonM.Mount;

/// <summary>One activity row for the live feed (mirrors OPS-EVENTS for cross-process transport).</summary>
public sealed record ActivityRow(string Kind, string Path, long Bytes, string? From, string? To, string Reason, string Stamp);

/// <summary>One member's measured latency for the dashboard (placement and read routing weigh it).</summary>
public sealed record MemberLatencyRow(Guid MemberId, double AvgMs, long Samples);

/// <summary>What one member moved since the mount: file content only, copies and repairs included.</summary>
public sealed record MemberTrafficRow(Guid MemberId, long ReadBytes, long WrittenBytes);

/// <summary>How a member was used since the mount (FR-UI-BOTTLENECK).</summary>
/// <param name="Classes">Operations by response time, see <see cref="DivisonM.Vfs.History.LatencyClasses"/>.</param>
/// <param name="UnderWayMs">Time spent in operations, each counted for itself.</param>
/// <param name="HeldBackMs">Time operations waited because of the member's limits.</param>
public sealed record MemberLoadRow(Guid MemberId, long[] Classes, double UnderWayMs, double HeldBackMs);

/// <summary>
/// One member's live free/total space, tracked by the POOL and published in the snapshot — the
/// manager reads this instead of probing disks itself (the pool already refreshes it cyclically).
/// </summary>
public sealed record MemberSpaceRow(Guid MemberId, bool Online, long BytesFree, long BytesTotal);

/// <summary>
/// One member's device health, as last sampled from SMART.
///
/// Carried in the live snapshot so the dashboard can colour a storage by how much life it has left
/// rather than only by whether it is reachable — a disk that is answering every request while its
/// spare blocks run out looks identical to a healthy one until it does not answer at all, which is
/// far too late to be told. <see cref="Health"/> is the enum's name, so the wire format stays
/// readable and a new severity does not silently renumber the old ones.
/// </summary>
public sealed record MemberHealthRow(
  Guid MemberId,
  string Health,
  string? Detail,
  int? TemperatureCelsius,
  int? PercentUsed,
  int? SparePercent,
  long? ReallocatedSectors,
  long? PendingSectors,
  long? MediaErrors,
  int? PowerOnHours,
  string? Model);

/// <summary>
/// A mounted pool's live metrics + recent activity, published each second by the mount
/// process to the config dir so the <c>serve</c> daemon can stream it to the web UI
/// without hosting the engine itself (§6.13 the GUI talks to the daemon over a local API).
/// </summary>
public sealed record MetricsSnapshot {
  public required Guid PoolId { get; init; }
  public required string Name { get; init; }
  public required string Target { get; init; }
  public long ReadBytes { get; init; }
  public long WrittenBytes { get; init; }
  public double CacheHitRate { get; init; }
  public long CacheHits { get; init; }
  public long CacheMisses { get; init; }
  public long DirtyFiles { get; init; }
  public long DrainedFiles { get; init; }
  public long RecoveredOperations { get; init; }
  public long BytesFree { get; init; }
  public long BytesTotal { get; init; }

  // cache occupancy for the dashboard bars (read cache vs write buffer, used vs capacity)
  public long CacheReadUsedBytes { get; init; }
  public long CacheReadMaxBytes { get; init; }
  public long CacheWriteUsedBytes { get; init; }
  public long CacheWriteMaxBytes { get; init; }

  // files with too few copies, those out of reach included, as last counted; null until there was a count
  public long? ShortFiles { get; init; }
  public long? ShortBytes { get; init; }

  public required string StampUtc { get; init; }
  public IReadOnlyList<ActivityRow> RecentActivity { get; init; } = [];
  public IReadOnlyList<MemberLatencyRow> MemberLatencies { get; init; } = [];
  public IReadOnlyList<MemberTrafficRow> MemberTraffic { get; init; } = [];
  public IReadOnlyList<MemberLoadRow> MemberLoad { get; init; } = [];
  public IReadOnlyList<MemberSpaceRow> MemberSpace { get; init; } = [];
  public IReadOnlyList<MemberHealthRow> MemberHealth { get; init; } = [];
}

/// <summary>Writes/reads the per-pool metrics snapshot files the daemon aggregates.</summary>
public sealed class MetricsPublisher(IHostEnvironment host) {

  private string _Directory => Path.Combine(host.ConfigRoot, "mounts");
  private string _Path(Guid poolId) => Path.Combine(this._Directory, $"{poolId:D}.metrics.json");

  public MetricsSnapshot Publish(PoolFileSystem fs, MountEntry entry, IReadOnlyList<IVolumeIO>? members = null,
    IReadOnlyDictionary<Guid, SmartStatus>? health = null, CopyCount? copies = null) {
    var isShort = copies?.Protection() is { } protection ? protection.TooFew + protection.Unreachable : (FileSum?)null;
    var metrics = fs.GetMetrics();
    var stats = fs.StatFs();
    var snapshot = new MetricsSnapshot {
      PoolId = entry.PoolId,
      Name = entry.Name,
      Target = entry.Target,
      ReadBytes = metrics.ReadBytes,
      WrittenBytes = metrics.WrittenBytes,
      CacheHitRate = metrics.CacheHitRate,
      CacheHits = metrics.CacheHits,
      CacheMisses = metrics.CacheMisses,
      DirtyFiles = metrics.DirtyFiles,
      DrainedFiles = metrics.DrainedFiles,
      RecoveredOperations = metrics.RecoveredOperations,
      BytesFree = stats.BytesFree,
      BytesTotal = stats.BytesTotal,
      CacheReadUsedBytes = fs.Cache.Pages.GetStatistics(entry.PoolId).Bytes,
      CacheReadMaxBytes = fs.Cache.ReadCacheMax,
      CacheWriteUsedBytes = fs.Cache.WriteBytesReserved,
      CacheWriteMaxBytes = fs.Cache.WriteBufferMax,
      ShortFiles = isShort?.Files,
      ShortBytes = isShort?.Bytes,
      StampUtc = DateTime.UtcNow.ToString("O"),
      RecentActivity = [.. fs.Activity.History.Take(40).Select(e => new ActivityRow(
        e.Kind.ToString(), e.Path, e.Bytes, e.FromMember, e.ToMember, e.Reason, e.TimestampUtc.ToString("O")))],
      MemberLatencies = members == null
        ? []
        : [.. members.OfType<MeasuredVolumeIO>().Select(m => new MemberLatencyRow(m.MemberId, Math.Round(m.AverageLatencyMs, 2), m.Samples))],
      MemberTraffic = members == null
        ? []
        : [.. members.OfType<MeasuredVolumeIO>().Select(m => new MemberTrafficRow(m.MemberId, m.BytesRead, m.BytesWritten))],
      MemberLoad = members == null
        ? []
        : [.. members.OfType<MeasuredVolumeIO>().Select(m => new MemberLoadRow(m.MemberId, m.OperationsByClass,
          Math.Round(m.TimeUnderWay.TotalMilliseconds, 3), Math.Round(fs.TimeHeldBack(m.MemberId).TotalMilliseconds, 3)))],
      // per-member free/total from the engine's own live view — no disk probing needed downstream
      MemberSpace = members == null
        ? []
        : [.. members.Select(m => new MemberSpaceRow(m.MemberId, m.IsOnline, m.IsOnline ? m.BytesFree : 0, m.IsOnline ? m.BytesTotal : 0))],
      MemberHealth = health == null
        ? []
        : [.. health.Select(h => new MemberHealthRow(h.Key, h.Value.Health.ToString(), h.Value.Detail,
          h.Value.TemperatureCelsius, h.Value.PercentageUsed, h.Value.AvailableSparePercent,
          h.Value.ReallocatedSectors, h.Value.PendingSectors, h.Value.MediaErrors,
          h.Value.PowerOnHours, h.Value.Model))],
    };

    try {
      host.CreateDirectory(this._Directory);
      host.WriteAllTextAtomic(this._Path(entry.PoolId), JsonSerializer.Serialize(snapshot));
    } catch (IOException) {
      // metrics are best-effort; never let publishing perturb I/O
    }

    return snapshot;
  }

  public void Remove(Guid poolId) {
    var path = this._Path(poolId);
    if (host.FileExists(path))
      host.DeleteFile(path);
  }

  public MetricsSnapshot? TryRead(Guid poolId) {
    var path = this._Path(poolId);
    if (!host.FileExists(path))
      return null;

    try {
      return JsonSerializer.Deserialize<MetricsSnapshot>(host.ReadAllText(path));
    } catch (Exception) {
      return null;
    }
  }

}
