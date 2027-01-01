using System.Text.Json;
using DivisonM.Vfs.History;

namespace DivisonM.Vfs.Overview;

/// <summary>Keeps a pool's last copy count beside its history, so an unmounted pool still has an answer.</summary>
public static class CopyCountStore {

  private const int _VERSION = 1;

  // members are named by their place in the list: a thousand names would repeat each id a thousand times
  private sealed record File(int Version, DateTime Utc, double Seconds, bool AllowSameDisk, CountedMember[] Members, Class[] Classes,
    long WritingFiles, long WritingBytes, Name[] Short, Name[] OnOneDisk);

  private sealed record Class(int[] M, int Level, long Files, long Bytes, long Largest);
  private sealed record Name(string P, long B, int[] M, int L);

  public static string PathOf(string configRoot, Guid poolId) => Path.Combine(PoolHistory.DirectoryOf(configRoot, poolId), "copies.json");

  public static void Save(IHostEnvironment host, Guid poolId, CopyCount count) {
    var ids = count.Members.Select((m, i) => (m.Id, i)).ToDictionary(m => m.Id, m => m.i);
    host.WriteAllTextAtomic(PathOf(host.ConfigRoot, poolId), JsonSerializer.Serialize(new File(
      _VERSION, count.Utc, count.Seconds, count.AllowSameDisk, [.. count.Members],
      [.. count.Classes.Select(c => new Class(Places(c.Members), c.Level, c.Files, c.Bytes, c.Largest))],
      count.BeingWritten.Files, count.BeingWritten.Bytes, Names(count.Short), Names(count.OnOneDisk))));

    int[] Places(IEnumerable<Guid> members) => [.. members.Where(ids.ContainsKey).Select(m => ids[m])];
    Name[] Names(IEnumerable<NamedFile> files) => [.. files.Select(f => new Name(f.Path, f.Bytes, Places(f.Members), f.Level))];
  }

  /// <returns>Null when the pool was never counted, or the file is damaged or of a later version.</returns>
  public static CopyCount? TryLoad(IHostEnvironment host, Guid poolId) {
    try {
      var path = PathOf(host.ConfigRoot, poolId);
      if (!host.FileExists(path) || JsonSerializer.Deserialize<File>(host.ReadAllText(path)) is not { Version: _VERSION } file)
        return null;

      return new() {
        Utc = file.Utc,
        Seconds = file.Seconds,
        AllowSameDisk = file.AllowSameDisk,
        Members = file.Members,
        Classes = [.. file.Classes.Select(c => new CopyClass(Ids(c.M), c.Level, c.Files, c.Bytes, c.Largest))],
        BeingWritten = new(file.WritingFiles, file.WritingBytes),
        Short = Names(file.Short),
        OnOneDisk = Names(file.OnOneDisk),
      };

      Guid[] Ids(int[] places) => [.. places.Select(p => file.Members[p].Id)];
      NamedFile[] Names(Name[] names) => [.. names.Select(n => new NamedFile(n.P, n.B, Ids(n.M), n.L))];
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]the last copy count of pool {poolId} cannot be read: {e.Message}");
      return null;
    }
  }
}
