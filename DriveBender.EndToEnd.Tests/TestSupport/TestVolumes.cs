using System.Diagnostics;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests.TestSupport;

/// <summary>
/// Two small volumes the suite makes for itself, so that scenarios about a second disk also run on a machine with one
/// (TST-BOTH): a <c>tmpfs</c> of fixed size on Linux, a virtual disk on Windows. Both are devices of their own and run full.
///
/// Mounting needs an administrator, so this happens only where it is expected: in CI, or with <c>DBE2E_VOLUMES=1</c>.
/// </summary>
public static class TestVolumes {

  private const int _SIZE_MIB = 256;
  private const int _COUNT = 2;

  private static readonly TimeSpan _PATIENCE = TimeSpan.FromMinutes(1);
  private static readonly string _root = Path.Combine(Path.GetTempPath(), "dbe2e-volumes-" + Guid.NewGuid().ToString("N")[..8]);
  private static readonly List<Action> _undo = [];
  private static readonly Lazy<IReadOnlyList<string>> _paths = new(_Make);

  /// <summary>Where the volumes are mounted; empty where they may not or cannot be made.</summary>
  public static IReadOnlyList<string> Paths => _paths.Value;

  private static bool _Allowed
    => Environment.GetEnvironmentVariable("CI") is { Length: > 0 } || Environment.GetEnvironmentVariable("DBE2E_VOLUMES") == "1";

  private static IReadOnlyList<string> _Make() {
    if (!_Allowed)
      return [];

    var made = new List<string>();
    try {
      Directory.CreateDirectory(_root);
      for (var i = 0; i < _COUNT; ++i)
        made.Add(OperatingSystem.IsWindows() ? _MakeVirtualDisk(i) : _MakeTmpfs(i));

      return made;
    } catch (Exception e) {
      // said aloud: the scenarios that wanted them skip themselves, and this is why
      TestContext.Progress.WriteLine($"[volumes] cannot make volumes here: {e.Message}");
      Remove();
      return [];
    }
  }

  private static string _MakeTmpfs(int index) {
    var path = Path.Combine(_root, "v" + index);
    Directory.CreateDirectory(path);
    // the source is the name of the disk to the pool, so each has its own
    _RunAsRoot("mount", "-t", "tmpfs", "-o", $"size={_SIZE_MIB}m,mode=0777", Path.GetFileName(_root) + "-" + index, path);
    _undo.Add(() => _RunAsRoot("umount", "-l", path));
    return path;
  }

  private static string _MakeVirtualDisk(int index) {
    var image = Path.Combine(_root, $"v{index}.vhdx");
    var taken = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
    var letter = "EFGHIJKL".First(l => !taken.Contains(l)); // test pools take theirs from the other end
    _undo.Add(() => _DiskPart($"select vdisk file=\"{image}\"", "detach vdisk"));
    _DiskPart($"create vdisk file=\"{image}\" maximum={_SIZE_MIB} type=expandable", $"select vdisk file=\"{image}\"", "attach vdisk",
      "create partition primary", "format fs=ntfs quick label=dbe2e", $"assign letter={letter}");
    return $"{letter}:\\";
  }

  private static void _DiskPart(params string[] commands) {
    var script = Path.Combine(_root, "diskpart.txt");
    File.WriteAllLines(script, commands);
    _Run("diskpart.exe", "/s", script);
  }

  private static void _RunAsRoot(string command, params string[] arguments) {
    try {
      _Run(command, arguments);
    } catch (InvalidOperationException) {
      _Run("sudo", ["-n", command, .. arguments]);
    }
  }

  private static void _Run(string command, params string[] arguments) {
    using var process = Process.Start(new ProcessStartInfo(command, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(_PATIENCE)) {
      process.Kill(true);
      throw new InvalidOperationException($"{command} did not end");
    }

    if (process.ExitCode != 0)
      throw new InvalidOperationException($"{command}: {output.Result} {error.Result}".ReplaceLineEndings(" "));
  }

  /// <summary>Takes the volumes away again.</summary>
  internal static void Remove() {
    foreach (var undo in _undo)
      try {
        undo();
      } catch (Exception e) {
        TestContext.Progress.WriteLine($"[volumes] {e.Message}");
      }

    _undo.Clear();
    try {
      if (Directory.Exists(_root))
        Directory.Delete(_root, true);
    } catch (Exception) {
      // best effort
    }
  }

}
