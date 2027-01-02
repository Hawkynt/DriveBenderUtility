using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DivisonM.EndToEnd.Tests.TestSupport;

/// <summary>Stops a process without ending it, so that whatever waits for its answer hangs, and lets it go on.</summary>
public static class ProcessPause {

  [DllImport("ntdll.dll")]
  private static extern int NtSuspendProcess(IntPtr process);

  [DllImport("ntdll.dll")]
  private static extern int NtResumeProcess(IntPtr process);

  public static void Pause(Process process) => _Do(process, "-STOP", NtSuspendProcess);

  public static void Resume(Process process) => _Do(process, "-CONT", NtResumeProcess);

  private static void _Do(Process process, string signal, Func<IntPtr, int> native) {
    if (OperatingSystem.IsWindows()) {
      var status = native(process.Handle);
      if (status != 0)
        throw new Win32Exception($"process {process.Id}: NTSTATUS 0x{status:X8}");

      return;
    }

    using var kill = Process.Start("kill", [signal, process.Id.ToString()]);
    kill.WaitForExit();
    if (kill.ExitCode != 0)
      throw new InvalidOperationException($"kill {signal} {process.Id} ended with {kill.ExitCode}");
  }

}
