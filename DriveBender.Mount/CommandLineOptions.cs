using CommandLine;

namespace DivisonM.Mount;

// `dbmount pool create …` is translated to the "pool-create" verb by the arg
// preprocessor in Program (CommandLineParser has no nested verbs).

[Verb("pool-create", HelpText = "Create a manifest pool from arbitrary member paths (drive roots, subfolders, UNC shares).")]
public sealed class PoolCreateOptions {
  [Option('n', "name", Required = true, HelpText = "Name of the new pool.")]
  public string Name { get; set; } = "";

  [Option('m', "member", Required = true, Min = 1, HelpText = "Member path(s): drive root (A:\\), subfolder (C:\\pools\\dir), or UNC share (\\\\server\\share\\pool).")]
  public IEnumerable<string> Members { get; set; } = [];

  [Option('l', "landing", HelpText = "Member path(s) that form the fast tier (SSD/NVMe landing zones).")]
  public IEnumerable<string> LandingZones { get; set; } = [];

  [Option("mount", HelpText = "Mount target: a drive letter (X:\\) or an empty directory.")]
  public string? MountTarget { get; set; }

  [Option("force", HelpText = "Consent to absorbing pre-existing content of a non-empty member folder into the pool.")]
  public bool Force { get; set; }
}

[Verb("pool-import", HelpText = "Import a pool from a manifest JSON file.")]
public sealed class PoolImportOptions {
  [Value(0, Required = true, MetaName = "manifest", HelpText = "Path to the *.dbpool.json manifest file.")]
  public string ManifestPath { get; set; } = "";

  [Option("force", HelpText = "Consent to absorbing pre-existing content of non-empty member folders.")]
  public bool Force { get; set; }
}

[Verb("pool-export", HelpText = "Export a pool's manifest as JSON.")]
public sealed class PoolExportOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Option('o', "output", HelpText = "Target file; writes to stdout when omitted.")]
  public string? Output { get; set; }
}

[Verb("pool-list", HelpText = "List all discovered pools (explicit manifests and native scan).")]
public sealed class PoolListOptions {
  [Option("json", HelpText = "Machine-readable JSON output.")]
  public bool Json { get; set; }
}

[Verb("pool-add-member", HelpText = "Add a member to an existing manifest pool.")]
public sealed class PoolAddMemberOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Option('m', "member", Required = true, HelpText = "Path of the new member.")]
  public string Member { get; set; } = "";

  [Option("role", Default = "capacity", HelpText = "capacity | landing | readonly | idle (idle: joins to receive a retiring disk's files, and takes nothing else).")]
  public string Role { get; set; } = "capacity";

  [Option("reserve", HelpText = "Bytes the pool must not consume on the member's volume (e.g. 20GiB).")]
  public string? Reserve { get; set; }

  [Option("credential", HelpText = "NAME of a stored credential for remote members (cred-ref:<name> or just <name>); store it first with 'credential-set'. Never pass the secret itself.")]
  public string? Credential { get; set; }

  [Option("force", HelpText = "Consent to absorbing pre-existing content of a non-empty folder.")]
  public bool Force { get; set; }
}

[Verb("pool-remove-member", HelpText = "Remove a member from a manifest pool; its data stays in place.")]
public sealed class PoolRemoveMemberOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Option('m', "member", Required = true, HelpText = "Member path or member id.")]
  public string Member { get; set; } = "";
}

[Verb("pool-adopt", HelpText = "Materialise a discovered native pool into an explicit, editable manifest — in place, no data is moved.")]
public sealed class PoolAdoptOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Native pool name or id.")]
  public string Pool { get; set; } = "";
}

[Verb("pool-repair-manifest", HelpText = "Reconcile divergent manifest copies (registry vs. member mirrors); highest version wins.")]
public sealed class PoolRepairManifestOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";
}

[Verb("pool-health", HelpText = "Check pool health (SMART, temperature, missing copies, inconsistent files); --deep also re-checksums everything for bit-rot; --fix corrects what it can.")]
public sealed class PoolHealthOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Option("deep", HelpText = "Re-checksum every file to detect silent bit-rot (reads all pool data — can take a long time).")]
  public bool Deep { get; set; }

  [Option("fix", HelpText = "Repair bit-rot from good copies, re-sync stale copies, resolve conflicts, and restore missing shadows/primaries (always deep).")]
  public bool Fix { get; set; }

  [Option("json", HelpText = "Print the report as JSON (used by the manager's transient worker).")]
  public bool Json { get; set; }
}

[Verb("pool-restore", HelpText = "Restore the pool to its duplication level (recreate missing shadows, promote surviving shadows).")]
public sealed class PoolRestoreOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Option("json", HelpText = "Print the result as JSON (used by the manager's transient worker).")]
  public bool Json { get; set; }
}

[Verb("pool-snapshot-take", HelpText = "Record the pool as it is now. Copies no data — see docs/Snapshots.md for what it costs later.")]
public sealed class PoolSnapshotTakeOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Value(1, Required = true, MetaName = "name", HelpText = "A name for the snapshot.")]
  public string Name { get; set; } = "";
}

[Verb("pool-snapshot-list", HelpText = "List the pool's snapshots: when each was taken, how many paths it names, and what it is holding.")]
public sealed class PoolSnapshotListOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Option("json", HelpText = "Print the listing as JSON.")]
  public bool Json { get; set; }
}

[Verb("pool-snapshot-delete", HelpText = "Forget a snapshot and release the versions only it was holding.")]
public sealed class PoolSnapshotDeleteOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Value(1, Required = true, MetaName = "id", HelpText = "Snapshot id, as shown by pool-snapshot-list.")]
  public string Id { get; set; } = "";
}

[Verb("pool-snapshot-restore", HelpText = "Put one file back as it was at a snapshot.")]
public sealed class PoolSnapshotRestoreOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Value(1, Required = true, MetaName = "id", HelpText = "Snapshot id.")]
  public string Id { get; set; } = "";

  [Value(2, Required = true, MetaName = "path", HelpText = "Pool-relative path of the file to put back.")]
  public string Path { get; set; } = "";
}

[Verb("pool-trash-list", HelpText = "List what the pool's recycle bin is holding: what was deleted, when, and how big.")]
public sealed class PoolTrashListOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Option("json", HelpText = "Print the listing as JSON.")]
  public bool Json { get; set; }
}

[Verb("pool-trash-restore", HelpText = "Put a deleted file back where it came from.")]
public sealed class PoolTrashRestoreOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Value(1, Required = true, MetaName = "path", HelpText = "The file's original pool-relative path, as shown by pool-trash-list.")]
  public string Path { get; set; } = "";
}

[Verb("pool-trash-purge", HelpText = "Apply the retention and size policy to the recycle bin now, oldest first.")]
public sealed class PoolTrashPurgeOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";
}

[Verb("pool-remove-media", HelpText = "Scatter a member's data over the remaining members, then remove it from the pool.")]
public sealed class PoolRemoveMediaOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Option('m', "member", Required = true, HelpText = "Member path or id to remove.")]
  public string? Member { get; set; }
}

[Verb("pool-replace-media", HelpText = "Migrate a member's data onto a replacement folder, then swap it in the manifest.")]
public sealed class PoolReplaceMediaOptions {
  [Value(0, Required = true, MetaName = "pool", HelpText = "Pool name or id.")]
  public string Pool { get; set; } = "";

  [Option("old", Required = true, HelpText = "Member path or id to replace.")]
  public string Old { get; set; } = "";

  [Option("new", Required = true, HelpText = "Replacement member folder.")]
  public string New { get; set; } = "";
}

[Verb("credential-set", HelpText = "Store a secret in the OS credential store; reference it from members as cred-ref:<name>.")]
public sealed class CredentialSetOptions {
  [Value(0, Required = true, MetaName = "name", HelpText = "Reference name (e.g. MyPool-server).")]
  public string Name { get; set; } = "";

  [Option('u', "user", Default = "", HelpText = "User name part of the credential.")]
  public string User { get; set; } = "";

  [Option("secret", HelpText = "The secret; omit to read it from stdin (recommended - keeps it out of shell history).")]
  public string? Secret { get; set; }
}

[Verb("credential-remove", HelpText = "Remove a stored secret.")]
public sealed class CredentialRemoveOptions {
  [Value(0, Required = true, MetaName = "name", HelpText = "Reference name.")]
  public string Name { get; set; } = "";
}

[Verb("credential-login", HelpText = "Run the OAuth browser login for a cloud provider (bring your own client id) and store the refresh token as cred-ref:<name>.")]
public sealed class CredentialLoginOptions {
  [Value(0, Required = true, MetaName = "name", HelpText = "Reference name (e.g. MyPool-gdrive).")]
  public string Name { get; set; } = "";

  [Option("provider", Required = true, HelpText = "One of: google, onedrive, dropbox, box, yandex, hidrive.")]
  public string Provider { get; set; } = "";

  [Option("client-id", Required = true, HelpText = "Your own registered OAuth client id for the provider.")]
  public string ClientId { get; set; } = "";

  [Option("client-secret", Default = "", HelpText = "Your registered OAuth client secret (required by most providers).")]
  public string ClientSecret { get; set; } = "";
}

[Verb("mount", HelpText = "Mount a pool manifest at a target (drive letter, directory, or Linux mountpoint).")]
public sealed class MountOptions {
  [Option("manifest", Required = true, HelpText = "Manifest path or pool id/name.")]
  public string Manifest { get; set; } = "";

  [Option('t', "target", HelpText = "Mount target; defaults to the manifest's mount.target.")]
  public string? Target { get; set; }

  [Option("owner", HelpText = "Linux, mounting as root: the user whose files the pool shows, as <uid>:<gid>; root without it.")]
  public string? Owner { get; set; }

  [Option("read-only", HelpText = "Mount read-only.")]
  public bool ReadOnly { get; set; }

  [Option("foreground", HelpText = "Stay attached to the console instead of daemonizing.")]
  public bool Foreground { get; set; }
}

[Verb("install-service", HelpText = "Install a Windows service that mounts a manifest at boot (FR-MOUNT-WIN-CLI).")]
public sealed class InstallServiceOptions {
  [Option("manifest", Required = true, HelpText = "Manifest path or pool id/name.")]
  public string Manifest { get; set; } = "";

  [Option('t', "target", HelpText = "Mount target; defaults to the manifest's mount.target.")]
  public string? Target { get; set; }
}

[Verb("uninstall-service", HelpText = "Remove the Windows service for a manifest.")]
public sealed class UninstallServiceOptions {
  [Option("manifest", Required = true, HelpText = "Manifest path or pool id/name.")]
  public string Manifest { get; set; } = "";
}

[Verb("install-systemd", HelpText = "Install the systemd unit + mount.drivebender fstab helper on Linux (FR-MOUNT-FSTAB).")]
public sealed class InstallSystemdOptions {
  [Option("manifest", Required = true, HelpText = "Manifest path or pool id/name.")]
  public string Manifest { get; set; } = "";

  [Option("owner", HelpText = "The user whose files the pool shows, as <uid>:<gid>; whoever called sudo without it.")]
  public string? Owner { get; set; }

  [Option("enable", HelpText = "Mount the pool at every boot from now on.")]
  public bool Enable { get; set; }

  [Option("now", HelpText = "With --enable: mount it now as well.")]
  public bool Now { get; set; }
}

[Verb("uninstall-systemd", HelpText = "Stop a pool's boot service on Linux and remove it; the pool and its files stay.")]
public sealed class UninstallSystemdOptions {
  [Option("manifest", Required = true, HelpText = "Manifest path or pool id/name.")]
  public string Manifest { get; set; } = "";
}

[Verb("register-shell", HelpText = "Register the right-click \"mount\" action for *.dbpool.json manifests (Windows, FR-MOUNT-WIN-GUI).")]
public sealed class RegisterShellOptions {
}

[Verb("serve", HelpText = "Run the local management web UI + API (animated live dashboard) on 127.0.0.1.")]
public sealed class ServeOptions {
  [Option('p', "port", Default = 9723, HelpText = "Localhost port for the management UI.")]
  public int Port { get; set; }

  [Option("open", HelpText = "Open the UI in the default browser.")]
  public bool OpenBrowser { get; set; }

  [Option("token", HelpText = "Fixed bearer token (the desktop shell passes a stable one so a daemon restart keeps the same URL, and open dialogs survive).")]
  public string? Token { get; set; }
}

[Verb("unmount", HelpText = "Unmount a mounted pool.")]
public sealed class UnmountOptions {
  [Value(0, Required = true, MetaName = "target", HelpText = "Mount target or pool id.")]
  public string Target { get; set; } = "";
}

[Verb("status", HelpText = "Show mount/daemon status.")]
public sealed class StatusOptions {
  [Option("json", HelpText = "Machine-readable JSON output.")]
  public bool Json { get; set; }
}

[Verb("list", HelpText = "List all discovered pools (alias of pool-list).")]
public sealed class ListOptions {
  [Option("json", HelpText = "Machine-readable JSON output.")]
  public bool Json { get; set; }
}
