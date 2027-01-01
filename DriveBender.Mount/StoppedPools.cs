using DivisonM.Vfs;
using DivisonM.Vfs.Alarms;
using DivisonM.Vfs.Changes;

namespace DivisonM.Mount;

/// <summary>Notes that the process of a mounted pool is gone though nobody unmounted it (FR-UI-ALARMS).</summary>
public static class StoppedPools {

  public static void Note(IHostEnvironment host, MountEntry entry) {
    try {
      var finding = new Finding(AlarmKind.Stopped, "", AlarmLevel.Critical, Facts: new(Detail: entry.Target));
      // whoever noticed it first logs it: several processes look at the mounts
      if (AlarmStore.Of(host, entry.PoolId).Update(book => book.Open(AlarmKind.Stopped, "") != null ? book : book.With([finding], DateTime.UtcNow)))
        new ChangeRecorder(host.ConfigRoot, Actor.Unknown).Record(entry.PoolId, new ChangeNote(ChangeKind.Stopped, entry.Target));
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]pool '{entry.Name}' stopped without an unmount, which could not be noted: {e.Message}");
    }
  }
}
