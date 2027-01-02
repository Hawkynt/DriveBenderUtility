using DivisonM.EndToEnd.Tests.TestSupport;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

[SetUpFixture]
public class TestVolumesCleanup {

  [OneTimeTearDown]
  public void RemoveTheVolumes() => TestVolumes.Remove();

}
