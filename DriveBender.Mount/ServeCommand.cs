using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using DivisonM.Backends;
using DivisonM.Vfs;
using DivisonM.Vfs.Alarms;
using DivisonM.Vfs.Analysis;
using DivisonM.Vfs.Changes;
using DivisonM.Vfs.History;
using DivisonM.Vfs.Overview;

namespace DivisonM.Mount;

/// <summary>A mount was requested but the filesystem driver prerequisite is missing.</summary>
internal sealed class PrereqException(PrereqStatus status) : Exception(status.Detail) {
  public PrereqStatus Status { get; } = status;
}

/// <summary>A mount was requested for a pool with no configured target — the UI should ask where.</summary>
internal sealed class NeedsMountTargetException(string message) : Exception(message);

/// <summary>
/// The local management daemon (§6.13): a loopback-bound HTTP API + Server-Sent-Events
/// metrics stream serving the animation-rich web UI. Bound to 127.0.0.1 and gated by a
/// per-session bearer token so no other local user can drive it (SEC — management API
/// authenticated). The same page is what the desktop shim hosts.
/// </summary>
/// <param name="host">A host that gives up on a drive that does not answer; everything here but <paramref name="lifecycle"/> uses it.</param>
/// <param name="settings">Edits a pool's settings; never held up by a silent drive.</param>
/// <param name="lifecycle">Creates, extends, recovers and deletes pools; takes as long as the drives do.</param>
internal sealed class ServeCommand(
  PatientHostEnvironment host,
  ManifestStore store,
  IPoolProvider provider,
  PoolLifecycle settings,
  PoolLifecycle lifecycle,
  BackendMemberResolver remoteResolver,
  CredentialStore credentials,
  MountRegistry mountRegistry) {

  private static readonly JsonSerializerOptions _Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };

  private readonly MetricsPublisher _metrics = new(host);
  private string _token = "";

  // the manager MANAGES; it does not probe. One background sampler builds the live frame off the
  // client path and caches it as JSON — every SSE client and /api/pools just ship this cache, so a
  // client connection can never stall on a drive scan. Discovery (the expensive drive walk) runs on a
  // thread of its own and the sampler takes its latest result, so it cannot stall either; a mounted
  // pool's per-storage space comes from the pool's own published snapshot, never a fresh disk probe here.
  private volatile string _frameJson = "{\"pools\":[],\"looking\":true}";
  private LatestKnown<IReadOnlyList<DiscoveredPool>> _discovery = null!;
  private readonly MemberSightings _sightings = new();

  /// <summary>The boot services of this machine by their instance; asking systemd takes a process, so never on the way of a frame.</summary>
  private readonly LatestKnown<IReadOnlyDictionary<string, BootService.Status>> _bootServices = new(
    () => BootService.IsSupported
      ? BootService.OfMachine.Installed().ToDictionary(instance => instance, BootService.OfMachine.State)
      : new Dictionary<string, BootService.Status>(),
    TimeSpan.FromSeconds(5));

  private sealed record DiscoveredPool(PoolRef Pool, PoolHealth Health, IReadOnlyDictionary<Guid, (long free, long total)> MemberSpace);

  public int Run(ServeOptions options) {
    // a fixed token (from the desktop shell) keeps the URL stable across a daemon restart, so the
    // page's SSE/fetches just resume and open dialogs survive; else a fresh per-session token
    this._token = string.IsNullOrWhiteSpace(options.Token) ? _NewToken() : options.Token!;
    var prefix = $"http://127.0.0.1:{options.Port}/";

    this._discovery = new(this._LookAtDrives, _DISCOVERY_FRESH);
    using var stop = new ManualResetEventSlim();
    var announced = false;

    // the single frame sampler runs for the whole daemon lifetime, independent of any client
    new Thread(() => this._Sampler(stop)) { IsBackground = true, Name = "frame-sampler" }.Start();

    // the listener is self-healing: if HTTP.sys drops it we rebuild and keep serving instead of
    // exiting the process — an exit would force the desktop shell to reload and lose UI state
    while (!stop.IsSet) {
      using var listener = new HttpListener();
      listener.Prefixes.Add(prefix);
      // also accept the 'localhost' hostname so a browser typing http://localhost:<port> works, not
      // only http://127.0.0.1 — HTTP.sys matches by Host header, and the two are distinct prefixes.
      // Binding localhost can need a URL ACL on some setups, so it is best-effort: fall back to
      // 127.0.0.1-only rather than failing to start.
      var localhostPrefix = $"http://localhost:{options.Port}/";
      listener.Prefixes.Add(localhostPrefix);
      try {
        listener.Start();
      } catch (HttpListenerException) {
        listener.Prefixes.Remove(localhostPrefix);
        try {
          listener.Start();
        } catch (HttpListenerException e) {
          Console.Error.WriteLine($"Could not bind {prefix}: {e.Message}");
          return 1;
        }
      }

      if (!announced) {
        var url = $"{prefix}?token={this._token}";
        Console.WriteLine($"Management UI: {url}");
        if (options.OpenBrowser)
          _TryOpenBrowser(url);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); try { listener.Stop(); } catch { } };
        announced = true;
      }

      try {
        this._Accept(listener, stop);
      } catch (Exception e) {
        if (stop.IsSet)
          break;

        DriveBender.Logger($"[Warning]listener died ({e.Message}) — rebuilding");
        Thread.Sleep(250); // let HTTP.sys settle before rebinding
      }
    }

    return 0;
  }

  private void _Accept(HttpListener listener, ManualResetEventSlim stop) {
    while (!stop.IsSet) {
      HttpListenerContext context;
      try {
        context = listener.GetContext();
      } catch (Exception e) {
        if (stop.IsSet)
          return;
        if (!listener.IsListening)
          throw; // the listener itself broke — Run rebuilds it

        // transient accept failure (client aborted mid-handshake etc.): keep THIS listener —
        // rebuilding would tear down every live SSE stream and show "reconnecting…" in the UI
        DriveBender.Logger($"[Warning]management accept failed: {e.Message}");
        continue;
      }

      // the SSE stream blocks for the life of the connection; run it on a DEDICATED thread so it
      // can never starve the request thread pool. Short requests stay on the pool.
      if ((context.Request.Url?.AbsolutePath ?? "") == "/api/stream")
        new Thread(() => this._Handle(context)) { IsBackground = true }.Start();
      else
        ThreadPool.QueueUserWorkItem(_ => this._Handle(context));
    }
  }

  private void _Handle(HttpListenerContext context) {
    try {
      var request = context.Request;
      var path = request.Url?.AbsolutePath ?? "/";

      // when a valid token arrives in the URL/header (the initial tokenised page load), drop a
      // session cookie: thereafter same-origin fetches AND the EventSource stream (which cannot set
      // headers) authenticate via the cookie, so a browser can bookmark/reopen the plain URL and the
      // token no longer has to ride in every request URL (SEC-API). HttpOnly keeps it out of JS.
      if (this._TokenInHeaderOrQuery(request))
        context.Response.AppendHeader("Set-Cookie", $"db_token={this._token}; Path=/; HttpOnly; SameSite=Strict");

      // static assets are public; everything under /api requires the token
      if (path.StartsWith("/api", StringComparison.Ordinal) && !this._Authorized(request)) {
        context.Response.StatusCode = 401;
        context.Response.Close();
        return;
      }

      switch (path) {
        case "/" or "/index.html":
          this._ServeAsset(context, "index.html", "text/html; charset=utf-8");
          break;
        case "/app.js":
          this._ServeAsset(context, "app.js", "text/javascript; charset=utf-8");
          break;
        case "/styles.css":
          this._ServeAsset(context, "styles.css", "text/css; charset=utf-8");
          break;
        case "/api/pools":
          this._WriteRawJson(context, this._frameJson); // the sampler's cached frame — no collection on this request
          break;
        case "/api/fs/list":
          this._WriteJson(context, this._FsList(request));
          break;
        case "/api/pool/browse":
          this._WriteJson(context, _Guard(() => PoolOpsCommand.Browse(host, provider, remoteResolver, this._RequirePool(request), request.QueryString["path"])));
          break;
        case "/api/stream":
          this._Stream(context);
          break;
        case "/api/health" when request.HttpMethod == "POST":
          this._WriteJson(context, this._RunHealth(request));
          break;
        case "/api/job":
          this._WriteJson(context, this._JobStatus(request));
          break;
        case "/api/job/cancel" when request.HttpMethod == "POST":
          this._WriteJson(context, this._CancelJob(request));
          break;

        case "/api/restore" when request.HttpMethod == "POST":
          this._WriteJson(context, this._RunRestore(request));
          break;
        case "/api/pool/create" when request.HttpMethod == "POST":
          this._WriteJson(context, this._Create(request));
          break;
        case "/api/pool/recover" when request.HttpMethod == "POST":
          this._WriteJson(context, this._Recover(request));
          break;
        case "/api/pool/forget" when request.HttpMethod == "POST":
          this._WriteJson(context, this._Forget(request));
          break;
        case "/api/pool/duplication" when request.HttpMethod == "POST":
          this._WriteJson(context, this._SetDuplication(request));
          break;
        case "/api/pool/history" when request.HttpMethod == "GET":
          this._WriteRawJson(context, JsonSerializer.Serialize(this._History(request), _Json)); // reading changes nothing: no new drive walk
          break;
        case "/api/pool/analysis" when request.HttpMethod == "GET":
          this._WriteRawJson(context, JsonSerializer.Serialize(this._Analysis(request), _Json));
          break;
        case "/api/pool/overview" when request.HttpMethod == "GET":
          this._WriteRawJson(context, JsonSerializer.Serialize(this._Overview(request), _Json));
          break;
        case "/api/pool/overview/files" when request.HttpMethod == "GET":
          this._WriteRawJson(context, JsonSerializer.Serialize(_Guard(() =>
            PoolOverview.Files(CopyCountStore.TryLoad(host, this._Discover(this._RequirePool(request)).PoolId), request.QueryString["disk"])), _Json));
          break;
        case "/api/pool/overview/count" when request.HttpMethod == "POST":
          this._WriteRawJson(context, JsonSerializer.Serialize(this._CountCopies(request), _Json));
          break;
        case "/api/pool/alarms" when request.HttpMethod == "GET":
          this._WriteRawJson(context, JsonSerializer.Serialize(this._Alarms(request), _Json));
          break;
        case "/api/pool/alarms/acknowledge" when request.HttpMethod == "POST":
          this._WriteRawJson(context, JsonSerializer.Serialize(this._AcknowledgeAlarm(request), _Json));
          break;
        case "/api/pool/changes" when request.HttpMethod == "GET":
          this._WriteRawJson(context, JsonSerializer.Serialize(this._Changes(request), _Json));
          break;
        case "/api/pool/changes/export" when request.HttpMethod == "GET":
          this._ExportChanges(context);
          break;
        case "/api/pool/config" when request.HttpMethod == "GET":
          this._WriteJson(context, this._GetConfig(request));
          break;
        case "/api/pool/config" when request.HttpMethod == "POST":
          this._WriteJson(context, this._SetConfig(request));
          break;
        case "/api/pool/mount-target" when request.HttpMethod == "POST":
          this._WriteJson(context, this._SetMountTarget(request));
          break;
        case "/api/pool/boot" when request.HttpMethod == "GET":
          this._WriteJson(context, this._Boot(request));
          break;
        case "/api/pool/boot" when request.HttpMethod == "POST":
          this._WriteJson(context, this._SetBoot(request));
          break;
        case "/api/prereqs":
          this._WriteJson(context, _PrereqPayload(Prerequisites.Check()));
          break;
        case "/api/prereqs/install" when request.HttpMethod == "POST":
          // downloads an installer, verifies its signature and runs msiexec — minutes, not
          // milliseconds, and it used to hold the request open for all of it
          this._WriteJson(context, this._StartUnstoppableJob("install-prereq", () => _Guard(() => {
            var (ok, message) = Prerequisites.Install();
            if (!ok)
              throw new ManifestException(message);

            return message;
          })));
          break;
        case "/api/pool/mount" when request.HttpMethod == "POST":
          this._WriteJson(context, this._Mount(request));
          break;
        case "/api/pool/unmount" when request.HttpMethod == "POST":
          this._WriteJson(context, this._Unmount(request));
          break;
        case "/api/pool/add-member" when request.HttpMethod == "POST":
          this._WriteJson(context, this._AddMember(request));
          break;
        case "/api/pool/member-limits" when request.HttpMethod == "POST":
          this._WriteJson(context, _Guard(() => {
            var pool = this._Discover(this._RequirePool(request));
            var memberId = Guid.TryParse(request.QueryString["member"], out var id) ? id : throw new ManifestException("member-limits needs ?member=<id>");
            settings.SetMemberLimits(pool.Manifest, memberId, _ParseLimits(request.QueryString));
            return this._ApplyLive(pool);
          }));
          break;
        case "/api/pool/member-role" when request.HttpMethod == "POST":
          this._WriteJson(context, _Guard(() => {
            var pool = this._Discover(this._RequirePool(request));
            var memberId = Guid.TryParse(request.QueryString["member"], out var id) ? id : throw new ManifestException("member-role needs ?member=<id>");
            settings.SetMemberRole(pool.Manifest, memberId, _ParseRole(request.QueryString["role"]));
            return this._ApplyLive(pool);
          }));
          break;
        case "/api/pool/remove-member" when request.HttpMethod == "POST":
          this._WriteJson(context, _Guard(() => this._MediaOpJob("remove-media", this._RequirePool(request),
            ["pool-remove-media", this._RequirePool(request), "--member", request.QueryString["member"] ?? ""],
            subject: request.QueryString["member"] ?? "")));
          break;
        case "/api/pool/replace-media" when request.HttpMethod == "POST":
          this._WriteJson(context, _Guard(() => this._MediaOpJob("replace-media", this._RequirePool(request),
            ["pool-replace-media", this._RequirePool(request), "--old", request.QueryString["old"] ?? "", "--new", request.QueryString["new"] ?? ""],
            subject: request.QueryString["old"] ?? "")));
          break;
        case "/api/pool/snapshots" when request.HttpMethod == "GET":
          this._WriteJson(context, this._PoolOp(this._RequirePool(request), "snapshot-list",
            ["pool-snapshot-list", this._RequirePool(request), "--json"]));
          break;
        case "/api/pool/snapshots/take" when request.HttpMethod == "POST": {
          var label = request.QueryString["name"];
          this._WriteJson(context, string.IsNullOrWhiteSpace(label)
            ? _Guard(() => throw new ManifestException("taking a snapshot needs ?name=<label>"))
            : this._PoolOp(this._RequirePool(request), $"snapshot-take:{label}",
              ["pool-snapshot-take", this._RequirePool(request), label]));
          break;
        }
        case "/api/pool/snapshots/delete" when request.HttpMethod == "POST": {
          var which = request.QueryString["id"];
          this._WriteJson(context, string.IsNullOrWhiteSpace(which)
            ? _Guard(() => throw new ManifestException("deleting a snapshot needs ?id=<snapshot id>"))
            : this._PoolOp(this._RequirePool(request), $"snapshot-delete:{which}",
              ["pool-snapshot-delete", this._RequirePool(request), which]));
          break;
        }
        case "/api/pool/snapshots/browse" when request.HttpMethod == "GET": {
          var which = request.QueryString["id"];
          this._WriteJson(context, string.IsNullOrWhiteSpace(which)
            ? _Guard(() => throw new ManifestException("browsing a snapshot needs ?id=<snapshot id>"))
            : this._PoolOp(this._RequirePool(request), $"snapshot-browse:{which}", []));
          break;
        }
        case "/api/pool/snapshots/restore" when request.HttpMethod == "POST": {
          var which = request.QueryString["id"];
          var file = request.QueryString["path"];
          this._WriteJson(context, string.IsNullOrWhiteSpace(which) || string.IsNullOrWhiteSpace(file)
            ? _Guard(() => throw new ManifestException("restoring needs ?id=<snapshot id>&path=<file>"))
            : this._PoolOp(this._RequirePool(request), $"snapshot-restore:{which}:{file}",
              ["pool-snapshot-restore", this._RequirePool(request), which, file]));
          break;
        }
        case "/api/pool/trash" when request.HttpMethod == "GET":
          this._WriteJson(context, this._PoolOp(this._RequirePool(request), "trash-list",
            ["pool-trash-list", this._RequirePool(request), "--json"]));
          break;
        case "/api/pool/trash/restore" when request.HttpMethod == "POST": {
          // Validated into the SAME envelope the rest of the API answers in. _PoolOp is already
          // guarded, so a throw out here escaped it and the caller got an empty body — a dialog
          // showing nothing at all rather than the reason.
          var original = request.QueryString["path"];
          this._WriteJson(context, string.IsNullOrEmpty(original)
            ? _Guard(() => throw new ManifestException("restoring from the recycle bin needs ?path=<original path>"))
            : this._PoolOp(this._RequirePool(request), $"trash-restore:{original}",
              ["pool-trash-restore", this._RequirePool(request), original]));
          break;
        }
        case "/api/pool/trash/purge" when request.HttpMethod == "POST":
          this._WriteJson(context, this._PoolOp(this._RequirePool(request), "trash-purge",
            ["pool-trash-purge", this._RequirePool(request)]));
          break;
        case "/api/pool/delete" when request.HttpMethod == "POST":
          this._WriteJson(context, this._Delete(request, purge: false));
          break;
        case "/api/pool/purge" when request.HttpMethod == "POST":
          this._WriteJson(context, this._Delete(request, purge: true));
          break;
        case "/api/credential/set" when request.HttpMethod == "POST":
          this._WriteJson(context, this._CredentialSet(request));
          break;
        case "/api/credential/remove" when request.HttpMethod == "POST":
          this._WriteJson(context, _Guard(() => { credentials.Remove(request.QueryString["name"] ?? ""); return "ok"; }));
          break;
        default:
          context.Response.StatusCode = 404;
          context.Response.Close();
          break;
      }
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]management request failed: {e.Message}");
      try { context.Response.Abort(); } catch { /* client gone */ }
    }
  }

  private bool _TokenInHeaderOrQuery(HttpListenerRequest request) {
    var header = request.Headers["Authorization"];
    if (header != null && header.StartsWith("Bearer ", StringComparison.Ordinal) && _FixedTimeEquals(header["Bearer ".Length..], this._token))
      return true;

    return _FixedTimeEquals(request.QueryString["token"], this._token);
  }

  private bool _Authorized(HttpListenerRequest request) {
    // header or query (the bootstrap), OR the session cookie set on the first tokenised request so
    // the browser stays authenticated across reopens and on the header-less SSE stream. All compared
    // in constant time so the token can't be recovered by timing (SEC-API).
    if (this._TokenInHeaderOrQuery(request))
      return true;

    var cookie = request.Cookies["db_token"]?.Value;
    return _FixedTimeEquals(cookie, this._token);
  }

  private static bool _FixedTimeEquals(string? provided, string expected) {
    if (provided == null)
      return false;

    var a = System.Text.Encoding.UTF8.GetBytes(provided);
    var b = System.Text.Encoding.UTF8.GetBytes(expected);
    return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
  }

  /// <summary>Rebuilds the cached live frame once per second off the client path (never blocks a stream).</summary>
  private void _Sampler(ManualResetEventSlim stop) {
    while (!stop.IsSet) {
      try {
        this._frameJson = JsonSerializer.Serialize(this._BuildFrame(), _Json);
      } catch (Exception e) {
        DriveBender.Logger($"[Warning]dashboard sampler tick failed (last frame kept): {e.Message}");
      }

      stop.Wait(TimeSpan.FromSeconds(1));
    }
  }

  /// <summary>How long a drive walk counts as current; the walk is the expensive part, however many clients watch.</summary>
  private static readonly TimeSpan _DISCOVERY_FRESH = TimeSpan.FromSeconds(3);

  /// <summary>Discovery + health + per-member space: the drive walk, run in the background only.</summary>
  private IReadOnlyList<DiscoveredPool> _LookAtDrives() => [.. provider.Discover().Select(pool => {
    var health = provider.Inspect(pool);
    var space = health.Members.ToDictionary(m => m.MemberId, this._MemberSpace);
    foreach (var member in health.OnlineMembers)
      this._sightings.Saw(member.MemberId, DateTime.UtcNow, space[member.MemberId].free, space[member.MemberId].total);

    return new DiscoveredPool(pool, health, space);
  })];

  /// <summary>
  /// Live pool DTOs: the last drive walk merged with the registry's settings (so a saved one shows at
  /// once) and the mounted pool's own published snapshot (space + metrics). Reads only the manager's own
  /// files, so no drive can hold it up.
  /// </summary>
  private object _BuildFrame() {
    if (!this._discovery.TryRead(out var discovered))
      return new { jobs = this._RunningJobs(), looking = true, pools = Array.Empty<object>(), stampUtc = DateTime.UtcNow.ToString("O") };

    var mounted = mountRegistry.List().ToDictionary(m => m.PoolId);
    var registered = store.LoadRegistry().DistinctBy(m => m.PoolId).ToDictionary(m => m.PoolId);
    // a member whose data is being evacuated is neither healthy nor broken; it is on its way out
    var evacuating = this._jobs.Running()
      .Where(j => j.Kind is "remove-media" or "replace-media" && j.Subject.Length > 0)
      .Select(j => j.Subject).ToHashSet(StringComparer.OrdinalIgnoreCase);

    return new {
      // running jobs ride the live feed every client already has open, so a long operation shows
      // real progress without each tab polling for it — and survives a page reload mid-run
      jobs = this._RunningJobs(),
      pools = discovered
        .Where(d => d.Pool.IsVirtual || registered.ContainsKey(d.Pool.PoolId)) // else forgotten or deleted since the walk
        .Select(d => this._PoolFrame(d, registered.GetValueOrDefault(d.Pool.PoolId), mounted.GetValueOrDefault(d.Pool.PoolId), evacuating)),
      stampUtc = DateTime.UtcNow.ToString("O"),
    };
  }

  private object _PoolFrame(DiscoveredPool discovered, PoolManifest? registered, MountEntry? mount, HashSet<string> evacuating) {
    var (pool, health, discoveredSpace) = discovered;
    var manifest = registered ?? pool.Manifest;
    var snapshot = mount != null ? this._metrics.TryRead(pool.PoolId) : null;
    // mounted → the POOL reports each storage's live space; unmounted → the slow discovery probe
    var liveSpace = snapshot?.MemberSpace.ToDictionary(s => s.MemberId) ?? [];
    var liveHealth = snapshot?.MemberHealth.ToDictionary(h => h.MemberId) ?? [];
    return new {
      id = pool.PoolId,
      name = manifest.Name,
      source = manifest.IsVirtual ? "native" : "manifest",
      degraded = health.IsDegraded,
      mounted = mount?.Target,
      configuredTarget = manifest.Mount?.Target,
      boot = this._BootInShort(pool.PoolId),
      duplication = _DuplicationOf(manifest),
      allowSamePhysical = _AllowSamePhysicalOf(manifest),
      placementStrategy = _PlacementStringOf(manifest, "strategy") ?? "most-free-space",
      bytesFree = snapshot?.BytesFree ?? health.BytesFree,
      bytesTotal = snapshot?.BytesTotal ?? health.BytesTotal,
      failureDomains = health.IndependentFailureDomains,
      warnings = health.Warnings,
      alarms = this._AlarmsInShort(pool.PoolId),
      members = health.Members.Where(m => manifest.FindMember(m.MemberId) != null).Select(m => {
        var definition = manifest.FindMember(m.MemberId)!;
        var seen = this._sightings.Last(m.MemberId);
        var (free, total) = liveSpace.TryGetValue(m.MemberId, out var live) ? (live.BytesFree, live.BytesTotal)
          : discoveredSpace.TryGetValue(m.MemberId, out var walked) ? walked
          : (0L, 0L);
        if (total == 0 && !m.Answers && seen is { } last)
          (free, total) = (last.BytesFree, last.BytesTotal);

        var smart = liveHealth.GetValueOrDefault(m.MemberId);
        return new {
          id = m.MemberId,
          path = m.ResolvedPath,
          label = m.Label,
          role = definition.Role.ToString().ToLowerInvariant(),
          online = m.Online,
          network = m.Network,
          bytesFree = free,
          bytesTotal = total,
          // ONE state for the dashboard to colour by, resolved here rather than in the browser
          // so the precedence is stated once: silent, gone or being evacuated outranks anything SMART
          // has to say about a disk that is on its way out anyway.
          state = !m.Answers ? "silent"
            : !m.Online ? "detached"
            : evacuating.Contains(m.MemberId.ToString()) ? "replacing"
            : (smart?.Health ?? "unknown").ToLowerInvariant(),
          lastSeenUtc = seen?.Utc.ToString("O"),
          health = smart?.Health?.ToLowerInvariant() ?? "unknown",
          healthDetail = smart?.Detail,
          temperatureC = smart?.TemperatureCelsius,
          percentUsed = smart?.PercentUsed,
          sparePercent = smart?.SparePercent,
          reallocatedSectors = smart?.ReallocatedSectors,
          pendingSectors = smart?.PendingSectors,
          mediaErrors = smart?.MediaErrors,
          powerOnHours = smart?.PowerOnHours,
          model = smart?.Model,
          limits = definition.EffectiveLimits,
        };
      }),
      metrics = snapshot == null ? null : new {
        snapshot.StampUtc, // a pool whose process stands still keeps its last snapshot; the page says how old it is
        snapshot.ReadBytes,
        snapshot.WrittenBytes,
        snapshot.CacheHitRate,
        snapshot.DirtyFiles,
        snapshot.DrainedFiles,
        snapshot.CacheReadUsedBytes,
        snapshot.CacheReadMaxBytes,
        snapshot.CacheWriteUsedBytes,
        snapshot.CacheWriteMaxBytes,
        memberLatencies = snapshot.MemberLatencies,
        activity = snapshot.RecentActivity,
      },
    };
  }

  /// <summary>Invalidates the discovery cache so the next sample reflects a create/mount/delete immediately.</summary>
  private void _InvalidateDiscovery() => this._discovery.Invalidate();

  /// <summary>
  /// Read-only directory listing that backs the web folder picker — a browser can't open a
  /// native dialog, so the localhost daemon enumerates folders for it. No path (or an
  /// unreadable one) lists the machine's volume roots; only folder names are returned.
  /// </summary>
  private object _FsList(HttpListenerRequest request) {
    var path = request.QueryString["path"];
    string? error = null;
    try {
      if (!string.IsNullOrWhiteSpace(path) && !host.DirectoryExists(path))
        path = null;
    } catch (DriveSilentException e) {
      (path, error) = (null, e.Message);
    }

    if (string.IsNullOrWhiteSpace(path))
      return new { path = (string?)null, parent = (string?)null, dirs = _DirEntries(host.EnumerateVolumeRoots()), error };

    var parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    string[] children;
    try {
      children = host.EnumerateDirectories(path).ToArray();
    } catch (Exception e) {
      children = []; // unreadable folder — show it empty rather than failing the picker
      error = e.Message;
    }

    return new { path, parent = string.IsNullOrEmpty(parent) ? null : parent, dirs = _DirEntries(children), error };
  }

  private static object[] _DirEntries(IEnumerable<string> paths)
    => paths.Select(p => new { name = _LeafName(p), path = p }).OrderBy(d => d.name, StringComparer.OrdinalIgnoreCase).ToArray();

  private static string _LeafName(string path) {
    var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    var leaf = Path.GetFileName(trimmed);
    return leaf.Length > 0 ? leaf : path; // volume roots (e.g. "C:\") have no leaf — show the root itself
  }

  /// <summary>Free/total bytes of the volume under a member (0/0 when offline, remote or unprobeable).</summary>
  private (long free, long total) _MemberSpace(PoolMember member) {
    if (!member.Online || member.Network)
      return (0, 0);

    try {
      var identity = host.GetVolumeIdentity(member.ResolvedPath);
      return (identity.BytesFree, identity.BytesTotal);
    } catch (Exception) {
      return (0, 0);
    }
  }

  /// <summary>The pool-wide duplication level from the manifest defaults (1 when unset).</summary>
  private static int _DuplicationOf(PoolManifest manifest) {
    if (manifest.Defaults is { ValueKind: JsonValueKind.Object } defaults
        && defaults.TryGetProperty("duplication", out var d) && d.ValueKind == JsonValueKind.Number)
      return d.GetInt32();

    return 1;
  }

  /// <summary>Whether the pool opted into co-locating copies on one disk (placement.shadowNeverSamePhysical = false).</summary>
  private static bool _AllowSamePhysicalOf(PoolManifest manifest)
    => manifest.Defaults is { ValueKind: JsonValueKind.Object } defaults
       && defaults.TryGetProperty("placement", out var p) && p.ValueKind == JsonValueKind.Object
       && p.TryGetProperty("shadowNeverSamePhysical", out var s) && s.ValueKind == JsonValueKind.False;

  /// <summary>A string value from the manifest's placement block (e.g. strategy).</summary>
  private static string? _PlacementStringOf(PoolManifest manifest, string key)
    => manifest.Defaults is { ValueKind: JsonValueKind.Object } defaults
       && defaults.TryGetProperty("placement", out var p) && p.ValueKind == JsonValueKind.Object
       && p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
      ? v.GetString()
      : null;

  private int _openStreams;
  private const int _MAX_STREAMS = 64;

  private void _Stream(HttpListenerContext context) {
    // bound concurrent SSE streams: each runs on its own thread and a client that stops reading
    // (TCP zero-window) parks that thread on a blocking Flush indefinitely, so an unbounded number
    // of stuck tabs would leak threads/memory. 64 is ample for real browser+desktop use.
    if (Interlocked.Increment(ref this._openStreams) > _MAX_STREAMS) {
      Interlocked.Decrement(ref this._openStreams);
      try { context.Response.StatusCode = 503; context.Response.Close(); } catch { }
      return;
    }

    context.Response.ContentType = "text/event-stream";
    context.Response.Headers.Add("Cache-Control", "no-cache");
    context.Response.SendChunked = true;
    try {
      // a stuck client should not park this thread forever — set a write timeout where the stream
      // supports one (best effort: HttpListener's stream may not, in which case the cap is the bound)
      try { context.Response.OutputStream.WriteTimeout = 15_000; } catch (InvalidOperationException) { }

      using var writer = new StreamWriter(context.Response.OutputStream, new UTF8Encoding(false));
      writer.Write("retry: 1000\n\n"); // reconnect within 1s if the daemon restarts (stable URL)
      writer.Flush();
      try {
        // ships the SAMPLER'S cached frame — this loop never collects, so it can never stall; a
        // heartbeat comment keeps the connection alive even if the sampler pauses on a slow drive
        var lastSent = "";
        while (true) {
          var frame = this._frameJson;
          if (!ReferenceEquals(frame, lastSent) && frame != lastSent) {
            writer.Write($"data: {frame}\n\n");
            lastSent = frame;
          } else
            writer.Write(": ping\n\n");

          writer.Flush(); // throws once the client is gone → ends the stream
          Thread.Sleep(1000); // 1 Hz live feed (NFR-UI-LIVE)
        }
      } catch (Exception) {
        // client disconnected — normal
      }
    } catch (Exception) {
      // response already torn down; nothing to clean up
    } finally {
      Interlocked.Decrement(ref this._openStreams);
    }
  }

  #region long-running operations as jobs (NFR-UI-LIVE)

  private readonly JobRegistry _jobs = new();

  /// <summary>Starts work that CANNOT be stopped once begun (a system installer, or an operation handed to the pool's own process).</summary>
  private object _StartUnstoppableJob(string kind, Func<object> work, string pool = "")
    => this._StartJob(kind, (_, _) => work(), pool, cancellable: false);

  private object _StartJob(string kind, Func<CancellationToken, Action<JobRegistry.JobProgress>, object> work, string pool = "", bool cancellable = true, string subject = "") {
    var job = this._jobs.Start(kind, pool, work, cancellable, subject);
    return new { ok = true, result = new { jobId = job.Id, kind, state = "running", job.Cancellable } };
  }

  private object _JobStatus(HttpListenerRequest request) {
    if (this._jobs.Find(request.QueryString["id"] ?? "") is not { } job)
      return new { ok = false, error = "unknown or expired job" };

    if (!job.IsFinished)
      return new {
        ok = true,
        result = new {
          jobId = job.Id,
          job.Kind,
          state = "running",
          runningSeconds = (int)(DateTime.UtcNow - job.StartedUtc).TotalSeconds,
          job.Progress,
          job.Completed,
          job.Total,
          job.Item,
          job.Cancellable,
          cancelling = job.IsCancelling,
        },
      };

    return new { ok = true, result = new { jobId = job.Id, job.Kind, state = "done", completed = job.Result } };
  }

  /// <summary>
  /// Asks a running job to stop. The work runs in its own PROCESS, so cancellation kills that
  /// process tree — an operation the user started must be stoppable without taking the manager
  /// (or the pool) down with it.
  /// </summary>
  private object _CancelJob(HttpListenerRequest request) => this._jobs.Cancel(request.QueryString["id"] ?? "") switch {
    JobRegistry.CancelResult.Cancelling => new { ok = true, result = "cancelling" },
    JobRegistry.CancelResult.AlreadyFinished => new { ok = true, result = "already finished" },
    JobRegistry.CancelResult.NotCancellable => _Failure("this operation cannot be stopped once it has started"),
    _ => _Failure("unknown or expired job"),
  };

  /// <summary>
  /// Reads a limit set off the query string. Everything is optional and everything defaults to zero,
  /// which means "no limit for that" — so the three shapes the UI offers (none, one rate for
  /// everything, a rate per kind) are all just different subsets of the same parameters, and
  /// clearing a field is how a limit is removed.
  /// </summary>
  private static MemberLimits _ParseLimits(System.Collections.Specialized.NameValueCollection query) {
    static long Bytes(System.Collections.Specialized.NameValueCollection q, string name) {
      var raw = q[name];
      if (string.IsNullOrWhiteSpace(raw))
        return 0;

      // accepted as a plain byte count or as a size string, because the UI sends MiB and a hand-run
      // curl is far more likely to say "20MiB" than to have done the multiplication
      return long.TryParse(raw, out var plain) ? Math.Max(0, plain) : Math.Max(0, SizeSpec.ParseBytes(raw));
    }

    static int Number(System.Collections.Specialized.NameValueCollection q, string name)
      => int.TryParse(q[name], out var value) && value > 0 ? value : 0;

    return new() {
      MaxIops = Number(query, "maxIops"),
      MaxThroughput = Bytes(query, "maxThroughput"),
      ReadThroughput = Bytes(query, "readThroughput"),
      WriteThroughput = Bytes(query, "writeThroughput"),
      BackgroundThroughput = Bytes(query, "backgroundThroughput"),
      TimeoutMs = Number(query, "timeoutMs"),
      ReadTimeoutMs = Number(query, "readTimeoutMs"),
      WriteTimeoutMs = Number(query, "writeTimeoutMs"),
      BackgroundTimeoutMs = Number(query, "backgroundTimeoutMs"),
    };
  }

  private static object _Failure(string error) => new { ok = false, error };

  /// <summary>Running jobs, for the live frame — so progress rides the SSE stream every client already has open.</summary>
  private object[] _RunningJobs() {
    var now = DateTime.UtcNow;
    return [.. this._jobs.Running().Select(job => (object)new {
      jobId = job.Id,
      job.Kind,
      job.Pool,
      job.Subject,
      runningSeconds = (int)(now - job.StartedUtc).TotalSeconds,
      job.Progress,
      job.Completed,
      job.Total,
      job.Item,
      job.Cancellable,
      cancelling = job.IsCancelling,
    })];
  }

  #endregion

  /// <summary>
  /// Pool work never runs inside the manager (it is a reload-safe UI shell): a MOUNTED pool
  /// executes the operation in its own process via the op channel; an unmounted pool gets a
  /// TRANSIENT worker process. Either way, a manager reload cannot kill pool work.
  /// </summary>
  private object _PoolOp(string poolRef, string op, string[] workerArgs,
    CancellationToken cancellation = default, Action<JobRegistry.JobProgress>? progress = null) => _Guard(() => {
    var pool = this._Discover(poolRef);
    string? json;
    if (mountRegistry.Find(pool.PoolId.ToString()) != null) {
      // Relayed to the pool's OWN process, which owns the engine. The relay used to be one-way, so
      // this work reported itself un-cancellable and showed no progress — for a deep scrub of a
      // mounted pool that is hours of a dead spinner with no stop button. Both directions now ride
      // the channel directory: a cancel marker going in, a progress file coming back.
      var id = Guid.NewGuid().ToString("N");
      mountRegistry.RequestOp(pool.PoolId, id, op);
      using var relayCancel = cancellation.Register(() => mountRegistry.RequestOpCancel(pool.PoolId, id));
      json = _WaitRelayedOp(pool.PoolId, id, progress)
             ?? throw new ManifestException("the pool's process did not answer — check the mount");
    } else {
      // a transient worker is ours to kill, so this path honours cancellation and reports progress
      // a transient worker reports by printing; its lines become plain progress text
      json = _RunWorker(workerArgs, cancellation, line => progress?.Invoke(JobRegistry.JobProgress.Line(line)))
             ?? throw new ManifestException("the worker process failed — check the daemon log");
    }

    using var document = JsonDocument.Parse(json);
    if (document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
      throw new ManifestException(document.RootElement.TryGetProperty("error", out var error) ? error.GetString() ?? "pool operation failed" : "pool operation failed");

    return document.RootElement.Clone();
  });

  /// <summary>
  /// Waits for a relayed operation, forwarding whatever progress the pool's process publishes.
  ///
  /// The deadline is generous because these legitimately run for hours — but it is not the only
  /// way out any more: a cancelled job files a stop marker, the pool process answers "cancelled",
  /// and that answer arrives here like any other result.
  /// </summary>
  private string? _WaitRelayedOp(Guid poolId, string id, Action<JobRegistry.JobProgress>? progress) {
    var deadline = DateTime.UtcNow + TimeSpan.FromHours(12);
    var lastSeen = "";
    while (DateTime.UtcNow < deadline) {
      if (mountRegistry.TryTakeOpResult(poolId, id) is { } json)
        return json;

      if (progress != null && mountRegistry.ReadOpProgress(poolId, id) is { } stepJson && stepJson != lastSeen) {
        lastSeen = stepJson;
        try {
          var step = JsonDocument.Parse(stepJson).RootElement;
          progress(new(
            step.TryGetProperty("completed", out var done) ? done.GetInt64() : 0,
            step.TryGetProperty("total", out var total) ? total.GetInt64() : 0,
            step.TryGetProperty("item", out var item) ? item.GetString() ?? "" : "",
            step.TryGetProperty("text", out var text) ? text.GetString() ?? "" : ""));
        } catch (JsonException) {
          // a half-written progress file is not worth reporting; the next poll gets a whole one
        }
      }

      Thread.Sleep(250);
    }

    return null;
  }

  /// <summary>
  /// Runs the problem scan (optionally deep or correcting) — relayed to the pool's process or a
  /// transient worker. A deep or correcting pass reads all pool data and can run for many
  /// minutes, so it becomes a JOB; the quick metadata scan stays inline (it is sub-second and
  /// the UI would otherwise flicker through a pointless polling round-trip).
  /// </summary>
  private object _RunHealth(HttpListenerRequest request) {
    var poolRef = this._RequirePool(request);
    var fix = request.QueryString["fix"] == "true";
    var deep = request.QueryString["deep"] == "true";
    var op = fix ? "fix" : deep ? "health-deep" : "health";
    string[] args = fix ? ["pool-health", poolRef, "--fix", "--json"]
      : deep ? ["pool-health", poolRef, "--deep", "--json"]
      : ["pool-health", poolRef, "--json"];

    // Cancellable either way now. A transient worker is killed; one relayed into a MOUNTED pool's
    // own process is asked to stop through the channel directory, and stops between files.
    return fix || deep
      ? this._StartJob(op, (cancellation, progress) => this._PoolOp(poolRef, op, args, cancellation, progress), poolRef)
      : this._PoolOp(poolRef, op, args);
  }

  private object _RunRestore(HttpListenerRequest request) {
    var poolRef = this._RequirePool(request);
    return this._StartJob("restore", (cancellation, progress) => this._PoolOp(poolRef, "restore", ["pool-restore", poolRef, "--json"], cancellation, progress), poolRef);
  }

  /// <summary>
  /// Media surgery (scatter-remove / replace) runs in a transient worker process, never in the
  /// manager — and never concurrently with the pool's own engine: a mounted pool must be
  /// unmounted first (two engines over one member set would race).
  /// </summary>
  /// <summary>
  /// Media surgery becomes a JOB. Scattering a member's files across the survivors moves every
  /// byte it holds, so this runs for as long as the data takes — it held the browser's request
  /// (and a daemon thread) open for up to thirty minutes, showing a dead spinner that any proxy
  /// or client timeout would throw away, and which nothing could cancel or reopen.
  /// </summary>
  private object _MediaOpJob(string kind, string poolRef, string[] workerArgs, string subject = "") {
    var pool = this._Discover(poolRef);
    if (mountRegistry.Find(pool.PoolId.ToString()) != null)
      throw new ManifestException("unmount the pool first — media operations rearrange the members' files and must not race the live mount");

    return this._StartJob(kind, (cancellation, progress) => _Guard(() => {
      var output = _RunWorkerText(workerArgs, out var exitCode, cancellation, line => progress(JobRegistry.JobProgress.Line(line)));
      cancellation.ThrowIfCancellationRequested();
      if (exitCode != 0)
        throw new ManifestException(output.Length > 0 ? output : "the media operation failed — check the daemon log");

      return "ok";
    }), pool.PoolId.ToString(), subject: subject);
  }

  /// <summary>Spawns a short-lived dbmount worker and returns its full output + exit code.</summary>
  private static string _RunWorkerText(string[] args, out int exitCode, CancellationToken cancellation = default, Action<string>? progress = null) {
    _RunWorkerCore(args, out exitCode, out var stdout, out var stderr, cancellation, progress);
    return (stderr.Trim().Length > 0 ? stderr : stdout).Trim();
  }

  private const int _WORKER_TIMEOUT_MS = 30 * 60 * 1000;

  /// <summary>
  /// Runs a short-lived dbmount worker to completion. BOTH pipes are drained CONCURRENTLY:
  /// reading stdout to the end before touching stderr deadlocks the moment a worker fills the
  /// stderr pipe (~4 KiB) — it blocks writing while we block reading the other stream, and the
  /// daemon thread parks until the timeout. A worker that overruns the timeout is killed rather
  /// than left running with its exit code read off a live process.
  /// </summary>
  private static bool _RunWorkerCore(string[] args, out int exitCode, out string stdout, out string stderr,
    CancellationToken cancellation = default, Action<string>? progress = null) {
    exitCode = -1;
    stdout = stderr = "";

    var entryDll = Assembly.GetEntryAssembly()!.Location;
    var exe = Environment.ProcessPath ?? "dotnet";
    var viaDotnet = exe.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase) || exe.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase);

    var start = new System.Diagnostics.ProcessStartInfo {
      FileName = exe,
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      Environment = { [Origin.Variable] = nameof(ChangedBy.Dashboard) },
    };
    if (viaDotnet)
      start.ArgumentList.Add(entryDll);
    foreach (var argument in args)
      start.ArgumentList.Add(argument);

    try {
      using var worker = System.Diagnostics.Process.Start(start);
      if (worker == null)
        return false;

      // stdout is read LINE BY LINE when a progress sink is attached, so the UI can show what the
      // worker is doing rather than a spinner; both pipes are still drained concurrently, because
      // reading one to the end before touching the other deadlocks the moment the worker fills
      // the other's ~4 KiB buffer
      var outTask = progress == null
        ? worker.StandardOutput.ReadToEndAsync()
        : _DrainWithProgress(worker.StandardOutput, progress);
      var errTask = worker.StandardError.ReadToEndAsync();

      // cancellation kills the worker's whole process tree: the operation runs OUT of process
      // precisely so that stopping it cannot take the manager down with it
      using var killOnCancel = cancellation.Register(() => {
        try {
          worker.Kill(entireProcessTree: true);
        } catch (Exception) {
          // already gone
        }
      });

      if (!worker.WaitForExit(_WORKER_TIMEOUT_MS)) {
        DriveBender.Logger($"[Warning]worker '{(args.Length > 0 ? args[0] : "?")}' exceeded its time budget — killing it");
        try {
          worker.Kill(entireProcessTree: true);
        } catch (Exception) {
          // already gone, or we may not signal it — the reads below still unblock on pipe close
        }
      }

      stdout = outTask.GetAwaiter().GetResult();
      stderr = errTask.GetAwaiter().GetResult();
      cancellation.ThrowIfCancellationRequested();
      worker.WaitForExit(); // the streams are drained; this only reaps the exit code
      exitCode = worker.ExitCode;
      return true;
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]worker spawn failed: {e.Message}");
      stderr = e.Message;
      return false;
    }
  }

  /// <summary>Reads the worker's stdout line by line, reporting each non-JSON line as progress, and returns the whole text.</summary>
  private static async Task<string> _DrainWithProgress(StreamReader output, Action<string> progress) {
    var all = new StringBuilder();
    while (await output.ReadLineAsync() is { } line) {
      all.Append(line).Append('\n');
      var trimmed = line.Trim();
      if (trimmed.Length > 0 && !trimmed.StartsWith('{'))
        progress(trimmed); // the JSON result line is the answer, not progress
    }

    return all.ToString();
  }

  /// <summary>Spawns a short-lived dbmount worker and returns the JSON line it printed (null on failure).</summary>
  private static string? _RunWorker(string[] args, CancellationToken cancellation = default, Action<string>? progress = null)
    // the JSON result is the last line that looks like an object
    => _RunWorkerCore(args, out _, out var stdout, out _, cancellation, progress)
      ? stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'))
      : null;

  private sealed record CreateBody(string? Name, string? MountTarget, MemberBody[]? Members, bool TakeOver = false);
  private sealed record MemberBody(string Location, string? Role, string? Credential);
  private sealed record PathBody(string? Path);

  private object _Create(HttpListenerRequest request) => _Guard(() => {
    var body = _ReadBody<CreateBody>(request);
    if (body?.Name == null || body.Members == null || body.Members.Length == 0)
      throw new ManifestException("create needs a name and at least one member");

    var specs = body.Members.Select(m => new PoolLifecycle.MemberSpec(
      m.Location,
      _ParseRole(m.Role),
      Credential: this._CredentialReference(m.Credential),
      Network: MemberSchemes.IsRemote(MemberSchemes.SchemeOf(null, m.Location))));

    var manifest = lifecycle.Create(body.Name, specs, string.IsNullOrWhiteSpace(body.MountTarget) ? null : body.MountTarget, takeOver: body.TakeOver);
    return new { manifest.PoolId, manifest.Name };
  });

  private object _AddMember(HttpListenerRequest request) => _Guard(() => {
    var body = _ReadBody<MemberBody>(request);
    var pool = this._Discover(this._RequirePool(request));
    if (body == null)
      throw new ManifestException("add-member needs a member body");

    var credential = this._CredentialReference(body.Credential);
    lifecycle.AddMember(pool.Manifest, new(body.Location, _ParseRole(body.Role), Credential: credential), takeOver: request.QueryString["takeover"] == "true");
    return "ok";
  });

  /// <summary>
  /// Turns a posted credential field into a manifest reference, refusing anything that does not
  /// already name a stored secret (SEC-CRED).
  ///
  /// The field is called "credential", so a password typed into it is the obvious mistake — and the
  /// value goes straight into the manifest, which pool-export hands out. Requiring the name to
  /// resolve first means a secret can never become its own reference. The refusal deliberately
  /// echoes no part of the value back.
  /// </summary>
  private string? _CredentialReference(string? posted) {
    if (string.IsNullOrWhiteSpace(posted))
      return null;

    var name = CredentialStore.NormalizeReference(posted);
    if (credentials.Resolve(name) == null)
      throw new ManifestException("That credential name is not in the credential store. Store the secret "
                                  + "first, then reference it by name — a secret sent here would be written "
                                  + "to the pool manifest.");

    return "cred-ref:" + name;
  }

  /// <summary>Rebuilds an orphaned pool from a member folder's manifest mirror and re-registers it.</summary>
  private object _Recover(HttpListenerRequest request) => _Guard(() => {
    var path = _ReadBody<PathBody>(request)?.Path ?? request.QueryString["path"];
    if (string.IsNullOrWhiteSpace(path))
      throw new ManifestException("recover needs a member folder path");

    var manifest = lifecycle.Recover(path);
    return new { manifest.PoolId, manifest.Name };
  });

  private sealed record DuplicationBody(int? Level, string? Folder, bool? AllowSamePhysical, string? Strategy);
  private sealed record ConfigBody(string? Json);

  /// <summary>Sets pool-wide (or per-folder) duplication and the primary-placement strategy; applied live when mounted.</summary>
  private object _SetDuplication(HttpListenerRequest request) => _Guard(() => {
    var body = _ReadBody<DuplicationBody>(request);
    var pool = this._Discover(this._RequirePool(request));
    if (body?.Level == null)
      throw new ManifestException("duplication needs a level (1-10)");

    settings.SetDuplication(pool.Manifest, body.Level.Value, string.IsNullOrWhiteSpace(body.Folder) ? null : body.Folder, body.AllowSamePhysical, body.Strategy);
    return this._ApplyLive(pool);
  });

  /// <summary>After a settings change: asks a running mount to reload live; otherwise it lands on the next mount.</summary>
  private string _ApplyLive(PoolRef pool) {
    // the manifest just changed, so the cached discovery describes the pool as it WAS; without this
    // the dashboard shows the old setting for up to the cache's lifetime and the change reads as
    // having been ignored
    this._InvalidateDiscovery();

    if (mountRegistry.Find(pool.PoolId.ToString()) == null)
      return "saved — takes effect on the next mount";

    mountRegistry.RequestReload(pool.PoolId);
    return "saved — applying live to the running mount (owed copies are being created in the background)";
  }

  /// <summary>Returns the pool's current settings block plus the built-in defaults as a template.</summary>
  private object _GetConfig(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    var current = pool.Manifest.Defaults is { ValueKind: JsonValueKind.Object } d ? d.GetRawText() : "";
    return new { current, template = ConfigResolver.BuiltInDefaultsJson };
  });

  /// <summary>Validates and stores the pool's whole settings block (the settings editor); next-mount effective.</summary>
  private object _SetConfig(HttpListenerRequest request) => _Guard(() => {
    var body = _ReadBody<ConfigBody>(request);
    var pool = this._Discover(this._RequirePool(request));
    if (string.IsNullOrWhiteSpace(body?.Json))
      throw new ManifestException("settings need a JSON object");

    settings.SetConfig(pool.Manifest, body.Json);
    return this._ApplyLive(pool);
  });

  /// <summary>What the pool measured over a period (FR-HISTORY); read from the files, whether or not it is mounted.</summary>
  private object _History(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    var query = HistoryRequest.Parse(request.QueryString, DateTimeOffset.UtcNow);
    var answer = HistoryReader.Read(PoolHistory.DirectoryOf(host.ConfigRoot, pool.PoolId), query);
    return new {
      from = query.From,
      to = query.To,
      stepSeconds = answer.Step,
      series = answer.Series.Where(s => Enum.IsDefined(s.Metric)).Select(s => new {
        member = s.Subject == HistoryFrame.Pool ? (Guid?)null : s.Subject,
        metric = JsonNamingPolicy.CamelCase.ConvertName(s.Metric.ToString()),
        points = s.Points.Select(p => new double[] { p.Time, p.Mean, p.Lowest, p.Highest }).ToArray(),
      }).ToArray(),
    };
  });

  /// <summary>The changes that are marked in the charts.</summary>
  private static readonly HashSet<ChangeKind> _MARKED = [
    ChangeKind.Setting, ChangeKind.Role, ChangeKind.Limit, ChangeKind.MemberAdded, ChangeKind.MemberRemoved, ChangeKind.MemberReplaced,
    ChangeKind.MemberLost, ChangeKind.MemberReturned, ChangeKind.Repaired, ChangeKind.RepairFailed,
  ];

  private const int _MAX_MARKS = 1000;

  /// <summary>The charts of a period: the same times for every line, what was changed meanwhile, and the bottleneck (FR-UI-CHARTS).</summary>
  private object _Analysis(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    var directory = PoolHistory.DirectoryOf(host.ConfigRoot, pool.PoolId);
    var query = HistoryRequest.Parse(request.QueryString, DateTimeOffset.UtcNow, () => HistoryReader.FirstTime(directory)) with { Metrics = PoolAnalysis.Metrics, Subject = null };
    var count = CopyCountStore.TryLoad(host, pool.PoolId);
    var health = this._discovery.TryRead(out var discovered) ? discovered.FirstOrDefault(d => d.Pool.PoolId == pool.PoolId)?.Health.Members : null;
    var analysis = PoolAnalysis.Of(HistoryReader.Read(directory, query), member =>
      count?.Members.Any(m => m.Id == member) == true ? count.DiskOf(member)
      : health?.FirstOrDefault(m => m.MemberId == member) is { Online: true } seen ? seen.PhysicalVolumeId : member.ToString());

    var log = ChangeLog.Of(host.ConfigRoot, pool.PoolId).Newest().ToArray();
    var (from, to) = (DateTimeOffset.FromUnixTimeSeconds(query.From).UtcDateTime, DateTimeOffset.FromUnixTimeSeconds(query.To).UtcDateTime);
    var marks = log.Where(c => _MARKED.Contains(c.Note.Kind) && c.Utc >= from && c.Utc <= to).Take(_MAX_MARKS + 1).ToArray();
    var current = pool.Manifest.Members.Select(m => m.MemberId).ToHashSet();
    return new {
      query.From,
      query.To,
      stepSeconds = analysis.Step,
      analysis.Times,
      pool = Lines(HistoryFrame.Pool),
      members = pool.Manifest.Members.Select(m => new { id = m.MemberId, name = Secrets.NameOf(m), former = false, lines = Lines(m.MemberId) })
        .Concat(analysis.Subjects.Keys.Where(id => id != HistoryFrame.Pool && !current.Contains(id))
          .Select(id => new { id, name = log.FirstOrDefault(c => c.Note.MemberId == id && c.Note.Member != null)?.Note.Member ?? id.ToString("N")[..8], former = true, lines = Lines(id) })),
      bottleneck = new {
        kind = _Camel(analysis.Bottleneck.Kind), analysis.Bottleneck.Members, analysis.Bottleneck.UnderWay, analysis.Bottleneck.HeldBack, analysis.Bottleneck.Share,
      },
      moreMarks = marks.Length > _MAX_MARKS,
      marks = marks.Take(_MAX_MARKS).Reverse().Select(c => new {
        c.Utc, kind = _Camel(c.Note.Kind), c.Note.What, c.Note.Member, c.Note.MemberId, old = c.Note.Old, @new = c.Note.New,
      }),
    };

    Dictionary<string, LineValues> Lines(Guid subject) => analysis.Subjects.TryGetValue(subject, out var lines)
      ? lines.ToDictionary(l => _Camel(l.Key), l => l.Value)
      : [];
  });

  /// <summary>How long what the history says is kept: it moves over days, and reading a full one takes a moment.</summary>
  private static readonly TimeSpan _PAST_FRESH = TimeSpan.FromMinutes(5);

  private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (long Read, MeasuredPast Past)> _pasts = new();

  /// <summary>
  /// Whether anything has to be done about a pool (FR-UI-PROTECT and the requirements after it). Answered from
  /// what was measured: the last copy count, the history, the pool's statistics or the last look at the drives.
  /// </summary>
  private object _Overview(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    if (!this._discovery.TryRead(out var discovered))
      throw new ManifestException("still looking at this machine's drives");

    var health = discovered.FirstOrDefault(d => d.Pool.PoolId == pool.PoolId);
    var mounted = mountRegistry.Find(pool.PoolId.ToString()) != null;
    var snapshot = mounted ? this._metrics.TryRead(pool.PoolId) : null;
    MemberNow[] members = [.. pool.Manifest.Members.Select(m => {
      var seen = health?.Health.Members.FirstOrDefault(s => s.MemberId == m.MemberId);
      var smart = snapshot?.MemberHealth.FirstOrDefault(h => h.MemberId == m.MemberId);
      var (online, free, total) = snapshot?.MemberSpace.FirstOrDefault(s => s.MemberId == m.MemberId) is { } live ? (live.Online && seen is not { Answers: false }, live.BytesFree, live.BytesTotal)
        : snapshot == null && seen is { Online: true } && health!.MemberSpace.TryGetValue(m.MemberId, out var walked) ? (true, walked.free, walked.total)
        : (false, 0, 0); // a mounted pool goes on without a member it did not find when it was mounted
      return new MemberNow(m.MemberId, seen is { Online: true } ? seen.PhysicalVolumeId : null, online, free, total, smart?.Health.ToLowerInvariant() ?? "unknown", smart?.Detail);
    })];

    var globalPath = Path.Combine(host.ConfigRoot, "config.json");
    var config = ConfigResolver.ResolveEffective(host.FileExists(globalPath) ? host.ReadAllText(globalPath) : null, pool.Manifest.Defaults?.GetRawText());
    return PoolOverview.Build(pool.Manifest, config, members, CopyCountStore.TryLoad(host, pool.PoolId), this._PastOf(pool.PoolId), mounted, DateTimeOffset.UtcNow);
  });

  private MeasuredPast _PastOf(Guid poolId) {
    if (this._pasts.TryGetValue(poolId, out var known) && System.Diagnostics.Stopwatch.GetElapsedTime(known.Read) < _PAST_FRESH)
      return known.Past;

    var past = MeasuredPast.Read(PoolHistory.DirectoryOf(host.ConfigRoot, poolId), DateTimeOffset.UtcNow);
    this._pasts[poolId] = (System.Diagnostics.Stopwatch.GetTimestamp(), past);
    return past;
  }

  private object _CountCopies(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    if (mountRegistry.Find(pool.PoolId.ToString()) == null)
      throw new ManifestException("mount the pool first: its own process counts the copies");

    var job = this._jobs.Start("count-copies", pool.PoolId.ToString(),
      (cancellation, progress) => this._PoolOp(pool.PoolId.ToString(), "count-copies", [], cancellation, progress), cancellable: true);
    return new { jobId = job.Id, kind = job.Kind, state = "running", job.Cancellable };
  });

  private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, AlarmStore> _alarms = new();

  private AlarmStore _AlarmsOf(Guid poolId) => this._alarms.GetOrAdd(poolId, id => AlarmStore.Of(host, id));

  /// <summary>What the live frame says about the alarms: how many want attention, and a stamp that moves with any of them.</summary>
  private object? _AlarmsInShort(Guid poolId) {
    try {
      var open = this._AlarmsOf(poolId).Read().Alarms.Where(a => a.IsOpen).ToArray();
      var loud = open.Where(a => !a.IsQuiet).ToArray();
      return new {
        critical = loud.Count(a => a.Level == AlarmLevel.Critical),
        warning = loud.Count(a => a.Level == AlarmLevel.Warning),
        stamp = string.Join(' ', open.Select(a => $"{a.Id}.{a.Count}.{(int)a.Level}{(a.IsQuiet ? "q" : "")}")),
      };
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
      return null; // not known; the page with the alarms says why
    }
  }

  private object _Alarms(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    return new {
      mounted = mountRegistry.Find(pool.PoolId.ToString()) != null,
      alarms = this._AlarmsOf(pool.PoolId).Read().Alarms.OrderByDescending(a => a.IsOpen).ThenByDescending(a => a.Ended ?? a.BeganLast).Select(a => new {
        a.Id,
        kind = _Camel(a.Kind),
        level = _Camel(a.Level),
        a.Name,
        a.Began,
        a.BeganLast,
        a.Ended,
        a.Count,
        a.Acknowledged,
        quiet = a.IsQuiet,
        a.Facts.Files,
        a.Facts.Bytes,
        a.Facts.Date,
        a.Facts.Detail,
      }),
    };
  });

  private object _AcknowledgeAlarm(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    var id = long.TryParse(request.QueryString["id"], out var number) ? number : throw new ManifestException("acknowledge needs ?id=<alarm>");
    if (!this._AlarmsOf(pool.PoolId).Update(book => book.Acknowledge(id, DateTime.UtcNow))
        && this._AlarmsOf(pool.PoolId).Read().Alarms.FirstOrDefault(a => a.Id == id) is not { IsQuiet: true })
      throw new ManifestException("this alarm is over");

    return "ok";
  });

  private static string _Camel<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

  private const int _MAX_CHANGES = 5000;

  /// <summary>The change log of the pool, filtered by the kinds asked for.</summary>
  private static IEnumerable<PoolChange> _ChangesOf(string configRoot, Guid poolId, HttpListenerRequest request) {
    var kinds = (request.QueryString["kind"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
      .Select(k => Enum.TryParse<ChangeKind>(k, ignoreCase: true, out var kind) && Enum.IsDefined(kind) ? kind : throw new ManifestException($"there is no kind of change '{k}'"))
      .ToHashSet();
    return ChangeLog.Of(configRoot, poolId).Newest().Where(c => kinds.Count == 0 || kinds.Contains(c.Note.Kind));
  }

  private object _Changes(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    var limit = int.TryParse(request.QueryString["limit"], out var asked) ? Math.Clamp(asked, 1, _MAX_CHANGES) : 200;
    var found = _ChangesOf(host.ConfigRoot, pool.PoolId, request).Take(limit + 1).ToArray();
    return new {
      more = found.Length > limit,
      changes = found.Take(limit).Select(c => new {
        c.Utc, kind = _Camel(c.Note.Kind), c.Note.What, c.Note.Member, c.Note.MemberId, old = c.Note.Old, @new = c.Note.New, by = _Camel(c.Actor.By), c.Actor.Account,
      }),
    };
  });

  private void _ExportChanges(HttpListenerContext context) {
    string csv, name;
    try {
      var pool = this._Discover(this._RequirePool(context.Request));
      (csv, name) = (ChangeCsv.Write(pool.Name, _ChangesOf(host.ConfigRoot, pool.PoolId, context.Request)), pool.Name);
    } catch (Exception e) {
      this._WriteRawJson(context, JsonSerializer.Serialize(_Failure(e.Message), _Json));
      return;
    }

    context.Response.AddHeader("Content-Disposition", $"attachment; filename*=UTF-8''{Uri.EscapeDataString(_SafeFileName(name))}-changes.csv");
    this._Write(context, "text/csv; charset=utf-8", csv);
  }

  private sealed record MountTargetBody(string? Target);

  /// <summary>Sets the pool's default mount location; effective on the next mount.</summary>
  private object _SetMountTarget(HttpListenerRequest request) => _Guard(() => {
    var body = _ReadBody<MountTargetBody>(request);
    var pool = this._Discover(this._RequirePool(request));
    settings.SetMountTarget(pool.Manifest, body?.Target);
    return mountRegistry.Find(pool.PoolId.ToString()) != null
      ? "saved — unmount and mount again to move the running pool to the new location"
      : "saved — takes effect on the next mount";
  });

  /// <summary>The boot service of a pool for its card: <see langword="null"/> where there cannot be one, and until systemd was asked for the first time.</summary>
  private object? _BootInShort(Guid poolId) {
    if (!BootService.IsSupported || !this._bootServices.TryRead(out var services))
      return null;

    services.TryGetValue(poolId.ToString("D"), out var status);
    return new { status.Installed, status.Enabled, status.Running, status.Failing };
  }

  private sealed record BootBody(bool Enabled);

  /// <summary>Everything the page shows about mounting a pool at boot, with the commands that do the same (FR-MOUNT-BOOT).</summary>
  private object _Boot(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    var instance = pool.PoolId.ToString("D");
    var status = BootService.IsSupported ? BootService.OfMachine.State(instance) : default;
    return new {
      supported = BootService.IsSupported,
      unit = BootService.UnitOf(instance),
      status.Installed, status.Enabled, status.Running, status.Failing,
      outdated = status.Installed && _IsOutdated(pool.Manifest),
      target = pool.Manifest.Mount?.Target,
      secrets = pool.Manifest.Members.Any(MemberSchemes.IsRemoteMember) && !Environment.IsPrivilegedProcess,
      enableCommand = _ShellCommand(this._BootArguments(pool, true)),
      disableCommand = _ShellCommand(this._BootArguments(pool, false)),
    };
  });

  /// <summary>Whether the service still mounts the pool with settings of before.</summary>
  private static bool _IsOutdated(PoolManifest manifest) {
    try {
      return ManifestSerializer.Parse(File.ReadAllText(Path.Combine(RealHostEnvironment.MachineConfigRoot, "pools", $"{manifest.PoolId:D}.json"))).Version < manifest.Version;
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ManifestException) {
      return false; // cannot be told from here
    }
  }

  private object _SetBoot(HttpListenerRequest request) {
    (PoolRef Pool, string[] Arguments)? wanted = null;
    var answer = _Guard(() => {
      wanted = this._CheckBoot(request);
      return "";
    });
    return wanted is var (pool, arguments) ? this._ChangeBoot(pool, arguments) : answer;
  }

  private (PoolRef, string[]) _CheckBoot(HttpListenerRequest request) {
    var enabled = (_ReadBody<BootBody>(request) ?? throw new ManifestException("nothing to set")).Enabled;
    var pool = this._Discover(this._RequirePool(request));
    if (!BootService.IsSupported)
      throw new ManifestException("This machine has no systemd, which a boot service needs.");
    if (enabled && string.IsNullOrWhiteSpace(pool.Manifest.Mount?.Target))
      throw new ManifestException("The pool has no mount location. Set one in its settings first.");

    return (pool, this._BootArguments(pool, enabled));
  }

  private object _ChangeBoot(PoolRef pool, string[] arguments)
    // somebody has to type a password, which takes as long as it takes
    => this._StartUnstoppableJob("boot-service", () => {
      var (exitCode, output) = Environment.IsPrivilegedProcess
        ? Command.Run(arguments[0], arguments.Skip(1), _PASSWORD_PATIENCE)
        : Command.Run("pkexec", ["--disable-internal-agent", .. arguments], _PASSWORD_PATIENCE);
      this._bootServices.Invalidate();
      if (exitCode == 0)
        return new { ok = true, result = output };

      // pkexec: 126 for a dialog that was closed, 127 for nobody to ask or no right to; -1 where it is not installed
      var error = Environment.IsPrivilegedProcess || exitCode is not (-1 or 126 or 127) ? output : "The rights of the administrator were not given.";
      return (object)new { ok = false, error, command = _ShellCommand(arguments) };
    }, pool.PoolId.ToString());

  private static readonly TimeSpan _PASSWORD_PATIENCE = TimeSpan.FromMinutes(5);

  /// <summary>The program and its arguments that set up or remove the service of a pool.</summary>
  private string[] _BootArguments(PoolRef pool, bool enabled) {
    var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "dbmount.exe" : "dbmount");
    var manifest = Path.GetFullPath(store.RegistryPathFor(pool.PoolId));
    if (!enabled)
      return [executable, "uninstall-systemd", "--manifest", pool.PoolId.ToString("D")];

    string[] install = [executable, "install-systemd", "--manifest", File.Exists(manifest) ? manifest : pool.PoolId.ToString("D"), "--enable"];
    if (!Environment.IsPrivilegedProcess && _UserAndGroup.Value is { } user)
      install = [.. install, "--owner", user];
    // one engine per pool: what is mounted here stays so until it is unmounted, and the service takes over at the next boot
    return mountRegistry.Find(pool.PoolId.ToString()) != null ? install : [.. install, "--now"];
  }

  /// <summary>Who runs the manager, as uid:gid.</summary>
  private static readonly Lazy<string?> _UserAndGroup = new(() => {
    var user = Command.Run("id", ["-u"], TimeSpan.FromSeconds(5));
    var group = Command.Run("id", ["-g"], TimeSpan.FromSeconds(5));
    var text = $"{user.Output}:{group.Output}";
    return SystemdFiles.Owner(text) != null ? text : null;
  });

  private static string _ShellCommand(IEnumerable<string> arguments)
    => "sudo " + string.Join(' ', arguments.Select(a => a.All(c => char.IsAsciiLetterOrDigit(c) || "/-_.:=".Contains(c)) ? a : $"'{a.Replace("'", @"'\''")}'"));

  /// <summary>Removes a pool from this machine's registry only — data and on-media markers stay.</summary>
  private object _Forget(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    if (mountRegistry.Find(pool.PoolId.ToString()) != null)
      throw new ManifestException("unmount the pool before forgetting it");

    using var engine = this._TakeEngineLock(pool);
    lifecycle.Forget(pool.Manifest);
    return "forgotten";
  });

  private object _Mount(HttpListenerRequest request) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    if (mountRegistry.Find(pool.PoolId.ToString()) != null)
      return "already mounted";

    // don't launch a doomed child — check the driver first and tell the UI what to do
    var prereq = Prerequisites.Check();
    if (!prereq.Ok)
      throw new PrereqException(prereq);

    // Prefer an explicit target, else the pool's CURRENT manifest target (read fresh above). The UI
    // deliberately omits the target for a configured pool so a just-changed mount location always
    // applies rather than a value the client cached; only a truly unset target asks the user.
    var target = request.QueryString["target"] ?? pool.Manifest.Mount?.Target;
    if (string.IsNullOrWhiteSpace(target))
      throw new NeedsMountTargetException("No mount target — choose a drive letter (e.g. X:) or an empty folder to mount at.");

    mountRegistry.TakeError(pool.PoolId); // discard any stale failure report from a previous attempt
    var (process, logPath) = this._LaunchMount(pool.PoolId, pool.Name, target);

    // wait for the mount to actually appear (or the child to fail) so "Mount" reports the truth
    for (var i = 0; i < 40; ++i) {
      if (mountRegistry.Find(pool.PoolId.ToString()) != null)
        return "mounted";

      if (process is { HasExited: true }) {
        // prefer the child's own reported reason, then the concrete libfuse/fusermount3 line from
        // the debug log — never the bare, misleading EINTR when the log explains the real cause
        var reported = mountRegistry.TakeError(pool.PoolId);
        if (reported == null) {
          Thread.Sleep(250); // give a crashing child a moment to flush its report
          reported = mountRegistry.TakeError(pool.PoolId);
        }

        var log = _ReadLog(logPath);
        var concrete = _FuseFailureReason(log);
        var reason = !string.IsNullOrEmpty(reported) ? reported
          : concrete ?? (log.Length > 0
            ? log[..Math.Min(log.Length, 500)]
            : "The mount process exited before the pool came up. Check that a filesystem driver is installed.");
        throw new ManifestException(logPath != null ? $"{reason}  (debug log: {logPath})" : reason);
      }

      Thread.Sleep(250);
    }

    return "mounting"; // still coming up (large pools / remote members can take a moment)
  });

  private static string _ReadLog(string? path) {
    try {
      return path != null && File.Exists(path) ? File.ReadAllText(path).Trim() : "";
    } catch {
      return "";
    }
  }

  /// <summary>The most specific libfuse/fusermount3 line in the child's output, or null.</summary>
  private static string? _FuseFailureReason(string log) {
    if (string.IsNullOrEmpty(log))
      return null;

    return log.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)
      .LastOrDefault(l =>
        l.StartsWith("fusermount", StringComparison.OrdinalIgnoreCase)
        || l.StartsWith("fuse:", StringComparison.OrdinalIgnoreCase)
        || l.Contains("mountpoint", StringComparison.OrdinalIgnoreCase)
        || l.Contains("permission denied", StringComparison.OrdinalIgnoreCase));
  }

  private object _Unmount(HttpListenerRequest request) => _Guard(() => {
    var entry = mountRegistry.Find(this._RequirePool(request)) ?? throw new ManifestException("pool is not mounted");
    mountRegistry.RequestStop(entry.PoolId); // the mount process flushes and detaches cleanly
    return "unmounting";
  });

  /// <summary>
  /// Keeps the pool from being mounted meanwhile, and refuses one that somebody else has mounted: the boot service and
  /// root's mounts are in a registry this manager does not see (FR-MOUNT-ONE).
  /// </summary>
  private IDisposable _TakeEngineLock(PoolRef pool)
    => mountRegistry.TryAcquireMountLock(pool.PoolId)
       ?? throw new ManifestException("the pool is mounted by another process, such as its boot service — stop that first");

  private object _Delete(HttpListenerRequest request, bool purge) => _Guard(() => {
    var pool = this._Discover(this._RequirePool(request));
    if (mountRegistry.Find(pool.PoolId.ToString()) != null)
      throw new ManifestException("unmount the pool before deleting it");

    var engine = this._TakeEngineLock(pool);

    // dropping the manifest is a metadata edit and stays inline; a PURGE recursively erases every
    // member's data and runs for as long as the array is large, so it becomes a job rather than
    // holding the request open for it
    if (!purge)
      using (engine) {
        lifecycle.Delete(pool.Manifest, purgeData: false);
        return "deleted";
      }

    // a purge that has begun erasing members cannot be meaningfully un-begun — stopping half way
    // would leave the pool in a state neither deleted nor intact, so it is deliberately unstoppable
    return this._StartUnstoppableJob("purge", () => _Guard(() => {
      using (engine)
        lifecycle.Delete(pool.Manifest, purgeData: true);
      return "purged";
    }), pool.PoolId.ToString());
  });

  private object _CredentialSet(HttpListenerRequest request) => _Guard(() => {
    var body = _ReadBody<CredentialBody>(request);
    if (body?.Name == null || string.IsNullOrEmpty(body.Secret))
      throw new ManifestException("credential set needs a name and secret");

    credentials.Store(body.Name, body.User ?? "", body.Secret);
    return "ok";
  });

  private sealed record CredentialBody(string? Name, string? User, string? Secret);

  private static MemberRole _ParseRole(string? role) => role?.ToLowerInvariant() switch {
    "landing" => MemberRole.Landing,
    "readonly" => MemberRole.ReadOnly,
    "idle" => MemberRole.Idle,
    _ => MemberRole.Capacity,
  };

  /// <summary>
  /// The pool a request names: from the registry, which needs no drive (NFR-UI-APPLY), then from the
  /// last walk, and only for a pool neither knows from a walk of its own.
  /// </summary>
  private PoolRef _Discover(string nameOrId) {
    var isId = Guid.TryParse(nameOrId, out var id);
    return _Named(store.LoadRegistry().Select(m => new PoolRef(m.PoolId, m.Name, m.IsVirtual, m)))
           ?? (this._discovery.TryRead(out var known) ? _Named(known.Select(d => d.Pool).Where(p => p.IsVirtual)) : null)
           ?? _Named(provider.Discover())
           ?? throw new ManifestException($"no pool '{nameOrId}'");

    PoolRef? _Named(IEnumerable<PoolRef> pools)
      => pools.FirstOrDefault(p => isId ? p.PoolId == id : p.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase));
  }

  /// <summary>
  /// Launches a detached <c>dbmount mount</c> child so the daemon never holds the mount itself.
  /// The child runs in the SAME (interactive, non-elevated) session as the daemon on purpose:
  /// mounting a WinFsp/Dokan/FUSE volume doesn't need elevation, and a drive letter created by an
  /// elevated process lives in a different logon session than the user's Explorer — so it would
  /// mount but never appear. Only installing the driver needs elevation (handled separately).
  /// </summary>
  private (System.Diagnostics.Process? process, string? logPath) _LaunchMount(Guid poolId, string name, string? target) {
    var entryDll = Assembly.GetEntryAssembly()!.Location;
    var exe = Environment.ProcessPath ?? "dotnet";
    var viaDotnet = exe.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase) || exe.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase);

    var start = new System.Diagnostics.ProcessStartInfo {
      FileName = exe,
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      Environment = { [Origin.Variable] = nameof(ChangedBy.Dashboard) },
    };
    if (viaDotnet)
      start.ArgumentList.Add(entryDll);
    start.ArgumentList.Add("mount");
    start.ArgumentList.Add("--manifest");
    start.ArgumentList.Add(poolId.ToString());
    if (!string.IsNullOrWhiteSpace(target)) {
      start.ArgumentList.Add("--target");
      start.ArgumentList.Add(target);
    }

    System.Diagnostics.Process process;
    try {
      process = System.Diagnostics.Process.Start(start)!;
    } catch (Exception) {
      return (null, null);
    }

    // Capture the child's FULL output — the manager's own log lines, libfuse, and fusermount3 —
    // into a per-mount debug log. Draining both pipes on background threads also stops the detached
    // child from ever blocking on a full pipe, so it is safe to keep running after Mount returns.
    string? logPath = null;
    try {
      var logDir = Path.Combine(host.ConfigRoot, "logs");
      Directory.CreateDirectory(logDir);
      logPath = Path.Combine(logDir, $"mount-{_SafeFileName(name)}-{process.Id}.log");
      var writer = new StreamWriter(logPath, append: false) { AutoFlush = true };
      var open = 2;
      void Drain(System.IO.StreamReader reader) => new Thread(() => {
        try {
          for (string? line; (line = reader.ReadLine()) != null;)
            lock (writer)
              writer.WriteLine(line);
        } catch { /* stream closed */ } finally {
          if (Interlocked.Decrement(ref open) == 0)
            try { writer.Dispose(); } catch { }
        }
      }) { IsBackground = true }.Start();
      Drain(process.StandardOutput);
      Drain(process.StandardError);
    } catch {
      logPath = null; // logging is best-effort — never fail a mount because a log file couldn't open
    }

    return (process, logPath);
  }

  private static string _SafeFileName(string name) {
    var safe = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
    return string.IsNullOrWhiteSpace(safe) ? "pool" : safe;
  }

  private static T? _ReadBody<T>(HttpListenerRequest request) {
    using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
    var json = reader.ReadToEnd();
    return string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, _Json);
  }

  private string _RequirePool(HttpListenerRequest request)
    => request.QueryString["pool"] ?? throw new ManifestException("missing ?pool=");

  private static object _Guard(Func<object> action) {
    try {
      return new { ok = true, result = action() };
    } catch (NeedsMountTargetException e) {
      return new { ok = false, error = e.Message, needsTarget = true };
    } catch (PrereqException e) {
      return new { ok = false, error = e.Message, needsPrereq = true, driver = e.Status.Driver, installable = e.Status.Installable };
    } catch (MemberClaimConflictException e) {
      return new { ok = false, error = e.Message, conflict = new { path = e.Path, poolId = e.ConflictPoolId, restorable = e.Restorable, registered = e.Registered } };
    } catch (Exception e) {
      return new { ok = false, error = e.Message };
    }
  }

  private void _WriteJson(HttpListenerContext context, object payload) {
    // any mutating API result invalidates the discovery cache so a create/mount/delete/role
    // change shows up on the very next sample instead of up to 3s later
    this._InvalidateDiscovery();
    this._WriteRawJson(context, JsonSerializer.Serialize(payload, _Json));
  }

  private void _WriteRawJson(HttpListenerContext context, string json) => this._Write(context, "application/json; charset=utf-8", json);

  private void _Write(HttpListenerContext context, string contentType, string text) {
    var bytes = Encoding.UTF8.GetBytes(text);
    context.Response.ContentType = contentType;
    context.Response.OutputStream.Write(bytes);
    context.Response.Close();
  }

  private void _ServeAsset(HttpListenerContext context, string name, string contentType) {
    var content = _ReadAsset(name);
    if (content == null) {
      context.Response.StatusCode = 404;
      context.Response.Close();
      return;
    }

    var bytes = Encoding.UTF8.GetBytes(content);
    context.Response.ContentType = contentType;
    context.Response.OutputStream.Write(bytes);
    context.Response.Close();
  }

  private static string? _ReadAsset(string name) {
    var assembly = Assembly.GetExecutingAssembly();
    var resource = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(".WebAssets." + name, StringComparison.OrdinalIgnoreCase));
    if (resource == null)
      return null;

    using var stream = assembly.GetManifestResourceStream(resource)!;
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd();
  }

  private static object _PrereqPayload(PrereqStatus status)
    => new { status.Ok, status.Driver, status.Detail, status.Installable, status.NeedsElevation };

  private static string _NewToken() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

  private static void _TryOpenBrowser(string url) {
    try {
      if (OperatingSystem.IsWindows())
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
      else if (OperatingSystem.IsLinux())
        System.Diagnostics.Process.Start("xdg-open", url);
    } catch (Exception) {
      // headless / no browser — the URL is printed anyway
    }
  }

}
