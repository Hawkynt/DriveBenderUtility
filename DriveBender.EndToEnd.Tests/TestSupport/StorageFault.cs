using System.Security.AccessControl;
using System.Security.Principal;

namespace DivisonM.EndToEnd.Tests.TestSupport;

/// <summary>
/// Makes a storage fail, or refuse writes, while its path stays: the dying disk, as opposed to the pulled one.
///
/// Windows denies it by an access rule that everything below inherits; a deny goes before every allow, also for an
/// administrator, once <see cref="BackupRights"/> are given up. Files are still seen and none can be opened. Linux can take the permission bits of folders only: the
/// pool shows the mode of a stored file as its own, so a changed one would be a changed file and not a failing disk. A
/// closed root hides the member's marker too, and the pool soon takes such a member for unplugged (docs/Issues.md).
/// Both are checked when a file is opened, so handles that are open already go on working.
/// </summary>
public static class StorageFault {

  private const UnixFileMode _READ = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
  private const UnixFileMode _PASS = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

#pragma warning disable CA1416 // names of rights, used on Windows only
  private const FileSystemRights _WRITES = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes
                                           | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles;
  private const FileSystemRights _ALL = _WRITES | FileSystemRights.ReadData | FileSystemRights.ReadExtendedAttributes;
#pragma warning restore CA1416

  /// <summary>Nothing in the storage can be opened, listed or created. False where the filesystem cannot do that.</summary>
  public static bool FailEverything(string storage)
    => _Apply(storage, UnixFileMode.None, _ALL);

  /// <summary>Everything can be read and nothing changed, as when a filesystem remounts itself read-only.</summary>
  public static bool RefuseWrites(string storage) => _Apply(storage, _READ | _PASS, _WRITES);

  /// <summary>Takes the fault away again.</summary>
  public static void Repair(string storage) {
    if (!OperatingSystem.IsWindows()) {
      _SetModes(storage, _READ | _PASS | UnixFileMode.UserWrite);
      return;
    }

    _Deny(storage, null);
  }

  private static bool _Apply(string storage, UnixFileMode folders, FileSystemRights denied) {
    try {
      if (OperatingSystem.IsWindows())
        _Deny(storage, denied);
      else
        _SetModes(storage, folders);
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) {
      return false; // a filesystem without permissions (vfat)
    }

    // root passes every permission bit, and vfat accepts a mode without keeping it
    try {
      File.WriteAllBytes(Path.Combine(storage, "probe.tmp"), []);
      File.Delete(Path.Combine(storage, "probe.tmp"));
      return false;
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
      return true;
    }
  }

  [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
  private static void _SetModes(string folder, UnixFileMode mode) {
    // readable first, or there is nothing to walk through
    File.SetUnixFileMode(folder, _READ | _PASS | UnixFileMode.UserWrite);
    foreach (var child in Directory.EnumerateDirectories(folder))
      _SetModes(child, mode);

    File.SetUnixFileMode(folder, mode);
  }

  [System.Runtime.Versioning.SupportedOSPlatform("windows")]
  private static void _Deny(string storage, FileSystemRights? denied) {
    using var identity = WindowsIdentity.GetCurrent();
    var directory = new DirectoryInfo(storage);
    var security = directory.GetAccessControl(AccessControlSections.Access);
    foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
      if (rule.AccessControlType == AccessControlType.Deny)
        security.RemoveAccessRuleSpecific(rule);

    if (denied is { } rights)
      security.AddAccessRule(new(identity.User!, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny));

    directory.SetAccessControl(security);
  }

}
