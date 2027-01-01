using System.Collections.Concurrent;

namespace DivisonM.Vfs;

/// <summary>
/// Which of many drives answer. All are asked at once, so any number of hung ones cost one wait, and a
/// drive whose last probe is still out is not asked again: it costs one thread, not one per walk.
/// </summary>
/// <param name="answers">Whether a drive is there and ready; may never return.</param>
/// <param name="limit">How long the whole roll may take.</param>
internal sealed class DriveRoll(Func<string, bool> answers, TimeSpan limit) {

  private readonly ConcurrentDictionary<string, Task<bool>> _late = new(StringComparer.Ordinal);

  /// <summary>The drives that answered in time, in the order given.</summary>
  public IReadOnlyList<string> Call(IEnumerable<string> drives) {
    var asked = new List<(string drive, Task<bool> probe)>();
    foreach (var drive in drives) {
      if (this._late.TryGetValue(drive, out var late)) {
        if (!late.IsCompleted)
          continue;

        this._late.TryRemove(new(drive, late));
      }

      asked.Add((drive, Task.Factory.StartNew(() => this._Probe(drive), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
    }

    Task.WaitAll([.. asked.Select(a => a.probe)], limit);

    var present = new List<string>();
    foreach (var (drive, probe) in asked)
      if (probe.IsCompleted) {
        if (probe.Result)
          present.Add(drive);
      } else if (this._late.TryAdd(drive, probe))
        DriveBender.Logger($"[Warning]Skipping '{drive}': it did not answer within {limit.TotalSeconds:0.#}s (a hung network or FUSE mount)");

    return present;
  }

  private bool _Probe(string drive) {
    try {
      return answers(drive);
    } catch (Exception e) {
      if (e is not (IOException or UnauthorizedAccessException))
        DriveBender.Logger($"[Warning]Skipping '{drive}': {e.Message}");

      return false;
    }
  }
}
