using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>What the suite promises about itself (TST-BOTH); needs neither a driver nor a pool.</summary>
[TestFixture]
[Category("EndToEnd")]
public class SuiteRulesTests {

  private static T? _On<T>(MethodInfo test) where T : Attribute
    => test.GetCustomAttribute<T>() ?? test.DeclaringType!.GetCustomAttribute<T>();

  [Test]
  [Description("A scenario that does not run on both systems, or only by hand, says so and why in its description, which this table prints.")]
  public void Skip_GivenAScenarioOfOneSystem_ThenItsDescriptionSaysWhy() {
    var silent = new List<string>();
    foreach (var test in typeof(SuiteRulesTests).Assembly.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))) {
      if (!test.IsDefined(typeof(TestAttribute)) && !test.IsDefined(typeof(TestCaseSourceAttribute)) && !test.IsDefined(typeof(TestCaseAttribute)))
        continue;

      var wanted = _On<ExplicitAttribute>(test) != null ? "By hand: "
        : _On<PlatformAttribute>(test) is { } platform ? $"Only on {(platform.Include == "Win" ? "Windows" : platform.Include)}: "
        : null;

      var description = test.GetCustomAttribute<DescriptionAttribute>()?.Properties["Description"].Cast<string>().FirstOrDefault() ?? "";
      if (wanted != null && !description.Contains(wanted, StringComparison.Ordinal))
        silent.Add($"{test.DeclaringType!.Name}.{test.Name} lacks \"{wanted}…\"");
    }

    silent.Should().BeEmpty("\"skipped\" alone does not say whether anything is missing");
  }

  [Test]
  [Description("No scenario skips itself on one system in its code, where the table of scenarios cannot see the reason.")]
  public void Skip_GivenTheSources_ThenNoneDependsOnTheSystemAlone() => _SkipsByCode().Should().BeEmpty("[Platform] and the description are the place for that");

  private static string[] _SkipsByCode([CallerFilePath] string here = "") {
    var folder = Path.GetDirectoryName(here)!;
    if (!Directory.Exists(folder))
      Assert.Ignore($"the sources are not on this machine: {folder}");

    return [.. Directory.EnumerateFiles(folder, "*EndToEndTests.cs")
      .Where(f => Regex.IsMatch(File.ReadAllText(f), @"if \([^\n]*OperatingSystem\.Is(Windows|Linux)\(\)[^\n]*\)\s*\{?\s*Assert\.Ignore"))
      .Select(f => Path.GetFileName(f))];
  }

  [Test]
  [Description("A storage made to fail is still there, and nothing on it can be opened, listed or created until it is repaired.")]
  public void Fault_GivenAFailingStorage_ThenItIsPresentAndNothingOpens()
    => _WithAStorage((storage, file, nested) => {
      _MustHold(StorageFault.FailEverything(storage));

      Directory.Exists(storage).Should().BeTrue();
      if (OperatingSystem.IsWindows())
        File.Exists(file).Should().BeTrue("a pool takes a member whose marker is gone for unplugged, and that is another failure");

      _Refused(() => File.ReadAllBytes(file)).Should().BeTrue("reading");
      _Refused(() => File.ReadAllBytes(nested)).Should().BeTrue("reading in a folder below");
      _Refused(() => File.WriteAllText(file, "x")).Should().BeTrue("writing");
      _Refused(() => Directory.GetFileSystemEntries(storage)).Should().BeTrue("listing");
      _Refused(() => File.WriteAllText(Path.Combine(storage, "new"), "x")).Should().BeTrue("creating");
    });

  [Test]
  [Description("A storage made read-only answers every read and refuses to create, rename and delete until it is repaired.")]
  public void Fault_GivenAReadOnlyStorage_ThenItIsReadAndNotWritten()
    => _WithAStorage((storage, file, nested) => {
      _MustHold(StorageFault.RefuseWrites(storage));

      File.ReadAllText(file).Should().Be("a");
      File.ReadAllText(nested).Should().Be("b");
      Directory.GetFileSystemEntries(storage).Should().HaveCount(2);
      if (OperatingSystem.IsWindows())
        _Refused(() => File.WriteAllText(file, "x")).Should().BeTrue("writing");

      _Refused(() => File.WriteAllText(Path.Combine(Path.GetDirectoryName(nested)!, "new"), "x")).Should().BeTrue("creating");
      _Refused(() => File.Move(file, file + ".moved")).Should().BeTrue("renaming");
      _Refused(() => File.Delete(nested)).Should().BeTrue("deleting");
    });

  /// <summary>On Linux root passes every permission bit; on Windows nobody passes the access rule.</summary>
  private static void _MustHold(bool refused) {
    if (!refused && !OperatingSystem.IsWindows())
      Assert.Ignore("permission bits do not hold for this user on this filesystem");

    refused.Should().BeTrue("the access rule holds for an administrator too");
  }

  private static void _WithAStorage(Action<string, string, string> work) {
    var root = Path.Combine(Path.GetTempPath(), "dbe2e-fault-" + Guid.NewGuid().ToString("N")[..8]);
    var folder = Path.Combine(root, "folder");
    Directory.CreateDirectory(folder);
    var (file, nested) = (Path.Combine(root, "a"), Path.Combine(folder, "b"));
    File.WriteAllText(file, "a");
    File.WriteAllText(nested, "b");
    try {
      work(root, file, nested);
    } finally {
      StorageFault.Repair(root);
    }

    File.WriteAllText(file, "after");
    File.ReadAllText(nested).Should().Be("b");
    Directory.Delete(root, true);
  }

  private static bool _Refused(Action work) {
    try {
      work();
      return false;
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
      return true;
    }
  }

}
