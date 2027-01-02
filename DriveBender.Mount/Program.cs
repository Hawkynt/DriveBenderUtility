using System.Text.Json;
using CommandLine;
using DivisonM;
using DivisonM.Backends;
using DivisonM.Vfs;
using DivisonM.Vfs.Changes;
using Hawkynt.CloudStorage.OAuth;

namespace DivisonM.Mount;

internal static class Program {

  private const int ExitOk = 0;
  private const int ExitError = 1;
  private const int ExitNotFound = 2;
  private const int ExitNotImplemented = 3;

  private static int Main(string[] args) {
    // never let logging kill the process: a long-lived daemon/mount child whose parent's stdout
    // pipe broke would otherwise die inside a catch block the first time it tries to log
    DriveBender.Logger = message => {
      try {
        Console.WriteLine(message);
      } catch (IOException) {
        // stdout is gone (parent exited) — the process must keep serving/mounting regardless
      }
    };

    var host = new RealHostEnvironment();
    var store = new ManifestStore(host);
    var credentialStore = new CredentialStore(host);
    var registry = BackendRegistry.CreateDefault(host);
    using var remoteResolver = new BackendMemberResolver(registry, credentialStore);
    var provider = new PoolProvider(host, store, [new JsonManifestSource(store), new NativeScanSource(host)], remoteResolver: remoteResolver);
    var actor = Origin.OfProcess(args);
    var lifecycle = new PoolLifecycle(host, store, new(host.ConfigRoot, actor));
    var mountRegistry = new MountRegistry(host, actor, entry => StoppedPools.Note(host, entry));

    // the object-based ParseArguments overload — the generic MapResult caps at 16 verbs, we have more
    var verbTypes = new[] {
      typeof(PoolCreateOptions), typeof(PoolImportOptions), typeof(PoolExportOptions), typeof(PoolListOptions),
      typeof(PoolAddMemberOptions), typeof(PoolRemoveMemberOptions), typeof(PoolAdoptOptions), typeof(PoolRepairManifestOptions),
      typeof(PoolHealthOptions), typeof(PoolRestoreOptions), typeof(PoolRemoveMediaOptions), typeof(PoolReplaceMediaOptions),
      typeof(PoolTrashListOptions), typeof(PoolTrashRestoreOptions), typeof(PoolTrashPurgeOptions),
      typeof(PoolSnapshotTakeOptions), typeof(PoolSnapshotListOptions), typeof(PoolSnapshotDeleteOptions), typeof(PoolSnapshotRestoreOptions),
      typeof(CredentialSetOptions), typeof(CredentialRemoveOptions), typeof(CredentialLoginOptions),
      typeof(InstallServiceOptions), typeof(UninstallServiceOptions), typeof(InstallSystemdOptions), typeof(UninstallSystemdOptions), typeof(RegisterShellOptions),
      typeof(ServeOptions),
      typeof(MountOptions), typeof(UnmountOptions), typeof(StatusOptions), typeof(ListOptions),
    };

    return Parser.Default.ParseArguments(_TranslateVerbs(args), verbTypes).MapResult(
      parsed => _Guard(() => parsed switch {
        PoolCreateOptions o => _PoolCreate(lifecycle, o),
        PoolImportOptions o => _PoolImport(lifecycle, o),
        PoolExportOptions o => _PoolExport(provider, lifecycle, o),
        PoolListOptions o => _PoolList(provider, o.Json),
        PoolAddMemberOptions o => _PoolAddMember(provider, lifecycle, credentialStore, o),
        PoolRemoveMemberOptions o => _PoolRemoveMember(provider, lifecycle, o),
        PoolAdoptOptions o => _PoolAdopt(provider, lifecycle, o),
        PoolRepairManifestOptions o => _PoolRepairManifest(provider, store, o),
        PoolHealthOptions o => PoolOpsCommand.Health(host, provider, remoteResolver, mountRegistry, o),
        PoolRestoreOptions o => PoolOpsCommand.Restore(host, provider, remoteResolver, mountRegistry, o),
        PoolSnapshotTakeOptions o => PoolOpsCommand.SnapshotTake(provider, mountRegistry, o),
        PoolSnapshotListOptions o => PoolOpsCommand.SnapshotList(provider, mountRegistry, o),
        PoolSnapshotDeleteOptions o => PoolOpsCommand.SnapshotDelete(provider, mountRegistry, o),
        PoolSnapshotRestoreOptions o => PoolOpsCommand.SnapshotRestore(provider, mountRegistry, o),
        PoolTrashListOptions o => PoolOpsCommand.TrashList(host, provider, remoteResolver, o),
        PoolTrashRestoreOptions o => PoolOpsCommand.TrashRestore(host, provider, remoteResolver, mountRegistry, o),
        PoolTrashPurgeOptions o => PoolOpsCommand.TrashPurge(host, provider, remoteResolver, mountRegistry, o),
        PoolRemoveMediaOptions o => PoolOpsCommand.RemoveMedia(host, store, provider, lifecycle, remoteResolver, mountRegistry, o),
        PoolReplaceMediaOptions o => PoolOpsCommand.ReplaceMedia(host, store, provider, lifecycle, remoteResolver, mountRegistry, o),
        CredentialSetOptions o => _CredentialSet(credentialStore, o),
        CredentialRemoveOptions o => _CredentialRemove(credentialStore, o),
        CredentialLoginOptions o => _CredentialLogin(credentialStore, o),
        InstallServiceOptions o => ServiceInstaller.InstallWindowsService(o.Manifest, o.Target),
        UninstallServiceOptions o => ServiceInstaller.UninstallWindowsService(o.Manifest),
        InstallSystemdOptions o => ServiceInstaller.InstallSystemd(o, host, store, provider),
        UninstallSystemdOptions o => ServiceInstaller.UninstallSystemd(o.Manifest, host, store, provider),
        RegisterShellOptions => ServiceInstaller.RegisterShellAssociation(),
        ServeOptions o => _Serve(host, lifecycle, remoteResolver, credentialStore, mountRegistry, o),
        MountOptions o => MountCommand.Run(host, store, provider, remoteResolver, mountRegistry, o),
        UnmountOptions o => _Unmount(mountRegistry, o),
        StatusOptions o => _Status(mountRegistry, o),
        ListOptions o => _PoolList(provider, o.Json),
        _ => ExitError,
      }),
      _ => ExitError
    );
  }

  /// <summary>How long the manager waits for one call on a drive (NFR-UI-STEADY).</summary>
  private static readonly TimeSpan _DRIVE_PATIENCE = TimeSpan.FromSeconds(3);

  /// <summary>How long the manager waits for a remote member; connecting to a healthy one takes seconds.</summary>
  private static readonly TimeSpan _REMOTE_PATIENCE = TimeSpan.FromSeconds(10);

  /// <summary>
  /// The manager looks at every drive of the host and must keep answering, so it looks and saves settings
  /// through a host that gives up on a silent drive. Only <paramref name="lifecycle"/> keeps the real one:
  /// creating, extending, recovering and deleting pools may take long and must not be cut off half way.
  /// </summary>
  private static int _Serve(IHostEnvironment host, PoolLifecycle lifecycle, BackendMemberResolver remoteResolver, CredentialStore credentials, MountRegistry mountRegistry, ServeOptions options) {
    var patient = new PatientHostEnvironment(host, _DRIVE_PATIENCE);
    var store = new ManifestStore(patient);
    var provider = new PoolProvider(patient, store, [new JsonManifestSource(store), new NativeScanSource(patient)],
      remoteResolver: new PatientRemoteResolver(remoteResolver, _REMOTE_PATIENCE));
    return new ServeCommand(patient, store, provider, new PoolLifecycle(patient, store, new(host.ConfigRoot, mountRegistry.Actor)), lifecycle, remoteResolver, credentials, mountRegistry).Run(options);
  }

  /// <summary>Accepts the documented two-token form (`dbmount pool create …`) by folding it into the internal "pool-create" verb.</summary>
  private static string[] _TranslateVerbs(string[] args) {
    if (args.Length >= 2 && args[0].Equals("pool", StringComparison.OrdinalIgnoreCase) && !args[1].StartsWith('-'))
      args = ["pool-" + args[1], .. args.Skip(2)];
    else if (args.Length >= 2 && args[0].Equals("credential", StringComparison.OrdinalIgnoreCase) && !args[1].StartsWith('-'))
      args = ["credential-" + args[1], .. args.Skip(2)];

    return _GroupRepeatedOptions(args, new() {
      ["--member"] = "--member",
      ["-m"] = "--member",
      ["--landing"] = "--landing",
      ["-l"] = "--landing",
    });
  }

  /// <summary>
  /// The documented CLI repeats multi-value options (`--member A --member B`, §6.0.6);
  /// CommandLineParser wants one occurrence with several values, so repeats are folded.
  /// </summary>
  private static string[] _GroupRepeatedOptions(string[] args, Dictionary<string, string> aliasToCanonical) {
    var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    var result = new List<string>();
    var firstOccurrence = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    for (var i = 0; i < args.Length; ++i) {
      var arg = args[i];
      if (!aliasToCanonical.TryGetValue(arg, out var canonical)) {
        result.Add(arg);
        continue;
      }

      if (!values.TryGetValue(canonical, out var list)) {
        values.Add(canonical, list = []);
        firstOccurrence.Add(canonical, result.Count);
        result.Add(canonical);
      }

      while (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
        list.Add(args[++i]);
    }

    // splice collected values in after each option's first occurrence, last first so indices stay valid
    foreach (var (canonical, index) in firstOccurrence.OrderByDescending(pair => pair.Value))
      result.InsertRange(index + 1, values[canonical]);

    return [.. result];
  }

  private static int _Guard(Func<int> action) {
    try {
      return action();
    } catch (NonDestructiveViolationException e) {
      Console.Error.WriteLine($"Refused: {e.Message}");
      return ExitError;
    } catch (ManifestException e) {
      Console.Error.WriteLine($"Error: {e.Message}");
      return ExitError;
    } catch (PoolFsException e) {
      Console.Error.WriteLine($"Error ({e.Error}): {e.Message}");
      return ExitError;
    } catch (IOException e) {
      Console.Error.WriteLine($"I/O error: {e.Message}");
      return ExitError;
    } catch (UnauthorizedAccessException e) {
      Console.Error.WriteLine($"Access denied: {e.Message}");
      return ExitError;
    } catch (Exception e) {
      // last resort: an unexpected failure (e.g. a native driver version mismatch throwing
      // TypeInitializationException) should exit with a readable message, not an unhandled crash
      var inner = e;
      while (inner.InnerException != null)
        inner = inner.InnerException;
      Console.Error.WriteLine($"Error: {inner.Message}");
      return ExitError;
    }
  }

  private static int _NotImplemented(string verb) {
    Console.Error.WriteLine($"'{verb}' requires the mount engine (milestone M1) and is not available yet.");
    return ExitNotImplemented;
  }

  private static PoolRef? _FindPool(IPoolProvider provider, string nameOrId) {
    var pools = provider.Discover();
    if (Guid.TryParse(nameOrId, out var id))
      return pools.FirstOrDefault(p => p.PoolId == id);

    return pools.FirstOrDefault(p => p.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase));
  }

  private static int _PoolCreate(PoolLifecycle lifecycle, PoolCreateOptions options) {
    var landing = new HashSet<string>(options.LandingZones, StringComparer.OrdinalIgnoreCase);
    var members = options.Members
      .Concat(options.LandingZones)
      .Distinct(StringComparer.OrdinalIgnoreCase)
      .Select(path => new PoolLifecycle.MemberSpec(path, landing.Contains(path) ? MemberRole.Landing : MemberRole.Capacity))
      .ToArray();

    var manifest = lifecycle.Create(options.Name, members, options.MountTarget, options.Force);
    Console.WriteLine($"Created pool '{manifest.Name}' ({manifest.PoolId}) with {manifest.Members.Count} member(s).");
    return ExitOk;
  }

  private static int _PoolImport(PoolLifecycle lifecycle, PoolImportOptions options) {
    if (!File.Exists(options.ManifestPath)) {
      Console.Error.WriteLine($"Manifest file not found: {options.ManifestPath}");
      return ExitNotFound;
    }

    var manifest = lifecycle.Import(File.ReadAllText(options.ManifestPath), options.Force);
    Console.WriteLine($"Imported pool '{manifest.Name}' ({manifest.PoolId}).");
    return ExitOk;
  }

  private static int _PoolExport(IPoolProvider provider, PoolLifecycle lifecycle, PoolExportOptions options) {
    var pool = _FindPool(provider, options.Pool);
    if (pool == null) {
      Console.Error.WriteLine($"No pool named '{options.Pool}'.");
      return ExitNotFound;
    }

    var json = lifecycle.Export(pool.Manifest);
    if (options.Output == null)
      Console.WriteLine(json);
    else {
      File.WriteAllText(options.Output, json);
      Console.WriteLine($"Exported '{pool.Name}' to {options.Output}.");
    }

    return ExitOk;
  }

  private static int _PoolList(IPoolProvider provider, bool json) {
    var pools = provider.Discover();
    if (json) {
      var report = pools.Select(p => {
        var health = provider.Inspect(p);
        return new {
          poolId = p.PoolId,
          name = p.Name,
          source = p.IsVirtual ? "native-scan" : "manifest",
          degraded = health.IsDegraded,
          bytesFree = health.BytesFree,
          bytesTotal = health.BytesTotal,
          members = health.Members.Select(m => new {
            memberId = m.MemberId,
            path = m.ResolvedPath,
            role = m.Role.ToString().ToLowerInvariant(),
            online = m.Online,
            physicalVolume = m.PhysicalVolumeId,
          }),
          warnings = health.Warnings,
        };
      });
      Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
      return ExitOk;
    }

    if (pools.Count == 0) {
      Console.WriteLine("No pools found.");
      return ExitOk;
    }

    foreach (var pool in pools) {
      var health = provider.Inspect(pool);
      Console.WriteLine($"Pool: {pool.Name} ({pool.PoolId})");
      Console.WriteLine($"  Source: {(pool.IsVirtual ? "native scan (adopt with 'pool adopt' to edit)" : "manifest")}");
      Console.WriteLine($"  Free: {DriveBender.SizeFormatter.Format((ulong)Math.Max(0, health.BytesFree))} / {DriveBender.SizeFormatter.Format((ulong)Math.Max(0, health.BytesTotal))}");
      foreach (var member in health.Members)
        Console.WriteLine($"    - [{member.Role,-8}] {member.ResolvedPath} {(member.Online ? "" : "(OFFLINE)")}");
      foreach (var warning in health.Warnings)
        Console.WriteLine($"  ! {warning}");
      Console.WriteLine();
    }

    return ExitOk;
  }

  private static int _PoolAddMember(IPoolProvider provider, PoolLifecycle lifecycle, CredentialStore credentials, PoolAddMemberOptions options) {
    var pool = _FindPool(provider, options.Pool);
    if (pool == null) {
      Console.Error.WriteLine($"No pool named '{options.Pool}'.");
      return ExitNotFound;
    }

    var role = options.Role.ToLowerInvariant() switch {
      "capacity" => MemberRole.Capacity,
      "landing" => MemberRole.Landing,
      "readonly" => MemberRole.ReadOnly,
      "idle" => MemberRole.Idle,
      _ => throw new ManifestException($"Unknown role '{options.Role}' (capacity | landing | readonly | idle)"),
    };

    var reserve = options.Reserve == null ? 0 : SizeSpec.ParseBytes(options.Reserve);
    // '--credential' takes a reference NAME, but the flag reads like it wants the credential, and a
    // secret pasted here used to be minted into the reference itself and written to the manifest —
    // which pool-export then hands out. A secret cannot be un-shared, so refuse anything that does
    // not already name an entry in the store. This also catches the ordinary typo at add time
    // rather than at mount time.
    string? credentialReference = null;
    if (options.Credential != null) {
      var name = CredentialStore.NormalizeReference(options.Credential);
      if (credentials.Resolve(name) == null) {
        // deliberately quotes nothing back: if the operator did paste a secret here, repeating it
        // would put it in terminal scrollback and CI logs, which is the disclosure being prevented
        Console.Error.WriteLine("That credential name is not in the credential store. Store the secret first "
                                + "with 'dbmount credential-set <name>', then reference it here by NAME — "
                                + "a secret passed here would be written to the pool manifest.");
        return ExitError;
      }

      credentialReference = "cred-ref:" + name;
    }

    var manifest = lifecycle.AddMember(pool.Manifest, new(options.Member, role, ReserveBytes: reserve, Credential: credentialReference), options.Force);
    Console.WriteLine($"Added '{options.Member}' to pool '{manifest.Name}' ({manifest.Members.Count} members).");
    return ExitOk;
  }

  private static int _PoolRemoveMember(IPoolProvider provider, PoolLifecycle lifecycle, PoolRemoveMemberOptions options) {
    var pool = _FindPool(provider, options.Pool);
    if (pool == null) {
      Console.Error.WriteLine($"No pool named '{options.Pool}'.");
      return ExitNotFound;
    }

    var member = Guid.TryParse(options.Member, out var memberId)
      ? pool.Manifest.FindMember(memberId)
      : pool.Manifest.Members.FirstOrDefault(m => m.Path.Equals(options.Member, StringComparison.OrdinalIgnoreCase));

    if (member == null) {
      Console.Error.WriteLine($"Pool '{pool.Name}' has no member '{options.Member}'.");
      return ExitNotFound;
    }

    var manifest = lifecycle.RemoveMember(pool.Manifest, member.MemberId);
    Console.WriteLine($"Removed '{member.Path}' from pool '{manifest.Name}'; its data stays in place.");
    return ExitOk;
  }

  private static int _PoolAdopt(IPoolProvider provider, PoolLifecycle lifecycle, PoolAdoptOptions options) {
    var pool = _FindPool(provider, options.Pool);
    if (pool == null) {
      Console.Error.WriteLine($"No pool named '{options.Pool}'.");
      return ExitNotFound;
    }

    var manifest = lifecycle.Adopt(pool);
    Console.WriteLine($"Adopted native pool '{manifest.Name}' ({manifest.PoolId}) into an explicit manifest — no data was moved.");
    return ExitOk;
  }

  private static int _Unmount(MountRegistry registry, UnmountOptions options) {
    var entry = registry.Find(options.Target);
    if (entry == null) {
      Console.Error.WriteLine($"No mounted pool matches '{options.Target}'.");
      return ExitNotFound;
    }

    Console.WriteLine($"Requesting clean unmount of '{entry.Name}' at '{entry.Target}'…");
    registry.RequestStop(entry.PoolId);

    // wait for the mounting process to flush and deregister
    for (var i = 0; i < 100; ++i) {
      if (registry.Find(options.Target) == null) {
        Console.WriteLine("Unmounted.");
        return ExitOk;
      }

      Thread.Sleep(200);
    }

    Console.Error.WriteLine("Unmount request sent, but the mount is still active — the mounting process may be busy.");
    return ExitError;
  }

  private static int _Status(MountRegistry registry, StatusOptions options) {
    var entries = registry.List();
    if (options.Json) {
      Console.WriteLine(JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
      return ExitOk;
    }

    if (entries.Count == 0) {
      Console.WriteLine("No pools are currently mounted.");
      return ExitOk;
    }

    foreach (var entry in entries)
      Console.WriteLine($"{entry.Name}  ->  {entry.Target}  [{entry.Backend}, pid {entry.ProcessId}, since {entry.StartedUtc}]");

    return ExitOk;
  }

  private static int _CredentialSet(CredentialStore credentials, CredentialSetOptions options) {
    var secret = options.Secret;
    if (secret == null) {
      Console.Error.Write("Secret (input hidden): ");
      secret = _ReadSecretFromConsole();
    }

    if (string.IsNullOrEmpty(secret)) {
      Console.Error.WriteLine("Empty secret — nothing stored.");
      return ExitError;
    }

    credentials.Store(options.Name, options.User, secret);
    Console.WriteLine($"Stored credential '{CredentialStore.NormalizeReference(options.Name)}'; reference it from members as cred-ref:{CredentialStore.NormalizeReference(options.Name)}");
    return ExitOk;
  }

  private static string _ReadSecretFromConsole() {
    if (Console.IsInputRedirected)
      return Console.In.ReadToEnd().Trim();

    var buffer = new System.Text.StringBuilder();
    while (true) {
      var key = Console.ReadKey(intercept: true);
      if (key.Key == ConsoleKey.Enter) {
        Console.Error.WriteLine();
        return buffer.ToString();
      }

      if (key.Key == ConsoleKey.Backspace) {
        if (buffer.Length > 0)
          buffer.Length -= 1;
        continue;
      }

      if (key.KeyChar != '\0')
        buffer.Append(key.KeyChar);
    }
  }

  private static int _CredentialLogin(CredentialStore credentials, CredentialLoginOptions options) {
    Func<string, string, OAuth2Config>? factory = options.Provider.Trim().ToLowerInvariant() switch {
      "google" or "gdrive" or "googledrive" => (id, secret) => CloudOAuthProviders.GoogleDrive(id, secret),
      "onedrive" or "microsoft" => (id, secret) => CloudOAuthProviders.OneDrive(id, secret),
      "dropbox" => (id, secret) => CloudOAuthProviders.Dropbox(id, secret),
      "box" => (id, secret) => CloudOAuthProviders.Box(id, secret),
      "yandex" => (id, secret) => CloudOAuthProviders.YandexDisk(id, secret),
      "hidrive" or "strato" => (id, secret) => CloudOAuthProviders.HiDrive(id, secret),
      _ => null,
    };

    if (factory == null) {
      Console.Error.WriteLine($"Unknown provider '{options.Provider}'. Use one of: google, onedrive, dropbox, box, yandex, hidrive.");
      return ExitError;
    }

    var config = factory(options.ClientId, options.ClientSecret);
    Console.Error.WriteLine("Opening your browser to authorize; complete the consent there. Waiting for the redirect…");

    OAuth2Token token;
    try {
      token = new LoopbackAuthorizer(new OAuth2Client(new HttpClient())).AuthorizeAsync(config).GetAwaiter().GetResult();
    } catch (Exception e) {
      Console.Error.WriteLine($"Login failed: {e.Message}");
      return ExitError;
    }

    if (string.IsNullOrEmpty(token.RefreshToken)) {
      Console.Error.WriteLine("The provider returned no refresh token. Ensure offline access is granted and re-run the login.");
      return ExitError;
    }

    var secret = JsonSerializer.Serialize(new {
      clientId = options.ClientId,
      clientSecret = options.ClientSecret,
      refreshToken = token.RefreshToken,
      accessToken = token.AccessToken,
      expiresAt = token.ExpiresAtUtc.ToString("o"),
    });
    credentials.Store(options.Name, "", secret);
    Console.WriteLine($"Authorized '{CredentialStore.NormalizeReference(options.Name)}'; reference it from members as cred-ref:{CredentialStore.NormalizeReference(options.Name)}");
    return ExitOk;
  }

  private static int _CredentialRemove(CredentialStore credentials, CredentialRemoveOptions options) {
    credentials.Remove(options.Name);
    Console.WriteLine($"Removed credential '{CredentialStore.NormalizeReference(options.Name)}' (if it existed).");
    return ExitOk;
  }

  private static int _PoolRepairManifest(IPoolProvider provider, ManifestStore store, PoolRepairManifestOptions options) {
    var pool = _FindPool(provider, options.Pool);
    if (pool == null) {
      Console.Error.WriteLine($"No pool named '{options.Pool}'.");
      return ExitNotFound;
    }

    var winner = store.Reconcile(pool.PoolId, pool.Manifest.Members.Select(m => m.Path));
    if (winner == null) {
      Console.Error.WriteLine($"No manifest copy of '{pool.Name}' found anywhere.");
      return ExitNotFound;
    }

    Console.WriteLine($"Reconciled manifest of '{winner.Name}' at version {winner.Version}; stale copies refreshed.");
    return ExitOk;
  }

}
