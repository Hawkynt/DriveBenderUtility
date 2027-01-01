using DivisonM.Vfs.History;

namespace DivisonM.Mount;

/// <summary>Turns a pool's statistics into history frames: counters become rates, what is not known is left out (FR-HISTORY).</summary>
public sealed class MeasurementSampler {

  /// <summary>A little under the 5 s of the finest level, as the statistics come once a second and never exactly.</summary>
  private static readonly TimeSpan _PACE = TimeSpan.FromMilliseconds(HistoryLevel.All[0].Step * 1000 - 500);

  private MetricsSnapshot? _last;
  private TimeSpan _lastElapsed;

  /// <param name="utc">The time the frame is filed under.</param>
  /// <param name="elapsed">A steady clock for the rates, which a corrected wall clock would falsify.</param>
  /// <returns>Null while the last frame is less than 5 s old.</returns>
  public HistoryFrame? Sample(MetricsSnapshot now, DateTime utc, TimeSpan elapsed) {
    var (last, seconds) = (this._last, (elapsed - this._lastElapsed).TotalSeconds);
    if (last != null && elapsed - this._lastElapsed < _PACE)
      return null;

    (this._last, this._lastElapsed) = (now, elapsed);
    var readings = new List<Reading>();
    var pool = HistoryFrame.Pool;
    Rate(pool, HistoryMetric.ReadRate, now.ReadBytes, last?.ReadBytes);
    Rate(pool, HistoryMetric.WriteRate, now.WrittenBytes, last?.WrittenBytes);
    Rate(pool, HistoryMetric.CacheHits, now.CacheHits, last?.CacheHits);
    Rate(pool, HistoryMetric.CacheMisses, now.CacheMisses, last?.CacheMisses);
    Value(pool, HistoryMetric.DirtyFiles, now.DirtyFiles);
    Value(pool, HistoryMetric.ShortFiles, now.ShortFiles);
    Value(pool, HistoryMetric.ShortBytes, now.ShortBytes);
    Space(pool, now.BytesFree, now.BytesTotal);

    double? operations = null;
    foreach (var member in now.MemberSpace) {
      var id = member.MemberId;
      Value(id, HistoryMetric.Online, member.Online ? 1 : 0);
      if (!member.Online)
        continue;

      Space(id, member.BytesFree, member.BytesTotal);
      if (now.MemberTraffic.FirstOrDefault(t => t.MemberId == id) is { } traffic) {
        var before = last?.MemberTraffic.FirstOrDefault(t => t.MemberId == id);
        Rate(id, HistoryMetric.ReadRate, traffic.ReadBytes, before?.ReadBytes);
        Rate(id, HistoryMetric.WriteRate, traffic.WrittenBytes, before?.WrittenBytes);
      }

      // the average moves only when the member is used; repeating it would draw a line nobody measured
      if (now.MemberLatencies.FirstOrDefault(l => l.MemberId == id) is { } latency) {
        var before = last?.MemberLatencies.FirstOrDefault(l => l.MemberId == id)?.Samples;
        if (Rate(id, HistoryMetric.Operations, latency.Samples, before) is { } rate)
          operations = (operations ?? 0) + rate;
        if (latency.Samples > 0 && latency.Samples != before)
          Value(id, HistoryMetric.LatencyMs, latency.AvgMs);
      }

      // zeros included: how many operations a class had over an hour needs the seconds in which it had none
      if (now.MemberLoad.FirstOrDefault(l => l.MemberId == id) is { } load
          && last?.MemberLoad.FirstOrDefault(l => l.MemberId == id) is { } loadBefore) {
        for (var i = 0; i < LatencyClasses.Count; ++i)
          Rate(id, LatencyClasses.MetricOf(i), load.Classes[i], loadBefore.Classes[i]);

        Value(id, HistoryMetric.UnderWay, Math.Max(0, load.UnderWayMs - loadBefore.UnderWayMs) / (seconds * 1000));
        Value(id, HistoryMetric.HeldBack, Math.Max(0, load.HeldBackMs - loadBefore.HeldBackMs) / (seconds * 1000));
      }

      if (now.MemberHealth.FirstOrDefault(h => h.MemberId == id) is not { } health)
        continue;

      Value(id, HistoryMetric.Temperature, health.TemperatureCelsius);
      Value(id, HistoryMetric.WearUsedPercent, health.PercentUsed);
      Value(id, HistoryMetric.SparePercent, health.SparePercent);
      Value(id, HistoryMetric.ReallocatedSectors, health.ReallocatedSectors);
      Value(id, HistoryMetric.PendingSectors, health.PendingSectors);
      Value(id, HistoryMetric.MediaErrors, health.MediaErrors);
    }

    Value(pool, HistoryMetric.Operations, operations);
    return new(new DateTimeOffset(utc).ToUnixTimeSeconds(), 1, readings);

    void Value(Guid subject, HistoryMetric metric, double? value) {
      if (value is { } known)
        readings.Add(Reading.Of(subject, metric, known));
    }

    void Space(Guid subject, long free, long total) {
      if (total <= 0)
        return; // a remote that does not say

      Value(subject, HistoryMetric.BytesFree, free);
      Value(subject, HistoryMetric.BytesTotal, total);
    }

    double? Rate(Guid subject, HistoryMetric metric, long counter, long? before) {
      if (before is not { } start)
        return null;

      var rate = (counter >= start ? counter - start : counter) / seconds; // smaller: it started over
      Value(subject, metric, rate);
      return rate;
    }
  }
}

/// <summary>Keeps the history of the pool this process has mounted. Never throws: a history that cannot be written costs only itself.</summary>
public sealed class HistoryRecorder(string configRoot, TimeProvider? time = null) {

  private readonly TimeProvider _time = time ?? TimeProvider.System;
  private readonly long _started = (time ?? TimeProvider.System).GetTimestamp();
  private readonly MeasurementSampler _sampler = new();
  private PoolHistory? _history;
  private bool _failing;

  public void Record(MetricsSnapshot snapshot) {
    try {
      if (this._sampler.Sample(snapshot, this._time.GetUtcNow().UtcDateTime, this._time.GetElapsedTime(this._started)) is not { } frame)
        return;

      this._history ??= new(PoolHistory.DirectoryOf(configRoot, snapshot.PoolId));
      this._history.Append(frame);
      if (this._failing)
        DriveBender.Logger($"The history of pool '{snapshot.Name}' is being written again");

      this._failing = false;
    } catch (Exception e) {
      this._history = null; // opened again for the next frame, which repairs what was left half written
      if (!this._failing)
        DriveBender.Logger($"[Warning]the history of pool '{snapshot.Name}' cannot be written, trying on: {e.Message}");

      this._failing = true;
    }
  }
}
