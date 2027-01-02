using DivisonM.EndToEnd.Tests.TestSupport;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

[SetUpFixture]
public class TestVolumesCleanup {

  [OneTimeSetUp]
  public void ObeyPermissions() {
    var given = BackupRights.GiveUp();
    if (given.Count > 0)
      TestContext.Progress.WriteLine($"the suite was started with {string.Join(" and ", given)}, and gave them up");
  }

  [OneTimeTearDown]
  public void RemoveTheVolumes() => TestVolumes.Remove();

}
