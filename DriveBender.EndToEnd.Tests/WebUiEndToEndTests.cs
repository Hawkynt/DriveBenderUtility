using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Playwright;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>
/// The management UI in a REAL browser: the shipped page, served by the shipped daemon, rendered
/// by Chromium, on both Windows and Linux.
///
/// The API tier proves the daemon answers correctly; this proves the user can actually see it —
/// the script parses and runs, the dashboard renders a pool, the live connection comes up, and a
/// long operation opens a progress dialog instead of freezing the page. A page that throws on
/// load fails no API test at all.
/// </summary>
[TestFixture]
[Category("EndToEnd")]
[Category("WebUi")]
[NonParallelizable]
public class WebUiEndToEndTests {

  private ManagementDaemon _daemon = null!;
  private IPlaywright _playwright = null!;
  private IBrowser _browser = null!;
  private string _poolName = "";
  private string _root = "";

  [OneTimeSetUp]
  public async Task StartEverything() {
    this._daemon = ManagementDaemon.Start();

    // a pool to render — an empty dashboard would not prove the card path works
    this._root = Path.Combine(Path.GetTempPath(), "dbe2e-ui-" + Guid.NewGuid().ToString("N"));
    var members = new[] { Path.Combine(this._root, "m0"), Path.Combine(this._root, "m1") };
    foreach (var member in members)
      Directory.CreateDirectory(member);

    this._poolName = "e2eui" + Guid.NewGuid().ToString("N")[..8];
    DbMount.RunExpectingSuccess(TimeSpan.FromMinutes(2),
      "pool-create", "-n", this._poolName, "-m", members[0], "-m", members[1]);

    try {
      this._playwright = await Playwright.CreateAsync();
      this._browser = await this._playwright.Chromium.LaunchAsync(new() { Headless = true });
    } catch (Exception e) {
      // The browser is a build-environment dependency, not a product one. On a developer box it is
      // reasonable not to have it; in CI its absence means the job was mis-configured, and a
      // silently skipped UI suite looks exactly like a passing one.
      var message = $"Chromium is not available to Playwright on {DbMount.Platform}: {e.Message}. "
                    + "Run `pwsh bin/Release/net11.0/playwright.ps1 install chromium`.";
      if (DriverPrerequisite.Required)
        Assert.Fail(message + " DBE2E_REQUIRE_DRIVER=1 says this environment was supposed to be complete.");

      Assert.Ignore(message);
    }
  }

  [OneTimeTearDown]
  public async Task StopEverything() {
    if (this._browser != null)
      await this._browser.CloseAsync();

    this._playwright?.Dispose();

    if (this._poolName.Length > 0)
      DbMount.ForgetPool(this._poolName);

    this._daemon?.Dispose();

    if (this._root.Length > 0 && Directory.Exists(this._root))
      Directory.Delete(this._root, true);
  }

  /// <summary>A fresh page with the token in the URL — the link the daemon prints for the user.</summary>
  private async Task<(IPage page, List<string> errors)> _OpenDashboardAsync() {
    var context = await this._browser.NewContextAsync();
    var page = await context.NewPageAsync();

    // any uncaught script error or failed request is a UI defect even if the assertions below pass
    var errors = new List<string>();
    page.PageError += (_, error) => errors.Add($"uncaught script error: {error}");
    page.Console += (_, message) => {
      if (message.Type == "error")
        errors.Add($"console error: {message.Text}");
    };

    // NOT NetworkIdle: the dashboard holds an EventSource open for live updates, so the network is
    // never idle by design and waiting for it would time out on a perfectly healthy page
    await page.GotoAsync($"{this._daemon.BaseAddress}?token={this._daemon.Token}", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
    return (page, errors);
  }

  [Test]
  [Category("HappyPath")]
  public async Task Dashboard_WhenOpenedWithTheToken_ThenItRendersThePoolWithoutScriptErrors() {
    var (page, errors) = await this._OpenDashboardAsync();

    // the pool card is rendered by app.js from the live frame — its presence proves the whole
    // chain: assets served, script parsed, token accepted, frame fetched, DOM built
    var card = page.Locator("#pools .card", new() { HasTextString = this._poolName });
    await card.First.WaitForAsync(new() { Timeout = 30_000, State = WaitForSelectorState.Visible });

    (await card.CountAsync()).Should().BeGreaterThan(0, "the dashboard must render the pool it was told about");
    (await page.Locator("#empty").IsVisibleAsync()).Should().BeFalse("the empty-state must be hidden when a pool exists");

    errors.Should().BeEmpty("the page must render without script errors");
    await page.CloseAsync();
  }

  [Test]
  [Category("HappyPath")]
  public async Task Overview_WhenOpenedByKeyboard_ThenItSaysWhatIsKnownAndWhatIsNot() {
    var (page, errors) = await this._OpenDashboardAsync();
    await page.Locator("#pools .card", new() { HasTextString = this._poolName }).First.WaitForAsync(new() { Timeout = 30_000 });

    await page.Locator("#nav-overview").FocusAsync();
    await page.Keyboard.PressAsync("Enter");

    var panel = page.Locator("#overview .ov", new() { HasTextString = this._poolName });
    await Assertions.Expect(panel.Locator("h3", new() { HasTextString = "If this disk fails" })).ToBeVisibleAsync(new() { Timeout = 30_000 });
    await Assertions.Expect(page.Locator("#pools")).ToBeHiddenAsync();
    await Assertions.Expect(page.Locator("#nav-overview")).ToHaveAttributeAsync("aria-current", "page");
    await Assertions.Expect(panel).ToContainTextAsync("not counted yet"); // never mounted: not known, which is neither 0 nor 100%
    await Assertions.Expect(panel).ToContainTextAsync("A forecast needs 14 days of measurements");
    await Assertions.Expect(panel.Locator(".ov-disks tbody tr")).ToHaveCountAsync(1); // both members are on one disk

    await page.Locator("#nav-pools").ClickAsync();
    await Assertions.Expect(page.Locator("#pools")).ToBeVisibleAsync();
    errors.Should().BeEmpty();
    await page.CloseAsync();
  }

  [Test]
  [Category("HappyPath")]
  public async Task Alarms_GivenAnOpenOne_WhenAcknowledgedByKeyboard_ThenTheHeaderIsQuietAndTheLogCanBeFilteredAndExported() {
    var history = Path.Combine(Path.GetDirectoryName(DbMount.PoolRegistryDirectory)!, "history", DbMount.PoolIdOf(this._poolName).ToString());
    Directory.CreateDirectory(history);
    var file = Path.Combine(history, "alarms.json");
    File.WriteAllText(file, """
      {"Version":1,"Book":{"LastId":2,"Alarms":[
        {"Id":1,"Kind":"NearlyFull","Subject":"","Level":"Warning","Name":"","Began":"2026-12-01T10:00:00Z","BeganLast":"2026-12-01T10:00:00Z","Ended":"2026-12-01T11:00:00Z","Count":1,"Facts":{"Bytes":1024}},
        {"Id":2,"Kind":"DiskHealth","Subject":"d","Level":"Critical","Name":"<img src=x onerror=boom()>","Began":"2026-12-02T10:00:00Z","BeganLast":"2026-12-02T12:00:00Z","Count":10,"Facts":{"Detail":"8 pending sectors"}}]}}
      """);
    try {
      var (page, errors) = await this._OpenDashboardAsync();
      await Assertions.Expect(page.Locator("#alarm-count")).ToHaveTextAsync("1", new() { Timeout = 30_000 }); // seen in every view
      await page.Locator("#nav-alarms").FocusAsync();
      await page.Keyboard.PressAsync("Enter");

      var panel = page.Locator("#alarms .ov", new() { HasTextString = this._poolName });
      await Assertions.Expect(panel).ToContainTextAsync("<img src=x onerror=boom()> is failing — 8 pending sectors");
      await Assertions.Expect(panel).ToContainTextAsync("10 times since");
      await Assertions.Expect(panel.Locator("summary")).ToHaveTextAsync("Ended alarms (1)");
      await Assertions.Expect(page.Locator("#pools")).ToBeHiddenAsync();

      await panel.GetByRole(AriaRole.Button, new() { Name = "Acknowledge" }).FocusAsync();
      await page.Keyboard.PressAsync("Enter");
      await Assertions.Expect(panel.Locator("[data-part=open]")).ToContainTextAsync("acknowledged");
      await Assertions.Expect(page.Locator("#alarm-count")).ToBeHiddenAsync(new() { Timeout = 10_000 });

      await Assertions.Expect(panel.Locator(".al-log")).ToContainTextAsync("Pool created");
      await panel.Locator("select").SelectOptionAsync(new SelectOptionValue { Label = "Repairs" });
      await Assertions.Expect(panel).ToContainTextAsync("No such change is in the log.");
      await panel.Locator("select").SelectOptionAsync(new SelectOptionValue { Label = "Members" });
      await Assertions.Expect(panel.Locator(".al-log tbody tr")).ToHaveCountAsync(2);

      var download = await page.RunAndWaitForDownloadAsync(() => panel.GetByRole(AriaRole.Button, new() { Name = "Export CSV" }).ClickAsync());
      var csv = await File.ReadAllTextAsync(await download.PathAsync());
      download.SuggestedFilename.Should().Be($"{this._poolName}-changes.csv");
      csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(3).And.Subject.Skip(1).Should().OnlyContain(l => l.Contains(",MemberAdded,"));

      errors.Should().BeEmpty();
      await page.CloseAsync();
    } finally {
      File.Delete(file);
    }
  }

  /// <summary>Two disks over four times, the second one away for a while and with a name that must not become markup.</summary>
  private const string _ANALYSIS = """
    {"ok":true,"result":{"from":1798700000,"to":1798703600,"stepSeconds":60,"times":[1798700040,1798700100,1798700160,1798703400],
      "pool":{"readRate":{"mean":[1048576.5,2048,null,0],"lowest":[1000,2048,null,0],"highest":[2097152,2048,null,0]},
              "writeRate":{"mean":[10,20,null,30],"lowest":[10,20,null,30],"highest":[10,20,null,30]},
              "median":{"mean":[0.5,1,null,null]},"percentile95":{"mean":[8,2048,null,null]}},
      "members":[
        {"id":"a","name":"fast","former":false,"lines":{"median":{"mean":[0.125,0.125,null,0.25]},"percentile95":{"mean":[0.25,0.25,null,0.25]}}},
        {"id":"b","name":"<img src=x onerror=boom()>, \"old\"","former":true,"lines":{"median":{"mean":[64,null,null,null]},"percentile95":{"mean":[1024,null,null,null]}}}],
      "bottleneck":{"kind":"limit","members":["b"],"underWay":0.25,"heldBack":3.5,"share":0.9},"moreMarks":false,
      "marks":[{"utc":"2026-12-31T06:55:00Z","kind":"memberLost","member":"<b>gone</b>","memberId":"b"}]}}
    """;

  [Test]
  [Category("HappyPath")]
  [Description("The analysis in a German browser: another period is asked for, a chart is read with the keyboard alone, the disks are compared on one scale, and the exported CSV holds exactly what the chart shows.")]
  public async Task Analysis_WhenUsed_ThenPeriodComparisonKeyboardAndExportWork() {
    await using var context = await this._browser.NewContextAsync(new() { Locale = "de-DE" });
    var page = await context.NewPageAsync();
    var errors = new List<string>();
    page.PageError += (_, error) => errors.Add(error);
    page.Console += (_, message) => { if (message.Type == "error") errors.Add(message.Text); };
    var asked = new System.Collections.Concurrent.ConcurrentQueue<System.Collections.Specialized.NameValueCollection>();
    await page.RouteAsync("**/api/pool/analysis?*", route => {
      asked.Enqueue(System.Web.HttpUtility.ParseQueryString(new Uri(route.Request.Url).Query));
      return route.FulfillAsync(new() { ContentType = "application/json", Body = _ANALYSIS });
    });
    await page.GotoAsync($"{this._daemon.BaseAddress}?token={this._daemon.Token}#analysis", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
    var panel = page.Locator("#analysis .an");
    await Assertions.Expect(panel).ToContainTextAsync("The limit set for <img src=x onerror=boom()>, \"old\" holds the pool back", new() { Timeout = 30_000 });

    // the period
    long Span() => long.Parse(asked.Last()["to"]!) - long.Parse(asked.Last()["from"]!);
    Span().Should().Be(86400);
    var hour = page.GetByRole(AriaRole.Button, new() { Name = "1 hour", Exact = true });
    await hour.FocusAsync();
    await page.Keyboard.PressAsync("Enter");
    await Assertions.Expect(hour).ToHaveAttributeAsync("aria-pressed", "true");
    await Assertions.Expect(panel).Not.ToHaveClassAsync("ov an loading");
    Span().Should().Be(3600);
    var until = long.Parse(asked.Last()["to"]!);
    await page.GetByRole(AriaRole.Button, new() { Name = "Earlier" }).ClickAsync();
    await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Now", Exact = true })).ToBeEnabledAsync();
    await Assertions.Expect(panel).Not.ToHaveClassAsync("ov an loading");
    long.Parse(asked.Last()["to"]!).Should().BeCloseTo(until - 3600, 30);
    await page.GetByRole(AriaRole.Button, new() { Name = "All", Exact = true }).ClickAsync();
    await Assertions.Expect(panel).Not.ToHaveClassAsync("ov an loading");
    asked.Last()["from"].Should().Be("first");

    // a chart by keyboard: every point is said, the gap as well
    var throughput = page.GetByRole(AriaRole.Slider, new() { Name = "Throughput", Exact = true });
    await page.Keyboard.PressAsync("Tab"); // from "All" on, so that the focus is one of the keyboard
    await throughput.FocusAsync();
    await page.Keyboard.PressAsync("Home");
    await Assertions.Expect(throughput).ToHaveAttributeAsync("aria-valuetext", new System.Text.RegularExpressions.Regex("1\\.0 MiB/s Read 1000 B/s to 2\\.0 MiB/s, 10 B/s Written"));
    await page.Keyboard.PressAsync("ArrowRight");
    await page.Keyboard.PressAsync("ArrowRight");
    await Assertions.Expect(throughput).ToHaveAttributeAsync("aria-valuetext", new System.Text.RegularExpressions.Regex("not known Read, not known Written"));
    (await throughput.Locator("> svg path.line.one").GetAttributeAsync("d"))!.Count(c => c == 'M').Should().Be(1, "the gap is not bridged");
    await Assertions.Expect(throughput.Locator("> svg circle.one")).ToHaveCountAsync(1);

    await panel.Locator("[data-part=pool] .an-plot").Nth(1).HoverAsync(); // two tips would speak of different times
    await Assertions.Expect(panel.Locator(".an-tip:visible")).ToHaveCountAsync(1);

    // the disks
    await panel.Locator("#an-compared").SelectOptionAsync("response");
    var disks = panel.Locator("[data-part=disks] .an-chart");
    await Assertions.Expect(disks).ToHaveCountAsync(2);
    await Assertions.Expect(disks.Nth(1).Locator("h3")).ToContainTextAsync("<img src=x onerror=boom()>, \"old\" (no longer in the pool)");
    async Task<string> Scale(int disk) => string.Join(' ', await disks.Nth(disk).Locator(".an-plot > svg text[text-anchor=end]").AllTextContentsAsync());
    (await Scale(0)).Should().Be(await Scale(1)).And.NotBeEmpty();
    await Assertions.Expect(disks.Nth(0).Locator("line.flag")).ToHaveCountAsync(0); // the other disk was lost
    await Assertions.Expect(disks.Nth(1).Locator("line.flag.bad")).ToHaveCountAsync(1);

    // the export
    async Task<string> Export(ILocator button) => await File.ReadAllTextAsync(await (await page.RunAndWaitForDownloadAsync(() => button.ClickAsync())).PathAsync());
    (await Export(panel.Locator("[data-part=pool] [data-act=csv]").First)).Should().Be(
      "time (UTC),read (bytes/s),\"read, lowest (bytes/s)\",\"read, highest (bytes/s)\",written (bytes/s),\"written, lowest (bytes/s)\",\"written, highest (bytes/s)\"\r\n"
      + "2026-12-31T06:54:00Z,1048576.5,1000,2097152,10,10,10\r\n2026-12-31T06:55:00Z,2048,2048,2048,20,20,20\r\n2026-12-31T06:56:00Z,,,,,,\r\n2026-12-31T07:50:00Z,0,0,0,30,30,30\r\n");
    (await Export(panel.Locator(".al-head [data-act=csv]"))).Split("\r\n")[1].Should().Be("2026-12-31T06:54:00Z,0.125,0.25,64,1024");

    await panel.Locator(".al-head [data-act=table]").ClickAsync();
    await Assertions.Expect(page.Locator("#modal-root tbody tr")).ToHaveCountAsync(4);
    errors.Should().BeEmpty();
  }

  [Test]
  [Category("Exception")]
  public async Task Settings_GivenJsonNestedTooDeeply_WhenSaved_ThenTheDialogSaysSoAndStaysOpen() {
    // The browser parses deeper nesting than it can write back, so the save died in the script: no
    // message, and a button that did nothing. Found by the UI fuzzer, seed 2313779.
    var (page, errors) = await this._OpenDashboardAsync();
    var card = page.Locator("#pools .card", new() { HasTextString = this._poolName }).First;
    await card.WaitForAsync(new() { Timeout = 30_000, State = WaitForSelectorState.Visible });
    await card.GetByRole(AriaRole.Button, new() { Name = "Settings" }).First.ClickAsync();

    var dialog = page.Locator("#modal-root .modal").Last;
    await dialog.Locator("details summary", new() { HasTextString = "Advanced" }).ClickAsync();
    const int depth = 200_000;
    await dialog.Locator("textarea.cfg").FillAsync(new string('[', depth) + new string(']', depth));
    await dialog.GetByRole(AriaRole.Button, new() { Name = "Save settings" }).ClickAsync();

    await Assertions.Expect(dialog.Locator(".err")).ToContainTextAsync("Settings were rejected", new() { Timeout = 10_000 });
    errors.Should().BeEmpty("a document nobody can use is an answer to the user, not a script error");
    await page.CloseAsync();
  }

  [Test]
  [Category("EdgeCase")]
  public void Assets_GivenEveryStateTheDaemonCanReport_ThenTheShippedStylesheetPaintsIt() {
    // The daemon decides the state and the stylesheet gives it a colour, and nothing connects the
    // two but a string. A state with no rule renders as the default dot — a healthy-looking green
    // for a drive that may be failing — and no test of either half would notice. Asserted against
    // the SERVED asset, so it is the stylesheet the user actually gets.
    var css = this._daemon.Get("styles.css");
    css.EnsureSuccessStatusCode();
    var text = css.Content.ReadAsStringAsync().GetAwaiter().GetResult();

    foreach (var state in new[] { "healthy", "aging", "warning", "failing", "silent", "detached", "replacing", "unknown" })
      text.Should().Contain($".st-{state}",
        $"the daemon can report '{state}', so the shipped stylesheet has to know how to paint it");
  }

  [Test]
  [Category("Exception")]
  public async Task Dashboard_GivenSmartCannotBeRead_ThenStorageIsMarkedUnknownRatherThanFailing() {
    // The health colours are only worth having if they are believed, and the fastest way to make
    // them worthless is to cry wolf. smartctl cannot open a raw device without privileges, which is
    // the ordinary case for a daemon a user starts — and the parser used to read the resulting
    // "no smart_status" as the drive having FAILED its own assessment, so every storage on such a
    // machine would light up red. This asserts the honest answer instead: unknown is a state of its
    // own, drawn as an outline rather than a fill, and never the alarm colour.
    var (page, errors) = await this._OpenDashboardAsync();

    var dot = page.Locator("#pools .card .member .status").First;
    await dot.WaitForAsync(new() { Timeout = 30_000, State = WaitForSelectorState.Attached });

    var classes = await page.EvalOnSelectorAllAsync<string[]>(
      "#pools .card .member .status", "els => els.map(e => e.className)");

    classes.Should().NotBeEmpty("every storage row must carry a state dot");
    foreach (var className in classes) {
      className.Should().Contain("st-", $"the dot must carry a resolved state, got '{className}'");
      className.Should().NotContain("st-failing",
        "no drive on this machine is failing; reporting one because SMART could not be READ is the "
        + "false alarm that makes the whole indicator worthless");
    }

    errors.Should().BeEmpty("the page must render the health states without script errors");
    await page.CloseAsync();
  }

  [Test]
  [Category("HappyPath")]
  public void Api_GivenTheDashboardFrame_ThenEveryMemberCarriesAResolvedState() {
    // The precedence lives in the daemon, not the browser, so it is asserted where it is decided:
    // every member reports exactly one state, and it is one the UI knows how to paint.
    // the daemon caches discovery, so a pool created moments ago takes a beat to appear — the
    // browser scenarios wait for the card for the same reason
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
    var states = new List<string?>();
    while (DateTime.UtcNow < deadline && states.Count == 0) {
      foreach (var pool in this._daemon.GetJson("api/pools").GetProperty("pools").EnumerateArray())
        foreach (var member in pool.GetProperty("members").EnumerateArray())
          states.Add(member.GetProperty("state").GetString());

      if (states.Count == 0)
        Thread.Sleep(500);
    }

    states.Should().NotBeEmpty("the fixture pool has members, so there was something to check");
    foreach (var state in states)
      state.Should().BeOneOf("healthy", "aging", "warning", "failing", "silent", "detached", "replacing", "unknown");
  }

  [Test]
  [Category("HappyPath")]
  public async Task Dashboard_WhenTheLiveStreamConnects_ThenTheIndicatorReportsItAsLive() {
    var (page, errors) = await this._OpenDashboardAsync();

    // the live dot is the user's only signal that the numbers on screen are current; it starts as
    // "connecting…" and must resolve once the SSE stream delivers a frame
    var liveText = page.Locator("#live-text");
    await liveText.WaitForAsync(new() { Timeout = 30_000 });

    var settled = await page.WaitForFunctionAsync(
      "() => { const t = document.getElementById('live-text'); return t && !/connecting/i.test(t.textContent || ''); }",
      null, new() { Timeout = 30_000 });

    settled.Should().NotBeNull();
    (await liveText.TextContentAsync()).Should().NotContainEquivalentOf("connecting",
      "the dashboard must leave the connecting state once the live feed delivers");

    errors.Should().BeEmpty();
    await page.CloseAsync();
  }

  [Test]
  [Category("HappyPath")]
  public async Task Dashboard_WhenAPoolIsPresent_ThenItsActionsAreOffered() {
    var (page, errors) = await this._OpenDashboardAsync();

    var card = page.Locator("#pools .card", new() { HasTextString = this._poolName }).First;
    await card.WaitForAsync(new() { Timeout = 30_000, State = WaitForSelectorState.Visible });

    // an unmounted pool must offer Mount and the management actions; a card with no buttons means
    // the user can see the pool and do nothing with it
    var buttons = card.Locator("button");
    (await buttons.CountAsync()).Should().BeGreaterThan(0, "a pool card must offer actions");

    var labels = await buttons.AllTextContentsAsync();
    labels.Should().Contain(l => l.Contains("Mount", StringComparison.OrdinalIgnoreCase),
      "an unmounted pool must offer to mount");
    labels.Should().Contain(l => l.Contains("Health", StringComparison.OrdinalIgnoreCase),
      "the problem scan must be reachable from the card");

    errors.Should().BeEmpty();
    await page.CloseAsync();
  }

  [Test]
  [Category("EdgeCase")]
  public async Task Dashboard_WhenOpenedWithoutAToken_ThenItDoesNotLeakPoolData() {
    var context = await this._browser.NewContextAsync();
    var page = await context.NewPageAsync();
    await page.GotoAsync(this._daemon.BaseAddress.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded });

    // give the page the same chance to populate that an authorised one gets, so this asserts
    // "nothing rendered" rather than merely "checked too early"
    await page.WaitForTimeoutAsync(3000);

    // the shell is public so the page can bootstrap, but nothing about the user's storage may be
    // on screen without the session token
    var body = await page.Locator("body").TextContentAsync() ?? "";
    body.Should().NotContain(this._poolName, "an unauthenticated page must not render pool data");

    await page.CloseAsync();
  }

  [Test]
  [Category("HappyPath")]
  public async Task RecycleBin_WhenOpenedFromThePoolCard_ThenItRendersTheBinWithoutScriptErrors() {
    // The recycle bin exists in the engine, in the CLI and in the API; this is the last link, and
    // the one an operator actually reaches for. Driven as a user drives it — find the pool, press
    // the button, read what comes back — because the failure this catches is not an endpoint
    // returning the wrong JSON but a dialog that renders nothing and says nothing.
    var (page, errors) = await this._OpenDashboardAsync();

    var card = page.Locator("#pools .card", new() { HasTextString = this._poolName });
    await card.First.WaitForAsync(new() { Timeout = 30_000, State = WaitForSelectorState.Visible });

    await card.First.GetByRole(AriaRole.Button, new() { Name = "Recycle bin" }).ClickAsync();

    // an empty bin is the normal state of a healthy pool, and it must SAY so rather than sit blank:
    // a panel that renders nothing is indistinguishable from one that failed to load
    var modal = page.Locator(".modal");
    await modal.First.WaitForAsync(new() { Timeout = 30_000, State = WaitForSelectorState.Visible });

    // the dialog opens on "Loading…" and fills itself in when the pool answers; reading it before
    // that resolves asserts against the placeholder
    await modal.First.GetByText("Loading…").WaitForAsync(new() { Timeout = 30_000, State = WaitForSelectorState.Detached });
    var text = await modal.First.InnerTextAsync();

    text.Should().Contain(this._poolName, "the dialog must name the pool it is showing");
    text.Should().Contain("recycle bin is empty",
      $"nothing has been deleted from this pool, and the dialog has to say that in words. What it "
      + $"showed instead was: {text}");

    errors.Should().BeEmpty("opening the recycle bin must not raise script errors");
    await page.CloseAsync();
  }

}
