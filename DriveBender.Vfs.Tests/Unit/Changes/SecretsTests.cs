using DivisonM.Vfs.Changes;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Changes;

[TestFixture]
[Category("Unit")]
public class SecretsTests {

  [TestCase("/mnt/disk1", "/mnt/disk1")]
  [TestCase("/mnt/a@b?c", "/mnt/a@b?c")] // a folder may be called that
  [TestCase("sftp://nas/share", "sftp://nas/share")]
  [TestCase("sftp://anna:geheim@nas/share", "sftp://nas/share")]
  [TestCase("sftp://anna:ge@heim@nas/share", "sftp://nas/share")]
  [TestCase("ftp://anna:ge/he:im@nas/share", "ftp://…@nas/share")]
  [TestCase("ftp://anna:ge#he?im@nas/share", "ftp://nas/share")]
  [TestCase("https://cloud/dav?sig=geheim", "https://cloud/dav")]
  [TestCase("cannot reach ftp://anna:ge heim@nas/share: refused", "cannot reach ftp://nas/share: refused")]
  public void Cut_GivenAText_ThenAccountPasswordAndQueryAreGone(string text, string expected) => Secrets.Cut(text).Should().Be(expected);

  [TestCase("ftp://anna:geheim@nas/share/photos/", "photos")]
  [TestCase("ftp://anna:geheim@nas", "nas")]
  [TestCase("/mnt/disk1", "disk1")]
  [TestCase("https://cloud/?sig=ab/geheim", "cloud")]
  public void NameOf_GivenNoLabel_ThenItIsTheEndOfTheAddress(string path, string expected)
    => Secrets.NameOf(new() { MemberId = Guid.NewGuid(), Path = path }).Should().Be(expected);

  [TestCase("remote.password", true)]
  [TestCase("remote.accessKey", true)]
  [TestCase("oauth.refresh_token", true)]
  [TestCase("duplication", false)]
  [TestCase("cache.read.maxSize", false)]
  public void IsNameOfOne(string setting, bool expected) => Secrets.IsNameOfOne(setting).Should().Be(expected);
}
