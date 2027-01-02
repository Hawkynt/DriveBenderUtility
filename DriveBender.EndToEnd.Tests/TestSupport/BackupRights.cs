using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace DivisonM.EndToEnd.Tests.TestSupport;

/// <summary>
/// The two Windows privileges that pass every access rule when a file is listed, renamed or deleted.
///
/// An administrator has them switched off, but Git Bash, which the CI starts the suite from, switches them on for
/// itself and for all it starts. A storage made read-only then still let its files be renamed and deleted. Switched off
/// here, they are off for every mount process the suite starts too.
/// </summary>
public static class BackupRights {

  private const uint _SE_PRIVILEGE_ENABLED = 2;
  private const int _ERROR_NOT_ALL_ASSIGNED = 1300;

  [StructLayout(LayoutKind.Sequential, Pack = 4)]
  private struct TokenPrivileges {
    public uint Count;
    public long Luid;
    public uint Attributes;
  }

  [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "LookupPrivilegeValueW")]
  private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

  [DllImport("advapi32.dll", SetLastError = true)]
  private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges wanted, int length, out TokenPrivileges previous, out int previousLength);

  /// <summary>Switches them off for this process and what it starts from now on, and returns those that were on.</summary>
  public static IReadOnlyList<string> GiveUp() => OperatingSystem.IsWindows() ? _GiveUp() : [];

  [SupportedOSPlatform("windows")]
  private static List<string> _GiveUp() {
    using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.AdjustPrivileges);
    var wereOn = new List<string>();
    foreach (var name in (string[])["SeBackupPrivilege", "SeRestorePrivilege"]) {
      if (!LookupPrivilegeValue(null, name, out var luid))
        throw new Win32Exception();

      var off = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 0 };
      if (!AdjustTokenPrivileges(identity.Token, false, ref off, Marshal.SizeOf<TokenPrivileges>(), out var previous, out _))
        throw new Win32Exception();

      var error = Marshal.GetLastPInvokeError();
      if (error is not (0 or _ERROR_NOT_ALL_ASSIGNED)) // a user who is no administrator does not have them
        throw new Win32Exception(error);

      if (previous.Count > 0 && (previous.Attributes & _SE_PRIVILEGE_ENABLED) != 0)
        wereOn.Add(name);
    }

    return wereOn;
  }

}
