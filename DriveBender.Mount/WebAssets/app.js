"use strict";
// Dependency-free live dashboard: SSE feed → animated meters, sparklines, tier topology.
const token = new URLSearchParams(location.search).get("token") || "";
const auth = { headers: { Authorization: "Bearer " + token } };
const history = new Map();   // poolId -> [hitRate samples]
const HIST = 120;            // 2 minutes of 1 Hz hit-rate history

function fmtBytes(n) {
  if (!n || n <= 0) return "0 B";
  const u = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
  let i = 0; while (n >= 1024 && i < u.length - 1) { n /= 1024; i++; }
  return n.toFixed(n < 10 && i > 0 ? 1 : 0) + " " + u[i];
}
function el(tag, cls, html) { const e = document.createElement(tag); if (cls) e.className = cls; if (html != null) e.innerHTML = html; return e; }

// HTML-escape EVERY server-supplied string before it goes into innerHTML: pool/member/file
// names, activity paths/reasons and health messages are all attacker-controllable (a file in
// the pool can be named literally "<img onerror=...>"), and this page holds the management
// token — an unescaped name would be stored XSS with full control of the manager.
function esc(s) {
  return String(s == null ? "" : s).replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}

// coarse relative age (5 s buckets under a minute) — coarse on purpose, so the rendered HTML
// doesn't change every second and re-trigger the anti-flicker diff
function ago(stamp) {
  if (!stamp) return "";
  const s = Math.max(0, (Date.now() - Date.parse(stamp)) / 1000);
  if (s < 5) return "· just now";
  if (s < 60) return "· " + Math.floor(s / 5) * 5 + "s ago";
  if (s < 3600) return "· " + Math.floor(s / 60) + "m ago";
  return "· " + Math.floor(s / 3600) + "h ago";
}

// Exact ages for what stands still. Both stamps come from the daemon, so the browser's clock does not matter.
let frameStamp = "";
function secondsBefore(stamp) { return stamp && frameStamp ? Math.max(0, Math.round((Date.parse(frameStamp) - Date.parse(stamp)) / 1000)) : null; }
function ageText(s) { return s < 60 ? `${s} s ago` : s < 3600 ? `${Math.floor(s / 60)} min ago` : s < 86400 ? `${Math.floor(s / 3600)} h ago` : `${Math.floor(s / 86400)} d ago`; }
const STALE_SECONDS = 5; // frames and statistics come every second; older than this they are worth a word

// The capacity ring is drawn as a disk platter: concentric tracks, a used-space arc on the rim, and
// a sheen that turns with the pool's live throughput (see fx below). The spinning part carries the
// pool id, so the rotation survives the 1 Hz re-render of the card's top zone.
function donut(free, total, poolId) {
  const used = total > 0 ? (total - free) / total : 0;
  const r = 37, c = 2 * Math.PI * r, off = c * (1 - used);
  const pct = Math.round(used * 100);
  const tone = pct > 90 ? "var(--bad)" : pct > 75 ? "var(--warn)" : "var(--accent)";
  const tracks = [31, 27, 23].map(t => `<circle class="trk" cx="46" cy="46" r="${t}"/>`).join("");
  return `<svg class="donut platter" width="92" height="92" viewBox="0 0 92 92" role="img" aria-label="${pct}% used">
    <circle class="disc" cx="46" cy="46" r="34"/>
    <g class="spin" data-spin="${esc(poolId || "")}">${tracks}
      <path class="sheen" d="M46 46 L46 12 A34 34 0 0 1 75.4 29 Z"/>
      <path class="sheen dim" d="M46 46 L46 80 A34 34 0 0 1 16.6 63 Z"/></g>
    <circle class="hub" cx="46" cy="46" r="17"/>
    <circle class="track" cx="46" cy="46" r="${r}" fill="none" stroke-width="5"/>
    <circle class="fill" cx="46" cy="46" r="${r}" fill="none" stroke-width="5"
      stroke-dasharray="${c.toFixed(1)}" stroke-dashoffset="${off.toFixed(1)}"
      transform="rotate(-90 46 46)" style="stroke:${tone}"/>
    <text x="46" y="50.5" text-anchor="middle">${pct}%</text>
  </svg>`;
}

function sparkline(samples) {
  if (samples.length < 2) return `<svg class="spark" viewBox="0 0 100 44" preserveAspectRatio="none"></svg>`;
  const max = 1, min = 0, w = 100, h = 40;
  const pts = samples.map((v, i) => [i / (samples.length - 1) * w, h - (v - min) / (max - min || 1) * h + 2]);
  const line = pts.map((p, i) => (i ? "L" : "M") + p[0].toFixed(1) + " " + p[1].toFixed(1)).join(" ");
  const area = line + ` L ${w} ${h+2} L 0 ${h+2} Z`;
  return `<svg class="spark" viewBox="0 0 100 44" preserveAspectRatio="none">
    <path class="area" d="${area}"/><path class="line" d="${line}"/></svg>`;
}

// ---- live flow map: pool entry → RAM cache → fast tier → capacity storage, with data-block ----
// particles flying on curves. The SVG PERSISTS across the 1 Hz refresh (rebuilding it would kill
// running animations); only labels update in place, and particles spawn from real activity rows
// and counter deltas, so what flies is what actually moves inside the pool.
const flowState = new Map(); // poolId -> { sig, svg, pos, latEls, ... }

function leafName(p) { return (p || "").replace(/[\\/]+$/, "").split(/[\\/]/).pop() || p; }

function pathBetween(a, b) {
  const ax = a.x + a.w, ay = a.y + a.h / 2, bx = b.x, by = b.y + b.h / 2;
  return `M ${ax} ${ay} C ${ax + 36} ${ay}, ${bx - 36} ${by}, ${bx} ${by}`;
}

function spawnParticle(svg, d, cls, dur, label) {
  const ns = "http://www.w3.org/2000/svg";
  const g = document.createElementNS(ns, "g");
  g.setAttribute("class", "pkt " + cls);
  const c = document.createElementNS(ns, "circle");
  c.setAttribute("r", "3.2");
  g.appendChild(c);
  if (label) {
    // the file's name travels with its data block, so distinct files are followable
    const t = document.createElementNS(ns, "text");
    t.setAttribute("y", "-5");
    t.setAttribute("text-anchor", "middle");
    t.textContent = label.length > 14 ? label.slice(0, 13) + "…" : label;
    g.appendChild(t);
  }
  const am = document.createElementNS(ns, "animateMotion");
  am.setAttribute("dur", (dur || 900) + "ms");
  am.setAttribute("path", d);
  am.setAttribute("fill", "freeze");
  am.setAttribute("calcMode", "spline");
  am.setAttribute("keyTimes", "0;1");
  am.setAttribute("keySplines", "0.4 0 0.2 1");
  g.appendChild(am);
  svg.appendChild(g);
  setTimeout(() => g.remove(), (dur || 900) + 200);
}

function burst(st, fromId, toId, cls, n, label) {
  const a = st.pos[fromId], b = st.pos[toId];
  if (!a || !b) return;
  const d = pathBetween(a, b);
  for (let i = 0; i < (n || 1); i++)
    setTimeout(() => st.svg.isConnected && spawnParticle(st.svg, d, cls, 850, i === 0 ? label : null), i * 140);
}

// Mounted by the boot service, which is in the registry of root and not in this manager's.
function byBootService(pool) { return !pool.mounted && !!pool.boot && pool.boot.running; }

function buildFlowmap(wrap, pool, fast, cap) {
  const rows = Math.max(fast.length, cap.length, 1);
  const H = Math.max(64, 12 + rows * 38);
  const midY = Math.max(4, H / 2 - 22);
  const pos = { entry: { x: 1, y: midY, w: 58, h: 44 }, cache: { x: 89, y: midY, w: 58, h: 44 } };
  // (uses the global esc() — escapes the full set of HTML-significant characters)
  const memberBox = (mm, x, y) => {
    pos[mm.id] = { x, y, w: 86, h: 30 };
    const name = leafName(mm.label || mm.path);
    return `<g class="fnode ${mm.online ? "" : "off"}"><rect x="${x}" y="${y}" width="86" height="30" rx="7"/>
      <text x="${x + 43}" y="${y + 12}" text-anchor="middle">${mm.online ? "" : "⚠"}${esc(name.length > 12 ? name.slice(0, 11) + "…" : name)}</text>
      <text class="lat" data-lat="${mm.id}" x="${x + 43}" y="${y + 21}" text-anchor="middle"></text>
      <rect class="filltrack" x="${x + 4}" y="${y + 24}" width="78" height="3" rx="1.5"/>
      <rect class="nodefill" data-fill="${mm.id}" x="${x + 4}" y="${y + 24}" width="0" height="3" rx="1.5"/></g>`;
  };
  const fastBoxes = fast.map((mm, i) => memberBox(mm, 177, 8 + i * 38)).join("");
  const capBoxes = cap.map((mm, i) => memberBox(mm, 295, 8 + i * 38)).join("");
  const guides = [pathBetween(pos.entry, pos.cache)];
  fast.forEach(mm => guides.push(pathBetween(pos.cache, pos[mm.id])));
  cap.forEach(mm => guides.push(pathBetween(fast.length ? pos[fast[0].id] : pos.cache, pos[mm.id])));
  wrap.innerHTML = `<svg class="flowmap" width="100%" viewBox="0 0 382 ${H}" preserveAspectRatio="xMidYMid meet">
    ${guides.map(d => `<path class="guide" d="${d}"/>`).join("")}
    <g class="fnode hub"><rect x="${pos.entry.x}" y="${pos.entry.y}" width="58" height="44" rx="8"/>
      <text x="${pos.entry.x + 29}" y="${pos.entry.y + 19}" text-anchor="middle">Pool I/O</text>
      <text class="lat" x="${pos.entry.x + 29}" y="${pos.entry.y + 33}" text-anchor="middle">${esc(pool.mounted || (byBootService(pool) ? "at boot" : "not mounted"))}</text></g>
    <g class="fnode hub"><rect x="${pos.cache.x}" y="${pos.cache.y}" width="58" height="44" rx="8"/>
      <text x="${pos.cache.x + 29}" y="${pos.cache.y + 19}" text-anchor="middle">RAM</text>
      <text class="lat" data-cachesub="1" x="${pos.cache.x + 29}" y="${pos.cache.y + 33}" text-anchor="middle">cache</text></g>
    ${fast.length ? `<text class="collabel" x="220" y="${H - 1}">fast (landing)</text>` : ""}
    <text class="collabel" x="338" y="${H - 1}">capacity</text>
    ${fastBoxes}${capBoxes}
  </svg>`;
  const svgEl = wrap.querySelector("svg");
  const latEls = {};
  svgEl.querySelectorAll("[data-lat]").forEach(t => latEls[t.dataset.lat] = t);
  const fillEls = {};
  svgEl.querySelectorAll("[data-fill]").forEach(r => fillEls[r.dataset.fill] = r);
  return {
    sig: null, svg: svgEl, pos, latEls, fillEls,
    cacheSub: svgEl.querySelector("[data-cachesub]"),
    firstFast: fast.length ? fast[0].id : null,
    firstCap: cap.length ? cap[0].id : null,
    lastStamp: null, lastRead: null, lastWrite: null,
  };
}

function memberNodeId(st, pool, displayName) {
  if (!displayName) return null;
  const hit = pool.members.find(mm => (mm.label || mm.path) === displayName || leafName(mm.label || mm.path) === leafName(displayName));
  return hit && st.pos[hit.id] ? hit.id : null;
}

function updateFlowmap(wrap, pool) {
  const fast = pool.members.filter(mm => mm.role === "landing");
  const cap = pool.members.filter(mm => mm.role !== "landing");
  const sig = pool.members.map(mm => mm.id + mm.role + (mm.online ? 1 : 0)).join("|") + "|" + (pool.mounted || byBootService(pool));
  let st = flowState.get(pool.id);
  if (!st || st.sig !== sig) {
    st = buildFlowmap(wrap, pool, fast, cap);
    st.sig = sig;
    flowState.set(pool.id, st);
  }
  const m = pool.metrics || {};

  // live labels: measured per-member latency (what placement weighs) + cache state
  const lat = {};
  (m.memberLatencies || []).forEach(l => lat[l.memberId] = l.avgMs);
  pool.members.forEach(mm => {
    const t = st.latEls[mm.id];
    if (t) t.textContent = mm.state === "silent" ? "no answer" : !mm.online ? "offline" : lat[mm.id] != null ? lat[mm.id].toFixed(1) + " ms" : "";
    // live fill level inside the node: used vs free of this storage's volume
    const f = st.fillEls[mm.id];
    if (f && mm.bytesTotal > 0) {
      const frac = (mm.bytesTotal - mm.bytesFree) / mm.bytesTotal;
      f.setAttribute("width", Math.max(0, Math.min(78, Math.round(frac * 78))));
    }
  });
  if (st.cacheSub) st.cacheSub.textContent = (m.dirtyFiles || 0) > 0 ? m.dirtyFiles + " dirty" : "cache";
  if (!pool.mounted) return;

  // real activity rows first: distinct FILES flying between the exact nodes involved —
  // reads leave the member that served them, writes land on the member that took them.
  // Only rows NEWER than the last seen stamp animate: the ring buffer is history, and finished
  // work must not replay — neither on page load (baseline first) nor when rows carry no stamp.
  const newest = (m.activity || []).length ? m.activity[0].stamp : null;
  const fresh = [];
  if (st.lastStamp !== null && newest) {
    for (const a of m.activity || []) {
      if (!a.stamp || a.stamp <= st.lastStamp) break;
      fresh.push(a);
    }
  }
  if (newest !== null || st.lastStamp === null) st.lastStamp = newest || ""; // "" = baselined, nothing to replay

  let labeled = 0;
  for (const a of fresh.reverse()) { // oldest first so the motion reads causally
    if (labeled >= 6) break; // keep the map readable under load
    const name = leafName(a.path || "");
    const from = memberNodeId(st, pool, a.from), to = memberNodeId(st, pool, a.to);
    if (a.kind === "Read") {
      const src = from || st.firstFast || st.firstCap;
      if (src) { burst(st, src, "cache", "read", 1, name); setTimeout(() => burst(st, "cache", "entry", "read", 1, name), 420); ++labeled; }
    } else if (a.kind === "Write") {
      const dst = to || st.firstFast || st.firstCap;
      burst(st, "entry", "cache", "write", 1, name);
      if (dst) setTimeout(() => burst(st, "cache", dst, "write", 1, name), 420);
      ++labeled;
    } else if ((a.kind === "Drain" || a.kind === "Rebalance" || a.kind === "RemoteTransfer") && from && to) {
      burst(st, from, to, "drain", 1, name); ++labeled;
    } else if ((a.kind === "Duplicate" || a.kind === "ShadowCreate") && to) {
      burst(st, from || st.firstFast || "cache", to, "dup", 1, name); ++labeled;
    }
  }

  // ambient fallback: the activity feed is sampled/rate-limited, so when counters moved but no
  // row arrived this tick, unlabeled blocks still show the traffic
  const nOf = b => Math.max(1, Math.min(4, Math.round(Math.log2(1 + b / 4096))));
  const rd = st.lastRead == null ? 0 : (m.readBytes || 0) - st.lastRead;
  const wr = st.lastWrite == null ? 0 : (m.writtenBytes || 0) - st.lastWrite;
  st.lastRead = m.readBytes || 0;
  st.lastWrite = m.writtenBytes || 0;
  if (!labeled) {
    if (wr > 0) {
      burst(st, "entry", "cache", "write", nOf(wr));
      const tgt = st.firstFast || st.firstCap;
      if (tgt) setTimeout(() => burst(st, "cache", tgt, "write", 1), 400);
    }
    if (rd > 0) {
      const src = st.firstFast || st.firstCap;
      if (src) burst(st, src, "cache", "read", nOf(rd));
      setTimeout(() => burst(st, "cache", "entry", "read", 1), 400);
    }
  }
}

const KINDS = [
  ["file", "Local folder / drive"], ["unc", "UNC share"], ["ftp", "FTP"], ["ftps", "FTPS"],
  ["sftp", "SFTP"], ["webdav", "WebDAV"], ["webdavs", "WebDAV (HTTPS)"], ["s3", "Amazon S3"],
  ["azblob", "Azure Blob"], ["azfile", "Azure File"], ["dropbox", "Dropbox"], ["onedrive", "OneDrive"],
  ["gdrive", "Google Drive"], ["gcs", "Google Cloud Storage"]
];
// idle: joined to receive a retiring disk's files — takes no new files, nothing is balanced onto it
const ROLES = ["capacity", "landing", "readonly", "idle"];

// local kinds are picked with the folder browser and need no credentials; every other kind is
// a remote service with a scheme-specific credential form (mapped to the daemon's user/secret).
const LOCAL_KINDS = new Set(["file", "unc"]);
const needsCred = k => !LOCAL_KINDS.has(k);
const CRED_SPECS = {
  ftp:      [["user", "Username", "text"], ["pass", "Password", "password"]],
  ftps:     [["user", "Username", "text"], ["pass", "Password", "password"]],
  webdav:   [["user", "Username", "text"], ["pass", "Password", "password"]],
  webdavs:  [["user", "Username", "text"], ["pass", "Password", "password"]],
  sftp:     "sftp", // special: password or private-key authentication
  s3:       [["accessKey", "Access key ID", "text"], ["secretKey", "Secret access key", "password"],
             ["region", "Region (optional)", "text"], ["serviceUrl", "Endpoint URL (optional, S3-compatible)", "text"]],
  azblob:   [["accountKey", "Storage account key", "password"]],
  azfile:   [["accountKey", "Storage account key", "password"]],
  dropbox:  [["token", "Access token", "password"]],
  onedrive: [["token", "Access token", "password"]],
  gdrive:   [["json", "Service account JSON", "textarea"]],
  gcs:      [["json", "Service account JSON", "textarea"]],
};
const kindLabel = k => (KINDS.find(x => x[0] === k) || [, k])[1];

// collapse the scheme-specific fields into the daemon's { user, secret } shape (multi-field
// secrets are stored as a JSON object the matching backend knows how to read — see CredentialPayload)
function credPayload(kind, v) {
  switch (kind) {
    case "ftp": case "ftps": case "webdav": case "webdavs":
      return { user: v.user || "", secret: v.pass || "" };
    case "sftp":
      return v.mode === "key"
        ? { user: v.user || "", secret: JSON.stringify({ privateKey: v.privateKey || "", passphrase: v.passphrase || "" }) }
        : { user: v.user || "", secret: v.pass || "" };
    case "s3": {
      const o = { accessKey: v.accessKey || "", secretKey: v.secretKey || "" };
      if (v.serviceUrl) o.serviceUrl = v.serviceUrl; else if (v.region) o.region = v.region;
      return { user: "", secret: JSON.stringify(o) };
    }
    case "azblob": case "azfile": return { user: "", secret: v.accountKey || "" };
    case "dropbox": case "onedrive": return { user: "", secret: v.token || "" };
    case "gdrive": case "gcs": return { user: "", secret: v.json || "" };
    default: return { user: "", secret: "" };
  }
}

// One storage's state, as the dashboard paints it. The daemon already resolved the precedence
// (evacuating and detached outrank whatever SMART thinks of a disk on its way out), so this only
// has to describe what the colour MEANS — the tooltip is where an operator finds out why.
const MEMBER_STATES = {
  healthy:   { title: "Healthy", note: "" },
  aging:     { title: "Aging — worth watching", note: "" },
  warning:   { title: "Degraded — plan a replacement", note: "" },
  failing:   { title: "FAILING — get the data off it", note: "" },
  silent:    { title: "Not answering — left alone until it does", note: "" },
  detached:  { title: "Detached — this storage is not connected", note: "" },
  replacing: { title: "Being replaced — its data is moving to another disk", note: "" },
  unknown:   { title: "Health unknown — SMART could not be read", note: "" },
};

function memberStateOf(m) {
  const state = (m.state || (m.online ? "unknown" : "detached")).toLowerCase();
  return MEMBER_STATES[state] ? state : "unknown";
}

/// A one-line reason for anything that is not plainly healthy, from the drive's own counters.
function memberHealthNote(m) {
  const bits = [];
  const seen = secondsBefore(m.lastSeenUtc);
  if (m.state === "silent") return "not answering, " + (seen == null ? "not seen since the manager started" : "last seen " + ageText(seen));
  if (m.state === "detached" && seen != null) return "not connected, last seen " + ageText(seen);
  if (m.pendingSectors > 0) bits.push(`${m.pendingSectors} sector(s) pending`);
  if (m.reallocatedSectors > 0) bits.push(`${m.reallocatedSectors} reallocated`);
  if (m.mediaErrors > 0) bits.push(`${m.mediaErrors} media error(s)`);
  if (m.percentUsed >= 75) bits.push(`${m.percentUsed}% life used`);
  if (m.sparePercent != null && m.sparePercent < 20) bits.push(`${m.sparePercent}% spare left`);
  if (m.temperatureC >= 50) bits.push(`${m.temperatureC} °C`);
  return bits.join(" · ");
}


// --- per-member I/O limits -------------------------------------------------
// A pool is rarely the only thing using a disk, and the point of these is to leave some of it for
// everything else. Three shapes, because the useful answers are genuinely that different: none at
// all; one rate covering everything INCLUDING the pool's own healing and exchanging, which is what
// moves the most data; or a rate per kind, so an operator can throttle the housekeeping right down
// while leaving the reads an application is actually waiting on untouched.
const MIB = 1024 * 1024;

function limitsDialog(pool, m) {
  const cur = m.limits || {};
  const mib = v => (v > 0 ? Math.round(v / MIB) : "");

  // which shape the member is already in, so the dialog opens on what is set rather than on a guess
  const rateMode = (cur.readThroughput > 0 || cur.writeThroughput > 0 || cur.backgroundThroughput > 0) ? "fine"
    : cur.maxThroughput > 0 || cur.maxIops > 0 ? "simple" : "none";
  const timeMode = (cur.readTimeoutMs > 0 || cur.writeTimeoutMs > 0 || cur.backgroundTimeoutMs > 0) ? "fine"
    : cur.timeoutMs > 0 ? "simple" : "none";

  const form = el("div");
  form.innerHTML = `
    <p class="hint">How hard the pool may work <b>${esc(m.label || m.path)}</b>. Leave everything off
      and it uses the disk as fast as it can; that is the default.</p>

    <div class="g"><label>Throughput limit</label>
      <select class="ratemode">
        <option value="none">No limit — use the disk as fast as it can</option>
        <option value="simple">One limit for everything, including healing and exchanging</option>
        <option value="fine">A separate limit per kind of work</option>
      </select></div>

    <div class="ratesimple">
      <div class="g"><label>All operations (MB/s)</label>
        <input class="all" type="number" min="0" step="1" placeholder="e.g. 50"></div>
    </div>

    <div class="ratefine">
      <div class="g"><label>Reading (MB/s)</label>
        <input class="rd" type="number" min="0" step="1" placeholder="unlimited"></div>
      <div class="g"><label>Writing (MB/s)</label>
        <input class="wr" type="number" min="0" step="1" placeholder="unlimited"></div>
      <div class="g"><label>Healing &amp; exchanging (MB/s)</label>
        <input class="bg" type="number" min="0" step="1" placeholder="unlimited"></div>
      <p class="hint">Healing and exchanging is the pool's own copying — draining a landing zone,
        rebuilding a missing duplicate, moving a disk's contents to a replacement. It moves far more
        data than reads and writes do, and nobody is waiting for it, so it is usually the one worth
        holding down.</p>
    </div>

    <div class="g"><label>Operations per second</label>
      <input class="iops" type="number" min="0" step="1" placeholder="unlimited">
      <p class="hint">What a mechanical disk runs out of before it runs out of bandwidth.</p></div>

    <div class="g"><label>Time limit</label>
      <select class="timemode">
        <option value="none">No time limit</option>
        <option value="simple">One limit per operation (ms)</option>
        <option value="fine">A separate limit per kind of work (ms)</option>
      </select></div>

    <div class="timesimple">
      <div class="g"><label>Any operation (ms)</label>
        <input class="tall" type="number" min="0" step="10" placeholder="e.g. 500"></div>
    </div>

    <div class="timefine">
      <div class="g"><label>Reading (ms)</label><input class="trd" type="number" min="0" step="10" placeholder="none"></div>
      <div class="g"><label>Writing (ms)</label><input class="twr" type="number" min="0" step="10" placeholder="none"></div>
      <div class="g"><label>Healing &amp; exchanging (ms)</label><input class="tbg" type="number" min="0" step="10" placeholder="none"></div>
    </div>

    <p class="hint">A time limit caps how long the throttle may hold one operation back — past it the
      operation goes through anyway. So a limit set far too low can slow this pool down and can never
      wedge it. It does not abort I/O already in progress on the disk.</p>`;

  const q = sel => form.querySelector(sel);
  q(".all").value = mib(cur.maxThroughput);
  q(".rd").value = mib(cur.readThroughput);
  q(".wr").value = mib(cur.writeThroughput);
  q(".bg").value = mib(cur.backgroundThroughput);
  q(".iops").value = cur.maxIops > 0 ? cur.maxIops : "";
  q(".tall").value = cur.timeoutMs > 0 ? cur.timeoutMs : "";
  q(".trd").value = cur.readTimeoutMs > 0 ? cur.readTimeoutMs : "";
  q(".twr").value = cur.writeTimeoutMs > 0 ? cur.writeTimeoutMs : "";
  q(".tbg").value = cur.backgroundTimeoutMs > 0 ? cur.backgroundTimeoutMs : "";
  q(".ratemode").value = rateMode;
  q(".timemode").value = timeMode;

  const sync = () => {
    const r = q(".ratemode").value, t = q(".timemode").value;
    q(".ratesimple").style.display = r === "simple" ? "" : "none";
    q(".ratefine").style.display = r === "fine" ? "" : "none";
    q(".timesimple").style.display = t === "simple" ? "" : "none";
    q(".timefine").style.display = t === "fine" ? "" : "none";
  };
  q(".ratemode").onchange = sync;
  q(".timemode").onchange = sync;
  sync();

  showModal(`I/O limits — ${m.label || m.path}`, form, async () => {
    const bytes = sel => { const v = parseInt(q(sel).value, 10); return v > 0 ? v * MIB : 0; };
    const ms = sel => { const v = parseInt(q(sel).value, 10); return v > 0 ? v : 0; };
    const r = q(".ratemode").value, t = q(".timemode").value;

    // only the selected shape is sent; switching to "none" therefore CLEARS the limit rather than
    // hiding it, which is what an operator turning a limit off means
    const p = new URLSearchParams({ pool: pool.id, member: m.id });
    p.set("maxIops", String(ms(".iops")));
    p.set("maxThroughput", String(r === "simple" ? bytes(".all") : 0));
    p.set("readThroughput", String(r === "fine" ? bytes(".rd") : 0));
    p.set("writeThroughput", String(r === "fine" ? bytes(".wr") : 0));
    p.set("backgroundThroughput", String(r === "fine" ? bytes(".bg") : 0));
    p.set("timeoutMs", String(t === "simple" ? ms(".tall") : 0));
    p.set("readTimeoutMs", String(t === "fine" ? ms(".trd") : 0));
    p.set("writeTimeoutMs", String(t === "fine" ? ms(".twr") : 0));
    p.set("backgroundTimeoutMs", String(t === "fine" ? ms(".tbg") : 0));

    const res = await post("/api/pool/member-limits?" + p.toString());
    return res.ok ? null : (res.error || "could not apply the limits");
  }, "Apply");
}

// A row's controls are built once and stay: replacing a node loses the focus, closes an open dropdown and
// swallows a click between press and release. patchMemberRow refreshes what changes, on every frame.
function memberRow(pool, m) {
  const row = el("div", "member");
  row._m = m;
  row.append(el("span", "status"), el("span", "name"));
  if (m.network) row.appendChild(el("span", "badge info", "remote"));
  if (pool.source === "manifest") {
    // live tier reconfiguration: switching the role reflows new writes immediately on a mounted pool
    const sel = el("select", "role-select");
    sel.innerHTML = ROLES.map(r => `<option value="${r}">${r}</option>`).join("");
    sel.title = "Change this storage's tier: landing = fast intake that drains to capacity; readonly = no new data";
    sel.onchange = async () => {
      if (!await op(`/api/pool/member-role?pool=${pool.id}&member=${encodeURIComponent(m.id)}&role=${sel.value}`))
        sel.value = row._m.role; // rejected — snap back
    };
    row.appendChild(sel);
    const limits = el("button", "small", "limits");
    limits.title = "How hard the pool may work this storage — throughput and time limits, per kind of work";
    limits.onclick = () => limitsDialog(row._pool, row._m);
    row.appendChild(limits);
  } else
    row.appendChild(el("span", "role"));

  const scatter = el("button", "small danger", "remove");
  scatter.title = "Scatter this member's data to the others, then remove it";
  scatter.onclick = async () => {
    // scattering moves every byte the member holds onto the survivors — as long as the data
    // takes, so it runs as a cancellable job with live progress rather than a 30-minute request
    const name = row._m.label || row._m.path;
    if (!confirm(`Remove member "${name}"? Its data is scattered to the other members first.`))
      return;

    const j = await runJobWithProgress("Removing storage",
      `Scattering ${name} onto the remaining members…`,
      await post(`/api/pool/remove-member?pool=${pool.id}&member=${encodeURIComponent(m.id)}`));
    if (!j.ok)
      alert("Failed: " + (j.error || ""));
  };
  row.appendChild(scatter);
  return row;
}

function patchMemberRow(row, pool, m) {
  row._pool = pool;
  row._m = m;
  const state = memberStateOf(m);
  const meta = MEMBER_STATES[state];
  const dot = row.querySelector(".status"), name = row.querySelector(".name");
  // the tooltip carries the drive's own words: the model, and whatever smartctl actually said
  const tip = [meta.title, m.model, m.healthDetail].filter(Boolean).join(" — ");
  if (dot.className !== "status st-" + state) dot.className = "status st-" + state;
  if (dot.title !== tip) dot.title = tip;
  const shown = m.label || m.path;
  if (name.textContent !== shown) name.textContent = shown;

  const sel = row.querySelector(".role-select"), role = row.querySelector(".role");
  if (sel && sel !== document.activeElement && sel.value !== m.role) sel.value = m.role; // not while somebody is choosing
  if (role && role.textContent !== m.role) role.textContent = m.role;

  // why it is not green, in the drive's own numbers — only when there is something to say, so a
  // healthy pool stays quiet and an operator's eye is drawn to the row that changed
  const note = memberHealthNote(m);
  const say = state !== "healthy" && (note || state === "replacing" || state === "detached") ? note || meta.title : "";
  let line = row.querySelector(".healthnote");
  if (!say) { if (line) line.remove(); }
  else {
    const cls = "healthnote " + (state === "failing" ? "bad" : state === "warning" || state === "aging" || state === "silent" ? "warn" : "");
    if (!line) { line = el("div"); row.insertBefore(line, row.querySelector(".fillbar")); }
    if (line.className !== cls) line.className = cls;
    if (line.textContent !== say) line.textContent = say;
  }

  // fill level: how full this storage's volume is (used = dodgerblue, free = white — a glanceable gauge)
  let bar = row.querySelector(".fillbar");
  if (!(m.bytesTotal > 0)) { if (bar) bar.remove(); return; }
  if (!bar) { bar = el("div", "fillbar", "<span></span> <i></i>"); row.appendChild(bar); }
  const used = m.bytesTotal - m.bytesFree;
  const width = Math.min(100, Math.round(used / m.bytesTotal * 100)) + "%";
  const text = `${fmtBytes(used)} used · ${fmtBytes(m.bytesFree)} free${state === "silent" ? " when last seen" : ""}`;
  const fill = bar.querySelector("span"), label = bar.querySelector("i");
  if (fill.style.width !== width) fill.style.width = width;
  if (label.textContent !== text) label.textContent = text;
}

// rows are matched to members by id and shape; only a member that came, went or changed its kind gets a new one
function patchMembers(box, pool) {
  const rows = new Map([...box.children].map(r => [r._key, r]));
  let at = box.firstElementChild;
  for (const m of pool.members || []) {
    const key = `${m.id}|${pool.source}|${m.network}`;
    let row = rows.get(key);
    rows.delete(key);
    if (!row) { row = memberRow(pool, m); row._key = key; }
    patchMemberRow(row, pool, m);
    if (row === at) at = at.nextElementSibling; else box.insertBefore(row, at);
  }
  rows.forEach(r => r.remove());
}

let cardsShown = 0;

function card(pool) {
  const c = el("div", "card");
  c.dataset.id = pool.id;
  c.style.setProperty("--enter", `${Math.min(cardsShown++, 8) * 90}ms`); // one staggered entrance on first paint
  patchCard(c, pool);
  return c;
}

// Update a card's contents in place. The card NODE is reused across the 1 Hz refresh on purpose:
// replacing it re-triggers the :hover lift transform (and reflows the grid), which is the "jumps a
// few pixels up and down" the user saw. Only the inner content is refreshed.
function patchCard(c, pool) {
  // three zones: the flow map in the middle persists across refreshes (rebuilding it every second
  // would kill its running particle animations); top and bottom are re-rendered
  let top = c.querySelector(":scope > .card-top"), fm = c.querySelector(":scope > .flowmap-wrap"), bottom = c.querySelector(":scope > .card-bottom");
  if (!top) {
    top = el("div", "card-top");
    fm = el("div", "flowmap-wrap");
    bottom = el("div", "card-bottom");
    bottom.append(el("div", "members"), el("div", "card-info"), el("div", "actions"));
    c.append(top, fm, bottom);
  }
  c._pool = pool; // the buttons below outlive this frame, so they ask for the pool as it is when pressed

  c.classList.toggle("degraded", !!pool.degraded);
  c.classList.toggle("spun-up", !!pool.mounted);
  const health = pool.degraded ? '<span class="badge warn">degraded</span>' : '<span class="badge ok">healthy</span>';
  const byService = byBootService(pool);
  const bootBadge = byService ? `<span class="badge info" title="the boot service keeps this pool mounted for all users of the machine">mounted by the boot service${pool.configuredTarget ? " " + esc(pool.configuredTarget) : ""}</span>`
    : pool.boot && pool.boot.failing ? '<span class="badge warn" title="the boot service was started and the pool does not come up">boot service fails</span>' : "";
  const mountBadge = bootBadge + (pool.mounted ? `<span class="badge info" title="mounted at ${esc(pool.mounted)}">mounted ${esc(pool.mounted)}</span>` : "");
  // a mounted pool always shows its live-stats section (zeros until the first snapshot lands);
  // an unmounted pool shows a hint where the stats will appear
  const m = pool.metrics || (pool.mounted ? {} : null);
  const hist = history.get(pool.id) || [];
  const statsAge = pool.mounted && pool.metrics ? secondsBefore(pool.metrics.stampUtc) : null;
  const stale = statsAge != null && statsAge >= STALE_SECONDS
    ? `<div class="statsage" title="The pool's own process has not reported since; it may be waiting for a drive">⏱ statistics from ${ageText(statsAge)}</div>` : "";

  const topHtml = `
    <h2>${esc(pool.name)} ${health} ${mountBadge}</h2>
    <div class="sub">${esc(pool.source)} · ${pool.failureDomains} failure domain(s) · <span title="primary placement strategy — change it via the Duplication dialog">⚖ ${esc(pool.placementStrategy || "most-free-space")}</span></div>
    <div class="capacity-row">
      ${donut(pool.bytesFree, pool.bytesTotal, pool.id)}
      <div class="cap-legend">
        <div><b>${fmtBytes(pool.bytesFree)}</b> free</div>
        <div>of <b>${fmtBytes(pool.bytesTotal)}</b></div>
      </div>
    </div>
    ${stale}
    ${m ? `<div class="meters">
      <div class="meter"><div class="label"><span>Cache hit</span><span>${Math.round((m.cacheHitRate||0)*100)}%</span></div>
        <div class="bar hit"><span style="width:${Math.round((m.cacheHitRate||0)*100)}%"></span></div></div>
      <div class="meter"><div class="label"><span>Dirty files</span><span>${m.dirtyFiles||0}</span></div>
        <div class="bar write"><span style="width:${Math.min(100,(m.dirtyFiles||0)*10)}%"></span></div></div>
      <div class="meter"><div class="label"><span>Read cache</span><span>${fmtBytes(m.cacheReadUsedBytes)} / ${fmtBytes(m.cacheReadMaxBytes)}</span></div>
        <div class="bar hit"><span style="width:${m.cacheReadMaxBytes ? Math.min(100, Math.round(m.cacheReadUsedBytes / m.cacheReadMaxBytes * 100)) : 0}%"></span></div></div>
      <div class="meter"><div class="label"><span>Write buffer</span><span>${fmtBytes(m.cacheWriteUsedBytes)} / ${fmtBytes(m.cacheWriteMaxBytes)}</span></div>
        <div class="bar write"><span style="width:${m.cacheWriteMaxBytes ? Math.min(100, Math.round(m.cacheWriteUsedBytes / m.cacheWriteMaxBytes * 100)) : 0}%"></span></div></div>
    </div>
    <div class="meter"><div class="label"><span>Hit-rate history (2 min)</span><span>read ${fmtBytes(m.readBytes)} · wrote ${fmtBytes(m.writtenBytes)} · drained ${m.drainedFiles||0}</span></div>
      ${sparkline(hist)}</div>` : `<div class="nostats">📊 ${byService ? "The boot service runs this pool; its statistics are in the dashboard of root." : "Mount the pool to see live I/O statistics."}</div>`}`;

  // anti-flicker: only touch the DOM when the rendered HTML actually changed — rebuilding
  // identical nodes every second makes badges/emoji shimmer and closes an open role dropdown
  if (c._topHtml !== topHtml) {
    top.innerHTML = topHtml;
    c._topHtml = topHtml;
  }

  updateFlowmap(fm, pool);

  // The legend appears only when some storage is NOT plainly healthy. A permanent key would be
  // noise on a pool that is fine, and the colours are only worth explaining at the moment one of
  // them changes and somebody has to decide what it means.
  const shownStates = [...new Set((pool.members || []).map(memberStateOf))].filter(x => x !== "healthy");
  const legendHtml = shownStates.length === 0 ? "" : `<div class="legend">${
    shownStates.map(x => `<span><i class="status st-${x}"></i>${esc(MEMBER_STATES[x].title)}</span>`).join("")}</div>`;

  patchMembers(bottom.querySelector(".members"), pool);

  const infoHtml = `
    ${legendHtml}
    ${pool.warnings && pool.warnings.length ? `<div class="warnings">${pool.warnings.map(w => "<div>⚠ " + esc(w) + "</div>").join("")}</div>` : ""}
    ${m ? `<div class="activity">${(m.activity && m.activity.length ? m.activity.slice(0,10).map(a => {
      const icon = ({Read:"📖",Write:"✍️",Drain:"⬇️",Duplicate:"🔁",Rebalance:"⚖️",RemoteTransfer:"☁️",CacheAdmit:"📥",CacheEvict:"📤",Recovery:"🩹",Scrub:"🔬",TrashMove:"🗑️"})[a.kind] || "•";
      const move = a.from || a.to ? ` <span class="mv">${esc(a.from || "?")} → ${esc(a.to || "?")}</span>` : "";
      return `<div>${icon} ${esc(a.kind)} <b>${esc(a.path||"")}</b> ${a.bytes?fmtBytes(a.bytes):""}${move} ${a.reason?`<span class="rsn">${esc(a.reason)}</span>`:""} <span class="age">${ago(a.stamp)}</span></div>`;
    }).join("") : '<div class="rsn">no activity yet — reads, writes, drains and duplications appear here live</div>')}</div>` : ""}`;

  if (c._infoHtml !== infoHtml) {
    bottom.querySelector(".card-info").innerHTML = infoHtml;
    c._infoHtml = infoHtml;
  }

  patchActions(c, bottom.querySelector(".actions"));
}

// The buttons change only with what can be done to the pool, so a press is never lost to a refresh.
function patchActions(c, actions) {
  const byService = byBootService(c._pool);
  const key = `${!!c._pool.mounted}|${c._pool.source}|${!!c._pool.boot}|${byService}`;
  if (c._actionsKey === key)
    return;

  c._actionsKey = key;
  actions.innerHTML = "";
  const pool = c._pool; // for what does not change while these buttons stand: id, source, whether it is mounted
  const add = (label, cls, fn) => { const b = el("button", cls, label); b.onclick = fn; actions.appendChild(b); };
  if (pool.mounted)
    add("Unmount", "", () => op("/api/pool/unmount?pool=" + pool.id));
  else if (!byService) // a pool is mounted once
    add("Mount", "primary", () => mountPool(c._pool));
  add("Browse", "", () => browseDialog(c._pool, ""));
  add("Recycle bin", "", () => trashDialog(c._pool));
  if (pool.mounted)
    add("Snapshots", "", () => snapshotDialog(c._pool));
  add("Health", "", () => healthDialog(c._pool, false));
  add("Fix", "", () => healthDialog(c._pool, true));
  add("Restore", "", async () => {
    // restore rebuilds every missing copy — minutes on a large pool, so it runs as a job
    const j = await awaitJob(await post("/api/restore?pool=" + pool.id));
    if (j.ok)
      alert("Restore finished — missing copies were recreated.");
    else
      alert("Failed: " + (j.error || ""));
  });
  add("Add member", "", () => addMemberDialog(c._pool));
  if (pool.source === "manifest")
    add("Duplication", "", () => duplicationDialog(c._pool));
  if (pool.source === "manifest")
    add("Settings", "", () => settingsDialog(c._pool));
  if (pool.source === "manifest" && pool.boot)
    add("Mount at boot", "", () => bootDialog(c._pool));
  if (pool.source === "manifest")
    add("Forget", "", () => confirm(`Remove "${c._pool.name}" from this machine's list? Data and on-disk markers are kept — the pool can be restored or re-imported later.`) && op("/api/pool/forget?pool=" + pool.id));
  add("Delete", "danger", () => confirm(`Delete pool "${c._pool.name}"? The manifest is removed; your files are kept on disk.`) && op("/api/pool/delete?pool=" + pool.id));
  add("Purge", "danger", async () => {
    // purge erases every member's data — as long as the array is large, so it runs as a
    // cancellable job instead of holding the request (and the browser) open for all of it
    const name = c._pool.name;
    if (prompt(`PURGE wipes all data in "${name}". Type the pool name to confirm:`) !== name)
      return;

    const j = await runJobWithProgress("Purging pool", `Erasing all data in ${name}…`,
      await post("/api/pool/purge?pool=" + pool.id));
    if (!j.ok)
      alert("Failed: " + (j.error || ""));
  });
}

// modal with just a Close button (reports, browsers)
function infoModal(title, bodyNode, wide) {
  const overlay = el("div", "overlay");
  const modal = el("div", "modal" + (wide ? " wide" : ""));
  const actions = el("div", "modal-actions");
  const close = el("button", "primary", "Close"); close.onclick = closeModal;
  actions.appendChild(close);
  modal.append(el("h2", null, esc(title)), bodyNode, actions); // titles carry pool/file names — escape
  overlay.appendChild(modal);
  overlay.onclick = e => { if (e.target === overlay) closeModal(); };
  document.getElementById("modal-root").appendChild(overlay);
  return modal;
}

// Problem scan: runs the health check and shows the full report — under-duplicated files,
// integrity issues (stale copies, conflicts, external edits), device SMART. The default scan
// checks metadata only (fast, never changes anything); the DEEP scan re-checksums every file
// to also surface silent bit-rot (reads all pool data — can take a long time); FIX repairs.
async function healthDialog(pool, fix, deep) {
  const body = el("div");
  const what = fix ? "Scanning and repairing" : deep ? "Deep-scanning (re-checksumming every file — this can take a long time)" : "Scanning";
  const progress = el("p", "hint");
  body.innerHTML = `<p class="hint">${what} <b>${esc(pool.name)}</b> —
    checking duplication levels, integrity and device health…</p>`;
  body.appendChild(progress);
  infoModal(fix ? "Fix problems" : deep ? "Deep scan (bit-rot)" : "Pool problem scan", body);

  // a deep/fix pass comes back as a job ticket at once — the dialog stays live and reports
  // elapsed time instead of the browser hanging on one very long request
  const j = await awaitJob(
    await post("/api/health?pool=" + pool.id + (fix ? "&fix=true" : "") + (deep && !fix ? "&deep=true" : "")),
    secs => { progress.textContent = `Still working — ${secs}s elapsed. You can leave this open; the scan runs in the background.`; });
  if (!j.ok) { body.innerHTML = `<p class="hint">Scan failed: ${esc(j.error || "unknown error")}</p>`; return; }
  const r = j.result;
  const smartBadge = h => h === "Healthy" ? '<span class="badge ok">healthy</span>'
    : h === "Failing" ? '<span class="badge bad">FAILING</span>'
    : h === "Warning" ? '<span class="badge warn">warning</span>' : '<span class="badge info">unknown</span>';
  body.innerHTML = `
    <p>${r.healthy ? '<span class="badge ok">no problems found</span>' : '<span class="badge warn">attention needed</span>'}
       ${r.deep ? '<span class="badge info">deep scan — every byte verified</span>' : '<span class="badge info">metadata scan</span>'}</p>
    <div class="report-row"><span>Files below their duplication level</span><b>${r.underDuplicatedFiles}</b></div>
    ${r.corrected ? `<div class="report-row"><span>Copies repaired / created</span><b>${r.copiesRepaired}</b></div>` : ""}
    ${r.spaceSaved ? `<div class="report-row"><span>Space saved (identical files shared, zeros released)</span><b>${fmtBytes((r.spaceSaved.bytesDeduplicated || 0) + (r.spaceSaved.bytesReleased || 0))}</b></div>` : ""}
    ${r.issues && r.issues.length ? `<label>Integrity issues</label><div class="issues">${r.issues.map(i =>
      `<div>⚠ <b>${esc(i.kind)}</b> ${esc(i.path)}<br><span class="rsn">${esc(i.message)}</span></div>`).join("")}</div>` : ""}
    <label>Device health (SMART)</label>
    <div class="issues">${(r.members || []).map(mm =>
      `<div>${smartBadge(mm.health)} <b>${esc(mm.name)}</b>${mm.model ? " · " + esc(mm.model) : ""}${mm.temperatureC != null ? " · " + mm.temperatureC + "°C" : ""}${mm.reallocatedSectors ? " · " + mm.reallocatedSectors + " reallocated sectors" : ""}${mm.detail ? `<br><span class="rsn">${esc(mm.detail)}</span>` : ""}</div>`).join("")}</div>
    ${!fix && !r.deep ? `<p class="hint">This scan checks metadata only and never changes anything — missing duplicates, inconsistent file sizes and external edits show up here. Silent bit-rot needs the <b>deep scan</b>, which re-reads and re-checksums every file (it can take a long time on a large pool).</p>` : ""}
    ${!fix && !r.healthy ? `<p class="hint"><b>Fix</b> repairs what was found: bit-rot from a good copy, stale copies re-synced, conflicts preserved, missing copies recreated.</p>` : ""}`;
  if (!fix) {
    const row = el("div", "modal-actions");
    if (!r.deep) {
      const deepBtn = el("button", "", "Deep scan (bit-rot)");
      deepBtn.onclick = () => { closeModal(); healthDialog(pool, false, true); };
      row.appendChild(deepBtn);
    }
    if (!r.healthy) {
      const fixBtn = el("button", "primary", "Fix problems now");
      fixBtn.onclick = () => { closeModal(); healthDialog(pool, true); };
      row.appendChild(fixBtn);
    }
    if (row.childNodes.length)
      body.appendChild(row);
  }
}

// Pool browser (FR-UI-MAP): a tree-style listing with one column per member showing exactly
// where every file/folder physically lives — ✅ primary copy, 🔁 shadow copy, ❌ not present.
// Snapshots. Deliberately blunt about two things the UI is the only place to say: a snapshot is not
// a backup, and what one costs depends on how the files in it get written. See docs/Snapshots.md.
async function snapshotDialog(pool) {
  const body = el("div");
  body.innerHTML = `<p class="hint">Loading…</p>`;
  infoModal(`Snapshots — ${esc(pool.name)}`, body, true);
  await snapshotsInto(pool, body);
}

/// The snapshot view's path, spelled the way this host spells paths, so it can be pasted.
function snapshotViewPath(pool) {
  const at = pool.mounted || "";
  if (!at) return null;

  const windows = /^[A-Za-z]:/.test(at) || at.includes("\\");
  const sep = windows ? "\\" : "/";
  return at.replace(/[\\/]+$/, "") + sep + ".snapshots";
}

async function snapshotsInto(pool, body) {
  const j = await fetch(`/api/pool/snapshots?pool=${pool.id}&token=${encodeURIComponent(token)}`)
    .then(r => r.json()).catch(e => ({ ok: false, error: String(e) }));
  if (!j.ok) { body.innerHTML = `<p class="hint">Could not read the snapshots: ${esc(j.error || "")}</p>`; return; }

  const shots = (j.result && j.result.snapshots) || [];
  const store = (j.result && j.result.storeBytes) || 0;
  const view = snapshotViewPath(pool);

  body.innerHTML = `
    <p class="hint"><b>A snapshot is not a backup.</b> It shares this pool's disks, so it protects
      against deleting or overwriting a file — not against losing the storage underneath it.</p>
    ${view ? `<p class="hint">Every snapshot is also a folder inside the pool, at
      <code>${esc(view)}</code>. Open it in your file manager and copy a file back — no admin needed.
      It is read-only, and deliberately does not show up when something walks the pool, so backup
      tools never copy the history alongside the live files.</p>` : ""}
    ${shots.length ? `<table class="browse"><thead><tr>
      <th style="text-align:left">Snapshot</th><th>Taken</th><th>Paths</th><th>Holding</th><th></th>
    </tr></thead><tbody>
      ${shots.map((s, i) => `<tr>
        <td>📷 ${esc(s.name)}</td>
        <td class="sz" title="${esc(s.createdUtc)}">${esc(trashAge(s.createdUtc))}</td>
        <td class="sz">${s.files}</td>
        <td class="sz">${fmtBytes(s.bytesHeld)}</td>
        <td class="sz"><button data-browse="${i}">Browse</button> <button class="danger" data-drop="${i}">Delete</button></td>
      </tr>`).join("")}
    </tbody></table>
    <p class="hint">The store is holding ${fmtBytes(store)}. A snapshot costs nothing when taken and
      nothing for files nobody touches; it starts costing when a file it names is replaced or deleted.</p>`
    : `<p class="hint">No snapshots yet.</p>`}
    <p><input id="snapname" placeholder="name this snapshot" style="min-width:16rem"> <button class="primary" id="snaptake">Take snapshot</button></p>`;

  const take = body.querySelector("#snaptake");
  take.onclick = async () => {
    const name = (body.querySelector("#snapname").value || "").trim();
    if (!name) { alert("Give the snapshot a name."); return; }
    take.disabled = true;
    if (await op(`/api/pool/snapshots/take?pool=${pool.id}&name=${encodeURIComponent(name)}`))
      await snapshotsInto(pool, body);
    else
      take.disabled = false;
  };

  body.querySelectorAll("button[data-drop]").forEach(button => {
    button.onclick = async () => {
      const shot = shots[Number(button.dataset.drop)];
      if (!confirm(`Forget the snapshot "${shot.name}"?\n\nVersions no other snapshot needs are deleted for good.`))
        return;

      button.disabled = true;
      if (await op(`/api/pool/snapshots/delete?pool=${pool.id}&id=${encodeURIComponent(shot.id)}`))
        await snapshotsInto(pool, body);
      else
        button.disabled = false;
    };
  });

  body.querySelectorAll("button[data-browse]").forEach(button => {
    button.onclick = () => snapshotBrowse(pool, shots[Number(button.dataset.browse)], body);
  });
}

async function snapshotBrowse(pool, shot, body) {
  body.innerHTML = `<p class="hint">Loading ${esc(shot.name)}…</p>`;
  const j = await fetch(`/api/pool/snapshots/browse?pool=${pool.id}&id=${encodeURIComponent(shot.id)}&token=${encodeURIComponent(token)}`)
    .then(r => r.json()).catch(e => ({ ok: false, error: String(e) }));
  if (!j.ok) { body.innerHTML = `<p class="hint">Could not read it: ${esc(j.error || "")}</p>`; return; }

  const entries = (j.result && j.result.entries) || [];
  body.innerHTML = `
    <p class="fp-path">📷 ${esc(shot.name)} — ${esc(shot.createdUtc)}</p>
    ${entries.length ? `<table class="browse"><thead><tr>
      <th style="text-align:left">File as it was</th><th>Size</th><th>Kept</th><th></th>
    </tr></thead><tbody>
      ${entries.map((e, i) => `<tr>
        <td>📄 ${esc(e.path)}</td>
        <td class="sz">${fmtBytes(e.length)}</td>
        <td class="sz" title="${e.preserved ? "a version was set aside when the live file changed" : "nothing has touched it — the live file is this snapshot's content"}">${e.preserved ? "version" : "unchanged"}</td>
        <td class="sz"><button data-restore="${i}">Restore</button></td>
      </tr>`).join("")}
    </tbody></table>` : `<p class="hint">This snapshot names no files that still exist.</p>`}
    <p class="hint"><button id="snapback">← all snapshots</button> Restoring overwrites the live file —
      which is itself preserved first, for any newer snapshot that still needs it.</p>`;

  body.querySelector("#snapback").onclick = () => snapshotsInto(pool, body);
  body.querySelectorAll("button[data-restore]").forEach(button => {
    button.onclick = async () => {
      const entry = entries[Number(button.dataset.restore)];
      if (!confirm(`Put "${entry.path}" back as it was in "${shot.name}"?\n\nThe current version is replaced.`))
        return;

      button.disabled = true;
      button.textContent = "Restoring…";
      if (await op(`/api/pool/snapshots/restore?pool=${pool.id}&id=${encodeURIComponent(shot.id)}&path=${encodeURIComponent(entry.path)}`))
        await snapshotBrowse(pool, shot, body);
      else {
        button.disabled = false;
        button.textContent = "Restore";
      }
    };
  });
}

// The recycle bin. The engine has moved deleted files aside since deletes were first journalled;
// until now nothing could open it, which made it a disk-space cost with no benefit. For a pool used
// as a backup target this is the screen someone reaches for in a hurry, so it says plainly what is
// there, how long ago it went, and what restoring will do.
async function trashDialog(pool) {
  const body = el("div");
  body.innerHTML = `<p class="hint">Loading…</p>`;
  infoModal(`Recycle bin — ${esc(pool.name)}`, body, true);
  await trashInto(pool, body);
}

// The shared `ago` reads as an inline aside ("· 5m ago") and stops at hours. A recycle bin is
// measured in days against a retention policy, and the age is a column here rather than an aside.
function trashAge(stamp) {
  if (!stamp) return "";
  const seconds = Math.max(0, (Date.now() - Date.parse(stamp)) / 1000);
  if (seconds < 60) return "just now";
  if (seconds < 3600) return Math.floor(seconds / 60) + "m ago";
  if (seconds < 86400) return Math.floor(seconds / 3600) + "h ago";
  return Math.floor(seconds / 86400) + "d ago";
}

async function trashInto(pool, body) {
  const j = await fetch(`/api/pool/trash?pool=${pool.id}&token=${encodeURIComponent(token)}`)
    .then(r => r.json()).catch(e => ({ ok: false, error: String(e) }));
  if (!j.ok) { body.innerHTML = `<p class="hint">Could not read the recycle bin: ${esc(j.error || "")}</p>`; return; }

  const entries = (j.result && j.result.entries) || [];
  if (!entries.length) {
    body.innerHTML = `<p class="hint">The recycle bin is empty. Deleted files are kept here while
      <code>trash.enabled</code> is on, and are cleared by the retention and size policy in Settings.</p>`;
    return;
  }

  const total = entries.reduce((a, e) => a + (e.length || 0), 0);
  body.innerHTML = `
    <table class="browse"><thead><tr>
      <th style="text-align:left">Deleted file</th><th>Size</th><th>Deleted</th><th></th>
    </tr></thead><tbody>
      ${entries.map((e, i) => `<tr>
        <td>🗑 ${esc(e.path)}</td>
        <td class="sz">${fmtBytes(e.length)}</td>
        <td class="sz" title="${esc(e.deletedUtc)}">${esc(trashAge(e.deletedUtc))}</td>
        <td class="sz"><button data-restore="${i}">Restore</button></td>
      </tr>`).join("")}
    </tbody></table>
    <p class="hint">${entries.length} item(s), ${fmtBytes(total)}. Restoring puts a file back at its
      original path and rebuilds its duplication level. <button class="danger" data-purge="1">Empty now</button>
      applies the retention and size policy immediately.</p>`;

  body.querySelectorAll("button[data-restore]").forEach(button => {
    button.onclick = async () => {
      const entry = entries[Number(button.dataset.restore)];
      button.disabled = true;
      button.textContent = "Restoring…";
      const ok = await op(`/api/pool/trash/restore?pool=${pool.id}&path=${encodeURIComponent(entry.path)}`);
      if (ok)
        await trashInto(pool, body);
      else {
        button.disabled = false;
        button.textContent = "Restore";
      }
    };
  });

  const purge = body.querySelector("button[data-purge]");
  if (purge)
    purge.onclick = async () => {
      // destructive and not undoable — the one action in this dialog that needs asking about
      if (!confirm("Apply the retention and size policy now?\n\nItems past either limit are deleted for good."))
        return;

      if (await op(`/api/pool/trash/purge?pool=${pool.id}`))
        await trashInto(pool, body);
    };
}

async function browseDialog(pool, path) {
  const body = el("div");
  body.innerHTML = `<p class="hint">Loading…</p>`;
  infoModal(`Browse — ${esc(pool.name)}`, body, true);
  await browseInto(pool, path, body);
}

async function browseInto(pool, path, body) {
  const j = await fetch(`/api/pool/browse?pool=${pool.id}&path=${encodeURIComponent(path)}&token=${encodeURIComponent(token)}`)
    .then(r => r.json()).catch(e => ({ ok: false, error: String(e) }));
  if (!j.ok) { body.innerHTML = `<p class="hint">Browse failed: ${esc(j.error || "")}</p>`; return; }
  const r = j.result;
  const leaf = p => (p || "").replace(/[\\/]+$/, "").split(/[\\/]/).pop() || p;
  const crumbs = r.path ? r.path.split("/") : [];
  body.innerHTML = `
    <div class="fp-path">🗂 /${esc(r.path || "")}</div>
    <table class="browse"><thead><tr>
      <th style="text-align:left">Name</th><th>Size</th>
      ${r.members.map(mm => `<th title="${esc(mm.label)}">${esc(leaf(mm.label))}</th>`).join("")}
    </tr></thead><tbody>
      ${r.path ? `<tr class="dir up"><td>⬆ ..</td><td></td>${r.members.map(() => "<td></td>").join("")}</tr>` : ""}
      ${r.entries.map(e => `<tr class="${e.isDirectory ? "dir" : ""}" data-name="${esc(e.name)}">
        <td>${e.isDirectory ? "📁" : "📄"} ${esc(e.name)}</td>
        <td class="sz">${e.isDirectory ? "" : fmtBytes(e.length)}</td>
        ${e.presence.map(p => `<td class="pm">${p.primary ? "✅" : p.shadow ? "" : "❌"}${p.shadow ? "🔁" : ""}</td>`).join("")}
      </tr>`).join("")}
      ${!r.entries.length ? `<tr><td colspan="${2 + r.members.length}" class="rsn">(empty folder)</td></tr>` : ""}
    </tbody></table>
    <p class="hint">✅ primary copy · 🔁 shadow (duplicate) copy · ❌ not on this storage. Folders count as present when the member holds the folder itself.</p>`;
  body.querySelectorAll("tr.dir").forEach(row => {
    row.onclick = () => {
      if (row.classList.contains("up")) {
        const upPath = crumbs.slice(0, -1).join("/");
        browseInto(pool, upPath, body);
      } else
        browseInto(pool, (r.path ? r.path + "/" : "") + row.dataset.name, body);
    };
  });
}

// nested-path helpers for the visual settings form (paths like "write.policy")
function getPath(o, path) { return path.split(".").reduce((a, k) => (a == null ? undefined : a[k]), o); }
function setPath(o, path, v) {
  const ks = path.split("."); let a = o;
  for (let i = 0; i < ks.length - 1; i++) { if (typeof a[ks[i]] !== "object" || a[ks[i]] == null) a[ks[i]] = {}; a = a[ks[i]]; }
  a[ks[ks.length - 1]] = v;
}
function deletePath(o, path) {
  const ks = path.split("."); let a = o; const stack = [];
  for (let i = 0; i < ks.length - 1; i++) { if (a == null || typeof a[ks[i]] !== "object") return; stack.push([a, ks[i]]); a = a[ks[i]]; }
  delete a[ks[ks.length - 1]];
  for (let i = stack.length - 1; i >= 0; i--) { const [par, k] = stack[i]; if (par[k] && typeof par[k] === "object" && !Object.keys(par[k]).length) delete par[k]; }
}

// The knobs shown as form controls. Everything else stays reachable via the Advanced (JSON) box,
// and omitted controls keep inheriting the built-in default (§8). "inherit" = don't override.
const SETTINGS_SCHEMA = [
  ["Writing", [
    { path: "write.policy", label: "Write policy", type: "enum", options: [
      ["write-through", "Write-through — safest; acknowledge only once on stable storage"],
      ["write-back", "Write-back — cache writes and flush in the background (faster)"],
      ["deferred", "Deferred — batch writes over a short window"],
      ["performance", "Performance — lowest latency, weakest durability"]] },
    { path: "write.minCopiesBeforeAck", label: "Copies that must be written before a write is acknowledged", type: "int", min: 1, max: 10 },
  ]],
  ["Cache", [
    { path: "cache.size", label: "Cache size (e.g. 4GiB, 512MiB, or 10%)", type: "size" },
    { path: "readAhead.enabled", label: "Read-ahead — prefetch sequential reads", type: "bool" },
  ]],
  ["Background maintenance", [
    { path: "background.balancerEnabled", label: "Rebalance data across drives in the background", type: "bool" },
    { path: "background.duplicatorEnabled", label: "Create owed duplicate copies in the background", type: "bool" },
    { path: "background.maxThroughput", label: "Background throughput cap (e.g. 100MiB; empty = unlimited)", type: "size" },
  ]],
  ["Safety", [
    { path: "safety.journalEnabled", label: "Write-ahead journal (crash-consistent)", type: "bool" },
    { path: "safety.refuseMountOnUnrecoverable", label: "Refuse to mount on unrecoverable damage", type: "bool" },
  ]],
  ["Resilience", [
    { path: "resilience.onMemberLoss", label: "When a member drive goes offline", type: "enum", options: [
      ["retain-metadata", "Keep serving — complete metadata from the in-memory shadow"],
      ["discard-inaccessible", "Hide files that live only on the lost member"]] },
    { path: "resilience.memberPollSeconds", label: "Re-check an offline member every (seconds)", type: "number", min: 1 },
  ]],
  ["Integrity", [
    { path: "integrity.checksumDb", label: "Maintain a checksum database (enables scrub / heal)", type: "bool" },
    { path: "integrity.parity", label: "Repair strength (Reed-Solomon parity)", type: "steps", defaultValue: 2,
      steps: [0, 1, 2, 4, 8, 16],
      show: v => v === 0
        ? "Off — damage is still detected, but repaired only from another copy."
        : `${v} parity piece${v > 1 ? "s" : ""} per 32 — ${+(v / 32 * 100).toFixed(1)}% extra space. Rebuilds up to ${v} damaged piece${v > 1 ? "s" : ""} in every 2 MiB of a file, even where no other copy is intact.` },
    { path: "integrity.blockIndexMinSize", label: "Protect files from this size up", type: "steps", defaultValue: "1",
      steps: ["1", "4KiB", "64KiB", "1MiB", "16MiB"],
      show: v => ({ "1": "Every file with content — even a single small copy can be restored.",
        "4KiB": "Files of 4 KiB and more. Tinier files are checked whole, but have no parity.",
        "64KiB": "Files of 64 KiB and more. Smaller files are checked whole, but have no parity.",
        "1MiB": "Files of 1 MiB and more — fewer index files for pools of many small files.",
        "16MiB": "Only large files — the least background work; small files rely on their other copies." })[v] || v },
    { path: "integrity.verifyReads", label: "Check reads against the stored checksum", type: "enum", options: [
      ["blocks", "Shard by shard as they are served — default; damage is served around, rebuilt from parity and repaired"],
      ["never", "Never — fastest; damage is found by scheduled checks only"],
      ["before", "Before handing data over — a damaged copy is skipped, the read fails only if every copy is damaged"],
      ["after", "After handing data over — full speed; damage is logged and repaired afterwards"]] },
    { path: "integrity.onExternalEdit", label: "When a file is edited outside the pool", type: "enum", options: [
      ["accept-newest", "Accept the newest copy"],
      ["conflict-only", "Flag it as a conflict only"],
      ["read-only-until-reconciled", "Make it read-only until reconciled"]] },
  ]],
];

// Visual settings: a form of the common knobs + the pool's mount location, with an Advanced (JSON)
// box that still exposes every setting. The dedicated Duplication dialog owns copies/placement.
async function settingsDialog(pool) {
  const j = await fetch("/api/pool/config?pool=" + pool.id, auth).then(r => r.json()).catch(() => ({}));
  const data = (j && j.result) || {};
  let cfg = {}; try { cfg = data.current ? JSON.parse(data.current) : {}; } catch (_) { cfg = {}; }
  const template = (() => { try { return JSON.stringify(JSON.parse(data.template || "{}"), null, 2); } catch (_) { return "{}"; } })();

  const form = el("div");
  form.append(el("p", "hint", "Overrides on top of the built-in defaults. Leave a control on “inherit” to keep the default. Changes apply live to a mounted pool, otherwise on the next mount."));

  // --- mount location -------------------------------------------------------
  const mountWrap = el("div", "setgroup");
  mountWrap.innerHTML = `<h3>Mount location</h3>
    <div class="row"><input class="mtpath" placeholder="X:\\ or /mnt/pool (empty = ask each time)" value="${(pool.configuredTarget || "").replace(/"/g, "&quot;")}">
    <button type="button" class="mtbrowse" style="flex:0 0 auto">📁 Browse</button></div>
    <p class="hint">The default place this pool mounts. Pick a drive letter (Windows) or an empty folder you own (Linux/macOS).</p>`;
  mountWrap.querySelector(".mtbrowse").onclick = () => folderPicker(p => { mountWrap.querySelector(".mtpath").value = p; });
  form.appendChild(mountWrap);

  // --- schema-driven controls ----------------------------------------------
  const controls = [];
  for (const [section, fields] of SETTINGS_SCHEMA) {
    const g = el("div", "setgroup");
    g.appendChild(el("h3", null, section));
    for (const f of fields) {
      const cur = getPath(cfg, f.path);
      g.appendChild(el("label", null, f.label));
      let input;
      if (f.type === "steps") {
        // A slider over fixed stops. The leftmost stop means "inherit the default"; the readout
        // says what the chosen position costs and buys, so nobody has to know what parity is.
        const wrap = el("div", "steps");
        const range = el("input");
        range.type = "range"; range.min = 0; range.max = f.steps.length; range.step = 1;
        const at = f.steps.findIndex(v => String(v) === String(cur));
        range.value = at < 0 ? 0 : at + 1;
        const ticks = el("div", "steps-ticks");
        ticks.innerHTML = [`<span>default</span>`, ...f.steps.map(v => `<span>${v === "1" ? "all" : v}</span>`)].join("");
        const readout = el("div", "steps-readout");
        const meter = el("div", "steps-meter"); const fill = el("span"); meter.appendChild(fill);
        const update = () => {
          const i = +range.value;
          const v = i === 0 ? f.defaultValue : f.steps[i - 1];
          readout.textContent = (i === 0 ? "Default: " : "") + f.show(v);
          fill.style.width = `${(i === 0 ? f.steps.indexOf(f.defaultValue) + 1 : i) / f.steps.length * 100}%`;
          range.style.setProperty("--pos", `${i / f.steps.length * 100}%`);
        };
        range.oninput = update; update();
        wrap.append(range, ticks, meter, readout);
        g.appendChild(wrap);
        // the save loop reads .value: inherit is "", otherwise the stop's value
        input = { get value() { const i = +range.value; return i === 0 ? "" : String(f.steps[i - 1]); } };
        controls.push({ f, input });
        continue;
      }
      if (f.type === "enum" || f.type === "bool") {
        input = el("select");
        const opts = f.type === "bool" ? [["true", "On"], ["false", "Off"]] : f.options;
        input.innerHTML = `<option value="">(inherit default)</option>` +
          opts.map(([v, l]) => `<option value="${v}">${l}</option>`).join("");
        input.value = cur === undefined || cur === null ? "" : String(cur);
      } else {
        input = el("input");
        input.type = f.type === "int" || f.type === "number" ? "number" : "text";
        if (f.min !== undefined) input.min = f.min;
        if (f.max !== undefined) input.max = f.max;
        input.placeholder = "inherit default";
        input.value = cur === undefined || cur === null ? "" : cur;
      }
      g.appendChild(input);
      controls.push({ f, input });
    }
    form.appendChild(g);
  }

  // --- advanced (raw JSON) escape hatch ------------------------------------
  let rawEdited = false;
  const adv = el("details"); adv.style.marginTop = "10px";
  adv.innerHTML = `<summary class="hint" style="cursor:pointer">Advanced — edit every setting as JSON</summary>
    <p class="hint">Editing here overrides the form above on save. Omitted keys keep inheriting.</p>
    <textarea class="cfg" rows="12" spellcheck="false"></textarea>
    <div class="row" style="margin-top:6px"><button type="button" class="cfg-template" style="flex:0 0 auto">Load all defaults as a template</button></div>`;
  const area = adv.querySelector(".cfg");
  area.value = Object.keys(cfg).length ? JSON.stringify(cfg, null, 2) : "";
  area.oninput = () => { rawEdited = true; };
  adv.querySelector(".cfg-template").onclick = () => { area.value = template; rawEdited = true; };
  form.appendChild(adv);

  showModal(`Settings — ${pool.name}`, form, async () => {
    // 1) mount location (its own endpoint)
    const mt = mountWrap.querySelector(".mtpath").value.trim();
    if (mt !== (pool.configuredTarget || "")) {
      const r = await post("/api/pool/mount-target?pool=" + pool.id, { target: mt });
      if (!r.ok) return "Mount location was rejected: " + (r.error || "");
    }

    // 2) settings: raw JSON overrides the form when edited
    let json;
    if (rawEdited) {
      // sent as typed: writing a parsed document back overflows the stack when it is nested deeply
      json = area.value.trim() || "{}";
      try { JSON.parse(json); } catch (e) { return "Advanced JSON is not valid: " + e.message; }
    } else {
      const out = JSON.parse(JSON.stringify(cfg)); // preserve keys not covered by the form
      for (const { f, input } of controls) {
        const v = input.value.trim();
        if (v === "") { deletePath(out, f.path); continue; }
        if (f.type === "bool") setPath(out, f.path, v === "true");
        else if (f.type === "steps") setPath(out, f.path, typeof f.defaultValue === "number" ? parseInt(v, 10) : v);
        else if (f.type === "int") setPath(out, f.path, parseInt(v, 10));
        else if (f.type === "number") setPath(out, f.path, parseFloat(v));
        else setPath(out, f.path, v);
      }
      json = JSON.stringify(out);
    }
    const r = await post("/api/pool/config?pool=" + pool.id, { json });
    return r.ok ? null : "Settings were rejected" + (r.error ? ": " + r.error : "") + ".";
  }, "Save settings");
}

// Configure copies + where new primaries land — pool-wide and optionally per folder/file.
function duplicationDialog(pool) {
  const STRATEGIES = [
    ["most-free-space", "Most free space — fill the emptiest drive first (balances usage)"],
    ["round-robin", "Round-robin — spread consecutive files across drives (parallel throughput, lower latency)"],
    ["least-used", "Least used — favour the drive holding the least data"],
    ["lowest-latency", "Lowest latency — the drive that currently measures fastest (live EWMA)"],
  ];
  const form = el("div");
  form.innerHTML = `
    <label>Where do new files land (primary placement strategy)</label>
    <select class="strategy">${STRATEGIES.map(([v, l]) => `<option value="${v}" ${v === (pool.placementStrategy || "most-free-space") ? "selected" : ""}>${l}</option>`).join("")}</select>
    <label>Copies of every file, pool-wide (1 = no duplication)</label>
    <input class="dup" type="number" min="1" max="10" value="${pool.duplication || 1}">
    <label style="display:flex;align-items:center;gap:8px;margin-top:10px">
      <input class="dupsame" type="checkbox" style="width:auto" ${pool.allowSamePhysical ? "checked" : ""}>
      Keep extra copies even on the same physical disk
    </label>
    <p class="hint">By default copies only land on <b>independent physical disks</b> — members on the
    same disk are one failure domain (SAFE-PHYS), and this pool has <b>${pool.failureDomains}</b> of them.
    Tick the box to store the extra copies anyway when no independent disk is free: that guards against
    <b>bit-rot / silent corruption</b> (a scrub can heal from the good copy) but <b>not</b> against the
    disk failing. Changes apply <b>live</b> to a mounted pool — owed copies are created right away —
    otherwise on the next mount.</p>
    <label>Optional — override a folder or file (glob, e.g. <code>Photos/**</code> or <code>Docs/tax.pdf</code>)</label>
    <input class="dupfolder" placeholder="leave empty to set only the pool-wide default">
    <label>Copies for that pattern</label>
    <input class="dupfolderlevel" type="number" min="1" max="10" value="2">`;
  showModal(`Duplication — ${pool.name}`, form, async () => {
    const folder = form.querySelector(".dupfolder").value.trim();
    if (folder) {
      const flvl = parseInt(form.querySelector(".dupfolderlevel").value, 10);
      if (!(flvl >= 1)) return "Enter a valid copy count for the pattern.";
      if (!await op("/api/pool/duplication?pool=" + pool.id, { level: flvl, folder })) return "Could not set the folder override.";
    }
    const level = parseInt(form.querySelector(".dup").value, 10);
    if (!(level >= 1)) return "Enter a valid pool-wide copy count.";
    const allowSamePhysical = form.querySelector(".dupsame").checked;
    const strategy = form.querySelector(".strategy").value;
    return await op("/api/pool/duplication?pool=" + pool.id, { level, allowSamePhysical, strategy }) ? null : "Could not set duplication.";
  }, "Save");
}

// Mount the pool. We ask the daemon WITHOUT a target so it uses the pool's CURRENT manifest target
// (a just-changed mount location applies immediately, not the value this client last cached); only
// when the daemon reports no target set do we ask the user where to mount.
async function mountPool(pool) {
  const j = await post("/api/pool/mount?pool=" + pool.id);
  if (j.ok) return;
  if (!j.needsTarget) {
    if (j.needsPrereq && j.installable && confirm(`${j.error}\n\nInstall ${j.driver} now?`)) { await installDriver(); return; }
    alert("Failed: " + (j.error || ""));
    return;
  }
  // No configured target — ask in an in-app modal. A hosting WebView's window.prompt() is
  // unreliable (WebKitGTK returns null), which made "Mount" silently do nothing.
  const form = el("div");
  form.innerHTML = `<label>Mount location</label>
    <input class="mt" placeholder="X:\\ or /mnt/mypool">
    <p class="hint">Windows: a free drive letter like <code>X:</code> or an empty folder.<br>
    Linux/macOS: an empty directory such as <code>/mnt/pool</code>.<br>
    Set a permanent one in <b>Settings</b>.</p>`;
  const browse = el("button", null, "📁 Browse"); browse.style.marginTop = "6px";
  browse.onclick = () => folderPicker(p => { form.querySelector(".mt").value = p; });
  form.appendChild(browse);
  showModal(`Mount ${pool.name}`, form, async () => {
    const target = form.querySelector(".mt").value.trim();
    if (!target) return "Enter a mount location.";
    const ok = await op("/api/pool/mount?pool=" + pool.id + "&target=" + encodeURIComponent(target));
    return ok ? null : "Mount failed.";
  }, "Mount");
}

// Mounting at boot: what the service does now, a button that changes it, and the command that does the same.
async function bootDialog(pool) {
  const body = el("div", "boot");
  infoModal(`Mount at boot — ${pool.name}`, body);

  async function show(message, command) {
    const j = await fetch("/api/pool/boot?pool=" + pool.id, auth).then(r => r.json()).catch(() => ({ error: "the manager service does not answer" }));
    if (!j.ok) { body.innerHTML = `<p class="err">${esc(j.error || "")}</p>`; return; }
    const b = j.result;
    const state = !b.installed ? "Not set up. The pool is mounted only when somebody mounts it."
      : b.failing ? "Set up, but the pool does not come up. The reason is in the system's log:"
      : b.running ? "Set up and running: the pool is mounted for all users of this machine."
      : b.enabled ? "Set up: the pool is mounted at the next boot." : "Set up, but not started at boot.";
    body.innerHTML = `
      <p class="bootstate" role="status"><span class="badge ${b.failing ? "warn" : b.running ? "ok" : "info"}">${b.failing ? "fails" : b.running ? "running" : b.installed ? "waiting" : "off"}</span> ${esc(state)}</p>
      ${b.failing ? `<pre>journalctl -u ${esc(b.unit)}</pre>` : ""}
      ${b.outdated ? '<p class="warnings">⚠ The settings were changed since. The service uses them once it is set up again, which unmounts the pool for a moment.</p>' : ""}
      ${b.target ? `<p class="hint">Mount location: <code>${esc(b.target)}</code></p>` : '<p class="warnings">⚠ The pool has no mount location. Set one in its settings first.</p>'}
      ${b.secrets ? '<p class="hint">The service runs as root and cannot read your stored passwords: store those of the remote members with <code>sudo dbmount credential-set</code> too.</p>' : ""}
      ${message ? `<p class="err">${esc(message)}</p>` : ""}
      ${command ? `<p>Run this in a terminal instead:</p><pre class="bootcommand">${esc(command)}</pre>` : ""}
      <div class="row bootactions"></div>`;
    const actions = body.querySelector(".bootactions");
    const add = (label, cls, enabled) => {
      const button = el("button", cls, label);
      button.onclick = async () => {
        for (const other of actions.children) other.disabled = true;
        button.textContent = "Waiting for the administrator's password…";
        const r = await awaitJob(await post("/api/pool/boot?pool=" + pool.id, { enabled }));
        await show(r.ok ? "" : r.error || "failed", r.ok ? "" : r.command || "");
      };
      actions.appendChild(button);
    };
    if (b.target && (!b.installed || !b.enabled || b.outdated))
      add(b.installed ? "Set up again" : "Mount at every boot", "primary", true);
    if (b.installed)
      add("Stop and remove", "danger", false);
  }

  await show();
}

async function post(url, body) {
  // one silent retry through a transient gap (e.g. the daemon restarting on its stable port):
  // a network-level "Failed to fetch" is retried after a short pause before it ever surfaces
  for (let attempt = 0; attempt < 2; attempt++) {
    try {
      const opts = { method: "POST", headers: { ...auth.headers } };
      if (body !== undefined) { opts.headers["Content-Type"] = "application/json"; opts.body = JSON.stringify(body); }
      const r = await fetch(url, opts);
      return await r.json().catch(() => ({ ok: r.ok }));
    } catch (e) {
      if (attempt === 0) { await new Promise(res => setTimeout(res, 1200)); continue; }
      return { ok: false, error: "the manager service is momentarily unavailable — please retry" };
    }
  }
}

// A long operation (deep scan, fix, restore) answers immediately with a job ticket instead of
// holding the request open for its whole run. This polls the job to completion and returns the
// SAME envelope the operation would have returned inline, so callers stay unchanged. onTick gets
// the elapsed seconds so a dialog can show that work is still happening rather than a dead spinner.
async function awaitJob(started, onTick) {
  if (!started.ok || !started.result || !started.result.jobId)
    return started; // ran inline (a quick scan) or failed outright — nothing to poll

  const id = started.result.jobId;
  for (;;) {
    await new Promise(res => setTimeout(res, 700));
    const j = await post("/api/job?id=" + encodeURIComponent(id));
    if (!j.ok)
      return j; // the job expired or the daemon forgot it — surface the error
    if (j.result.state === "done")
      return j.result.completed;
    // onTick gets the worker's own latest line as well as the elapsed time, so a long operation
    // reports what it is DOING rather than only that it is still going
    if (onTick)
      onTick(j.result.runningSeconds || 0, j.result.progress || "", j.result.cancelling === true, j.result);
  }
}

async function cancelJob(id) {
  return await post("/api/job/cancel?id=" + encodeURIComponent(id));
}

// Runs a long operation with a live modal: elapsed time, the worker's own progress line, and a
// Cancel that actually stops it (the work runs out of process, so cancelling kills that process
// rather than the manager). Returns the operation's normal envelope.
async function runJobWithProgress(title, what, started) {
  if (!started.ok || !started.result || !started.result.jobId)
    return started; // ran inline or failed outright

  const body = el("div");
  const line = el("p", "hint", what);
  const detail = el("p", "hint", "Starting…");
  body.append(line, detail);

  const overlay = el("div", "overlay");
  const modal = el("div", "modal");
  const actions = el("div", "modal-actions");
  // only offer Cancel where stopping is actually possible: a system installer part-way through,
  // or an operation handed to the pool's own mount process, cannot be called back — and a button
  // that silently does nothing is worse than no button
  if (started.result.cancellable !== false) {
    const cancel = el("button", "danger", "Cancel");
    cancel.onclick = async () => {
      cancel.disabled = true;
      cancel.textContent = "Cancelling…";
      const c = await cancelJob(started.result.jobId);
      if (!c.ok) { cancel.textContent = "Cancel"; cancel.disabled = false; alert(c.error || "could not cancel"); }
    };
    actions.appendChild(cancel);
  } else
    actions.appendChild(el("span", "hint", "This operation cannot be stopped once it has started."));
  modal.append(el("h2", null, esc(title)), body, actions);
  overlay.appendChild(modal);
  document.getElementById("modal-root").appendChild(overlay);

  // A bar only appears once the operation KNOWS its denominator. A scan spends its first moments
  // walking the pool to find out how much there is, and a bar that filled during that walk and then
  // reset would be a lie about progress rather than a report of it.
  const bar = el("div", "progress-bar");
  const fill = el("div", "progress-fill");
  bar.appendChild(fill);
  bar.style.display = "none";
  body.appendChild(bar);

  try {
    return await awaitJob(started, (secs, progress, cancelling, result) => {
      const total = (result && result.total) || 0;
      const done = (result && result.completed) || 0;
      if (total > 0) {
        bar.style.display = "";
        fill.style.width = `${Math.min(100, Math.round((done / total) * 100))}%`;
      }

      if (cancelling) {
        detail.textContent = `Cancelling — ${secs}s elapsed…`;
        return;
      }

      // "1,204 of 18,932 — Photos/2019/DSC_0043.NEF" says far more than a spinner: how far in, how
      // much is left, and whether it is moving at all
      const item = (result && result.item) || "";
      detail.textContent = total > 0
        ? `${done.toLocaleString()} of ${total.toLocaleString()}${item ? " — " + item : ""} (${secs}s)`
        : (progress ? `${progress} (${secs}s)` : `Still working — ${secs}s elapsed.`);
    });
  } finally {
    closeModal();
  }
}

async function op(url, body) {
  const j = await post(url, body);
  if (!j.ok) {
    if (j.needsPrereq && j.installable && confirm(`${j.error}\n\nInstall ${j.driver} now?`))
      await installDriver();
    else if (j.conflict)
      conflictDialog(j.conflict, url, body);
    else
      alert("Failed: " + (j.error || ""));
  }
  return j.ok;
}

// A member folder is claimed by another (often orphaned/invisible) pool — offer to restore that
// pool from the copy it left behind, or take the folder over for the pool we were creating.
function conflictDialog(conflict, retryUrl, retryBody) {
  const body = el("div");
  body.innerHTML = `<p>The folder <b>${esc(conflict.path)}</b> already belongs to another pool
    (<code>${esc(conflict.poolId)}</code>).${conflict.registered ? " It's already in your pool list." : ""}</p>
    <p>${conflict.restorable
      ? "You can restore that pool from the manifest copy still in the folder, or take the folder over for this pool."
      : "Its manifest copy is gone, so it can't be restored — you can take the folder over for this pool."}</p>`;
  const err = el("div", "err");
  const actions = el("div", "modal-actions");
  const cancel = el("button", null, "Cancel"); cancel.onclick = closeModal;
  actions.appendChild(cancel);
  if (conflict.restorable && !conflict.registered) {
    const rec = el("button", "primary", "Restore old pool");
    rec.onclick = async () => { if (await op("/api/pool/recover", { path: conflict.path })) closeModal(); else err.textContent = "Restore failed."; };
    actions.appendChild(rec);
  }
  const take = el("button", conflict.restorable ? "danger" : "primary", "Use this folder anyway");
  take.onclick = async () => {
    const ok = retryUrl.includes("/pool/create")
      ? await op(retryUrl, { ...retryBody, takeOver: true })
      : await op(retryUrl + (retryUrl.includes("?") ? "&" : "?") + "takeover=true", retryBody);
    if (ok) closeModal(); else err.textContent = "Could not take over the folder.";
  };
  actions.appendChild(take);
  const root = document.getElementById("modal-root");
  const overlay = el("div", "overlay");
  const modal = el("div", "modal");
  modal.append(el("h2", null, "Folder already in use"), body, err, actions);
  overlay.appendChild(modal);
  overlay.onclick = e => { if (e.target === overlay) closeModal(); };
  root.innerHTML = ""; root.appendChild(overlay);
}

async function installDriver() {
  const banner = document.getElementById("prereq");
  if (banner) banner.textContent = "Installing driver… (accept any prompt that appears)";
  try {
    // downloading, signature-verifying and running the installer takes minutes — a job, so the
    // page stays live and the progress is visible
    const j = await runJobWithProgress("Installing driver", "Downloading and verifying the installer…",
      await post("/api/prereqs/install"));
    alert(j.ok ? (j.result || "Installed.") : "Install failed: " + (j.error || ""));
  } catch (e) { alert("Install failed: " + e); }
  checkPrereqs();
}

async function checkPrereqs() {
  const banner = document.getElementById("prereq");
  if (!banner) return;
  try {
    const s = await fetch("/api/prereqs", auth).then(r => r.json());
    if (s.ok && !s.needsElevation) { banner.hidden = true; return; }
    banner.hidden = false;
    banner.innerHTML = "";
    const msg = el("span", null, s.ok
      ? "⚠ Mounting needs administrator rights — accepting the prompt when you click Mount is enough."
      : "⚠ " + s.detail + " Mounting won't work until it's installed.");
    banner.appendChild(msg);
    if (!s.ok && s.installable) {
      const b = el("button", "primary small", "Install " + s.driver);
      b.style.marginLeft = "12px";
      b.onclick = installDriver;
      banner.appendChild(b);
    }
  } catch (_) { banner.hidden = true; }
}

function render(data) {
  const container = document.getElementById("pools");
  const pools = data.pools || [];
  frameStamp = data.stampUtc || "";
  const empty = document.getElementById("empty");
  if (!empty._none) empty._none = empty.innerHTML;
  const says = data.looking ? "Looking for pools on this machine's drives…" : empty._none; // not "none" before the drives were asked
  if (empty.innerHTML !== says) empty.innerHTML = says;
  empty.hidden = pools.length > 0;
  const seen = new Set();
  for (const pool of pools) {
    seen.add(pool.id);
    const h = history.get(pool.id) || [];
    if (pool.metrics) { h.push(pool.metrics.cacheHitRate || 0); while (h.length > HIST) h.shift(); history.set(pool.id, h); }
    const existing = container.querySelector(`.card[data-id="${pool.id}"]`);
    if (existing) patchCard(existing, pool); else container.appendChild(card(pool));
  }
  container.querySelectorAll(".card").forEach(c => { if (!seen.has(c.dataset.id)) { flowState.delete(c.dataset.id); c.remove(); } });
  fx.sample(pools);
  overview.frame(pools);
  analysis.frame(pools);
  alarms.frame(pools);
}

// ---- what the views beside the pool cards share -----------------------------------------------
const count = n => Number(n).toLocaleString();
const files = n => `${count(n)} ${n === 1 ? "file" : "files"}`;
const sum = s => `${files(s.files)}, ${fmtBytes(s.bytes)}`;
const day = d => new Date(d).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });
const moment = d => new Date(d).toLocaleString(undefined, { day: "numeric", month: "short", year: "numeric", hour: "2-digit", minute: "2-digit" });
const mark = (cls, sign) => `<i class="ov-mark ${cls}" aria-hidden="true">${sign}</i>`;
const button = (act, text, value) => `<button class="small" data-act="${act}"${value == null ? "" : ` data-value="${esc(value)}"`}>${text}</button>`;

// a panel is replaced only when it says something else, and the button in use keeps the focus
function paint(panel, content) {
  if (panel._html === content)
    return;

  const held = panel.contains(document.activeElement) ? document.activeElement.dataset : null;
  const [act, value] = held ? [held.act, held.value] : [];
  panel.innerHTML = panel._html = content;
  if (act)
    [...panel.querySelectorAll("button")].find(b => b.dataset.act === act && b.dataset.value === value)?.focus();
}

async function askJson(url, options) {
  try { return await (await fetch(url, options || auth)).json(); }
  catch { return { ok: false, error: "the manager service does not answer" }; }
}

// an old answer stays, marked as such, rather than giving way to nothing
function markStale(panel, error) {
  let failed = panel.querySelector(":scope > .ov-failed");
  if (error == null) { failed?.remove(); return; }
  if (!failed) panel.append(failed = el("p", "ov-failed"));
  failed.textContent = `Not up to date: ${error}`;
}

// a change of the log in words; also beside its mark in the charts
function changeText(c) {
  const member = c.member ? `<b>${esc(c.member)}</b>` : "a member", what = `<b>${esc(c.what)}</b>`, now = esc(c.new);
  const values = c.old == null && c.new == null ? "" : c.old == null ? `: set to ${now}` : c.new == null ? `: removed, was ${esc(c.old)}` : `: ${esc(c.old)} → ${now}`;
  switch (c.kind) {
    case "poolCreated": return "Pool created";
    case "poolImported": return "Pool imported";
    case "poolAdopted": return "Pool adopted";
    case "poolRecovered": return "Pool recovered from its members";
    case "poolForgotten": return "Pool forgotten by this machine";
    case "setting": return `${c.member ? member + ", " : ""}${what}${values}`;
    case "role": return `${member}, role${values}`;
    case "limit": return `${member}, limit ${what}${values}`;
    case "memberAdded": return `${member} added: ${now}`;
    case "memberRemoved": return `${member} removed, was ${esc(c.old)}`;
    case "memberReplaced": return `${member} replaced${values}`;
    case "memberLost": return `${member} lost`;
    case "memberReturned": return `${member} returned`;
    case "mounted": return `Mounted at ${now}`;
    case "unmounted": return `Unmounted from ${esc(c.old)}`;
    case "stopped": return "Stopped without an unmount";
    case "repaired": return `Repair: ${now}${c.what ? ` (${esc(c.what)})` : ""}`;
    case "repairFailed": return `Repair failed: ${now}${c.what ? ` (${esc(c.what)})` : ""}`;
    case "snapshotTaken": return `Snapshot ${what} taken`;
    case "snapshotDeleted": return `Snapshot ${what} deleted`;
    case "binEmptied": return `Recycle bin emptied: ${now}`;
    default: return `${esc(c.kind)} ${esc(c.what)}${values}`;
  }
}

// a plain link could not carry the token without showing it in the browser's list of downloads
function saveFile(blob, name) {
  const a = el("a");
  a.href = URL.createObjectURL(blob);
  a.download = name.replace(/[^\p{L}\p{N} ._-]/gu, "_");
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 60000);
}

const views = {}; // name in the address -> what to do when it is opened; the cards need nothing
function showView() {
  const here = ["overview", "analysis", "alarms"].find(v => location.hash === "#" + v) || "pools";
  for (const v of ["pools", "overview", "analysis", "alarms"]) {
    document.getElementById(v).hidden = v !== here;
    const link = document.getElementById("nav-" + v);
    if (v === here) link.setAttribute("aria-current", "page"); else link.removeAttribute("aria-current");
  }
  views[here]?.();
}
addEventListener("hashchange", showView);

// ---- administrator's overview (FR-UI-PROTECT, FR-UI-LOSS, FR-UI-TREND, FR-UI-FORECAST) --------
// One panel per pool that says first whether anything has to be done. It moves over minutes, not
// seconds, so it is asked for every half minute while it is shown, and at once when a pool changes.
const overview = (() => {
  const EVERY_MS = 30000;
  const box = document.getElementById("overview");
  let pools = [], seen = "", due = 0, asking = false;

  const VERDICTS = {
    good:     ["ok",   "✓", "Nothing to do"],
    unknown:  ["info", "?", "Nothing to do as far as is known"],
    warning:  ["warn", "!", "Needs attention"],
    critical: ["bad",  "✕", "Act now"],
  };
  const LEVELS = { critical: ["bad", "✕", "Critical"], warning: ["warn", "!", "Warning"], unknown: ["info", "?", "Not known"] };
  const METRICS = { reallocatedSectors: "reallocated sectors", pendingSectors: "pending sectors", mediaErrors: "media errors", sparePercent: "spare blocks", temperature: "mean temperature", latencyMs: "median response time" };

  function duration(s) {
    if (s < 60) return "less than a minute";
    const m = Math.ceil(s / 60), h = Math.floor(m / 60), d = Math.floor(h / 24);
    return d > 0 ? `${d} d ${h % 24} h` : h > 0 ? `${h} h ${m % 60} min` : `${m} min`;
  }

  function attentionText(a) {
    const disk = `<b>${esc(a.disk)}</b>`, why = a.detail ? ` — ${esc(a.detail)}` : "";
    switch (a.what) {
      case "unreachable": return `${files(a.count)} (${fmtBytes(a.bytes)}) without a copy in reach ${button("files", "Show")}`;
      case "tooFew": return `${files(a.count)} (${fmtBytes(a.bytes)}) with too few copies ${button("files", "Show")} ${button("repair", "Repair now")}`;
      case "offline": return `${disk} is not connected. Missing copies are restored when it returns, at the next mount or on request, not by themselves.`;
      case "failing": return `${disk} is failing${why}. Get the data off it.`;
      case "degraded": return `${disk} is degraded${why}`;
      case "getsWorse": return `${disk} gets worse, see below`;
      case "healthUnknown": return `Whether ${disk} gets worse${why}`;
      case "neverCounted": return "Whether every file has its copies: they were not counted yet. That happens a minute after the pool is mounted.";
      case "full": return `Room for ${fmtBytes(a.bytes)} of files is left`;
      case "nearlyFull": return `Room for ${fmtBytes(a.bytes)} of files is left${a.date ? `, full about ${day(a.date)}` : ""}`;
      default: return esc(a.what);
    }
  }

  function protectionTile(o) {
    const p = o.protection;
    if (!p)
      return `<section class="ov-tile"><h3>Files protected</h3><p class="ov-hero">Not known</p><p>The copies were not counted yet.</p></section>`;

    const parts = [["ok", "✓", "protected", p.whole], ["warn", "!", "too few copies", p.tooFew], ["bad", "✕", "no copy in reach", p.unreachable], ["info", "…", "being written", p.beingWritten]];
    const settled = p.whole.files + p.tooFew.files + p.unreachable.files;
    const all = settled + p.beingWritten.files;
    // never rounded up: "100%" is a promise
    const share = settled === 0 ? null : Math.floor(p.whole.files / settled * 1000) / 10;
    return `<section class="ov-tile"><h3>Files protected</h3>
      <p class="ov-hero">${all === 0 ? "No files" : share == null ? "Being written" : share.toLocaleString() + "%"}</p>
      ${all === 0 ? "" : `<div class="ov-bar" aria-hidden="true">${parts.filter(x => x[3].files > 0).map(([cls,, what, s]) =>
        `<span class="${cls}" style="flex-grow:${s.files / all}" title="${what}: ${sum(s)}"></span>`).join("")}</div>`}
      <ul class="ov-key">${parts.filter(x => x[2] === "protected" || x[3].files > 0).map(([cls, sign, what, s]) => `<li>${mark(cls, sign)}<span>${what}</span><b>${sum(s)}</b></li>`).join("")}</ul>
      <p class="ov-note">Counted ${moment(p.countedUtc)}${o.mounted ? "" : ", before the pool was unmounted"}</p></section>`;
  }

  const WHY_NO_DATE = {
    spaceUnknown: () => "The disks do not say how much room they have.",
    tooFewDays: f => `A forecast needs ${f.neededDays} days of measurements; there ${f.measuredDays === 1 ? "is" : "are"} ${f.measuredDays}.`,
    notGrowing: () => "The pool did not grow in the last four weeks.",
    beyondFiveYears: () => "At the pace of the last four weeks it lasts for more than five years.",
  };

  function forecastTile(f) {
    const range = f.earliest && f.latest && day(f.earliest) === day(f.latest) ? ""
      : `<p>Earliest ${day(f.earliest)}, ${f.latest ? "latest " + day(f.latest) : "latest open: some weeks did not grow"}</p>`;
    const now = f.full && f.room === 0;
    return `<section class="ov-tile"><h3>Pool full</h3>
      <p class="ov-hero">${now ? "Full" : f.full ? day(f.full) : "No date"}</p>
      ${now ? "<p>A new file no longer gets all its copies.</p>" : f.full ? range : `<p>${WHY_NO_DATE[f.why](f)}</p>`}
      <ul class="ov-key">
        <li><span>room for files, ${f.copies === 1 ? "one copy each" : f.copies + " copies each"}</span><b>${fmtBytes(f.room)}</b></li>
        ${f.full && !now ? `<li><span>growth per day</span><b>${fmtBytes(f.growthPerDay)}</b></li><li><span>measured</span><b>${f.measuredDays} of 28 days</b></li>` : ""}
      </ul>
      ${f.approximate ? '<p class="ov-note">Approximate: some folders have another number of copies.</p>' : ""}</section>`;
  }

  function trendCell(t) {
    const value = (m, v) => m === "temperature" ? `${v.toFixed(0)} °C` : m === "sparePercent" ? `${v}%` : m === "latencyMs" ? (v > 1024 ? "over 1024 ms" : `up to ${v} ms`) : count(v);
    const worn = t.wornOut ? `<div>worn out about ${day(t.wornOut)}</div>` : "";
    if (t.state === "worse")
      return `${mark("warn", "!")}gets worse${t.reasons.map(r => `<div>${METRICS[r.metric] || esc(r.metric)}: ${value(r.metric, r.from)} → ${value(r.metric, r.to)}</div>`).join("")}${worn}`;

    return t.state === "steady" ? `${mark("ok", "✓")}steady${worn}` : `${mark("info", "?")}not known${t.detail ? `<div>${esc(t.detail)}</div>` : ""}${worn}`;
  }

  function repairCell(l) {
    if (l.toCopy.files === 0) return "nothing to copy";
    const what = `${fmtBytes(l.toCopy.bytes)} in ${count(l.toCopy.files)} ${l.toCopy.files === 1 ? "copy" : "copies"}`;
    if (l.noOtherDisk) return `${mark("warn", "!")}${what}<div>no other disk to put them on</div>`;
    if (l.withoutRoom > 0) return `${mark("warn", "!")}${what}<div>${fmtBytes(l.withoutRoom)} of it without room</div>`;
    return `${what}, fits<div>${l.secondsAtLeast == null ? "time not known: no speed measured" : "takes at least " + duration(l.secondsAtLeast)}</div>`;
  }

  function diskRow(d) {
    const name = d.members.map(m => esc(m.name)).join(", ");
    const l = d.loss;
    const cells = l
      ? `<td data-label="Files lost">${l.lost.files === 0 ? "none" : `${mark("bad", "✕")}${sum(l.lost)} ${button("lost", "Show", d.id)}`}</td>
         <td data-label="Left on one disk">${l.leftOnOneDisk.files === 0 ? "none" : sum(l.leftOnOneDisk)}</td>
         <td data-label="Repair">${repairCell(l)}</td>`
      : `<td colspan="3" data-label="If it fails">${d.members.some(m => m.online) ? "not known until the copies are counted" : "not connected"}</td>`;
    return `<tr><th scope="row">${name}</th><td data-label="Trend">${trendCell(d.trend)}</td>${cells}</tr>`;
  }

  function html(pool, o) {
    const [cls, sign, says] = VERDICTS[o.verdict];
    return `<header><h2>${esc(pool.name)}</h2><span class="ov-verdict">${mark(cls, sign)}${says}</span>
        ${o.mounted ? button("count", "Count copies now") : '<span class="badge info">not mounted</span>'}</header>
      ${o.attention.length ? `<ul class="ov-todo">${o.attention.map(a => {
        const [c, s, level] = LEVELS[a.level];
        return `<li>${mark(c, s)}<span class="ov-level">${level}</span><span>${attentionText(a)}</span></li>`;
      }).join("")}</ul>` : ""}
      <div class="ov-tiles">${protectionTile(o)}${forecastTile(o.forecast)}</div>
      <h3>If this disk fails</h3>
      <table class="ov-disks"><thead><tr><th scope="col">Disk</th><th scope="col">Trend</th><th scope="col">Files lost</th><th scope="col">Left on one disk</th><th scope="col">Repair</th></tr></thead>
        <tbody>${o.disks.map(diskRow).join("")}</tbody></table>`;
  }

  async function ask(pool) {
    let panel = [...box.children].find(p => p.dataset.id === pool.id);
    if (!panel) {
      panel = el("article", "ov");
      panel.dataset.id = pool.id;
      panel.onclick = e => { const b = e.target.closest("button[data-act]"); if (b) press(pool, b); };
      paint(panel, `<header><h2>${esc(pool.name)}</h2><span class="ov-verdict">Reading…</span></header>`);
      box.appendChild(panel);
    }

    const answer = await askJson("/api/pool/overview?pool=" + pool.id);
    markStale(panel, answer.ok ? null : answer.error || "no answer");
    if (answer.ok)
      paint(panel, html(pool, answer.result));
  }

  async function refresh() {
    if (asking || box.hidden || document.hidden)
      return;

    asking = true;
    due = Date.now() + EVERY_MS;
    try {
      for (const panel of [...box.children]) if (!pools.some(p => p.id === panel.dataset.id)) panel.remove();
      await Promise.all(pools.map(ask));
    } finally { asking = false; }
  }

  async function press(pool, b) {
    const { act, value } = b.dataset;
    if (act === "files" || act === "lost") {
      await namesDialog(pool, act === "lost" ? value : null, b.closest("tr")?.querySelector("th").textContent);
      return;
    }

    b.disabled = true;
    const done = act === "count"
      ? await awaitJob(await post("/api/pool/overview/count?pool=" + pool.id))
      : await runJobWithProgress("Repairing", `Restoring missing copies in ${esc(pool.name)}…`, await post("/api/restore?pool=" + pool.id));
    if (done.ok && act === "repair" && pools.find(p => p.id === pool.id)?.mounted)
      await awaitJob(await post("/api/pool/overview/count?pool=" + pool.id));
    b.disabled = false;
    if (!done.ok) alert("Failed: " + (done.error || ""));
    await refresh();
  }

  async function namesDialog(pool, disk, diskName) {
    const body = el("div");
    infoModal(disk == null ? `Files with too few copies — ${pool.name}` : `Files only on ${diskName} — ${pool.name}`, body, true);
    const j = await askJson(`/api/pool/overview/files?pool=${pool.id}${disk == null ? "" : "&disk=" + encodeURIComponent(disk)}`);
    if (!j.ok) { body.innerHTML = `<p class="hint">${esc(j.error)}</p>`; return; }
    const r = j.result;
    body.innerHTML = `<p class="hint">As counted ${moment(r.countedUtc)}</p>
      <div class="ov-names" tabindex="0" role="region" aria-label="Files"><table><thead><tr><th scope="col">File</th><th scope="col">Size</th><th scope="col">Copies in reach</th></tr></thead><tbody>${
        r.files.map(f => `<tr><td>${esc(f.path)}</td><td>${fmtBytes(f.bytes)}</td><td>${f.copies} of ${f.asked}</td></tr>`).join("")}</tbody></table></div>
      ${r.others > 0 ? `<p class="hint">and ${files(r.others)} more, not listed by name</p>` : ""}`;
  }

  views.overview = refresh;
  document.addEventListener("visibilitychange", () => { if (Date.now() >= due) refresh(); });
  setInterval(() => { if (Date.now() >= due) refresh(); }, 1000);
  return {
    frame(now) {
      pools = now;
      const key = JSON.stringify(now.map(p => [p.id, p.name, !!p.mounted, (p.members || []).map(m => [m.id, m.online, m.state])]));
      if (key === seen) return;
      seen = key;
      due = 0;
      refresh();
    },
  };
})();

// ---- analysis: values over time, disks compared, export (FR-UI-CHARTS, -COMPARE, -BOTTLENECK, -EXPORT) ----
// One answer of the daemon holds all lines of a period over the same times, so a position means the same
// moment in every chart, and a chart, its table and its CSV are three views of the same rows.
const analysis = (() => {
  const EVERY_MS = 15000, HOUR = 3600, DAY = 24 * HOUR, POINTS = 400;
  const box = document.getElementById("analysis");
  const RANGES = [["1 hour", HOUR], ["6 hours", 6 * HOUR], ["1 day", DAY], ["7 days", 7 * DAY], ["30 days", 30 * DAY], ["1 year", 365 * DAY], ["All", 0]];

  const percent = v => `${+v.toFixed(1)}%`;
  const number = v => v >= 100 ? count(Math.round(v)) : String(+v.toPrecision(2));
  const OPEN_CLASS = 2048; // stands for everything over 1024 ms
  const upTo = v => v >= OPEN_CLASS ? "over 1024 ms" : `up to ${v} ms`;
  // line: [name in the answer, name on the page, style, unit in the CSV if it is another one]
  const CHARTS = {
    throughput:  { title: "Throughput", unit: "bytes/s", lines: [["readRate", "Read", "one"], ["writeRate", "Written", "two"]], show: v => (v < 1 ? "0 B" : fmtBytes(v)) + "/s", base: 1024 },
    response:    { title: "Response time", unit: "ms", csvUnit: `ms, upper bound, ${OPEN_CLASS} = over 1024`, lines: [["median", "Median", "one"], ["percentile95", "95th percentile", "one dashed"]], show: upTo, log: true },
    operations:  { title: "Operations", unit: "1/s", lines: [["operations", "Operations", "one"]], show: v => number(v) + "/s" },
    hits:        { title: "Cache hits", unit: "%", lines: [["cacheHits", "Cache hits", "one"]], show: percent, full: 100 },
    load:        { title: "Operations under way", unit: "on average", lines: [["underWay", "Worked on", "one"], ["heldBack", "Held back by a limit", "two dashed"]], show: number },
    temperature: { title: "Temperature", unit: "°C", lines: [["temperature", "Temperature", "one"]], show: v => `${+v.toFixed(1)} °C`, floating: true },
    fill:        { title: "Fill level", unit: "%", lines: [["fill", "Fill level", "one"]], show: percent, full: 100 },
  };
  const OF_POOL = ["throughput", "response", "operations", "hits", "temperature", "fill"];
  const OF_DISKS = ["throughput", "response", "operations", "load", "temperature", "fill"];

  const MARKS = { lost: ["bad", "✕", "disk lost or repair failed"], back: ["ok", "✓", "disk back or repaired"], changed: ["info", "•", "something changed"] };
  const markOf = kind => ["memberLost", "repairFailed"].includes(kind) ? "lost" : ["memberReturned", "repaired"].includes(kind) ? "back" : "changed";

  let pools = [], chosen = null, range = DAY, end = null, compared = "throughput";
  let data = null, due = 0, asked = 0, busy = false, charts = [];

  const now = () => Math.floor((Date.parse(frameStamp) || Date.now()) / 1000);
  const utc = t => new Date(t * 1000).toISOString().replace(".000Z", "Z");
  const pool = () => pools.find(p => p.id === chosen);

  // ---- scales ----
  function linear(top, base) {
    const unit = base ? base ** Math.max(0, Math.floor(Math.log(Math.max(top, 1)) / Math.log(base))) : 1;
    const raw = (top / unit || 1) / 3, power = 10 ** Math.floor(Math.log10(raw));
    const step = [1, 2, 5, 10].find(s => s * power >= raw) * power * unit;
    const ticks = [];
    for (let i = 0; i * step < top + step * 0.999; ++i) ticks.push(i * step);
    return ticks.length > 1 ? ticks : [0, step];
  }

  // the same for all charts that are compared
  function scaleOf(spec, subjects) {
    let low = Infinity, high = -Infinity;
    for (const lines of subjects)
      for (const [key] of spec.lines)
        for (const values of [lines[key]?.mean, lines[key]?.lowest, lines[key]?.highest])
          for (const v of values || []) if (v != null) { low = Math.min(low, v); high = Math.max(high, v); }
    if (low > high) return null;

    let ticks, place = v => v;
    if (spec.log) {
      place = Math.log2;
      const from = Math.floor(place(low)), to = Math.max(from + 1, Math.ceil(place(high))), step = Math.ceil((to - from) / 4);
      ticks = [];
      for (let e = from; e < to + step; e += step) ticks.push(2 ** e);
    } else if (spec.full) ticks = [0, 25, 50, 75, 100];
    else if (spec.floating) {
      const step = [1, 2, 5, 10].find(s => (high - low) / s <= 4) || 20;
      ticks = [];
      for (let v = Math.floor(low / step) * step; v < high + step; v += step) ticks.push(v);
      if (ticks.length < 2) ticks.push(ticks[0] + step);
    } else ticks = linear(high, spec.base);

    const [a, b] = [place(ticks[0]), place(ticks[ticks.length - 1])];
    return { ticks, at: v => (place(Math.max(v, spec.log ? ticks[0] : v)) - a) / (b - a) };
  }

  function timeTicks(from, to, most) {
    const span = to - from, ticks = [];
    const text = (t, options) => ticks.push([t, new Date(t * 1000).toLocaleString(undefined, options)]);
    if (span > 120 * DAY) {
      const every = [1, 2, 3, 6, 12, 24].find(m => span / (m * 30.4 * DAY) <= most) || 60;
      const d = new Date(from * 1000);
      for (let m = Math.ceil((d.getFullYear() * 12 + d.getMonth() + 1) / every) * every; ; m += every) {
        const t = new Date(Math.floor(m / 12), m % 12, 1).getTime() / 1000;
        if (t > to) return ticks;
        text(t, { month: "short", year: "numeric" });
      }
    }

    const every = [300, 600, 900, 1800, HOUR, 2 * HOUR, 3 * HOUR, 6 * HOUR, 12 * HOUR, DAY, 2 * DAY, 5 * DAY, 10 * DAY, 20 * DAY, 30 * DAY].find(s => span / s <= most) || 40 * DAY;
    const shift = new Date(from * 1000).getTimezoneOffset() * 60; // ticks at full hours and midnights of this place
    for (let t = Math.ceil((from - shift) / every) * every + shift; t <= to; t += every) {
      const d = new Date(t * 1000);
      if (every >= DAY || (span > DAY && d.getHours() === 0 && d.getMinutes() === 0)) text(t, { day: "numeric", month: "short" });
      else text(t, { hour: "2-digit", minute: "2-digit" });
    }
    return ticks;
  }

  // ---- one chart ----
  function chart(kind, name, actions) {
    const spec = CHARTS[kind], root = el("section", "an-chart");
    root.innerHTML = `<header><h3>${name == null ? spec.title : esc(name)}${kind === "temperature" && name == null ? ", hottest disk" : ""} <span>${spec.unit}</span></h3>
      ${spec.lines.length < 2 ? "" : `<span class="an-key">${spec.lines.map(([, text, style]) => `<span>${lineKey(style)}${text}</span>`).join("")}</span>`}
      ${actions ? `<span class="an-actions">${button("table", "Table")}${button("csv", "CSV")}</span>` : ""}</header>
      <div class="an-plot" tabindex="0" role="slider" aria-orientation="horizontal" aria-label="${esc(name == null ? spec.title : `${spec.title} of ${name}`)}"><svg aria-hidden="true"></svg><div class="an-tip" aria-hidden="true" hidden></div></div>`;
    const plot = root.querySelector(".an-plot"), svg = plot.querySelector("svg"), tip = root.querySelector(".an-tip");
    let lines = {}, marks = [], scale = null, x = () => 0, at = -1, left = 0, width = 0, height = 0;

    function draw(given, shownMarks, shared) {
      [lines, scale] = [given, shared];
      const { from, to, times } = data;
      [width, height] = [plot.clientWidth, plot.clientHeight];
      if (width === 0) return;
      svg.setAttribute("viewBox", `0 0 ${width} ${height}`);
      plot.setAttribute("aria-valuemin", 0);
      plot.setAttribute("aria-valuemax", Math.max(0, times.length - 1));
      const empty = !spec.lines.some(([key]) => lines[key]?.mean.some(v => v != null));
      if (!scale || empty) {
        svg.innerHTML = `<text class="none" x="${width / 2}" y="${height / 2}" text-anchor="middle">${kind === "temperature" ? "No disk reported it in this period" : kind === "response" ? "No operation in this period" : "Not measured in this period"}</text>`;
        if (!scale) { marks = []; point(-1); return; }
      }

      left = spec.base ? 66 : 54;
      const top = 14, bottom = height - 20, right = width - 10;
      x = t => left + (t - from) / (to - from) * (right - left);
      const y = v => bottom - scale.at(v) * (bottom - top), n = v => v.toFixed(1);
      const grid = scale.ticks.map(v => `<line class="grid" x1="${left}" x2="${right}" y1="${n(y(v))}" y2="${n(y(v))}"/><text x="${left - 6}" y="${n(y(v) + 4)}" text-anchor="end">${spec.log ? (v >= OPEN_CLASS ? ">1024" : v) : spec.show(v).replace("/s", "")}</text>`).join("");
      const time = timeTicks(from, to, Math.max(2, Math.floor((right - left) / 80))).filter(([t]) => x(t) > left + 14 && x(t) < right - 22)
        .map(([t, text]) => `<text x="${n(x(t))}" y="${height - 4}" text-anchor="middle">${esc(text)}</text>`).join("");

      const drawn = empty ? [`<text class="none" x="${(left + right) / 2}" y="${(top + bottom) / 2}" text-anchor="middle">${kind === "temperature" ? "It reports none" : "Nothing in this period"}</text>`] : spec.lines.map(([key, , style]) => {
        const l = lines[key];
        if (!l) return "";
        let path = "", area = "", dots = "";
        for (const [a, b] of runs(l.mean)) {
          const each = [...Array(b - a).keys()].map(i => a + i);
          if (b - a === 1) dots += `<circle class="${style}" cx="${n(x(times[a]))}" cy="${n(y(l.mean[a]))}" r="2"/>`;
          else path += "M" + each.map(i => `${n(x(times[i]))} ${n(y(l.mean[i]))}`).join("L");
          if (l.lowest && each.some(i => l.highest[i] > l.lowest[i]))
            area += "M" + [...each.map(i => `${n(x(times[i]))} ${n(y(l.highest[i]))}`), ...each.reverse().map(i => `${n(x(times[i]))} ${n(y(l.lowest[i]))}`)].join("L") + "Z";
        }
        return `<path class="spread ${style}" d="${area}"/><path class="line ${style}" d="${path}"/>${dots}`;
      });

      marks = [];
      for (const m of shownMarks) {
        const t = Date.parse(m.utc) / 1000, last = marks[marks.length - 1], what = markOf(m.kind);
        if (last && x(t) - last.x < 12) { last.all.push(m); if (what === "lost") last.what = what; }
        else marks.push({ x: x(t), what, all: [m] });
      }
      const flags = marks.map(m => `<line class="flag ${MARKS[m.what][0]}" x1="${n(m.x)}" x2="${n(m.x)}" y1="${top}" y2="${bottom}"/><text class="flag ${MARKS[m.what][0]}" x="${n(m.x)}" y="${top - 3}" text-anchor="middle">${MARKS[m.what][1]}</text>`).join("");
      svg.innerHTML = `${grid}${time}${flags}${drawn.join("")}<line class="cross" y1="${top}" y2="${bottom}" hidden/>`;
      point(at);
    }

    const near = px => marks.filter(m => Math.abs(m.x - px) < 8).flatMap(m => m.all);

    function point(i) {
      at = data && i >= 0 && i < data.times.length ? i : -1;
      const cross = svg.querySelector(".cross");
      if (cross) {
        cross.toggleAttribute("hidden", at < 0);
        if (at >= 0) { const px = x(data.times[at]); cross.setAttribute("x1", px); cross.setAttribute("x2", px); }
      }
      if (at >= 0) plot.setAttribute("aria-valuenow", at); else plot.removeAttribute("aria-valuenow");
    }

    function tell(i) {
      if (i < 0 || i >= data.times.length) { tip.hidden = true; plot.removeAttribute("aria-valuetext"); return; }
      const t = data.times[i], px = x(t), noted = near(px);
      const rows = spec.lines.map(([key, text, style]) => {
        const l = lines[key], v = l?.mean[i];
        const spread = v != null && l.lowest && l.highest[i] > l.lowest[i] ? ` <small>${spec.show(l.lowest[i])} to ${spec.show(l.highest[i])}</small>` : "";
        return `<div>${lineKey(style)}<b>${v == null ? "not known" : spec.show(v)}</b> ${text}${spread}</div>`;
      }).join("");
      tip.innerHTML = `<time>${new Date(t * 1000).toLocaleString(undefined, { day: "numeric", month: "short", year: data.to - data.from > 300 * DAY ? "numeric" : undefined, hour: "2-digit", minute: "2-digit", second: data.stepSeconds < 60 ? "2-digit" : undefined })}</time>${rows}
        ${noted.slice(0, 4).map(m => `<div class="an-noted">${mark(...MARKS[markOf(m.kind)])}<span>${changeText(m)}</span></div>`).join("")}${noted.length > 4 ? `<div>and ${count(noted.length - 4)} more changes</div>` : ""}`;
      tip.hidden = false;
      const room = width - tip.offsetWidth;
      tip.style.left = Math.max(0, Math.min(room, px < width / 2 ? px + 12 : px - 12 - tip.offsetWidth)) + "px";
      plot.setAttribute("aria-valuetext", [...tip.children].map(c => c.textContent.trim().replace(/\s+/g, " ")).join(", "));
    }

    const go = i => { for (const c of charts) { c.point(i); c.hush(); } tell(i); };
    plot.onpointermove = e => {
      if (!data?.times.length) return;
      const t = data.from + (e.clientX - plot.getBoundingClientRect().left - left) / (width - 10 - left) * (data.to - data.from);
      go(nearest(data.times, t));
    };
    plot.onpointerleave = plot.onblur = () => { if (document.activeElement !== plot || !plot.matches(":focus-visible")) go(-1); };
    plot.onfocus = () => { if (plot.matches(":focus-visible") && data?.times.length) go(at < 0 ? data.times.length - 1 : at); };
    plot.onkeydown = e => {
      const last = (data?.times.length || 0) - 1, far = Math.max(1, Math.round(last / 10)), here = at < 0 ? last : at;
      const to = { ArrowLeft: here - 1, ArrowDown: here - 1, ArrowRight: here + 1, ArrowUp: here + 1, PageDown: here - far, PageUp: here + far, Home: 0, End: last }[e.key];
      if (last < 0 || (to == null && e.key !== "Escape")) return;
      e.preventDefault();
      go(e.key === "Escape" ? -1 : Math.max(0, Math.min(last, to)));
    };
    return { root, kind, draw, point, hush: () => tell(-1), told: () => { if (!tip.hidden) tell(at); } };
  }

  const lineKey = style => `<svg class="an-line" width="18" height="8" aria-hidden="true"><path class="line ${style}" d="M0 4H18"/></svg>`;

  function* runs(values) {
    for (let a = 0; a < values.length; ++a) {
      if (values[a] == null) continue;
      let b = a;
      while (b < values.length && values[b] != null) ++b;
      yield [a, b];
      a = b;
    }
  }

  function nearest(times, t) {
    let a = 0, b = times.length - 1;
    while (b - a > 1) { const m = (a + b) >> 1; if (times[m] < t) a = m; else b = m; }
    return t - times[a] <= times[b] - t ? a : b;
  }

  // ---- what a chart shows, as rows ----
  function rowsOf(kind, subjects) {
    const spec = CHARTS[kind], columns = [];
    for (const [name, lines] of subjects)
      for (const [key, text] of spec.lines) {
        const l = lines[key], title = `${name ? name + ": " : ""}${text.toLowerCase()}`;
        columns.push([title, l?.mean]);
        if (l?.lowest) columns.push([title + ", lowest", l.lowest], [title + ", highest", l.highest]);
      }
    return { unit: spec.csvUnit || spec.unit, show: spec.show, columns };
  }

  function csvOf({ unit, columns }) {
    const field = s => /[",\r\n]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
    return [["time (UTC)", ...columns.map(([title]) => `${title} (${unit})`)].map(field).join(","),
      ...data.times.map((t, i) => [utc(t), ...columns.map(([, values]) => values?.[i] ?? "")].join(","))].join("\r\n") + "\r\n";
  }

  function tableOf({ columns, show }, title) {
    const body = el("div");
    body.innerHTML = `<div class="ov-names" tabindex="0" role="region" aria-label="Values"><table><thead><tr><th scope="col">Time</th>${columns.map(([t]) => `<th scope="col">${esc(t)}</th>`).join("")}</tr></thead><tbody>${
      data.times.map((t, i) => `<tr><td>${new Date(t * 1000).toLocaleString()}</td>${columns.map(([, v]) => `<td>${v?.[i] == null ? "" : show(v[i])}</td>`).join("")}</tr>`).reverse().join("")}</tbody></table></div>`;
    infoModal(title, body, true);
  }

  // ---- the page ----
  box.innerHTML = `<div class="an-controls">
      <label data-part="which" hidden>Pool <select id="an-pool"></select></label>
      <div role="group" aria-label="Period">${RANGES.map(([text, s]) => `<button class="small" data-range="${s}" aria-pressed="${s === range}">${text}</button>`).join("")}</div>
      <div role="group" aria-label="Move the period">${button("earlier", "← Earlier")}${button("later", "Later →")}${button("now", "Now")}</div></div>
    <article class="ov an" hidden><header><h2></h2><span class="an-period"></span></header>
      <p data-part="bottleneck"></p><p class="ov-note" data-part="marks"></p>
      <div class="an-grid" data-part="pool"></div>
      <div class="al-head"><h3>Disks compared</h3><label>Show <select id="an-compared">${OF_DISKS.map(k => `<option value="${k}">${CHARTS[k].title}</option>`).join("")}</select></label>
        <span class="an-actions">${button("table", "Table")}${button("csv", "CSV")}</span></div>
      <div class="an-grid small" data-part="disks"></div></article>`;
  const part = name => box.querySelector(`[data-part="${name}"]`), panel = box.querySelector(".an"), which = box.querySelector("#an-pool");
  const ofPool = OF_POOL.map(kind => chart(kind, null, true));
  part("pool").append(...ofPool.map(c => c.root));
  let ofDisks = [], shape = "";

  const nameOf = m => m.former ? `${m.name} (no longer in the pool)` : m.name;

  function bottleneckText(b) {
    const each = b.members.map(id => `<b>${esc(data.members.find(m => m.id === id)?.name ?? id)}</b>`).join(", ");
    const names = b.members.length > 1 ? `the disk that holds ${each}` : each;
    switch (b.kind) {
      case "disk": return `${mark("warn", "!")}The pool waits for ${names}: ${Math.round(b.share * 100)}% of all operations under way were on it, ${number(b.underWay)} at a time on average.`;
      case "limit": return `${mark("warn", "!")}The limit set for ${names} holds the pool back: ${number(b.heldBack)} operations waited for it on average, ${number(b.underWay)} were being worked on.`;
      case "none": return `${mark("ok", "✓")}No disk held the pool back in this period.`;
      default: return `${mark("info", "?")}Whether a disk held the pool back is not known: that was not measured in this period.`;
    }
  }

  function draw() {
    if (!data || box.hidden) return;
    const kinds = [...new Set(data.marks.map(m => markOf(m.kind)))];
    paint(part("bottleneck"), bottleneckText(data.bottleneck));
    paint(part("marks"), kinds.length === 0 ? "" : `In the charts: ${Object.keys(MARKS).filter(k => kinds.includes(k)).map(k => `${mark(...MARKS[k])}${MARKS[k][2]}`).join(" ")}${data.moreMarks ? " (the newest 1,000)" : ""}`);
    for (const c of ofPool) c.draw(data.pool, data.marks, scaleOf(CHARTS[c.kind], [data.pool]));

    const wanted = JSON.stringify([compared, data.members.map(m => [m.id, nameOf(m)])]);
    if (wanted !== shape) {
      shape = wanted;
      ofDisks = data.members.map(m => chart(compared, nameOf(m), false));
      part("disks").replaceChildren(...ofDisks.map(c => c.root));
    }
    charts = [...ofPool, ...ofDisks];
    const scale = scaleOf(CHARTS[compared], data.members.map(m => m.lines));
    data.members.forEach((m, i) => ofDisks[i].draw(m.lines, data.marks.filter(x => !x.memberId || x.memberId === m.id), scale));
    for (const c of charts) c.told();
  }

  async function refresh() {
    const p = pool();
    if (box.hidden || document.hidden || !p) return;

    due = Date.now() + EVERY_MS;
    const mine = ++asked, to = end ?? now();
    busy = true;
    const answer = await askJson(`/api/pool/analysis?pool=${p.id}&to=${to}&points=${POINTS}&from=${range ? to - range : "first"}`);
    if (mine !== asked) return; // another choice was made meanwhile

    busy = false;
    panel.hidden = false;
    panel.classList.remove("loading");
    markStale(panel, answer.ok ? null : answer.error || "no answer");
    if (!answer.ok) return;

    data = answer.result;
    panel.querySelector("h2").textContent = p.name;
    panel.querySelector(".an-period").textContent = `${moment(data.from * 1000)} to ${moment(data.to * 1000)}`;
    controls();
    draw();
  }

  function controls() {
    for (const b of box.querySelectorAll("[data-range]")) b.setAttribute("aria-pressed", +b.dataset.range === range);
    box.querySelector("[data-act=earlier]").disabled = range === 0;
    box.querySelector("[data-act=later]").disabled = box.querySelector("[data-act=now]").disabled = end == null;
  }

  function change() {
    for (const c of charts) c.point(-1);
    panel.classList.add("loading"); // what is shown stays until the answer is there
    controls();
    refresh();
  }

  box.onclick = e => {
    const b = e.target.closest("button");
    if (!b) return;
    if (b.dataset.range != null) { range = +b.dataset.range; if (range === 0) end = null; change(); return; }

    const { act } = b.dataset;
    if (act === "earlier") { end = (end ?? now()) - range; change(); return; }
    if (act === "later") { end += range; if (end >= now()) end = null; change(); return; }
    if (act === "now") { end = null; change(); return; }
    if (!data) return;

    const one = ofPool.find(c => c.root.contains(b)), kind = one ? one.kind : compared;
    const rows = rowsOf(kind, one ? [["", data.pool]] : data.members.map(m => [nameOf(m), m.lines]));
    const title = `${CHARTS[kind].title}${one ? "" : " of the disks"}`;
    if (act === "table") tableOf(rows, `${title} — ${pool().name}`);
    else saveFile(new Blob([csvOf(rows)], { type: "text/csv;charset=utf-8" }), `${pool().name}-${title}.csv`);
  };
  which.onchange = () => { chosen = which.value; data = null; panel.hidden = true; change(); };
  box.querySelector("#an-compared").onchange = e => { compared = e.target.value; draw(); };

  let drawnAt = 0;
  new ResizeObserver(() => { if (panel.clientWidth !== drawnAt) { drawnAt = panel.clientWidth; draw(); } }).observe(panel);
  views.analysis = refresh;
  const live = () => { if (end == null && !busy && Date.now() >= due) refresh(); };
  document.addEventListener("visibilitychange", live);
  setInterval(live, 1000);
  return {
    frame(list) {
      pools = list;
      if (!pool()) { chosen = list[0]?.id ?? null; data = null; panel.hidden = true; due = 0; }
      const options = list.map(p => `<option value="${esc(p.id)}">${esc(p.name)}</option>`).join("");
      if (which._html !== options) { which.innerHTML = which._html = options; which.value = chosen; }
      part("which").hidden = list.length < 2;
      if (!data && !busy && due === 0) refresh();
    },
  };
})();

// ---- alarms and the log of changes (FR-UI-ALARMS, FR-UI-CHANGES) ------------------------------
// The live frame says how many alarms want attention, which the link in the header shows in every view.
// The lists are asked for when the frame says that an alarm changed, and now and then for the log.
const alarms = (() => {
  const EVERY_MS = 15000, FIRST = 50, STEP = 200, MOST = 5000;
  const box = document.getElementById("alarms"), badge = document.getElementById("alarm-count"), link = document.getElementById("nav-alarms");
  let pools = [], seen = "", due = 0, asking = false, again = false;

  const LEVELS = { critical: ["bad", "✕", "Critical"], warning: ["warn", "!", "Warning"] };
  const GROUPS = [
    ["Everything", ""],
    ["Settings", "setting,role,limit"],
    ["Members", "memberAdded,memberRemoved,memberReplaced,memberLost,memberReturned"],
    ["Repairs", "repaired,repairFailed"],
    ["Mounts", "mounted,unmounted,stopped"],
    ["Pool, snapshots and bin", "poolCreated,poolImported,poolAdopted,poolRecovered,poolForgotten,snapshotTaken,snapshotDeleted,binEmptied"],
  ];
  const BY = { pool: "the pool itself", dashboard: "dashboard", commandLine: "command line", unknown: "not known" };

  const plural = (n, word) => `${count(n)} ${word}${n === 1 ? "" : "s"}`;
  const numbers = pool => pool.alarms || { critical: 0, warning: 0 };
  const inWords = n => [n.critical && `${count(n.critical)} critical`, n.warning && plural(n.warning, "warning")].filter(Boolean).join(", ");

  function text(a) {
    const disk = `<b>${esc(a.name)}</b>`, why = a.detail ? ` — ${esc(a.detail)}` : "";
    switch (a.kind) {
      case "unreachable": return `${files(a.files)} (${fmtBytes(a.bytes)}) without a copy in reach`;
      case "memberOffline": return `${disk} does not answer`;
      case "tooFewCopies": return `${files(a.files)} (${fmtBytes(a.bytes)}) with too few copies`;
      case "diskHealth": return `${disk} ${a.level === "critical" ? "is failing" : "is degraded"}${why}`;
      case "diskGetsWorse": return `${disk} gets worse`;
      case "nearlyFull": return `Room for ${fmtBytes(a.bytes)} of files is left${a.date ? `, full about ${day(a.date)}` : ""}`;
      case "repairFailed": return `${files(a.files)} damaged on every copy and not repairable${a.detail ? `: ${esc(a.detail)}${a.files > 1 ? " and others" : ""}` : ""}`;
      case "stopped": return `The pool stopped without an unmount${a.detail ? `; it was mounted at ${esc(a.detail)}` : ""}`;
      default: return esc(a.kind);
    }
  }

  function row(a) {
    const [cls, sign, level] = LEVELS[a.level];
    const times = a.count > 1 ? `, ${count(a.count)} times since ${moment(a.began)}` : "";
    const when = a.ended ? `${moment(a.beganLast)} to ${moment(a.ended)}${times}` : `since ${moment(a.beganLast)}${times}`;
    const state = a.ended ? "" : a.quiet ? '<span class="badge info">acknowledged</span>' : button("acknowledge", "Acknowledge", a.id);
    return `<li>${mark(a.ended ? "info" : cls, sign)}<span class="ov-level">${level}</span><span>${text(a)} <span class="ov-note">${when}</span> ${state}</span></li>`;
  }

  function panelOf(pool) {
    let panel = [...box.children].find(p => p.dataset.id === pool.id);
    if (panel) return panel;

    panel = el("article", "ov", `<header></header><div data-part="open"></div>
      <details class="al-ended" hidden><summary></summary><div data-part="ended"></div></details>
      <div class="al-head"><h3>Changes</h3>
        <label>Show <select>${GROUPS.map(([name, kinds]) => `<option value="${kinds}">${name}</option>`).join("")}</select></label>
        ${button("export", "Export CSV")}</div>
      <div data-part="changes"></div>`);
    panel.dataset.id = pool.id;
    panel._limit = FIRST;
    panel.querySelector("select").onchange = () => { panel._limit = FIRST; refresh(); };
    panel.onclick = e => { const b = e.target.closest("button[data-act]"); if (b) press(pool, panel, b); };
    box.appendChild(panel);
    return panel;
  }

  function head(pool) {
    const n = numbers(pool), loud = inWords(n);
    const [cls, sign] = n.critical ? LEVELS.critical : n.warning ? LEVELS.warning : pool.alarms ? ["ok", "✓"] : ["info", "?"];
    return `<h2>${esc(pool.name)}</h2><span class="ov-verdict">${mark(cls, sign)}${loud || (pool.alarms ? "No alarm wants attention" : "Not known")}</span>
      ${pool.mounted ? "" : '<span class="badge info">not mounted: the alarms are as they were</span>'}`;
  }

  async function ask(pool) {
    const panel = panelOf(pool), part = name => panel.querySelector(`[data-part="${name}"]`);
    paint(panel.querySelector("header"), head(pool));
    const kinds = panel.querySelector("select").value;
    const [found, log] = await Promise.all([
      askJson("/api/pool/alarms?pool=" + pool.id),
      askJson(`/api/pool/changes?pool=${pool.id}&limit=${panel._limit}&kind=${kinds}`),
    ]);
    markStale(panel, found.ok && log.ok ? null : found.error || log.error || "no answer");
    if (found.ok) {
      const open = found.result.alarms.filter(a => !a.ended), ended = found.result.alarms.filter(a => a.ended);
      paint(part("open"), open.length ? `<ul class="ov-todo">${open.map(row).join("")}</ul>` : "");
      panel.querySelector(".al-ended").hidden = ended.length === 0;
      panel.querySelector(".al-ended summary").textContent = `Ended alarms (${count(ended.length)})`;
      paint(part("ended"), `<ul class="ov-todo">${ended.map(row).join("")}</ul>`);
    }
    if (!log.ok || panel.querySelector("select").value !== kinds) // another choice was made meanwhile
      return;

    const { changes, more } = log.result;
    paint(part("changes"), changes.length === 0 ? `<p class="ov-note">${kinds ? "No such change is in the log." : "Nothing was logged yet."}</p>`
      : `<table class="ov-disks al-log"><thead><tr><th scope="col">Time</th><th scope="col">Change</th><th scope="col">By</th></tr></thead><tbody>${
        changes.map(c => `<tr><td data-label="Time">${moment(c.utc)}</td><td data-label="Change">${changeText(c)}</td><td data-label="By">${BY[c.by] || esc(c.by)}${c.account ? `, ${esc(c.account)}` : ""}</td></tr>`).join("")}</tbody></table>
        ${!more ? "" : panel._limit < MOST ? button("older", "Show older") : '<p class="ov-note">Older ones are in the export.</p>'}`);
  }

  async function refresh() {
    if (box.hidden || document.hidden)
      return;
    if (asking) { again = true; return; } // what is under way may be older than the reason to ask

    asking = true;
    try {
      do {
        again = false;
        due = Date.now() + EVERY_MS;
        for (const panel of [...box.children]) if (!pools.some(p => p.id === panel.dataset.id)) panel.remove();
        await Promise.all(pools.map(ask));
      } while (again);
    } finally { asking = false; }
  }

  async function press(pool, panel, b) {
    const { act, value } = b.dataset;
    if (act === "older") {
      panel._limit = Math.min(MOST, panel._limit + STEP);
      await refresh();
      return;
    }

    b.disabled = true;
    const error = act === "export" ? await download(pool, panel.querySelector("select").value) : await acknowledge(pool, value);
    b.disabled = false;
    if (error) alert("Failed: " + error);
    if (act === "acknowledge") await refresh();
  }

  async function acknowledge(pool, id) {
    const done = await askJson(`/api/pool/alarms/acknowledge?pool=${pool.id}&id=${id}`, { ...auth, method: "POST" });
    return done.ok ? null : done.error || "no answer";
  }

  async function download(pool, kinds) {
    try {
      const answer = await fetch(`/api/pool/changes/export?pool=${pool.id}&kind=${kinds}`, auth);
      if (!(answer.headers.get("Content-Type") || "").startsWith("text/csv"))
        return (await answer.json()).error || "no answer";

      saveFile(await answer.blob(), `${pool.name}-changes.csv`);
      return null;
    } catch { return "the manager service does not answer"; }
  }

  views.alarms = refresh;
  document.addEventListener("visibilitychange", () => { if (Date.now() >= due) refresh(); });
  setInterval(() => { if (Date.now() >= due) refresh(); }, 1000);
  return {
    frame(now) {
      pools = now;
      const all = now.reduce((n, p) => ({ critical: n.critical + numbers(p).critical, warning: n.warning + numbers(p).warning }), { critical: 0, warning: 0 });
      const loud = all.critical + all.warning, says = loud ? "Alarms, " + inWords(all) : "Alarms";
      if (link.getAttribute("aria-label") !== says) {
        link.setAttribute("aria-label", says);
        badge.hidden = loud === 0;
        badge.textContent = count(loud);
        badge.className = "al-count " + (all.critical ? "bad" : "warn");
      }

      const key = JSON.stringify(now.map(p => [p.id, p.name, !!p.mounted, p.alarms && p.alarms.stamp]));
      if (key === seen) return;
      seen = key;
      refresh();
    },
  };
})();

// ---- modals: a stack so a folder picker / credential dialog can open on top of the -----------
// create dialog without destroying it. closeModal pops just the topmost overlay.
function closeModal() {
  const root = document.getElementById("modal-root");
  if (root.lastElementChild) root.removeChild(root.lastElementChild);
}

function showModal(title, bodyNode, onOk, okLabel) {
  const err = el("div", "err");
  const overlay = el("div", "overlay");
  const modal = el("div", "modal");
  modal.appendChild(el("h2", null, esc(title))); // titles carry pool/file names — escape
  modal.appendChild(bodyNode);
  modal.appendChild(err);
  const actions = el("div", "modal-actions");
  const cancel = el("button", null, "Cancel"); cancel.onclick = closeModal;
  const ok = el("button", "primary", okLabel || "OK");
  ok.onclick = async () => { const msg = await onOk(); if (msg) err.textContent = msg; else closeModal(); };
  actions.append(cancel, ok);
  modal.appendChild(actions);
  overlay.appendChild(modal);
  overlay.onclick = e => { if (e.target === overlay) closeModal(); };
  document.getElementById("modal-root").appendChild(overlay);
}

// a location input + a "Browse" button (local folders) + a scheme-aware "Set credentials" button.
// Returns { node, getKind, getLocation, getCred, reset }.
function locationControls(rowFor) {
  let cred = null;
  const wrap = el("div");
  wrap.innerHTML = `
    <div class="row">
      <select class="k">${KINDS.map(k => `<option value="${k[0]}">${k[1]}</option>`).join("")}</select>
      <select class="r">${ROLES.map(r => `<option value="${r}">${r}</option>`).join("")}</select>
    </div>
    <div class="row" style="margin-top:6px">
      <input class="loc" placeholder="path or URI (e.g. D:\\ , \\\\server\\share, sftp://user@host/path)">
      <button type="button" class="browse" style="flex:0 0 auto">📁 Browse</button>
    </div>
    <div class="row" style="margin-top:6px">
      <button type="button" class="setcred" style="flex:0 0 auto" hidden>🔑 Set credentials…</button>
      <span class="credmark"></span>
    </div>`;
  const kSel = wrap.querySelector(".k"), loc = wrap.querySelector(".loc");
  const browse = wrap.querySelector(".browse"), setcred = wrap.querySelector(".setcred"), credmark = wrap.querySelector(".credmark");
  const sync = () => { browse.hidden = kSel.value !== "file"; setcred.hidden = !needsCred(kSel.value); cred = null; credmark.textContent = ""; };
  kSel.onchange = sync; sync();
  browse.onclick = () => folderPicker(p => { loc.value = p; });
  setcred.onclick = () => credentialDialog(kSel.value, name => { cred = name; credmark.textContent = "🔑 " + name; });
  return {
    node: wrap,
    getKind: () => kSel.value,
    getLocation: () => loc.value.trim(),
    getRole: () => wrap.querySelector(".r").value,
    getCred: () => cred,
    reset: () => { loc.value = ""; cred = null; credmark.textContent = ""; },
  };
}

function memberEditor() {
  // returns { node, getMembers() } — a stack of open member-setting sections. Each "Add member"
  // click opens ANOTHER section; every open section that has a location is collected into the pool
  // on Create, with no separate per-member confirm step.
  const wrap = el("div");
  wrap.appendChild(el("label", null, "member"));
  const sections = el("div", "member-sections");
  wrap.appendChild(sections);
  const controls = [];
  const addSection = () => {
    const sec = el("div", "membersec");
    const ctl = locationControls();
    sec.appendChild(ctl.node);
    const rm = el("button", "small danger", "Remove member"); rm.style.marginTop = "8px";
    rm.onclick = () => {
      const i = controls.indexOf(ctl);
      if (i >= 0) controls.splice(i, 1);
      sec.remove();
      if (!controls.length) addSection(); // always keep at least one section open
    };
    sec.appendChild(rm);
    controls.push(ctl);
    sections.appendChild(sec);
    return ctl;
  };
  addSection(); // start with one open section
  const addBtn = el("button", null, "Add member"); addBtn.style.marginTop = "8px";
  addBtn.onclick = () => addSection();
  wrap.appendChild(addBtn);
  return {
    node: wrap,
    getMembers: () => controls
      .map(c => ({ location: c.getLocation(), role: c.getRole(), credential: c.getCred() }))
      .filter(m => m.location),
  };
}

function createPoolDialog() {
  const form = el("div");
  form.innerHTML = `<label>Pool name</label><input class="name" placeholder="MyPool">
    <label>Mount target (optional)</label><input class="mt" placeholder="X:\\ or /mnt/mypool">`;
  const editor = memberEditor();
  form.appendChild(editor.node);
  showModal("Create pool", form, async () => {
    const name = form.querySelector(".name").value.trim();
    const members = editor.getMembers();
    if (!name) return "Enter a pool name.";
    if (!members.length) return "Add at least one member.";
    const ok = await op("/api/pool/create", { name, mountTarget: form.querySelector(".mt").value.trim(), members });
    return ok ? null : "Create failed.";
  }, "Create");
}

function addMemberDialog(pool) {
  const form = el("div");
  const ctl = locationControls();
  form.appendChild(ctl.node);
  showModal(`Add member to ${pool.name}`, form, async () => {
    const loc = ctl.getLocation();
    if (!loc) return "Enter a location.";
    const ok = await op("/api/pool/add-member?pool=" + pool.id, { location: loc, role: ctl.getRole(), credential: ctl.getCred() });
    return ok ? null : "Add failed.";
  }, "Add");
}

// server-backed folder browser (a page can't open a native picker; the localhost daemon lists folders)
function folderPicker(onPick) {
  const body = el("div");
  const crumb = el("div", "fp-path", "This PC");
  const listBox = el("div", "fp-list");
  const manual = el("div");
  manual.innerHTML = `<label>Or type a folder path</label><input class="fp-manual" placeholder="D:\\Data\\Pool">`;
  body.append(crumb, listBox, manual);
  let cur = "";
  async function load(path) {
    const q = path ? "?path=" + encodeURIComponent(path) : "";
    let d;
    try { d = await fetch("/api/fs/list" + q, auth).then(r => r.json()); } catch (_) { d = { dirs: [] }; }
    cur = d.path || "";
    crumb.textContent = cur || "This PC";
    body.querySelector(".fp-manual").value = cur;
    listBox.innerHTML = "";
    if (cur) { const up = el("div", "fp-item", "⬆ .."); up.onclick = () => load(d.parent || ""); listBox.appendChild(up); }
    (d.dirs || []).forEach(x => { const it = el("div", "fp-item", "📁 " + esc(x.name)); it.onclick = () => load(x.path); listBox.appendChild(it); });
    if (d.error) listBox.appendChild(el("div", "fp-empty", "⚠ " + esc(d.error)));
    else if (cur && !(d.dirs || []).length) listBox.appendChild(el("div", "fp-empty", "(no subfolders)"));
  }
  load("");
  showModal("Select folder", body, async () => {
    const chosen = body.querySelector(".fp-manual").value.trim() || cur;
    if (!chosen) return "Navigate into a folder or type a path.";
    onPick(chosen); return null;
  }, "Select this folder");
}

// scheme-specific credential form → stored securely under a reference name (SEC-CRED)
function credFields(kind) {
  const wrap = el("div");
  if (kind === "sftp") {
    wrap.innerHTML = `
      <label>Username</label><input data-f="user">
      <label>Authentication</label>
      <select data-f="mode"><option value="password">Password</option><option value="key">Private key</option></select>
      <div class="pw"><label>Password</label><input type="password" data-f="pass"></div>
      <div class="key" hidden><label>Private key (PEM)</label><textarea data-f="privateKey" rows="4"></textarea>
        <label>Passphrase (optional)</label><input type="password" data-f="passphrase"></div>`;
    const sel = wrap.querySelector('[data-f="mode"]'), pw = wrap.querySelector(".pw"), key = wrap.querySelector(".key");
    sel.onchange = () => { const isKey = sel.value === "key"; pw.hidden = isKey; key.hidden = !isKey; };
    return wrap;
  }
  wrap.innerHTML = (CRED_SPECS[kind] || []).map(([f, label, type]) =>
    type === "textarea"
      ? `<label>${label}</label><textarea data-f="${f}" rows="6" placeholder="paste the JSON key"></textarea>`
      : `<label>${label}</label><input type="${type}" data-f="${f}">`).join("");
  return wrap;
}

function credentialDialog(kind, onDone) {
  const body = el("div");
  const nameWrap = el("div");
  nameWrap.innerHTML = `<label>Reference name (the manifest stores only this handle, never the secret)</label>
    <input class="crn" placeholder="e.g. backup-nas">`;
  const fields = credFields(kind);
  body.append(nameWrap, fields);
  showModal("Credentials — " + kindLabel(kind), body, async () => {
    const name = body.querySelector(".crn").value.trim();
    if (!name) return "Enter a reference name.";
    const v = {};
    fields.querySelectorAll("[data-f]").forEach(e => v[e.dataset.f] = e.tagName === "TEXTAREA" ? e.value : e.value.trim());
    const { user, secret } = credPayload(kind, v);
    if (!secret) return "Fill in the credential fields.";
    const ok = await op("/api/credential/set", { name, user, secret });
    if (!ok) return "Could not store the credential.";
    onDone(name);
    return null;
  }, "Save credentials");
}

document.getElementById("new-pool").onclick = createPoolDialog;
checkPrereqs();
setInterval(checkPrereqs, 15000);

function connect() {
  const es = new EventSource("/api/stream?token=" + encodeURIComponent(token));
  const dot = document.getElementById("live-dot"), text = document.getElementById("live-text");
  let lastFrame = Date.now(), connected = false;
  const show = (cls, says) => { if (dot.className !== cls) dot.className = cls; if (text.textContent !== says) text.textContent = says; };
  es.onopen = () => { connected = true; lastFrame = Date.now(); show("dot on", "live"); };
  es.onmessage = e => { lastFrame = Date.now(); show("dot on", "live"); try { render(JSON.parse(e.data)); } catch (x) { console.error(x); } };
  es.onerror = () => { connected = false; show("dot", "reconnecting…"); };
  // an open connection is not a live one: the daemon's pings keep it up without reaching onmessage
  setInterval(() => {
    const quiet = Math.floor((Date.now() - lastFrame) / 1000);
    if (connected && quiet >= STALE_SECONDS) show("dot stale", `no update for ${quiet} s`);
  }, 1000);
}

showView();

// initial paint, then live stream
fetch("/api/pools", auth).then(r => r.json()).then(render).catch(() => {});
connect();

// ---- ambient effects ------------------------------------------------------------------------
// Everything here is driven by the pools' real traffic. The background motes are magnetic domains
// drifting across the bay: a handful while the pools idle, a dense stream under load, cyan for reads
// and magenta for writes in the proportion actually measured. Each platter turns with its own pool's
// throughput and stands still while the pool is not mounted. Nothing moves for anyone who asked the
// system for reduced motion, and nothing runs while the page is in the background.
const fx = (() => {
  const reduced = matchMedia("(prefers-reduced-motion: reduce)");
  const pools = new Map();   // id -> { r, w, bps, readShare, mounted, angle }
  let level = 0;             // 0..1, smoothed across every pool
  let readShare = 0.5;

  const intensity = bps => Math.max(0, Math.min(1, Math.log10(1 + bps / 50_000) / 3.3)); // ~100 MB/s is full

  function sample(list) {
    const seen = new Set();
    let total = 0, reads = 0;
    for (const pool of list) {
      seen.add(pool.id);
      const st = pools.get(pool.id) || { r: null, w: null, bps: 0, readShare: 0.5, angle: Math.random() * 360 };
      const m = pool.metrics || {};
      const r = m.readBytes || 0, w = m.writtenBytes || 0;
      const dr = st.r == null ? 0 : Math.max(0, r - st.r), dw = st.w == null ? 0 : Math.max(0, w - st.w);
      st.r = r; st.w = w;
      st.bps = st.bps * 0.4 + (dr + dw) * 0.6;   // the stream ticks once a second
      if (dr + dw > 0) st.readShare = dr / (dr + dw);
      st.mounted = !!pool.mounted;
      pools.set(pool.id, st);
      total += st.bps; reads += st.bps * st.readShare;
    }
    for (const id of [...pools.keys()]) if (!seen.has(id)) pools.delete(id);
    level = intensity(total);
    readShare = total > 0 ? reads / total : 0.5;
  }

  // -- the mote field --------------------------------------------------------------------------
  const canvas = document.getElementById("fx");
  const ctx = canvas ? canvas.getContext("2d") : null;
  const motes = [];
  let w = 0, h = 0, dpr = 1, last = 0, running = false;

  const css = name => getComputedStyle(document.documentElement).getPropertyValue(name).trim();
  let tones = { read: "#52cfff", write: "#ff7ab6", idle: "#7fa3b8" }, strength = 1;
  const sprites = {};
  function sprite(color) {
    if (sprites[color]) return sprites[color];
    const s = document.createElement("canvas"); s.width = s.height = 32;
    const g = s.getContext("2d"), grad = g.createRadialGradient(16, 16, 0, 16, 16, 16);
    grad.addColorStop(0, color); grad.addColorStop(0.25, color + "cc"); grad.addColorStop(1, color + "00");
    g.fillStyle = grad; g.fillRect(0, 0, 32, 32);
    return sprites[color] = s;
  }
  function readTones() {
    tones = { read: css("--accent") || tones.read, write: css("--write") || tones.write, idle: css("--mote") || tones.idle };
    strength = parseFloat(css("--mote-strength")) || 1;
    for (const k in sprites) delete sprites[k];
  }

  function spawn(x) {
    const kind = level < 0.02 ? "idle" : Math.random() < readShare ? "read" : "write";
    return {
      x: x ?? Math.random() * w, y: Math.random() * h,
      v: 8 + Math.random() * 18, phase: Math.random() * Math.PI * 2,
      size: 0.6 + Math.random() * 1.8, depth: 0.35 + Math.random() * 0.65, kind,
    };
  }

  function resize() {
    if (!canvas) return;
    dpr = Math.min(2, window.devicePixelRatio || 1);
    w = canvas.clientWidth; h = canvas.clientHeight;
    canvas.width = Math.round(w * dpr); canvas.height = Math.round(h * dpr);
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    readTones();
    if (reduced.matches) drawStill();
  }

  function draw(dt) {
    ctx.clearRect(0, 0, w, h);
    const want = Math.round((w * h) / 26000 * (0.35 + level * 1.9));
    while (motes.length < want) motes.push(spawn(motes.length < want / 2 ? undefined : -10));
    if (motes.length > want) motes.length = Math.max(want, motes.length - 3);
    const speed = 1 + level * 9;
    ctx.globalCompositeOperation = "lighter";
    for (const p of motes) {
      p.x += p.v * speed * p.depth * dt;
      p.phase += dt * 0.6;
      p.y += Math.sin(p.phase) * 6 * dt;
      if (p.x > w + 20) Object.assign(p, spawn(-20));
      const alpha = (0.18 + 0.5 * level) * p.depth * strength;
      const r = p.size * (2.4 + level * 2) * p.depth;
      ctx.globalAlpha = alpha;
      ctx.drawImage(sprite(tones[p.kind] || tones.idle), p.x - r * 2, p.y - r * 2, r * 4, r * 4);
      if (level > 0.15) {                                    // under load the motes streak
        ctx.globalAlpha = alpha * 0.35;
        ctx.strokeStyle = tones[p.kind] || tones.idle;
        ctx.lineWidth = r * 0.6;
        ctx.beginPath(); ctx.moveTo(p.x, p.y); ctx.lineTo(p.x - p.v * speed * p.depth * 0.08, p.y); ctx.stroke();
      }
    }
    ctx.globalAlpha = 1; ctx.globalCompositeOperation = "source-over";
  }

  function drawStill() {
    if (!ctx) return;
    motes.length = 0; level = 0;
    for (let i = 0; i < (w * h) / 40000; ++i) motes.push(spawn());
    draw(0);
  }

  function spin(dt) {
    for (const [id, st] of pools) {
      const degPerSec = st.mounted ? 24 + intensity(st.bps) * 900 : 0;
      st.angle = (st.angle + degPerSec * dt) % 360;
      for (const g of document.querySelectorAll(`[data-spin="${CSS.escape(id)}"]`))
        g.setAttribute("transform", `rotate(${st.angle.toFixed(2)} 46 46)`);
    }
  }

  function frame(t) {
    if (!running) return;
    const dt = Math.min(0.05, last ? (t - last) / 1000 : 0);
    last = t;
    if (ctx) draw(dt);
    spin(dt);
    requestAnimationFrame(frame);
  }

  function start() {
    if (running || reduced.matches || document.hidden) return;
    running = true; last = 0; requestAnimationFrame(frame);
  }
  function stop() { running = false; }

  window.addEventListener("resize", resize);
  document.addEventListener("visibilitychange", () => (document.hidden ? stop() : start()));
  reduced.addEventListener("change", () => { if (reduced.matches) { stop(); drawStill(); } else start(); });
  matchMedia("(prefers-color-scheme: light)").addEventListener("change", readTones);
  resize();
  start();

  // -- a press answers where it landed ----------------------------------------------------------
  document.addEventListener("pointerdown", e => {
    const b = e.target.closest("button");
    if (!b || b.disabled || reduced.matches) return;
    const rect = b.getBoundingClientRect(), d = Math.max(rect.width, rect.height) * 2;
    const ink = document.createElement("span");
    ink.className = "ink";
    ink.style.cssText = `width:${d}px;height:${d}px;left:${e.clientX - rect.left - d / 2}px;top:${e.clientY - rect.top - d / 2}px`;
    b.appendChild(ink);
    ink.addEventListener("animationend", () => ink.remove());
  });

  return { sample };
})();
