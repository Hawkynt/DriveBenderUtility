using DivisonM.Vfs;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>What an adapter writes down when it answers the operating system with an error (FR-ERRNO).</summary>
[TestFixture]
[Category("Unit")]
[NonParallelizable]
public class PoolFsExceptionTests {

  private static List<string> _LoggedBy(PoolFsError error) {
    var log = new List<string>();
    var previous = DriveBender.Logger;
    DriveBender.Logger = message => {
      lock (log)
        log.Add(message);
    };
    try {
      new PoolFsException(error, "why it failed").LogFault();
    } finally {
      DriveBender.Logger = previous;
    }

    lock (log)
      return [.. log.Where(l => l.Contains("why it failed"))];
  }

  [TestCase(PoolFsError.Offline)]
  [TestCase(PoolFsError.IoError)]
  [TestCase(PoolFsError.NoSpace)]
  [TestCase(PoolFsError.StaleHandle)]
  public void LogFault_GivenThePoolCouldNotDoIt_ThenErrorAndReasonAreLogged(PoolFsError error)
    => _LoggedBy(error).Should().ContainSingle().Which.Should().Be($"[Warning]{error} surfaced to the application: why it failed");

  [TestCase(PoolFsError.NotFound)]
  [TestCase(PoolFsError.Exists)]
  [TestCase(PoolFsError.NotEmpty)]
  [TestCase(PoolFsError.AccessDenied)]
  [TestCase(PoolFsError.IsADirectory)]
  [TestCase(PoolFsError.NotADirectory)]
  [TestCase(PoolFsError.InvalidArgument)]
  [TestCase(PoolFsError.NotSupported)]
  public void LogFault_GivenAnOrdinaryAnswer_ThenNothingIsLogged(PoolFsError error)
    => _LoggedBy(error).Should().BeEmpty();

}
