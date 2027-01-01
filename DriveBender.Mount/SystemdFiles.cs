using System.Text;
using DivisonM.Vfs;

namespace DivisonM.Mount;

/// <summary>
/// What <c>install-systemd</c> writes (§6.12, FR-MOUNT-FSTAB): the template unit and the helper of <c>mount(8)</c> for the
/// place this <c>dbmount</c> lies in, and the instance of the unit that mounts a pool.
/// </summary>
public static class SystemdFiles {

  /// <summary>Where the shipped unit and helper expect <c>dbmount</c>; replaced by where it is.</summary>
  public const string PackagedExecutable = "/opt/drivebenderutility/dbmount";

  /// <summary>The unit with the path of this <c>dbmount</c>, quoted as systemd reads it.</summary>
  public static string Unit(string template, string executable)
    => template.Replace($"ExecStart={PackagedExecutable}", $"ExecStart={_UnitPath(executable)}", StringComparison.Ordinal);

  /// <summary>The helper with the path of this <c>dbmount</c>, quoted as the shell reads it.</summary>
  public static string Helper(string template, string executable)
    => template.Replace($"DBMOUNT={PackagedExecutable}", $"DBMOUNT='{executable.Replace("'", @"'\''", StringComparison.Ordinal)}'", StringComparison.Ordinal);

  /// <summary>
  /// The instance whose unit mounts a pool, which is the name of its file in the registry. A manifest that lies elsewhere is
  /// registered first, as the unit reads the registry only; <see langword="null"/> where there is no such pool.
  /// </summary>
  public static string? Instance(string manifest, IHostEnvironment host, ManifestStore store, IPoolProvider provider) {
    if (!host.FileExists(manifest)) {
      var pools = provider.Discover();
      var pool = Guid.TryParse(manifest, out var id)
        ? pools.FirstOrDefault(p => p.PoolId == id)
        : pools.FirstOrDefault(p => p.Name.Equals(manifest, StringComparison.OrdinalIgnoreCase));
      if (pool == null)
        return null;

      return _InRegistry(pool.Manifest, host, store);
    }

    var name = Path.GetFileNameWithoutExtension(manifest);
    return Path.GetFullPath(manifest) == Path.GetFullPath(Path.Combine(store.RegistryDirectory, name + ".json")) && _IsPlain(name)
      ? name
      : _InRegistry(ManifestSerializer.Parse(host.ReadAllText(manifest)), host, store);
  }

  /// <summary>
  /// The instance that was set up for a pool, which may be gone by now; registers nothing.
  /// <see langword="null"/> where there is none.
  /// </summary>
  public static string? InstalledInstance(string manifest, IHostEnvironment host, ManifestStore store, IPoolProvider provider, Func<string, bool> isInstalled) {
    string[] candidates;
    if (host.FileExists(manifest))
      candidates = [Path.GetFileNameWithoutExtension(manifest), ManifestSerializer.Parse(host.ReadAllText(manifest)).PoolId.ToString("D")];
    else if (Guid.TryParse(manifest, out var id))
      candidates = [id.ToString("D")];
    else
      candidates = [manifest, .. provider.Discover().Where(p => p.Name.Equals(manifest, StringComparison.OrdinalIgnoreCase)).Select(p => p.PoolId.ToString("D"))];

    return candidates.FirstOrDefault(name => _IsPlain(name) && isInstalled(name));
  }

  /// <summary>
  /// The setting of one instance: the unit is shared by all pools, who owns the files is not.
  /// </summary>
  public static string OwnerSetting((uint Uid, uint Gid)? owner)
    => owner is var (uid, gid) ? $"[Service]\nEnvironment=\"DBMOUNT_OPTIONS=--owner {uid}:{gid}\"\n" : "# the files are root's\n";

  /// <summary>Reads <c>uid:gid</c>; <see langword="null"/> where a text is none.</summary>
  public static (uint Uid, uint Gid)? Owner(string? text)
    => text?.Split(':') is [var user, var group] && _Id(user) is { } uid && _Id(group) is { } gid ? (uid, gid) : null;

  private static uint? _Id(string text)
    => uint.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id != uint.MaxValue ? id : null;

  private static string _InRegistry(PoolManifest manifest, IHostEnvironment host, ManifestStore store) {
    var registered = store.RegistryPathFor(manifest.PoolId);
    if (manifest.IsVirtual)
      store.Save(manifest); // found on the disks: this is its first manifest
    else if (!host.FileExists(registered) || ManifestSerializer.Parse(host.ReadAllText(registered)).Version < manifest.Version) {
      host.CreateDirectory(store.RegistryDirectory);
      host.WriteAllTextAtomic(registered, ManifestSerializer.Write(manifest)); // with its version: counted up, it would hide the next change
    }

    return manifest.PoolId.ToString("D");
  }

  /// <summary>Whether a name can be the instance of a unit as it is; systemd gives others a meaning of its own.</summary>
  private static bool _IsPlain(string name) => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

  private static string _UnitPath(string path) {
    var text = new StringBuilder("\"");
    foreach (var c in path)
      text.Append(c switch {
        '"' => "\\\"",
        '\\' => @"\\",
        '%' => "%%",
        '$' => "$$",
        _ => c.ToString(),
      });

    return text.Append('"').ToString();
  }

}
