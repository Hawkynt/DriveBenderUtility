using System.Text.Json;
using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>The administrator's overview of a really mounted pool, compared with what then happens to it.</summary>
[TestFixture]
[Category("EndToEnd")]
[Category("Driver")]
[Category("ManagementApi")]
[NonParallelizable]
public class OverviewEndToEndTests {

  private static JsonElement _Result(JsonElement answer) {
    answer.GetProperty("ok").GetBoolean().Should().BeTrue($"{answer}");
    return answer.GetProperty("result");
  }

  private static JsonElement _Overview(ManagementDaemon daemon, MountedPool pool) {
    JsonElement answer = default;
    MountedPool.WaitUntil(() => (answer = daemon.GetJson($"api/pool/overview?pool={pool.PoolName}")).GetProperty("ok").GetBoolean(), TimeSpan.FromSeconds(30));
    return _Result(answer);
  }

  private static JsonElement _CountNow(ManagementDaemon daemon, MountedPool pool) {
    _Job(daemon, $"api/pool/overview/count?pool={pool.PoolName}");
    return _Overview(daemon, pool);
  }

  private static void _Job(ManagementDaemon daemon, string path) {
    var id = _Result(daemon.PostJson(path)).GetProperty("jobId").GetString();
    JsonElement state = default;
    MountedPool.WaitUntil(() => (state = _Result(daemon.PostJson($"api/job?id={id}"))).GetProperty("state").GetString() == "done", TimeSpan.FromSeconds(90))
      .Should().BeTrue($"{path} has to end: {state}");
    _Result(state.GetProperty("completed"));
  }

  private static (long Files, long Bytes) _Sum(JsonElement parent, string name) {
    var sum = parent.GetProperty(name);
    return (sum.GetProperty("files").GetInt64(), sum.GetProperty("bytes").GetInt64());
  }

  [Test]
  [Category("Exception")]
  [Description("The overview names the file that is on one disk only and the bytes a repair would copy; that disk is pulled, exactly that file cannot be read, and the repair copies as much.")]
  public void Overview_GivenADiskIsTakenOut_ThenWhatItForetoldIsWhatHappens() {
    using var daemon = ManagementDaemon.Start();
    var here = StorageDevices.DeviceIdOf(Path.GetTempPath());
    var second = StorageDevices.All.LastOrDefault(d => d.DeviceId != here);
    if (second == null)
      Assert.Ignore("needs a second storage device: on one alone the loss of a disk is the loss of the pool");

    using var pool = MountedPool.Create(members: 3, poolDefaults: MountedPool.DuplicatedOnOneDisk, storageDevices: [null, null, second!.Path]);
    var names = Enumerable.Range(0, 12).Select(i => $"f{i}.bin").ToArray();
    foreach (var (name, i) in names.Select((n, i) => (n, i)))
      File.WriteAllBytes(pool.PathTo(name), [.. Enumerable.Repeat((byte)i, 20_000 + i)]);
    foreach (var name in names)
      pool.WaitForPhysicalCopies(name, 2).Should().HaveCount(2);

    var whole = _CountNow(daemon, pool).GetProperty("protection");
    _Sum(whole, "whole").Files.Should().Be(12);

    // somebody deletes a copy on its disk by hand; the other one is on the second device
    var lone = names.First(n => pool.CopiesOnDetachedStorage(2, n).Count == 1);
    foreach (var storage in pool.StoragePaths.Take(2))
      foreach (var copy in Directory.EnumerateFiles(storage, lone, SearchOption.AllDirectories).ToArray())
        File.Delete(copy);

    var before = _CountNow(daemon, pool);
    _Sum(before.GetProperty("protection"), "tooFew").Files.Should().Be(1);
    before.GetProperty("verdict").GetString().Should().Be("warning");
    var listed = _Result(daemon.GetJson($"api/pool/overview/files?pool={pool.PoolName}")).GetProperty("files");
    listed.EnumerateArray().Select(f => f.GetProperty("path").GetString()).Should().Equal(lone);

    var disk = before.GetProperty("disks").EnumerateArray().Single(d => d.GetProperty("members").GetArrayLength() == 1);
    var loss = disk.GetProperty("loss");
    var onIt = names.Count(n => pool.CopiesOnDetachedStorage(2, n).Count == 1);
    loss.GetProperty("lostNames").EnumerateArray().Select(n => n.GetString()).Should().Equal(lone);
    loss.GetProperty("withoutRoom").GetInt64().Should().Be(0);

    pool.Eject(2);

    names.Where(n => !_CanRead(pool.PathTo(n))).Should().Equal(lone);
    _Job(daemon, $"api/restore?pool={pool.PoolName}");
    var after = _CountNow(daemon, pool);
    var protection = after.GetProperty("protection");
    _Sum(protection, "whole").Files.Should().Be(11, $"{after}");
    _Sum(protection, "unreachable").Should().Be(_Sum(loss, "lost"));
    _Sum(protection, "tooFew").Files.Should().Be(0);
    _Sum(loss, "toCopy").Files.Should().Be(onIt - 1, "every file with a copy there but the lost one had to be copied once");
    after.GetProperty("verdict").GetString().Should().Be("critical");
    after.GetProperty("attention").EnumerateArray().Select(a => a.GetProperty("what").GetString()).Should().Contain(["unreachable", "offline"]);
  }

  private static bool _CanRead(string path) {
    try {
      return File.ReadAllBytes(path).Length > 0;
    } catch (IOException) {
      return false;
    } catch (UnauthorizedAccessException) {
      return false;
    }
  }

  [Test]
  [Category("EdgeCase")]
  [Description("An unmounted pool still shows the result of its last copy count and when that was.")]
  public void Overview_GivenThePoolIsUnmounted_ThenItShowsTheLastCountAndItsTime() {
    using var daemon = ManagementDaemon.Start();
    using var pool = MountedPool.Create(poolDefaults: MountedPool.DuplicatedOnOneDisk);
    File.WriteAllBytes(pool.PathTo("a.bin"), new byte[1000]);
    pool.WaitForPhysicalCopies("a.bin", 2);
    var counted = _CountNow(daemon, pool).GetProperty("protection");

    pool.WhileUnmounted(() => {
      var overview = _Overview(daemon, pool);
      overview.GetProperty("mounted").GetBoolean().Should().BeFalse();
      overview.GetProperty("protection").GetProperty("countedUtc").GetDateTime().Should().Be(counted.GetProperty("countedUtc").GetDateTime());
      _Sum(overview.GetProperty("protection"), "whole").Should().Be((1, 1000));
      daemon.PostJson($"api/pool/overview/count?pool={pool.PoolName}").GetProperty("ok").GetBoolean().Should().BeFalse("nothing counts an unmounted pool");
    });
  }
}
