using DivisonM.Vfs.Engine;

namespace DivisonM.Vfs.Overview;

/// <summary>
/// Counts the copies of a mounted pool by listing its folders, one at a time and beside its I/O
/// (FR-UI-PROTECT). A member that goes away or fails a listing ends the count without a result: half a
/// count would report files as short that are not.
/// </summary>
/// <param name="poolMembers">Every member of the pool's manifest with its last known disk; those the engine was not given are offline.</param>
public sealed class CopyCounter(PoolFileSystem fs, IReadOnlyList<CountedMember> poolMembers) {

  /// <returns>Null when a member did not last until the end.</returns>
  public CopyCount? Count(CopyCount? before, DateTime utc, CancellationToken stop = default) {
    var started = System.Diagnostics.Stopwatch.GetTimestamp();
    IVolumeIO[] online = [.. fs.Members.Where(m => m.IsOnline)];
    CountedMember[] members = [.. poolMembers.Select(m => fs.Members.FirstOrDefault(v => v.MemberId == m.Id) is { } volume
      ? new CountedMember(m.Id, volume.PhysicalVolumeId, online.Contains(volume))
      : m with { Disk = before?.DiskOf(m.Id) ?? m.Disk, Online = false })];

    var tally = new CopyTally(members, fs.AllowsSameDisk, before);
    var writing = new HashSet<string>(PoolPaths.PathComparer);
    try {
      var folders = new Stack<string>();
      folders.Push("");
      while (folders.TryPop(out var folder)) {
        stop.ThrowIfCancellationRequested();
        this._CountFolder(folder, online, tally, folders, writing);
      }

      // a new file has only its staging name until it is published
      foreach (var path in fs.StagedFiles)
        if (writing.Add(path))
          tally.AddBeingWritten(path, _LengthOf(path));

      // whoever left while the folders were walked looked like a member without files
      foreach (var member in online)
        _ = member.List("", false).Any();
    } catch (Exception e) when (e is PoolFsException or IOException) {
      DriveBender.Logger($"[Warning]counting the pool's copies was given up, a member does not answer: {e.Message}");
      return null;
    }

    return online.All(m => m.IsOnline)
      ? tally.Finish(utc, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds)
      : null;

    long _LengthOf(string path) {
      try {
        return fs.GetAttributes(path).Length;
      } catch (PoolFsException) {
        return 0; // published or deleted meanwhile
      }
    }
  }

  private void _CountFolder(string folder, IReadOnlyList<IVolumeIO> online, CopyTally tally, Stack<string> folders, HashSet<string> writing) {
    var files = new Dictionary<string, (long Bytes, List<Guid> Holders)>(PoolPaths.PathComparer);
    var below = new HashSet<string>(PoolPaths.PathComparer);
    foreach (var member in online) {
      foreach (var entry in _List(member, folder, false))
        if (entry.IsDirectory)
          below.Add(entry.Name);
        else
          Held(entry, member);

      foreach (var entry in _List(member, folder, true))
        if (!entry.IsDirectory)
          Held(entry, member);
    }

    var level = fs.Placement.DuplicationLevelFor(folder);
    foreach (var (name, (bytes, holders)) in files) {
      var path = folder.Length == 0 ? name : $"{folder}/{name}";
      if (fs.IsBeingWritten(path)) {
        writing.Add(path);
        tally.AddBeingWritten(path, bytes);
        continue;
      }

      // a copy that missed a write is none, unless no current one is in reach
      IReadOnlyList<Guid> current = [.. holders.Where(m => !fs.MissedAWrite(path, m))];
      if (current.Count == 0)
        current = holders;

      // it may have been on its way from one member to another while they were listed
      if (tally.CopiesOn(current) < level && tally.HasRoomForNames) {
        Guid[] now = [.. online.Where(m => (m.FileExists(path, false) || m.FileExists(path, true)) && !fs.MissedAWrite(path, m.MemberId)).Select(m => m.MemberId)];
        if (now.Length > 0)
          current = now;
      }

      tally.Add(path, bytes, current, level);
    }

    foreach (var name in below)
      folders.Push(folder.Length == 0 ? name : $"{folder}/{name}");

    void Held(VolumeEntry entry, IVolumeIO member) {
      if (files.TryGetValue(entry.Name, out var known))
        known.Holders.Add(member.MemberId);
      else
        files.Add(entry.Name, (entry.Length, [member.MemberId]));
    }
  }

  private static IEnumerable<VolumeEntry> _List(IVolumeIO member, string folder, bool shadow) {
    try {
      return member.List(folder, shadow).Where(e => !PoolPaths.IsHiddenName(e.Name));
    } catch (PoolFsException e) when (e.Error == PoolFsError.NotFound && (folder.Length > 0 || shadow)) {
      return []; // the member has nothing there; without its root it is gone
    }
  }
}
