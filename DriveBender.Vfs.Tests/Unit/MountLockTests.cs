using DivisonM.Mount;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>One engine per pool on a machine, whichever registry it was mounted from (FR-MOUNT-ONE).</summary>
[TestFixture]
[Category("Unit")]
public class MountLockTests {

  private string _root = null!;

  [SetUp]
  public void SetUp() => this._root = Path.Combine(Path.GetTempPath(), "dblock-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void TearDown() {
    if (Directory.Exists(this._root))
      Directory.Delete(this._root, true);
  }

  private MountRegistry _Registry(string name) {
    var folder = Path.Combine(this._root, name);
    Directory.CreateDirectory(Path.Combine(folder, "mounts"));
    return new(new FakeHostEnvironment { ConfigRoot = folder });
  }

  [Test]
  [Category("Exception")]
  public void Lock_GivenAnotherRegistryHoldsThePool_ThenItIsRefusedUntilReleased() {
    if (!OperatingSystem.IsLinux())
      Assert.Ignore("Windows has one registry per machine");

    var pool = Guid.NewGuid();
    using (var first = this._Registry("root").TryAcquireMountLock(pool)) {
      first.Should().NotBeNull();
      this._Registry("user").TryAcquireMountLock(pool).Should().BeNull();
      using var other = this._Registry("user").TryAcquireMountLock(Guid.NewGuid());
      other.Should().NotBeNull("another pool is none of its business");
    }

    using var again = this._Registry("user").TryAcquireMountLock(pool);
    again.Should().NotBeNull();
  }

}
