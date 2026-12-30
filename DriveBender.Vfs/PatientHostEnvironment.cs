using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace DivisonM.Vfs;

/// <summary>
/// A host whose drives may stop answering. A call that is not back in time fails with an
/// <see cref="IOException"/>, and until it does come back every further call on that drive fails at
/// once: a hung drive costs one wait, one thread and itself, never the other drives.
/// </summary>
/// <remarks>
/// For the manager, which looks at many drives and must keep answering; a mounted pool talks to its members directly.
/// Refusing a drive while a call is out also keeps writes in order: one that ends late cannot overtake a newer one.
/// </remarks>
/// <param name="host">The host that does the work.</param>
/// <param name="patience">How long one call may take.</param>
/// <param name="driveOf">The drive a path is on; paths that hang together have the same one.</param>
public sealed class PatientHostEnvironment(IHostEnvironment host, TimeSpan patience, Func<string, string> driveOf) : IHostEnvironment {

  private readonly ConcurrentDictionary<string, Task> _late = new(StringComparer.Ordinal);

  public PatientHostEnvironment(IHostEnvironment host, TimeSpan patience) : this(host, patience, DriveOf) { }

  /// <summary>
  /// The mount point or drive letter a path is on. Below the root of the system's own drive it is the path
  /// itself: a link there may lead to any other drive, whose silence is not the system drive's.
  /// </summary>
  public static string DriveOf(string path) {
    var full = Path.GetFullPath(path);
    var root = Path.GetPathRoot(full) ?? full;
    if (OperatingSystem.IsWindows())
      return root.Equals(Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase) ? full.ToUpperInvariant() : root.ToUpperInvariant();

    var mount = "/";
    try {
      foreach (var line in File.ReadLines("/proc/mounts")) {
        var fields = line.Split(' ');
        if (fields.Length < 2)
          continue;

        var point = PhysicalVolumeResolver.UnescapeProcField(fields[1]);
        if (point.Length > mount.Length && (full == point || full.StartsWith(point + "/", StringComparison.Ordinal)))
          mount = point;
      }
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
      // no mount table: every path stands for itself
    }

    return mount == "/" ? full : mount;
  }

  private T _Ask<T>(string path, Func<T> call) {
    // the manager's own files; without them there is nothing to manage, and the root is no pool member
    if (path.StartsWith(host.ConfigRoot, StringComparison.Ordinal))
      return call();

    var drive = driveOf(path);
    if (this._late.TryGetValue(drive, out var late)) {
      if (!late.IsCompleted)
        throw _NoAnswer(drive);

      this._late.TryRemove(new(drive, late));
    }

    // a thread of its own: hung calls must not use up the pool the requests are served from
    var answer = Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    try {
      if (answer.Wait(patience))
        return answer.Result;
    } catch (AggregateException e) {
      ExceptionDispatchInfo.Throw(e.InnerException!);
    }

    _ = answer.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    if (this._late.TryAdd(drive, answer))
      DriveBender.Logger($"[Warning]'{drive}' did not answer within {patience.TotalSeconds:0.#}s; it is left alone until it does");

    throw _NoAnswer(drive);
  }

  private static DriveSilentException _NoAnswer(string drive) => new($"'{drive}' does not answer");

  public string ConfigRoot => host.ConfigRoot;
  public IEnumerable<string> EnumerateVolumeRoots() => host.EnumerateVolumeRoots();

  // "cannot tell" is an error, never "no": a caller would take an unread marker for a free folder
  public bool FileExists(string path) => this._Ask(path, () => host.FileExists(path));
  public bool DirectoryExists(string path) => this._Ask(path, () => host.DirectoryExists(path));
  public string ReadAllText(string path) => this._Ask(path, () => host.ReadAllText(path));
  public void WriteAllTextAtomic(string path, string content) => this._Do(path, () => host.WriteAllTextAtomic(path, content));
  public void CreateDirectory(string path) => this._Do(path, () => host.CreateDirectory(path));
  public void DeleteFile(string path) => this._Do(path, () => host.DeleteFile(path));
  public void DeleteDirectory(string path, bool recursive) => this._Do(path, () => host.DeleteDirectory(path, recursive));
  public IEnumerable<string> EnumerateFiles(string directory, string pattern) => this._Ask(directory, () => host.EnumerateFiles(directory, pattern).ToArray());
  public IEnumerable<string> EnumerateDirectories(string directory) => this._Ask(directory, () => host.EnumerateDirectories(directory).ToArray());
  public VolumeIdentity GetVolumeIdentity(string path) => this._Ask(path, () => host.GetVolumeIdentity(path));

  private void _Do(string path, Action call) => this._Ask(path, () => { call(); return true; });
}

/// <summary>A drive did not answer in time, so nothing is known about what was asked.</summary>
public sealed class DriveSilentException(string message) : IOException(message);
