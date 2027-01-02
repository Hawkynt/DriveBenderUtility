using System.Diagnostics;

namespace DivisonM.Mount;

/// <summary>
/// The boot service of a pool on Linux (FR-MOUNT-BOOT): an instance of the unit all pools share, with settings of its own.
/// </summary>
/// <param name="root">The root of the machine; another folder in tests.</param>
/// <param name="systemctl">Runs <c>systemctl</c> with these arguments and returns exit code and output.</param>
public sealed class BootService(string root, Func<IReadOnlyList<string>, (int ExitCode, string Output)> systemctl) {

  /// <summary>What went with a pool's service besides its own settings.</summary>
  public readonly record struct Removal(bool UnitRemoved, bool HelperRemoved);

  /// <param name="Installed">It is set up for the pool.</param>
  /// <param name="Enabled">It starts at boot.</param>
  /// <param name="Running">Its process runs.</param>
  /// <param name="Failing">It was started and does not stay up.</param>
  public readonly record struct Status(bool Installed, bool Enabled, bool Running, bool Failing);

  private const string _PREFIX = "drivebender-pool@";
  private const string _SUFFIX = ".service";
  private const string _SETTINGS = ".d";

  /// <summary>The service of this machine.</summary>
  public static BootService OfMachine { get; } = new("/", _Systemctl);

  /// <summary>Whether systemd runs this machine.</summary>
  public static bool IsSupported => OperatingSystem.IsLinux() && Directory.Exists("/run/systemd/system");

  public static string UnitOf(string instance) => _PREFIX + instance + _SUFFIX;

  private readonly string _units = Path.Combine(root, "etc/systemd/system");
  private readonly string _helper = Path.Combine(root, "sbin/mount.drivebender");
  private readonly string _helperAlias = Path.Combine(root, "sbin/mount.fuse.drivebender");

  public string UnitPath => Path.Combine(this._units, UnitOf(""));

  private string _SettingsOf(string instance) => Path.Combine(this._units, UnitOf(instance) + _SETTINGS);

  public bool IsInstalled(string instance) => Directory.Exists(this._SettingsOf(instance));

  /// <summary>The pools it is set up for.</summary>
  public IReadOnlyList<string> Installed()
    => !Directory.Exists(this._units) ? [] : [.. Directory.EnumerateDirectories(this._units, _PREFIX + "*" + _SUFFIX + _SETTINGS).Select(_InstanceIn)];

  /// <param name="owner">Whose files the pool shows; <see langword="null"/> leaves them root's.</param>
  /// <param name="helper">The text of the helper of <c>mount(8)</c>, <see langword="null"/> where it was not shipped.</param>
  public void Install(string instance, (uint Uid, uint Gid)? owner, string unit, string? helper) {
    File.WriteAllText(this.UnitPath, unit);

    var settings = this._SettingsOf(instance);
    Directory.CreateDirectory(settings);
    File.WriteAllText(Path.Combine(settings, "owner.conf"), SystemdFiles.OwnerSetting(owner));

    if (helper != null) {
      File.WriteAllText(this._helper, helper);
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(this._helper, (UnixFileMode)0b111_101_101 /* 0755 */);
      this._LinkHelper();
    }

    this._Reload();
  }

  /// <param name="now">Mounts it now as well; one that runs starts again, as only then it reads newer settings.</param>
  /// <exception cref="IOException">systemd refused.</exception>
  public void Enable(string instance, bool now) {
    this._Demand("enable", UnitOf(instance));
    if (now)
      this._Demand("restart", UnitOf(instance));
  }

  /// <summary>Stops a pool's service and takes it away; the files all pools share go with the last one.</summary>
  /// <exception cref="IOException">It could not be stopped; nothing is removed then.</exception>
  public Removal Uninstall(string instance) {
    this._Demand("stop", UnitOf(instance));
    this._Demand("disable", UnitOf(instance));
    Directory.Delete(this._SettingsOf(instance), true);

    var last = !this._HasOthers();
    var helperUnused = last && !this._FstabNamesAPool();
    if (last)
      File.Delete(this.UnitPath);
    if (helperUnused) {
      File.Delete(this._helperAlias);
      File.Delete(this._helper);
    }

    this._Reload();
    systemctl(["reset-failed", UnitOf(instance)]); // fails where there is nothing to forget
    return new(last, helperUnused);
  }

  public Status State(string instance) {
    if (!this.IsInstalled(instance))
      return default;

    var (_, output) = systemctl(["show", "--property=ActiveState,SubState,UnitFileState,Result", UnitOf(instance)]);
    var values = output.Split('\n').Select(line => line.Trim().Split('=', 2)).Where(pair => pair.Length == 2)
      .DistinctBy(pair => pair[0]).ToDictionary(pair => pair[0], pair => pair[1]);
    var active = values.GetValueOrDefault("ActiveState");
    return new(
      true,
      values.GetValueOrDefault("UnitFileState") == "enabled",
      active == "active",
      active == "failed" || (active == "activating" && values.GetValueOrDefault("SubState") == "auto-restart"));
  }

  private static string _InstanceIn(string path) => Path.GetFileName(path).Split(_SUFFIX)[0][_PREFIX.Length..];

  /// <summary>Whether a pool is left; those an earlier version set up may have a link of the boot only.</summary>
  private bool _HasOthers()
    => this.Installed().Count > 0
       || Directory.EnumerateDirectories(this._units, "*.wants").Any(folder => Directory.EnumerateFileSystemEntries(folder, _PREFIX + "*" + _SUFFIX).Any());

  private bool _FstabNamesAPool() {
    var fstab = Path.Combine(root, "etc/fstab");
    return File.Exists(fstab) && File.ReadLines(fstab)
      .Select(line => line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
      .Any(fields => fields.Length > 2 && !fields[0].StartsWith('#') && fields[2] is "drivebender" or "fuse.drivebender");
  }

  private void _LinkHelper() {
    try {
      File.Delete(this._helperAlias);
      File.CreateSymbolicLink(this._helperAlias, this._helper);
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
      // the primary helper name is enough; the fuse.-prefixed alias is a convenience
    }
  }

  private void _Reload() => this._Demand("daemon-reload");

  private void _Demand(params string[] arguments) {
    var (exitCode, output) = systemctl(arguments);
    if (exitCode != 0)
      throw new IOException($"systemctl {string.Join(' ', arguments)} failed: {(output.Length > 0 ? output : $"exit code {exitCode}")}");
  }

  /// <summary>Longer than systemd itself waits for a service to stop.</summary>
  private static readonly TimeSpan _PATIENCE = TimeSpan.FromMinutes(3);

  private static (int, string) _Systemctl(IReadOnlyList<string> arguments) {
    // in a chroot or container without systemd the files can be set up all the same
    if (!IsSupported)
      return arguments[0] is "enable" ? (1, "systemd does not run this machine") : (0, "");

    return Command.Run("systemctl", arguments, _PATIENCE);
  }

}

/// <summary>Runs a program to its end.</summary>
internal static class Command {

  /// <returns>Its exit code and what it wrote; -1 and the reason where it did not start or did not end in time.</returns>
  public static (int ExitCode, string Output) Run(string file, IEnumerable<string> arguments, TimeSpan patience) {
    try {
      using var process = Process.Start(new ProcessStartInfo(file, arguments) {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = true,
        UseShellExecute = false,
      })!;
      process.StandardInput.Close();
      var output = process.StandardOutput.ReadToEndAsync();
      var errors = process.StandardError.ReadToEndAsync();
      if (!process.WaitForExit(patience)) {
        process.Kill(true);
        return (-1, $"'{file}' did not answer within {patience.TotalSeconds:F0} s");
      }

      return (process.ExitCode, (output.Result + errors.Result).Trim());
    } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException) {
      return (-1, e.Message);
    }
  }

}
