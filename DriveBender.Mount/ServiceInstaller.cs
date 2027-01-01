using System.Diagnostics;
using DivisonM.Vfs;

namespace DivisonM.Mount;

/// <summary>
/// Unattended-mount installers (§6.12): a Windows service (FR-MOUNT-WIN-CLI) and a Linux
/// systemd unit + fstab helper (FR-MOUNT-FSTAB) so a manifest mounts before login / at
/// boot. Each command reports the exact effect and needs the elevation the OS requires.
/// </summary>
internal static class ServiceInstaller {

  private static string _ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "dbmount");

  #region Windows service

  public static int InstallWindowsService(string manifest, string? target) {
    if (!OperatingSystem.IsWindows()) {
      Console.Error.WriteLine("install-service is a Windows command; use install-systemd on Linux.");
      return 1;
    }

    var serviceName = _ServiceName(manifest);
    var targetArg = string.IsNullOrWhiteSpace(target) ? "" : $" --target \\\"{target}\\\"";
    var binPath = $"\"{_ExecutablePath}\" mount --manifest \"{manifest}\"{targetArg}";

    var create = _RunSc($"create {serviceName} binPath= \"{binPath}\" start= auto DisplayName= \"Drive Bender pool {Path.GetFileNameWithoutExtension(manifest)}\"");
    if (create != 0)
      return create;

    _RunSc($"description {serviceName} \"Mounts the Drive Bender pool defined by {manifest}\"");
    Console.WriteLine($"Installed Windows service '{serviceName}'. Start it with: sc start {serviceName}");
    Console.WriteLine("Remote-member credentials must be stored under the service account's credential store.");
    return 0;
  }

  public static int UninstallWindowsService(string manifest) {
    if (!OperatingSystem.IsWindows()) {
      Console.Error.WriteLine("uninstall-service is a Windows command.");
      return 1;
    }

    var serviceName = _ServiceName(manifest);
    _RunSc($"stop {serviceName}");
    var delete = _RunSc($"delete {serviceName}");
    if (delete == 0)
      Console.WriteLine($"Removed Windows service '{serviceName}'.");

    return delete;
  }

  private static string _ServiceName(string manifest) => "DriveBenderPool_" + Path.GetFileNameWithoutExtension(manifest);

  private static int _RunSc(string arguments) {
    var process = Process.Start(new ProcessStartInfo("sc.exe", arguments) { UseShellExecute = false });
    process!.WaitForExit();
    if (process.ExitCode != 0)
      Console.Error.WriteLine($"sc {arguments.Split(' ')[0]} failed (exit {process.ExitCode}); run from an elevated prompt.");

    return process.ExitCode;
  }

  #endregion

  #region Linux systemd + fstab helper

  public static int InstallSystemd(InstallSystemdOptions options, IHostEnvironment host, ManifestStore store, IPoolProvider provider) {
    if (!_IsRootOnLinux("install-systemd", "install-service"))
      return 1;

    // whoever calls sudo is who wants to use the pool; called by root itself it stays root's
    var user = SystemdFiles.Owner(options.Owner ?? $"{Environment.GetEnvironmentVariable("SUDO_UID")}:{Environment.GetEnvironmentVariable("SUDO_GID")}");
    if (options.Owner != null && user == null) {
      Console.Error.WriteLine($"'{options.Owner}' is no owner; give the numbers of a user and a group, as in 1000:1000.");
      return 1;
    }

    // the service runs as root and reads the registry of the machine, not the one of whoever calls sudo
    if (SystemdFiles.Instance(options.Manifest, host, store, provider) is not { } instance) {
      Console.Error.WriteLine($"No pool or manifest '{options.Manifest}' found in '{store.RegistryDirectory}'. A pool created without sudo is registered for your user only: give the path of its manifest, ~/.config/drivebenderutility/pools/<pool id>.json.");
      return 2;
    }

    var registered = Path.Combine(store.RegistryDirectory, instance + ".json");
    if (options.Enable && string.IsNullOrWhiteSpace(ManifestSerializer.Parse(host.ReadAllText(registered)).Mount?.Target)) {
      Console.Error.WriteLine("The pool has no mount location, so it cannot be mounted at boot. Set one first.");
      return 1;
    }

    var executable = Path.Combine(AppContext.BaseDirectory, "dbmount");
    var service = BootService.OfMachine;
    try {
      service.Install(instance, user, SystemdFiles.Unit(_Shipped("drivebender-pool@.service") ?? _DefaultUnit(), executable),
        _Shipped("mount.drivebender") is { } helper ? SystemdFiles.Helper(helper, executable) : null);
      Console.WriteLine($"Installed systemd unit '{service.UnitPath}' and /sbin/mount.drivebender.");

      if (options.Enable) {
        service.Enable(instance, options.Now);
        Console.WriteLine($"The pool is mounted at every boot{(options.Now ? ", and now" : "")}: {BootService.UnitOf(instance)}");
        return 0;
      }

      Console.WriteLine($"Enable this pool at boot with: systemctl enable --now {BootService.UnitOf(instance)}");
      Console.WriteLine($"Or add to /etc/fstab: {registered}  <mountpoint>  fuse.drivebender  {(user is var (uid, gid) ? $"uid={uid},gid={gid}" : "defaults")},_netdev  0 0");
      return 0;
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
      Console.Error.WriteLine($"install-systemd failed: {e.Message}");
      return 1;
    }
  }

  public static int UninstallSystemd(string manifest, IHostEnvironment host, ManifestStore store, IPoolProvider provider) {
    if (!_IsRootOnLinux("uninstall-systemd", "uninstall-service"))
      return 1;

    var service = BootService.OfMachine;
    if (SystemdFiles.InstalledInstance(manifest, host, store, provider, service.IsInstalled) is not { } instance) {
      Console.Error.WriteLine($"No boot service is set up for '{manifest}'.");
      return 2;
    }

    try {
      var removal = service.Uninstall(instance);
      Console.WriteLine($"Removed {BootService.UnitOf(instance)}; the pool and its files stay.");
      if (removal.UnitRemoved)
        Console.WriteLine(removal.HelperRemoved
          ? "It was the last pool: the shared unit and /sbin/mount.drivebender are gone too."
          : "It was the last pool: the shared unit is gone too; /sbin/mount.drivebender stays, as /etc/fstab names a pool.");
      return 0;
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
      Console.Error.WriteLine($"uninstall-systemd failed: {e.Message}");
      return 1;
    }
  }

  private static bool _IsRootOnLinux(string verb, string onWindows) {
    if (!OperatingSystem.IsLinux())
      Console.Error.WriteLine($"{verb} is a Linux command; use {onWindows} on Windows.");
    else if (!Environment.IsPrivilegedProcess)
      Console.Error.WriteLine($"{verb} needs root — re-run with sudo.");
    else
      return true;

    return false;
  }

  private static string? _Shipped(string script) {
    var path = Path.Combine(AppContext.BaseDirectory, "scripts", script);
    return File.Exists(path) ? File.ReadAllText(path) : null;
  }

  private static string _DefaultUnit() => """
    [Unit]
    Description=Drive Bender pool %i
    After=network-online.target
    Wants=network-online.target

    [Service]
    Type=simple
    ExecStart=/opt/drivebenderutility/dbmount mount --manifest /etc/drivebenderutility/pools/%i.json $DBMOUNT_OPTIONS
    Restart=on-failure
    RestartSec=10

    [Install]
    WantedBy=multi-user.target
    """;

  #endregion

  #region Windows shell association (FR-MOUNT-WIN-GUI)

  public static int RegisterShellAssociation() {
    if (!OperatingSystem.IsWindows()) {
      Console.Error.WriteLine("register-shell is a Windows command.");
      return 1;
    }

    var exe = _ExecutablePath;
    var commands = new[] {
      @"reg add ""HKCU\Software\Classes\.dbpool.json"" /ve /d ""DriveBender.Pool"" /f",
      @"reg add ""HKCU\Software\Classes\DriveBender.Pool"" /ve /d ""Drive Bender Pool Manifest"" /f",
      $@"reg add ""HKCU\Software\Classes\DriveBender.Pool\shell\mount\command"" /ve /d ""\""{exe}\"" mount --manifest \""%1\"""" /f",
    };

    foreach (var command in commands) {
      var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + command) { UseShellExecute = false });
      process!.WaitForExit();
      if (process.ExitCode != 0) {
        Console.Error.WriteLine("register-shell failed writing the file association.");
        return process.ExitCode;
      }
    }

    Console.WriteLine("Registered the right-click \"mount\" action for *.dbpool.json manifests (current user).");
    return 0;
  }

  #endregion

}
