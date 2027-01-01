using System.Collections.Concurrent;
using System.Diagnostics;
using DivisonM.Vfs;
using DivisonM.Vfs.Alarms;
using DivisonM.Vfs.Changes;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.History;
using DivisonM.Vfs.Overview;

namespace DivisonM.Mount;

/// <summary>
/// Watches the pool this process has mounted: judges its alarms once a second and logs what is done to it
/// (FR-UI-ALARMS, FR-UI-CHANGES). Works on threads of its own and on what was measured already, so neither
/// a silent member nor a full system disk holds up the pool or the other alarms. Never throws.
/// </summary>
public sealed class PoolWatch : IDisposable {

  private static readonly TimeSpan _PACE = TimeSpan.FromSeconds(1), _STALE = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan _SUM_UP = TimeSpan.FromMinutes(1), _PAST_FRESH = TimeSpan.FromHours(1);
  private const int _MAX_PENDING = 1000;

  private sealed class Probe(IVolumeIO member) {
    public readonly IVolumeIO Member = member;
    public long LastAnswer = Stopwatch.GetTimestamp();
  }

  private readonly IHostEnvironment _host;
  private readonly PoolFileSystem _fs;
  private readonly MemberSmartCache _smart;
  private readonly Func<CopyCount?> _count;
  private readonly AlarmStore _store;
  private readonly ChangeLog _log;
  private readonly AlarmJudge _judge = new();
  private readonly Dictionary<Guid, Probe> _probes;
  private readonly ConcurrentQueue<PoolChange> _noticed = new();
  private readonly AsyncLocal<Actor?> _actor = new();
  private readonly ManualResetEventSlim _stop = new();
  private readonly DateTime _mountedUtc = DateTime.UtcNow;
  private readonly long _started = Stopwatch.GetTimestamp();
  private readonly Thread _thread;

  private volatile PoolManifest _manifest;
  private volatile PoolConfig _config;
  private volatile Measured? _measured;
  private sealed record Measured(MetricsSnapshot Snapshot, long At);

  private readonly Lock _repairs = new();
  private (string? First, int Files) _repaired;
  private long _healedLogged, _healedSeen;
  private int _repairing;
  private DateTime _healedLast = DateTime.MinValue;

  private MeasuredPast? _past;
  private long _pastRead, _summedUp = Stopwatch.GetTimestamp();
  private int _rechecking;
  private bool _first = true, _failing;
  private List<PoolChange> _pending = [];

  public PoolWatch(IHostEnvironment host, PoolFileSystem fs, PoolManifest manifest, PoolConfig config, MemberSmartCache smart, Func<CopyCount?> count, Actor mountedBy, string target) {
    (this._host, this._fs, this._manifest, this._config, this._smart, this._count) = (host, fs, manifest, config, smart, count);
    this._store = AlarmStore.Of(host, manifest.PoolId);
    this._log = ChangeLog.Of(host.ConfigRoot, manifest.PoolId);
    this._probes = fs.Members.ToDictionary(m => m.MemberId, m => new Probe(m));
    this._noticed.Enqueue(new(this._mountedUtc, new(ChangeKind.Mounted, New: target), mountedBy));

    fs.Noticed += this._OnNoticed;
    fs.Watcher.MemberLost += this._OnLost;
    fs.Watcher.MemberReturned += this._OnReturned;
    // one each: a member that hangs must not make the others look silent
    foreach (var probe in this._probes.Values)
      new Thread(() => this._Ask(probe)) { IsBackground = true, Name = "member-probe" }.Start();

    this._thread = new(this._Run) { IsBackground = true, Name = "pool-watch" };
    this._thread.Start();
  }

  /// <summary>The newest statistics; nothing here asks a drive for them.</summary>
  public void Measure(MetricsSnapshot snapshot) => this._measured = new(snapshot, Stopwatch.GetTimestamp());

  /// <summary>The settings were changed in the running pool. A member added to it takes part after the next mount.</summary>
  public void Reloaded(PoolManifest manifest, PoolConfig config) {
    var known = this._manifest.Members.Select(m => m.MemberId).ToHashSet();
    (this._manifest, this._config) = (manifest with { Members = [.. manifest.Members.Where(m => known.Contains(m.MemberId))] }, config);
  }

  /// <summary>What this thread does from here on is done for <paramref name="actor"/>.</summary>
  public void WorkFor(Actor actor) => this._actor.Value = actor;

  /// <summary>Logs something done by whom this thread works for, or else by the pool itself.</summary>
  public void Log(ChangeNote note) => this._noticed.Enqueue(new(DateTime.UtcNow, note, this._actor.Value ?? Actor.Pool));

  /// <summary>Runs a repair somebody asked for: the copies made meanwhile are its result, not the pool's own doing.</summary>
  public T Repair<T>(Func<T> repair) {
    lock (this._repairs)
      ++this._repairing;
    try {
      return repair();
    } finally {
      lock (this._repairs)
        if (--this._repairing == 0)
          this._healedLogged = this._fs.CopiesHealed;
    }
  }

  private void _OnNoticed(ChangeKind kind, string? what, int count) {
    if (kind == ChangeKind.Repaired) { // one by one they would push everything else out of the log
      lock (this._repairs)
        this._repaired = (this._repaired.First ?? what, this._repaired.Files + count);
      return;
    }

    this.Log(new(kind, what, New: kind switch {
      ChangeKind.RepairFailed => count == 1 ? "1 file is damaged on every copy" : $"{count} files are damaged on every copy",
      ChangeKind.BinEmptied => $"{count} removed",
      _ => null,
    }));
  }

  private void _OnLost(IVolumeIO member) => this._OnMember(ChangeKind.MemberLost, member);
  private void _OnReturned(IVolumeIO member) => this._OnMember(ChangeKind.MemberReturned, member);

  private void _OnMember(ChangeKind kind, IVolumeIO member)
    => this._noticed.Enqueue(new(DateTime.UtcNow, new(kind, Member: this._manifest.FindMember(member.MemberId) is { } known ? Secrets.NameOf(known) : null, MemberId: member.MemberId), Actor.Pool));

  private void _Ask(Probe probe) {
    do
      try {
        if (probe.Member.IsOnline)
          Interlocked.Exchange(ref probe.LastAnswer, Stopwatch.GetTimestamp());
      } catch (Exception) {
        // no answer either
      }
    while (!this._stop.Wait(_PACE));
  }

  private void _Run() {
    try {
      this._fs.RememberDamaged(this._store.Read().Damaged);
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]the alarms of pool '{this._manifest.Name}' cannot be read: {e.Message}");
    }

    do
      try {
        this._Judge();
        this._SumUpRepairs(force: false);
        this._Write();
        if (this._failing)
          DriveBender.Logger($"The alarms and changes of pool '{this._manifest.Name}' are being written again");

        this._failing = false;
      } catch (Exception e) {
        if (!this._failing)
          DriveBender.Logger($"[Warning]the alarms and changes of pool '{this._manifest.Name}' cannot be written, trying on: {e.Message}");

        this._failing = true;
      }
    while (!this._stop.Wait(_PACE));
  }

  private void _Judge() {
    var now = DateTime.UtcNow;
    var book = this._store.Read();
    var findings = this._judge.Judge(this._Look(now), book, now, Stopwatch.GetElapsedTime(this._started)).ToList();
    if (this._first)
      findings.Add(new(AlarmKind.Stopped, "", null));

    if (!ReferenceEquals(Next(book), book))
      this._store.Update(Next); // from what is on disk: somebody may have acknowledged one meanwhile

    this._first = false;

    AlarmBook Next(AlarmBook from) {
      var next = from.With(findings, now);
      var damaged = this._fs.Damaged.Snapshot();
      return damaged.Count == next.Damaged.Count && damaged.All(d => next.Damaged.TryGetValue(d.Key, out var look) && look == d.Value) ? next : next with { Damaged = damaged };
    }
  }

  private Seen _Look(DateTime now) {
    var (manifest, config, count) = (this._manifest, this._config, this._count());
    if (this._past == null || Stopwatch.GetElapsedTime(this._pastRead) >= _PAST_FRESH) {
      this._past = MeasuredPast.Read(PoolHistory.DirectoryOf(this._host.ConfigRoot, manifest.PoolId), now, speeds: false);
      this._pastRead = Stopwatch.GetTimestamp();
    }

    if (this._fs.CopiesHealed is var healed && healed != this._healedSeen)
      (this._healedSeen, this._healedLast) = (healed, now);

    if (Stopwatch.GetElapsedTime(this._summedUp) >= _SUM_UP && this._fs.Damaged.Paths.Count > 0 && Interlocked.Exchange(ref this._rechecking, 1) == 0)
      new Thread(() => { // reads files, which a silent member can hold up
        try {
          this._fs.RecheckDamaged();
        } catch (Exception e) {
          DriveBender.Logger($"[Warning]looking again at damaged files failed: {e.Message}");
        } finally {
          Volatile.Write(ref this._rechecking, 0);
        }
      }) { IsBackground = true, Name = "recheck-damaged" }.Start();

    var measured = this._measured is { } m && Stopwatch.GetElapsedTime(m.At) < _STALE ? m.Snapshot : null;
    MemberNow[] members = [.. manifest.Members.Select(m => {
      var space = measured?.MemberSpace.FirstOrDefault(s => s.MemberId == m.MemberId);
      return new MemberNow(m.MemberId, this._probes.GetValueOrDefault(m.MemberId)?.Member.PhysicalVolumeId, space is { Online: true }, space?.BytesFree ?? 0, space?.BytesTotal ?? 0, "", null);
    })];
    var disks = PoolOverview.DisksOf(manifest, members, null);
    return new() {
      Members = [.. manifest.Members.Select(m => new SeenMember(m.MemberId, Secrets.NameOf(m),
        Stopwatch.GetElapsedTime(this._probes.TryGetValue(m.MemberId, out var probe) ? Interlocked.Read(ref probe.LastAnswer) : this._started)))],
      Disks = [.. disks.Select(d => new SeenDisk(d.First().MemberId, string.Join(", ", d.Select(Secrets.NameOf)),
        d.Select(m => this._smart.Current.TryGetValue(m.MemberId, out var status) ? status : null).Where(r => r != null).MaxBy(r => r!.Health), PoolOverview.TrendOf(d, this._past)))],
      Copies = count?.Utc >= this._mountedUtc ? count.Protection() : null,
      RepairUnderWay = this._fs.HealPending || this._healedLast >= count?.Utc,
      Fill = measured == null ? null : PoolOverview.FillOf(disks, config, members, this._past, now),
      Damaged = this._fs.Damaged.Paths,
    };
  }

  private void _SumUpRepairs(bool force) {
    if (!force && Stopwatch.GetElapsedTime(this._summedUp) < _SUM_UP)
      return;

    this._summedUp = Stopwatch.GetTimestamp();
    lock (this._repairs) {
      if (this._repaired is { Files: > 0 } repaired)
        this._noticed.Enqueue(new(DateTime.UtcNow, new(ChangeKind.Repaired, repaired.First, New: Repairs(0, repaired.Files)), Actor.Pool));

      this._repaired = default;
      if (this._repairing == 0 && this._fs.CopiesHealed is var healed && healed > this._healedLogged) {
        this._noticed.Enqueue(new(DateTime.UtcNow, new(ChangeKind.Repaired, New: Repairs(healed - this._healedLogged, 0)), Actor.Pool));
        this._healedLogged = healed;
      }
    }
  }

  /// <summary>The result of a repair in words.</summary>
  public static string Repairs(long copies, int files, int lost = 0) {
    string[] parts = [
      .. copies > 0 ? [copies == 1 ? "1 copy made" : $"{copies} copies made"] : Array.Empty<string>(),
      .. files > 0 ? [files == 1 ? "1 damaged file repaired" : $"{files} damaged files repaired"] : Array.Empty<string>(),
      .. lost > 0 ? [lost == 1 ? "1 file could not be repaired" : $"{lost} files could not be repaired"] : Array.Empty<string>(),
    ];
    return parts.Length == 0 ? "nothing to repair" : string.Join(", ", parts);
  }

  private void _Write() {
    while (this._noticed.TryDequeue(out var change))
      this._pending.Add(change);
    if (this._pending.Count == 0)
      return;

    if (this._pending.Count > _MAX_PENDING) // it could not be written for long
      this._pending.RemoveRange(0, this._pending.Count - _MAX_PENDING);

    this._log.Append(this._pending);
    this._pending = [];
  }

  /// <summary>Stops watching, before or after the pool is unmounted; <see cref="Unmounted"/> still logs.</summary>
  public void Dispose() {
    if (this._stop.IsSet)
      return;

    this._fs.Noticed -= this._OnNoticed;
    this._fs.Watcher.MemberLost -= this._OnLost;
    this._fs.Watcher.MemberReturned -= this._OnReturned;
    this._stop.Set();
    if (!this._thread.Join(_STALE))
      DriveBender.Logger("[Warning]the last alarms of the pool were not judged to the end");
  }

  /// <summary>The pool is unmounted: logs that and whatever is still to be logged.</summary>
  public void Unmounted(string target, Actor by) {
    this.Dispose();
    try {
      this._SumUpRepairs(force: true);
      this._noticed.Enqueue(new(DateTime.UtcNow, new(ChangeKind.Unmounted, Old: target), by));
      this._Write();
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]the last changes of pool '{this._manifest.Name}' could not be logged: {e.Message}");
    }
  }
}
