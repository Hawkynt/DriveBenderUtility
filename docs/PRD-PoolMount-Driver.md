# PRD — DriveBender Pool Mount Driver

> **Status:** Implemented and shipping · **Owner:** Hawkynt · **Target repo:** `DriveBenderUtility`
>
> The driver this specifies is built and mounts through WinFsp on Windows and FUSE on Linux,
> with both exercised end to end in CI. The document stays because section 8 is the reference
> for the configuration schema and the README sends readers here for it; every key it declares
> is live in the source. Note that the `FR-*` / `NFR-*` / `SAFE-*` / `CFG-*` / `TST-*`
> identifiers are not cited anywhere outside this file, so they are a numbering of intent
> rather than a traceable link to the tests.
> **One-liner:** Mount a DriveBender pool — native *or* defined by a portable JSON manifest over arbitrary members (drive roots, subfolders, UNC, removable, remote FTP/SFTP/WebDAV) — as a live, read/write filesystem: a drive letter or directory junction on Windows, a mountpoint on Linux. A RAM→fast→capacity write cascade with configurable caching (global or per-pool, PrimoCache-style), read-ahead, multi-drive I/O acceleration, and write policies; managed from an awesome cross-platform GUI with live per-pool visualisation — all provably data-safe and fully unit-tested.

This document is the authoritative product & engineering spec. It is written to be
worked from directly: every requirement has an ID (`FR-*`, `NFR-*`, `SAFE-*`,
`CFG-*`, `TST-*`), a MoSCoW priority, and given-when-then acceptance criteria where
behaviour is testable. Component contracts are given as C# interface sketches so
the implementation can begin against fixed signatures.

---

## 1. Context & background

### 1.1 What exists today
`DriveBender.Core` (namespace `DivisonM`) already models a pool **offline**, at
file granularity:

- `DriveBender.DetectedMountPoints` discovers pools by scanning drives and
  grouping physical volumes by pool `Guid`.
- `IMountPoint` → many `IVolume` (one per physical drive). Each volume is a
  `DirectoryInfo` root holding the pool's per-GUID folder.
- Logical files (`IFile`) expose `Primary`/`Primaries` and
  `ShadowCopy`/`ShadowCopies`; the same relative path may exist as a *primary*
  on one volume and as a *shadow copy* (under a
  `FOLDER.DUPLICATE.$DRIVEBENDER` subfolder) on others.
- On-disk markers (`DriveBenderConstants`): `FOLDER.DUPLICATE.$DRIVEBENDER`
  (shadow folder), `MP.$DRIVEBENDER` (pool metadata), `TEMP.$DRIVEBENDER`
  (in-progress transfer).
- Whole-file operations exist: `IPhysicalFile.MoveToDrive/CopyToDrive`,
  `PoolManager` (create/add/remove/replace/rebalance), `DuplicationManager`
  (enable/disable/level, extra shadow copies), `IntegrityChecker` + `Repairer`
  (8 issue types, backup, dry-run), `Rebalancer` (free-space equalisation).

**Key architectural fact that shapes this whole PRD:** DriveBender stores every
file *whole* on a single volume, optionally mirrored whole onto other volumes as
shadow copies. Files are **not** block-striped across drives *at rest*. Therefore
"accelerated I/O using multiple physical drives" means **request-level and
mirror-level parallelism** (§6.4), *not* single-file RAID-0 striping — that would
require a new on-disk format and is an explicit non-goal (§3.3). What *is* striped
is a file **while it is being written**: its blocks go to whichever disks of its
group can take them first, into temps, and the disks that keep the file are filled
to whole copies before it is published under its name (FR-STRIPE-WRITE,
docs/IncomingFiles.md). The format on disk stays whole files.

### 1.2 Why a driver
Today the tool operates on a pool the OS cannot see as a filesystem. Users want
to *use* the pool live — open, read, write, rename, delete through Explorer /
`ls` / any application — while the pool's duplication, balancing and tiering
happen transparently underneath.

### 1.3 One pool model — the manifest is the pool
There is exactly **one** internal pool model: a **manifest** — a set of member
folders plus tuning — resolved into the in-memory `IMountPoint`, over the same
on-disk file layout (whole-file primaries + `FOLDER.DUPLICATE.$DRIVEBENDER`
shadow folders). Everything downstream (the VFS engine, placement, duplication,
balancing, safety, and all existing Core services) operates **only** on this
model and cannot tell how the manifest was obtained. There are two *definition
sources*, not two code paths:

1. **Manifest pools** *(new, §6.0)* — an explicit **JSON manifest** listing
   arbitrary member paths: drive roots (`A:\`), subfolders (`C:\pools\dir`,
   `B:\test`), UNC shares (`\\server\share\pool`), removable drives — mounted to
   any target (`X:\`, `Y:\Mounts\MyPool`).
2. **Native pools** — the classic drive-scan (group physical volumes by on-disk
   pool `Guid`) is just a **discovery adapter that synthesizes a virtual
   manifest** whose members are those drives' pool-GUID root folders. A native
   pool *is* a manifest pool whose membership happens to be derived by scanning
   instead of read from JSON; it is otherwise indistinguishable to the engine.

Because a native pool is a special case of the manifest model, a user can also
"adopt" a discovered native pool into an explicit, editable manifest (e.g. to add
a UNC member or a landing zone) without moving any data (`FR-ADOPT`, §6.0.6).

### 1.4 Format compatibility constraint
`SAFE-COMPAT` (**Must**): For **native pools**, the driver reads and writes the
**existing DriveBender on-disk layout** so the pool remains fully interoperable
with the original Division-M product and this repo's offline tools. No new
required on-disk structures except **opt-in, self-contained** sidecars (journal,
config) that the original product safely ignores and that must not collide with
its namespace; removing our sidecars leaves a byte-identical, valid DriveBender
pool. **Manifest pools** are a DriveBenderUtility-native construct: they are not
expected to be discoverable by Division-M (which has no notion of our manifest),
but they reuse the same *internal* file/shadow layout inside each member folder,
so the offline tools in this repo operate on them unchanged.

---

## 2. Goals, personas, use cases

### 2.1 Goals
- **G1** Mount a pool as a native filesystem on Windows (drive letter *or*
  directory/junction mountpoint) and Linux (any directory mountpoint).
- **G2** Full POSIX/Win32 read-write semantics: create, open, read, write,
  truncate, append, rename/move, delete, mkdir/rmdir, enumerate, stat, set
  timestamps/attributes, flush/fsync.
- **G3** Fast: caching, read-ahead, and concurrent use of multiple physical
  drives to exceed single-drive throughput for realistic workloads.
- **G4** Tiering: SSD/NVMe **landing zones** absorb writes first; background
  workers migrate, duplicate and rebalance onto capacity drives.
- **G5** Configurable write durability: write-through, write-back, deferred —
  per pool and per folder — with a hard "minimum copies before ack" safety knob.
- **G6** Provable data safety: no acknowledged write is ever lost or corrupted,
  the duplication invariant is always restorable, and a crash at any instant is
  recoverable to a consistent state.
- **G7** Everything configurable per pool with performance-tuned defaults that
  work well out of the box.
- **G8** Exhaustively unit-tested, including fault injection, so nothing breaks.
- **G9** Create pools from **arbitrary member paths** — drive roots, subfolders,
  UNC shares, removable drives — described by a portable JSON manifest, and
  mount to any target, with graceful handling of members that are offline or
  whose drive letters have changed.
- **G10** A **tiered performance write path** — RAM write cache → fast tier
  (SSD/NVMe) → capacity tier — where the capacity tier may be **local or
  remote** (UNC / FTP / SFTP / TFTP / WebDAV), with data cascading down tiers in
  the background and durability governed by explicit, safe defaults.
- **G11** **Mount however the platform wants it**: a manifest picker + CLI on
  Windows (so Task Scheduler / autorun can mount unattended) and an `fstab`
  helper on Linux (mount a manifest at boot).
- **G12** An **awesome, usable, cross-platform GUI** (Windows *and* Linux) from
  which every aspect of every pool — membership, tiers, write policy, caches,
  per-folder overrides, mount targets — is configurable, with a live health &
  performance dashboard.
- **G13** **Flexible cache scoping** (PrimoCache/PrimoRAMDisk-style): a shared
  **global** RAM cache serving all pools by default, with any pool able to opt
  into its **own dedicated** cache tuned for its workload (write-optimised,
  small-I/O, metadata-heavy, read-streaming …), all bounded by a machine-wide RAM
  ceiling that is never over-committed.
- **G14** An **optional per-pool trash** so deletes are recoverable for a
  configurable window instead of being immediately permanent.
- **G15** **Localised** GUI and CLI — English (default) and German at minimum,
  with a resource-based system open to more languages.
- **G16** **Bit-rot detection & repair** via a pool-stored checksum database,
  which also **detects out-of-band changes** — data written to a member's
  underlying storage *behind the driver's back* (edited on another machine, by
  Division-M, or directly on disk) — and reconciles it safely, never mistaking a
  legitimate external edit for corruption or vice-versa.

### 2.2 Personas
- **Home media hoarder** — big capacity pool, mixed HDD; wants Explorer to just
  work, duplication for irreplaceable data, quiet background balancing.
- **Prosumer / small server** — RAM first + NVMe landing zone + HDD capacity; wants fast
  ingest then background tiering; runs headless Linux.
- **Data-safety-first user** — accepts lower write speed for write-through;
  wants guarantees, alerts, and clean recovery after power loss.

### 2.3 Representative use cases (given-when-then)
- **UC1 Live read** — *Given* a mounted pool, *when* an app opens and reads a
  duplicated 4 GB file, *then* bytes are served correctly and read throughput
  exceeds a single drive's by mirror read-balancing.
- **UC2 Fast ingest** — *Given* a pool with an SSD landing zone and write-back,
  *when* the user copies 20 GB in, *then* the copy completes at ~SSD speed and
  the data is migrated+duplicated to capacity drives in the background without
  user action.
- **UC3 Crash during write-back** — *Given* dirty data in the landing zone,
  *when* power is lost, *then* on next mount every acknowledged write is present
  and the pool converges to a fully consistent, correctly duplicated state with
  zero corruption.
- **UC4 Drive removed hot** — *Given* a mounted pool, *when* a capacity drive
  disappears, *then* the mount stays up, reads served from surviving copies,
  affected duplicated files remain readable, and the event is surfaced.

---

## 3. Scope (MoSCoW)

### 3.1 Must
Live mount on both platforms; full RW semantics (G2); read cache + read-ahead;
metadata cache; write-through & write-back with min-copies-before-ack; landing
zones with background migrate/duplicate/rebalance; crash-consistent journaling;
per-pool + per-folder config with tuned defaults; duplication invariant
preservation; full unit + fault-injection test suite; format compatibility
(`SAFE-COMPAT`); **manifest pools** — create/mount/manage pools from arbitrary
member paths (drive roots, subfolders, UNC, removable) via a portable JSON
manifest, with member self-identification and offline-member tolerance (§6.0);
the **tiered write cascade** RAM→fast→capacity with at least local + UNC capacity
backends (§6.7); platform-native **mount invocation** — Windows picker + CLI,
Linux `fstab` helper (§6.12); a **cross-platform GUI** covering all of the above
(§6.13).

### 3.2 Should
Deferred/coalesced write-back with delay; mirror read-balancing across copies;
adaptive read-ahead; landing-zone eviction watermarks; live config reload;
metrics/observability endpoint; graceful hot drive-loss handling; xattr/ADS
best-effort passthrough; the **`performance` write mode** (RAM→fast→capacity
cascade, §6.8); **remote capacity backends** FTP / SFTP / WebDAV; auto-mount as a
Windows service / Linux `systemd` unit; live GUI dashboard metrics; **checksum DB
+ out-of-band-change detection & reconciliation** (§6.15); **GUI/CLI i18n**
(English + German, §6.13); **optional per-pool trash** (§6.14); **read-only members
inside disk images and archives** (§6.0.8).

### 3.3 Could
Per-file read prefetch heuristics from access patterns; compression/dedup of
cold data; **TFTP** capacity backend (archive-only, whole-file, no auth — low
priority given its limits, §6.7); GUI system-tray quick-mount; macOS support (via
macFUSE — same FUSE adapter); OS-native Recycle Bin integration on Windows
(vs. the built-in pool trash, §6.14); additional GUI languages beyond en/de;
periodic idle **deep scrub** (strong-hash re-verification of the whole pool).

### 3.4 Won't (this version) / explicit non-goals
Single-file block striping / RAID-0 across drives *at rest* (would change on-disk
format; transient striping while a file is written keeps the format — FR-STRIPE-WRITE);
kernel-mode drivers (user-mode FUSE/WinFsp only); network/SMB re-export (out of
scope — mount locally and share via OS); encryption at rest; changing
DriveBender's fundamental whole-file-copy model; treating **RAM as a durable
tier** (RAM only ever *accelerates* — a write is never acknowledged from RAM
alone unless the user explicitly accepts volatility, §6.8/`SAFE-RAM`); using
random-access remote protocols as if they were local disks (remote backends are
whole-file capacity/archive tiers, §6.7); writing to members inside images and
archives (§6.0.8 is read-only).

---

## 4. Platform & technology strategy

### 4.1 Mount backends
| Platform | Backend | Mount targets | .NET binding |
|---|---|---|---|
| Windows | **WinFsp** (user-mode, FUSE-compatible, actively maintained) | drive letter **or** empty NTFS directory (junction-style) | `winfsp` .NET layer (`Fsp`) |
| Linux | **libfuse (FUSE3)** | any directory mountpoint | **`Tmds.Fuse`** (modern, .NET 8+) |

Rationale: WinFsp and FUSE share a near-identical operation model, so we define
**one internal filesystem operation contract** (`IPoolFileSystem`, §6.2) and
write two thin adapters. Dokan is a fallback option on Windows only if a WinFsp
blocker appears; it is not the primary path.

`NFR-PORT` (**Must**): No pool logic lives in a platform adapter. Adapters only
translate backend callbacks ↔ `IPoolFileSystem`. Adding a third backend must
require zero changes to the I/O engine.

### 4.2 Runtime & projects
New projects (SDK-style, added to `DriveBender.sln`):

- **`DriveBender.Vfs`** — platform-agnostic VFS + I/O engine (cache, read-ahead,
  scheduler, write policies, tiers, journal, pool model). Depends on
  `DriveBender.Core`. Target **`net10.0`** (per house standard for new
  projects; polyfilled with **Hawkynt's Backports** package where needed).
- **`DriveBender.Backends`** — `IVolumeIO` backends beyond local disk: UNC, FTP,
  SFTP, WebDAV, (TFTP). Isolated so remote deps don't leak into the engine.
  `net10.0`.
- **`DriveBender.Mount.Windows`** — WinFsp adapter + host. `net10.0-windows`.
- **`DriveBender.Mount.Linux`** — FUSE adapter + host + `mount.drivebender`
  helper. `net10.0`.
- **`DriveBender.Mount`** — CLI/daemon entry (`mount` / `unmount` / `status`),
  picks the backend by OS; installable as a Windows service / `systemd` unit.
  `net10.0`.
- **`DriveBender.App`** — the cross-platform GUI (**Avalonia**, MVVM), Win+Linux
  (§6.13). `net10.0`.
- **`DriveBender.Vfs.Tests`** — the suite (§11). `net10.0`.

`DriveBender.Core` must be consumable from `net10.0`: multi-target it to
`netstandard2.0;net47` (task `T-CORE-MT`). The existing WPF `DriveBender.UI`
(net47) is superseded by `DriveBender.App` but kept until feature parity; the
`net47` Console keeps working unchanged.

**UI framework choice (`NFR-UI-XPLAT`, Must):** **Avalonia** — a mature,
cross-platform .NET XAML/MVVM toolkit that renders natively on Windows and Linux
(and macOS) from one codebase. Rejected: WPF (Windows-only), MAUI (weak Linux),
Electron (heavy, non-.NET). A local web UI is a possible *additional* headless
management surface (Could) but the primary is a native Avalonia desktop app.

---

## 5. Architecture overview

```
        Windows apps / Explorer                Linux apps / VFS
                 │                                    │
        ┌────────▼─────────┐               ┌──────────▼─────────┐
        │  WinFsp adapter  │               │   FUSE adapter     │   ← platform, thin
        └────────┬─────────┘               └──────────┬─────────┘
                 └───────────────┬────────────────────┘
                        IPoolFileSystem (VFS contract, §6.2)
                                 │
   ┌─────────────────────────────▼──────────────────────────────┐
   │                    VFS / I/O ENGINE (DriveBender.Vfs)        │
   │                                                             │
   │  Pool model /      Path→Placement   Cache instances         │
   │   manifest+scan    Handle table      (global / dedicated)   │
   │  Read-ahead        I/O scheduler    Write-policy machine    │
   │  Tier cascade mgr  Background workers (drain/dup/balance)   │
   │  Journal / WAL     Crash recovery   Config resolver         │
   │  Mgmt API + OPS-EVENTS (→ GUI)                              │
   └───────────────┬─────────────────────────────┬──────────────┘
                   │ IVolumeIO (§6.1)             │ IVolumeIOBackend (§6.1)
   ┌───────────────▼──────────────┐   ┌───────────▼──────────────┐
   │  DriveBender.Core            │   │  DriveBender.Backends     │
   │  IMountPoint/IVolume/…       │   │  UNC/FTP/SFTP/WebDAV/TFTP │
   │  Duplication·Rebalance·Integ.│   └───────────┬──────────────┘
   └───────────────┬──────────────┘               │
                   │                               │
        Local physical drives (DB layout)   Remote capacity tiers
```

(The GUI `DriveBender.App` and CLI/service `DriveBender.Mount` sit above the
engine, talking to it via the local management API.)

**Layering rule (`NFR-LAYER`, Must):** upward dependencies only. Core knows
nothing of the VFS; the VFS knows nothing of WinFsp/FUSE. The engine reuses
existing Core services (`DuplicationManager`, `Rebalancer`,
`IntegrityChecker`/`Repairer`) for background reconciliation rather than
re-implementing them.

---

## 6. Component specifications

### 6.0 Pool definition, membership & discovery (CMP-POOL)
The **manifest is the single pool model** (§1.3). This component owns manifest
parsing/writing, member resolution, and the discovery adapters that feed the
model. Native drive-scan discovery is one such adapter: it emits a *virtual
manifest* (members = each drive's pool-GUID root folder, physical-volume identity
= the drive) and returns it through the same path as an explicit JSON manifest.
No layer above this one branches on "native vs manifest".

#### 6.0.1 The pool manifest (`FR-MANIFEST`, Must)
A JSON manifest is the authoritative definition of a manifest pool:

```jsonc
{
  "schema": "drivebender-pool/1",
  "poolId": "b1f2…-guid",                 // stable identity, generated once
  "name": "MyPool",
  "members": [
    { "memberId": "m1-guid", "path": "A:\\",                 "role": "landing",  "label": "SSD" },
    { "memberId": "m2-guid", "path": "B:\\test",             "role": "capacity" },
    { "memberId": "m3-guid", "path": "C:\\pools\\dir",       "role": "capacity", "reserveBytes": "20GiB" },
    { "memberId": "m4-guid", "path": "\\\\server\\share\\pool","role":"capacity",
      "credential": "cred-ref:MyPool-server", "network": true }
  ],
  "mount": { "target": "X:\\", "volumeLabel": "MyPool" },     // or "Y:\\Mounts\\MyPool"
  "defaults": { /* the §8 config block: write/cache/landingZone/… */ },
  "folders":  { /* per-folder overrides, §8 */ }
}
```

- **`path` is a hint, not the identity.** The stable identity of a member is its
  `memberId`; the actual location is resolved at mount time (§6.0.3) because
  removable drives change letters and UNC hosts move.
- **`role`**: `capacity` | `landing` | `readonly` (contributes reads only, never
  receives writes/duplicates) | `idle` (joined to receive a retiring disk's files:
  never a target for new files, their copies, drains or heals; the moving service
  fills it first). A landing zone is only ever assigned by the operator, never by
  the pool itself. `role` is shorthand for tier membership —
  `landing` ⇒ the **fast tier**, `capacity` ⇒ the **capacity tier** (§6.7); it
  may be overridden per member by `tier` in `memberOverrides`. All tier sources
  for a member must agree (`CFG-VALIDATE`, §8).
- **`reserveBytes`**: for subfolder members that share a volume with foreign
  data, space the pool must not consume (§6.0.4).
- **`credential`**: an indirect reference to an OS credential-store entry for UNC
  members — **never a plaintext password** (`SEC-CRED`, Must).

#### 6.0.2 Manifest storage & redundancy (`SAFE-MANIFEST`, Must)
The manifest is stored **redundantly** so no single lost member destroys the
definition:
- A **registry copy** in a well-known config dir
  (`%ProgramData%\DriveBenderUtility\pools\<poolId>.json` /
  `/etc/drivebenderutility/pools/<poolId>.json`).
- A **mirrored copy on every online member** inside a self-describing marker
  folder `.drivebenderutility/` (distinct from the `$DRIVEBENDER` namespace so it
  never collides with native-pool interop).
Writes to the manifest are atomic (temp + rename + fsync) and versioned; on
mismatch the **highest version present on a quorum / most recently written**
copy wins, and stale copies are refreshed. A pool can be reconstructed from the
registry entry **or** from any single member marker.

#### 6.0.3 Member self-identification & resolution (`FR-RESOLVE-MEMBER`, Must)
Each member folder carries `.drivebenderutility/member.json`
(`{ poolId, memberId, name }`). At mount the provider resolves every `memberId`
to a live path by, in order: (1) the manifest's last-known `path`; (2) scanning
candidate roots — all local volumes, configured search paths, and reachable UNC
hints — for a marker matching `(poolId, memberId)`. Resolution is by **marker
content, not path**, so `A:\` today and `E:\` tomorrow resolve to the same
member. Newly resolved paths are written back to the manifest.
A path may lead through disk images and archives (§6.0.8); there the marker is always required.

#### 6.0.4 Physical-volume identity & failure domains (`SAFE-PHYS`, Must)
Because members may be **subfolders**, the engine must key placement and the
"shadow-never-same-physical" invariant (§6.3) on the **underlying physical
volume**, not the path: Windows volume GUID / `\\?\Volume{…}`, Linux `st_dev` /
mount source. Consequences:
- Two members resolving to the **same physical volume** form one failure domain;
  duplication must never place a file's copies within one domain (else "2 copies"
  survive a single disk loss as 0). The provider detects this and refuses to
  place redundant copies together, warning at mount.
- **Free-space accounting** uses the *volume's* free space, adjusted for
  `reserveBytes` and de-duplicated across members sharing a volume (never
  double-count) (`FR-SPACE-SHARED`, Must).
- A member **inside an image or archive** has the disk that holds the outermost file as its
  domain and adds no space (`SAFE-NEST-DOMAIN`, §6.0.8).

#### 6.0.5 Offline / removable / network members (`SAFE-OFFLINE`, Must)
Members may be absent at mount or vanish live (removable unplugged, UNC
unreachable). Behaviour reuses the drive-loss model (`SAFE-DEGRADE`, §10):
- **Mount with missing members**: allowed if surviving members can serve the
  namespace; affected files served from surviving copies; the pool mounts
  **degraded** with a clear diagnostic. Mount is refused only if a required
  member set is entirely unresolvable and `refuseMountOnUnrecoverable` is set.
- **Placement reroute**: writes destined for an offline member reroute to an
  online member; duplication owed to the offline member is recorded and deferred.
- **Member return / reconciliation**: when a member reappears, a background pass
  reconciles the duplication invariant and replays deferred copies (reuses
  `IntegrityChecker`/`DuplicationManager`).
- **A copy that missed a write is not a copy** (Must): a file written while a
  member is away is stale on that member. From the moment the member is back until
  that copy is replaced, it is neither read nor written, does not count towards the
  duplication level, and no timestamp makes it win over a copy that has the write.
  It is replaced as soon as the file is not being written, however long after the
  return that is; the old version is kept under `conflicts/` on its member. Only
  when every copy missed something does the newest write decide.
- **A folder is not the disk** (Must): a member whose marker
  (`.drivebenderutility/member.json`) was seen is present only while the marker is
  there. The mount point an unmounted disk leaves behind is not its return, and the
  pool never creates a member's root: with the disk away that is refused as offline.
  A disk that comes back wiped has no marker either: it stays away, and the next
  mount takes it in again and heals it.
- **Network members** (`network: true`): treated as higher-latency, possibly
  weaker-durability. `fsync` semantics on UNC are validated per share; if the
  share cannot guarantee durable flush, the member is ineligible to satisfy
  `minCopiesBeforeAck` and the mount warns (`SAFE-NET-DURABILITY`, Must).

#### 6.0.6 Lifecycle & CLI (`FR-POOL-CLI`, Must)
`DriveBender.Mount` / Console gain manifest-pool verbs:
`pool create --name MyPool --member "A:\" --member "B:\test" --member
"C:\pools\dir" --member "\\server\share\pool" --mount "X:\"`,
`pool add-member` / `remove-member`, `pool import <manifest.json>`,
`pool export`, `pool list`, `pool repair-manifest`, and `pool adopt <native>`
(`FR-ADOPT`: materialise a discovered native pool's virtual manifest into an
explicit, editable JSON manifest **in place, without moving data**, so members
like UNC shares or a landing zone can be added). Creating a pool writes the
manifest (registry + member markers) and initialises each member's internal
layout; it never destroys pre-existing data in a chosen folder without explicit
`--force` (`SAFE-NONDESTRUCTIVE`, Must).

#### 6.0.7 Provider contract
Both sources produce the **same** `PoolManifest`; only the *source adapter*
differs, so the provider that opens a pool never branches on kind:

```csharp
// Source adapters both yield a PoolManifest — the one true model.
public interface IManifestSource { IEnumerable<PoolManifest> Enumerate(); }
//   JsonManifestSource   → reads registry + member-marker JSON
//   NativeScanSource     → synthesizes a virtual manifest from the drive scan

public interface IPoolProvider {
    IReadOnlyList<PoolRef> Discover();            // union of all IManifestSource results
    IMountPoint Open(PoolRef pool, out PoolHealth health);   // resolves members, reports degraded state
}

public sealed record PoolMember(Guid MemberId, string ResolvedPath,
    string PhysicalVolumeId, MemberRole Role, bool Online, long ReserveBytes);
```
`PoolHealth` reports resolved/missing members, same-physical-volume conflicts,
and network-durability warnings so the host can surface them.

#### 6.0.8 Members inside images and archives (`FR-NEST`, Should)
`C:\MyImage.img\Data\MyArchive.zip\PoolData` is a member path like any other. The manifest holds that text
and nothing else: no marker character, no scheme, no note on what a step is. *Container* below means a disk
image or an archive, *outermost file* the first container of the path, the one that lies on a real drive or
share. Such a member is read-only; writing is a later step of its own. Not built yet: #124 to #127 follow
this section.

**The path**

- **`FR-NEST-WALK`** The path is walked from left to right. A folder is entered, a mount point and a link to
  a folder included. A regular file is recognised by its content and entered, and so on to the end, which is
  a folder or the root of a container. Anything else (device, pipe, a file that is not recognised) ends the
  walk. What the drive calls a folder is never opened as a container, whatever its name, so a path that
  exists as a folder from end to end is the ordinary member it has always been.
- **`FR-NEST-CONTENT`** The content decides what a file is. Its extension only says what to try first, and
  never makes a file unreadable or readable. A file system that describes the whole image is taken before a
  partition table, because a bootable ISO has both; a partition table is taken before a file system that
  only tolerates the content, because a FAT reader finds an empty disk in a partitioned one. Compression
  around a single file is not a step: `backup.tar.gz\PoolData` and `disk.img.gz\Data` lead straight inside.
- **`FR-NEST-PARTITION`** In an image with a partition table the next step is `Partition n`, counted from 1
  in the order of the table, in any case of letters. With exactly one partition it may be left out. With
  several it may not: the walk ends and names them all with label, file system and size. Where the step is
  possible it is read as the partition; a folder that really has this name is reached by writing the
  partition before it. An image without a partition table has no such step, there it is a folder's name.
- **`FR-NEST-NAMES`** On Windows `\` and `/` both separate, mixed as well. On Linux `/` separates and `\` is
  a character of a name, as everywhere there. `.` and `..` are resolved before the walk, so they never lead
  out of a container. In an archive, entries written with `\` are split into folders, on both systems. The
  exact name is looked for first; otherwise, where the host or the file system ignores case, the only one
  that differs in case, and if there are several the walk ends and names them. Of a folder and a file with
  one name in an archive the folder counts, of several files the last, which is what unpacking would leave.
- **`FR-NEST-INSIDE`** Nothing in a container leads out of it. An entry with `..`, a drive or a leading
  separator in its name is left out and counted in the log. A link is followed within its container only, an
  absolute one from the container's root, 40 at most.
- **`FR-NEST-REASON`** When the walk ends early, the member is offline, and the reason names the step and
  one cause: not found, not recognised, encrypted, damaged, several partitions, a part missing (split
  archive, image with a parent), not supported, too deep, too large, changing or in use, in its own pool, no
  or another marker, no answer. It is in the health of the pool, the command line and on the member's card.
- The outermost file lies on a drive or a share. Containers on remote members (`sftp://`, `webdav://`,
  cloud) are not supported.

**Who it is**

- **`FR-NEST-AGAIN`** Nothing is remembered about what a path was. At the mount and on every return the path
  is walked anew, and what is there now decides: an archive today, a mount point tomorrow. A role set by the
  operator stays in the manifest; it is without effect while the member lies in a container, and holds again
  when the path leads to an ordinary folder.
- **`SAFE-NEST-MARKER`** The end of the path holds `.drivebenderutility/member.json` with this pool and this
  member, or the member is offline and nothing is written. Unlike an ordinary folder (§6.0.3), a path
  through a container is never accepted without the marker. The search for a moved member looks at folders
  only, never into containers.
- **Adding** takes the member id from the marker, since none can be written. Refused, with the reason: no
  marker (the message gives the file's path and the content it needs), the marker of another pool (there is
  no taking over), and an id that is a member already, which is the case when a member was packed and is
  still in the pool. The manifest copy in the container is as old as the container: it is not refreshed,
  does not count towards `SAFE-MANIFEST`, and a pool recovered from it says how old it is.
- **`SAFE-NEST-DOMAIN`** The failure domain is the disk that holds the outermost file, after links. All
  members in one image, and ordinary members on the same disk, are one domain. An image which the operating
  system has mounted is an ordinary, writable member, and its domain is likewise the disk that holds the
  image file, where the system tells it.
- **`SAFE-NEST-OWN`** A member is refused when its outermost file lies in the same pool, however deep: below
  the folder of one of its members, below its mount, or inside another pool that in turn has a member in
  this one. Real locations are compared, not the text of the paths. It is checked at every walk, so a file
  moved there later takes the member offline. Members may not lie within each other in a container either.

**What it does**

- **`SAFE-NEST-READONLY`** No write reaches the container or anything in it: no marker, journal, checksum,
  recycle bin, time stamp or repair. It is never chosen for a new file, a copy, a move or a drain, whatever
  its role, and adds neither free nor total space to the pool. Removing the member leaves the container as
  it is; before that the files which are nowhere else are counted and named.
- **`SAFE-NEST-COPY`** A file in it is not a durable copy: not for the duplication level, not for
  `minCopiesBeforeAck`, not for `FR-UI-PROTECT` and `FR-UI-LOSS`. A file whose other copies are too few is
  reported as unprotected. Repair reads from the container to make the copies its folder asks for, so files
  that are only there come to lie on the writable members as well, as far as there is room; how many bytes
  that is, is said before the member is added. Other reads prefer a copy outside.
- **`SAFE-NEST-SUPERSEDED`** A file written, renamed or deleted in the pool is so for good, though the
  container keeps its old content. The new version goes to a writable member; a file or folder that is only
  in the container is copied there before it is renamed, and without room for that the rename fails. A
  deleted file that is only in the container does not go to the recycle bin. Before the change, the pool
  records on its writable members that the container's file no longer counts, whether the member is there at
  that moment or not; if the record cannot be written, the change fails. Such a file is never listed or read
  again, not after a mount, not when the new version is offline, which is then an error and not an old
  answer. If a name is on a writable member too, that one counts, whatever the times say. When the path
  becomes an ordinary folder, the changes owed are made there, as for every member that was away. A pool
  without a writable member refuses changes as read-only.
- **`SAFE-NEST-CHANGE`** The outermost file is identified by file id, size and modification time. They are
  compared before a read and again before its bytes are handed out. If they differ, the read is served by
  another copy or fails, everything cached from the container is dropped, and the path is walked again. So a
  read gives old contents or an error, never a mixture. A file changed less than 2 s ago, or with a time in
  the future, is entered only when two looks 2 s apart agree; one still being copied waits. On Windows
  nobody else can open the file for writing while it is in use; replacing it stays possible. Not noticed is
  a program that changes the file and restores its time, or writes through a memory map before the system
  updates the time.
- **`SAFE-NEST-LOST`** When the outermost file is moved, deleted or its disk ejected, the member goes
  offline and the pool goes on (§6.0.5). Damage inside costs the files it touches: a failed checksum of the
  container is a read error, never wrong bytes.

**Limits** (`SAFE-NEST-LIMITS`, Must for this section)

| What | Limit | Beyond it |
| --- | --- | --- |
| containers in one path | 8 | member offline, "too deep" |
| entries in one container | 1,000,000 | member offline, "too large" |
| unpacked content on disk, per machine | 64 GiB, and 10% of that disk stay free | the longest unused goes first; what still does not fit cannot be read, a container on the path: member offline, "too large" |
| one entry while unpacking | the size its container states | stopped, "damaged" |
| time a mount waits for the walk | 3 s | the pool comes up without the member, which joins when the walk is done |

- **`FR-NEST-RANGE`** What is stored as it is (file systems, tar, uncompressed zip entries) is read in
  place, in ranges. What is compressed is unpacked once, in the background and to disk, never as a whole in
  memory, into a folder below the configuration folder that only the pool's account can read. It is emptied
  at the unmount, and after a crash at the next mount.

**What the libraries give** (`Hawkynt.FileFormats.FileSystems` and `.Archives` 1.0.0.776, measured on images
made with `mkfs.fat`, `mkfs.ext4`, `sfdisk`, `xorriso`, `zip`, `7z` and `tar`). Names, sizes and times are
listed without unpacking, in under 0.1 s for archives and images with 300 MB in them. To be built or
repaired for #124 and #125:

- Opening an entry unpacks the whole of it, in memory, for tar and uncompressed zip too, and fails above 2
  GiB. `FR-NEST-RANGE` needs readers that seek, here or in the library.
- An encrypted file list (7z) and a truncated archive end in the same type of exception; only the message
  differs.
- The partition of a qcow2 image was listed, but came out empty.
- The packages recognise no file by themselves: the list of formats is empty until it is filled, FAT has no
  signature, and every zip also matches as an Android bundle.
- `..`, absolute names, `\` and double names are handed on as they are in the archive.

**Scenarios**

| Requirement | Given | When | Then |
| --- | --- | --- | --- |
| `FR-NEST-WALK` | a folder in a zip in a FAT image, with the marker | the pool is mounted | its files are in the pool |
| `FR-NEST-WALK` | a real folder called `x.zip` with the marker | the pool is mounted | an ordinary, writable member |
| `FR-NEST-WALK` | a pipe called `x.zip` | the path is walked | "not recognised" for that step, nothing waits |
| `FR-NEST-CONTENT` | a zip called `a.dat` | the path is walked | entered as an archive |
| `FR-NEST-CONTENT` | a text file called `a.zip` | the path is walked | "not recognised", step `a.zip` |
| `FR-NEST-CONTENT` | a bootable ISO that also has a partition table | the path is walked without `Partition n` | the files of the ISO |
| `FR-NEST-CONTENT` | `backup.tar.gz` | `backup.tar.gz\PoolData` is walked | found, with no step for the tar |
| `FR-NEST-PARTITION` | an image with one partition | walked with and without `Partition 1` | the same folder |
| `FR-NEST-PARTITION` | an image with two partitions | the step is left out | refused, both named with label, file system and size |
| `FR-NEST-PARTITION` | one partition with a folder `Partition 1` in it | `x.img\Partition 1\Partition 1` is walked | that folder |
| `FR-NEST-NAMES` | Windows, `C:\My.img/Data\My.zip/PoolData` | the path is walked | the same folder as with `\` alone |
| `FR-NEST-NAMES` | Linux, a real folder `a\b` | `/mnt/a\b` is walked | that folder |
| `FR-NEST-NAMES` | `Data` and `DATA` in an ext4 image, Windows | `x.img\data` is walked | refused, both named |
| `FR-NEST-INSIDE` | entries `../up.txt` and `/abs.txt`, and a link to `/etc` | the pool is listed and read | nothing from outside the archive |
| `FR-NEST-REASON` | an encrypted zip in an image | the path is walked | "encrypted", and the step is the zip, not the image |
| `FR-NEST-AGAIN` | a member in `~/archive.zip` | it returns as a mount point with the same marker | it goes on as an ordinary member, writable in its role |
| `FR-NEST-AGAIN` | that mount point | it returns as an archive | it goes on read-only, without a setting |
| `SAFE-NEST-MARKER` | the archive is replaced by one without the marker, or with that of another member | it returns | offline, nothing written |
| `SAFE-NEST-MARKER` | a member was packed into a zip and is still in the pool | the zip is added | refused: this member is in the pool already |
| `SAFE-NEST-DOMAIN` | 2 copies, a disk, and an image on the same disk | the pool is mounted | one failure domain, and the warning of §6.0.4 |
| `SAFE-NEST-OWN` | an image in a zip in a member's folder, reached through a link | it is added | refused |
| `SAFE-NEST-OWN` | the outermost file is moved into the mounted pool | the path is walked again | offline, "in its own pool" |
| `SAFE-NEST-READONLY` | the member has the role `capacity` and all others are full | a file is written | no room; size, time and content of the outermost file are as before |
| `SAFE-NEST-COPY` | 2 copies asked for, one on a disk, one in the archive | the copies are counted | unprotected; after the repair there are two outside |
| `SAFE-NEST-SUPERSEDED` | a file that is only in the archive | it is written | the new version is on a writable member, the archive unchanged |
| `SAFE-NEST-SUPERSEDED` | a file that is only in the archive | it is renamed | its content is on a writable member under the new name, the old name is gone |
| `SAFE-NEST-SUPERSEDED` | a file that is also in the archive was deleted | the pool is mounted again | it stays gone |
| `SAFE-NEST-SUPERSEDED` | it was written, and the member with the new version is offline | it is read | an error, not the old content |
| `SAFE-NEST-SUPERSEDED` | it was replaced by a version with an older time | the pool is mounted again and it is read | the version written last |
| `SAFE-NEST-CHANGE` | the outermost file is overwritten in place during a read | the read ends | old contents or an error, never a mixture |
| `SAFE-NEST-LOST` | the disk of the outermost file is ejected during a read | the pool is used | the member is offline, files with other copies stay readable |
| `SAFE-NEST-LIMITS` | a zip that states 1 KB and unpacks to 10 GB | it is read | stopped at 1 KB, "damaged" |
| `SAFE-NEST-LIMITS` | a zip in a zip, nine deep | the path is walked | "too deep" |
| `SAFE-NEST-LIMITS` | a path that takes 30 s to unpack | the pool is mounted | up after 3 s, the member joins later |
| `FR-NEST-RANGE` | a 3 GiB file in a tar | its last 4 KiB are read | right, with nothing unpacked |

### 6.1 Physical byte-range I/O — `IVolumeIO` (CMP-IO)
Core is file-granular; the engine needs byte-range access and atomic placement
primitives. Add a thin abstraction over a volume's files.

```csharp
namespace DivisonM.Vfs;

/// Byte-range + placement primitives over one physical volume.
public interface IVolumeIO {
    IVolume Volume { get; }
    long BytesFree { get; }

    Stream OpenRead(string relativePath, bool shadow);
    Stream OpenWrite(string relativePath, bool shadow, bool create);   // positional writes
    void   Truncate(string relativePath, bool shadow, long length);
    void   Delete(string relativePath, bool shadow);
    void   EnsureFolder(string relativeFolder, bool shadow);

    /// Atomic same-volume rename via TEMP.$DRIVEBENDER staging + rename.
    void   AtomicReplace(string tempRelative, string finalRelative, bool shadow);
    FileMeta Stat(string relativePath, bool shadow);
}
```

- `AtomicReplace` writes to a `*.TEMP.$DRIVEBENDER` name, fsyncs, then renames
  over the target — the only way new content becomes visible (`SAFE-ATOMIC`).
- An **in-memory fake** (`FakeVolumeIO`) implements this for unit tests so the
  entire engine is testable without touching a real disk (`TST-FAKE`).

**Backends & capability negotiation (`FR-REMOTE`, Must for UNC; Should for
FTP/SFTP/WebDAV; Could for TFTP).** `IVolumeIO` has multiple implementations —
`LocalVolumeIO` and remote backends in `DriveBender.Backends`. Because the
DriveBender model stores every file *whole*, remote backends do **not** need
efficient random writes: they operate **whole-file** (stage locally, then
put/get the whole object), which fits capacity/archive tiers naturally. Each
backend declares a **capability set** the engine honours:

```csharp
[Flags] public enum BackendCaps {
    RandomRead=1, RandomWrite=2, AtomicRename=4, DurableFlush=8,
    List=16, Delete=32, Timestamps=64, ServerCredentials=128
}
public interface IVolumeIOBackend {
    string Scheme { get; }            // file, unc, ftp, sftp, webdav, tftp
    BackendCaps Caps { get; }
    IVolumeIO Open(MemberDescriptor member, ICredentialResolver creds);
}
```

| Scheme | Random I/O | Atomic rename | Durable flush | Auth | Suitable as |
|---|---|---|---|---|---|
| `file`/`unc` local | ✅ | ✅ (rename) | ✅ (SMB: probe) | OS / stored ref | any tier, incl. fast |
| `sftp` | ✅ (ranged) | ✅ (`rename`) | ⚠️ (`fsync` ext varies) | key / password ref | capacity |
| `ftp`/`ftps` | ⚠️ (`REST`) | ⚠️ (`RNFR/RNTO`) | ❌ | user/pass ref | capacity (whole-file) |
| `webdav` | ⚠️ (`Range`+`PUT`) | ⚠️ (`MOVE`) | ❌ | basic/bearer ref | capacity (whole-file) |
| `tftp` | ❌ | ❌ | ❌ | none | archive only (Could) |
| inside an image or archive (no scheme, §6.0.8) | read only | ❌ | ❌ | that of the outermost file | read-only, never a durable copy (Should) |

- **Capability adaptation (`FR-CAP-ADAPT`, Must):** the engine queries `Caps`
  and degrades gracefully — a backend lacking `AtomicRename` gets a
  put-temp+list-verify+swap emulation with the journal covering the gap; a
  backend lacking `DurableFlush` is **excluded from satisfying
  `minCopiesBeforeAck`** and cannot be the *only* copy of acknowledged data
  (`SAFE-REMOTE`, Must).
- **Credentials (`SEC-CRED`, Must):** all backends take credentials via an
  `ICredentialResolver` that reads the OS credential store (Windows Credential
  Manager / Linux Secret Service / libsecret) by reference — never plaintext in
  the manifest. A credential field therefore accepts only the NAME of an
  already-stored secret: `pool-add-member --credential` and the management API's
  create/add-member bodies resolve the name first and **refuse** what does not
  exist, rather than minting `cred-ref:<value>` out of whatever was passed.
  Without that check a password typed into the field became the reference itself
  and was written to the manifest, which `pool-export` hands out; a secret cannot
  be un-shared afterwards. Refusals quote nothing back, since repeating the value
  would put it in terminal scrollback and CI logs. Covered by
  `CredentialLeakEndToEndTests`, which stores a marked secret and then sweeps the
  registry, the export, the member-disk mirrors and the console for it.
- **Read path (`FR-REMOTE-READ`, Should):** reads from a remote member use ranged
  GET where `RandomRead` is supported; otherwise the file is **staged whole** to a
  local scratch/fast tier on first access and served from there, with the staged
  copy managed by the cache (evictable). Prefer serving a duplicated file's read
  from a **local** copy when one exists (mirror-balancing favours local over
  remote). Large sequential reads from remote prefetch aggressively.
- **Resilience:** remote backends have per-op timeouts, bounded retries with
  backoff, and map transient failures to the offline-member path (`SAFE-OFFLINE`,
  §6.0.5) rather than failing the mount.
- **`FakeRemoteBackend`** simulates each capability profile (missing rename,
  no durable flush, high latency, disconnect) for headless tests (`TST-FAKE`).

### 6.2 VFS contract — `IPoolFileSystem` (CMP-VFS)
The single surface both platform adapters call. Backend-neutral, POSIX-ish;
Win32-only concepts map in the adapter.

```csharp
public interface IPoolFileSystem : IDisposable {
    // lifecycle
    void Mount(MountOptions options);
    void Unmount();

    // metadata
    FileMeta   GetAttributes(string path);
    void       SetAttributes(string path, FileMetaPatch patch);
    IReadOnlyList<DirEntry> ReadDirectory(string path);

    // namespace
    NodeHandle Create(string path, NodeKind kind, CreateFlags flags);
    NodeHandle Open(string path, AccessMode mode, ShareMode share);
    void       Rename(string from, string to, RenameFlags flags);
    void       Unlink(string path);
    void       MakeDir(string path);
    void       RemoveDir(string path);

    // data
    int  Read(NodeHandle h, Span<byte> buffer, long offset);
    int  Write(NodeHandle h, ReadOnlySpan<byte> data, long offset, WriteMode mode);
    void SetLength(NodeHandle h, long length);
    void ReserveRoom(NodeHandle h, long offset, long length); // on every copy, or refused (§6.2.1)
    void Flush(NodeHandle h);          // fsync semantics
    void Close(NodeHandle h);

    // volume-wide
    FsStatistics StatFs();             // total/free as pool aggregate
}
```

**Error contract (`FR-ERRNO`, Must):** every failure maps to a stable
platform-neutral `PoolFsError` enum (NotFound, AccessDenied, Exists, NotEmpty,
NoSpace, IoError, StaleHandle, …); adapters translate to NTSTATUS / errno.
- *Given* an operation the pool could not carry out (member offline, too few copies, I/O error, no space,
  stale handle), *when* an adapter answers it, *then* the log names the error and the reason, the same on
  Windows and Linux: the code alone tells the user nothing.
- *Given* an ordinary answer (not found, exists, not empty, access denied, wrong kind, invalid argument, not
  supported), *then* nothing is logged.

#### 6.2.1 Links, reserved room and extended attributes on Linux

**Symbolic links (`FR-SYMLINK`, Should).** A symbolic link is stored as an ordinary file of 1067 bytes in the
format of Minshall and French, which the SMB clients of Linux (`mfsymlinks`) and macOS use on servers without links:
`XSym`, the length of the target as four digits, the MD5 of the target as 32 lower-case hexadecimal digits, the
target; each ended by a line feed, the whole filled up with blanks. So every member holds links, also FAT, a share or
a cloud store, and duplication, checksums, repair, bin and snapshots treat them as the files they are.

- A file is a link when it has exactly this size, a target of 1 to 1024 bytes, and the MD5 fits. The target is kept
  byte by byte. A longer one is refused with `ENAMETOOLONG`.
- A file that a program has open for writing is shown as a file until it is closed, whatever it holds.
- A link whose content cannot be read is shown as a file, so that it can still be removed.
- Windows shows the 1067 bytes. Copying, moving and renaming there keep the link.
- Links that someone made in a member's folder beside the pool are not touched by this: they are followed, as before.

**Hard links (`FR-HARDLINK`, Should; open).** Until two names of the pool can be one file, `link` is refused with
`EPERM`, the answer of file systems that have none.

**Reserved room (`FR-RESERVE-ROOM`, Should).** `fallocate` without flags takes the room on every reachable copy and
then grows the file. If one copy has too little room, or growing it would take its disk below its `reserveBytes`, the answer is
`ENOSPC`, and the file and the room are as before. A member that cannot reserve (FAT, remote) makes it `ENOTSUP`,
before anything has grown, and the C library then writes the room itself. Holes inside the file count as room it has not got:
they are held against the free space and `reserveBytes` like growth, and a refusal makes them holes again. A file with holes
on a member that cannot name them or make them again is refused with `ENOTSUP`. `FALLOC_FL_KEEP_SIZE` is served within the
file's size; beyond its end, and with every other flag, the answer is `ENOTSUP`. The room belongs to the copies as they
are now: a file that moves to another disk gets there what it holds.

**Extended attributes (`FR-XATTR`, Should; open).** Not kept yet; setting one answers `ENOTSUP`.

| Requirement | Given | When | Then |
|---|---|---|---|
| `FR-SYMLINK` | a folder with 2 copies | `ln -s a b`, then a new mount | `readlink b` gives `a`, and both disks hold the link |
| `FR-SYMLINK` | a git repository with links | it is cloned into the pool | `git status` is clean |
| `FR-SYMLINK` | the stored file of a link | it is copied into the pool | it is the link |
| `FR-HARDLINK` | a file `a` | `ln a b` | `EPERM`, and `a` is unchanged |
| `FR-RESERVE-ROOM` | room on both disks | `fallocate -l 32M f` | both copies occupy 32 MiB |
| `FR-RESERVE-ROOM` | room on one of two disks | `fallocate -l` | `ENOSPC`, neither copy has grown or keeps the room |
| `FR-RESERVE-ROOM` | a file with holes, room for them on one of two disks | `fallocate` of a range inside it | `ENOSPC`, and the holes are holes again |
| `FR-RESERVE-ROOM` | a file with holes, and less usable room than they need above `reserveBytes` | `fallocate` of a range inside it | `ENOSPC`, and nothing was taken |

### 6.3 Path → placement resolver (CMP-PLACE)
Translates a pool-relative path to concrete physical locations and decides where
new data lands.

- **Resolution** (`FR-RESOLVE`, Must): for a path, produce the set of physical
  copies `{(volume, isShadow)}` by consulting Core's `IFile.Primaries` /
  `ShadowCopies`, cached in the metadata cache (§6.5).
- **Placement policy** (`FR-PLACE`, Must) for new/extended files, following the
  tier cascade (§6.7):
  1. Land on the highest eligible tier (RAM → fast → capacity) whose target
     member has free space above its `lowWatermark`.
  2. Within the chosen tier, pick the member by `CFG.placement.strategy`
     (`most-free-space` default, or `round-robin`, `least-used`).
  3. Shadow copies target the member(s) with most free space, never in the same
     physical failure domain as the primary (`SAFE-PHYS`; mirrors existing
     `FixMissingShadowCopies`).
- **Duplication level — definition (normative).** In this PRD the **duplication
  level `D` is the total number of copies** the pool keeps of a file: `D=1` = no
  redundancy (primary only), `D=2` = primary + 1 shadow, `D=k` = primary +
  `(k−1)` shadows. `D≥2` requires ≥ `D` independent failure domains (§6.0.4).
  (The legacy Console `set-duplication --level` used a different convention —
  see open question §15.14; the driver normalises to `D` = total copies.)
- **Invariant** (`SAFE-DUP`, Must): the number of physical copies of a file
  converges to its folder's effective duplication level `D` once background work
  settles; the engine never *reduces* copies below the configured minimum as part
  of normal operation. If `D` exceeds the number of available failure domains,
  the pool keeps the maximum placeable copies and raises a degraded warning
  (`SAFE-PHYS`) rather than silently co-locating copies.

### 6.4 I/O scheduler & multi-drive acceleration (CMP-SCHED)
- **Request-level parallelism** (`FR-PAR`, Must): independent reads/writes to
  files on *different* volumes execute concurrently on per-volume worker queues;
  one slow spindle never blocks I/O to others.
- **Mirror read-balancing** (`FR-MIRROR`, Should): for a duplicated file, large
  reads may be split into byte ranges served in parallel from the primary and
  shadow copies (RAID-1-style read acceleration), bounded by
  `CFG.io.mirrorReadSplitThreshold`. Correctness is verified against a
  single-source read in tests.
- **Per-volume concurrency cap** (`CFG.io.queueDepthPerVolume`): HDD default 2
  (avoid seek thrash), SSD/landing default 8+.
- **Elevator ordering** (Could): within a volume queue, order by offset to
  reduce seeks for HDDs.
- **Concurrency model** (`FR-CONCURRENCY`, Must): a central handle table maps
  open handles → a per-file state object that owns that file's dirty write-buffer
  (single-writer-owner, so no double-write races); reads take a shared lock,
  structural ops (rename/delete/truncate) an exclusive lock; locks are per-file,
  never global, so unrelated files never serialise. Lock ordering is defined
  (parent-before-child for namespace ops) to preclude deadlock; verified by
  stress tests (`TST-PROP`).

### 6.5 Cache subsystem (CMP-CACHE)
Three cooperating sub-caches make up a **cache instance** (§6.5A). Their *sizes*
are not fixed here — they are carved out of the instance's `size` per its
read/write `split` (§6.5A/`FR-CACHE-SPLIT`); the values below are the effective
defaults for the out-of-box `global` instance (`size: 4GiB`, `shared-auto`):

| Cache | Contents | Eviction | Default (global instance) |
|---|---|---|---|
| **Read (page) cache** | file byte ranges keyed by (fileId, aligned block) | **selectable** (default ARC); see below | grows within the shared 4 GiB (auto split) |
| **Metadata cache** | dir listings, stat, path→placement | **selectable** (default LRU) + TTL + invalidation on mutation | 100k entries (sized separately, by count) |
| **Write buffer** | dirty pages pending flush (write-back only) | flush by policy/timer/pressure (not "evicted") | grows within the shared 4 GiB; hard cap → backpressure |

- **Selectable replacement policy** (`FR-EVICT`, Should): the read and metadata
  caches' eviction algorithm is configurable per cache instance (§6.5A/§8):
  **`lru`** (default for metadata), **`arc`** (default for read — scan-resistant),
  **`fifo`**, **`lfu`**, **`clock`**/**`clock-pro`**, **`slru`** (segmented LRU),
  **`2q`**, **`mru`**, **`random`**. All implement one internal
  `ICacheEvictionPolicy` so policies are interchangeable and independently
  unit-tested; the write buffer is drained by write policy (§6.8), not by these.

- **Block size** `caches.<id>.blockSize` default 1 MiB (align read-ahead and page
  cache). **Coherency** (`SAFE-COHERE`, Must): a read after a write to the same
  range in the same mount session always returns the written bytes (read cache
  is updated/invalidated on write). Write buffer is authoritative until flushed.
- **Backpressure** (`FR-BACKP`, Must): when the write buffer hits its hard cap,
  new writes block (or degrade to write-through) rather than growing unbounded
  or dropping data.

### 6.5A Cache scope: global vs. dedicated (CMP-CACHE-SCOPE)
Caches are **allocatable, named instances**, not a single fixed pool-wide buffer
— modelled on PrimoCache/PrimoRAMDisk. A cache instance owns a RAM budget split
across the three sub-caches of §6.5 (read / metadata / write) plus its own block
size, **replacement policy** (`FR-EVICT`: lru/arc/fifo/lfu/clock/clock-pro/slru/
2q/mru/random, chosen independently for the read and metadata caches) and
read-ahead settings. Pools **attach** to a cache instance.

- **Global cache** (`FR-CACHE-GLOBAL`, Must): a default shared instance
  (`cache.id: "global"`) that all pools use unless they opt out. Pools sharing it
  compete for space under a weighted-fair eviction (per-pool `weight`), so a busy
  pool can't fully starve another; hit/occupancy is tracked per pool.
- **Dedicated cache** (`FR-CACHE-DEDICATED`, Must): a pool may attach to its own
  private instance with independent size and tuning — e.g. a **write-optimised**
  pool (large write buffer, aggressive coalescing), a **small-I/O** pool (small
  block size, oversized metadata cache), or a **read-streaming** pool (large read
  cache, wide read-ahead). A dedicated cache's RAM is reserved for that pool and
  not shared.
- **Read/write memory split (`FR-CACHE-SPLIT`, Should)** — each instance chooses
  how its RAM budget is divided between the read cache and the write buffer:
  - **`shared-auto`** (default) — one shared budget; the read/write ratio adapts
    continuously to the live workload (a write-heavy burst grows the write buffer,
    a read-heavy phase grows the read cache), within safety bounds so neither can
    be starved to zero and the write buffer can always drain.
  - **`shared-fixed`** — one shared budget split at a **fixed percentage**
    (e.g. `read: 70%, write: 30%`); the boundary does not move.
  - **`separate`** — **independent** read and write allocations, each with its own
    hard cap (fully isolated; a write flood can't shrink the read cache and vice
    versa).
  - (metadata cache is sized independently of this split, by entry count.)
  Whatever the mode, the instance's total still counts against `cacheHost.maxTotal`
  (`SAFE-RAM-BUDGET`) and the write buffer's durability rules (§6.8, `SAFE-RAM`)
  are unaffected — the split only governs *how much* RAM each side may use.
- **Cache profiles (`CFG.cacheProfiles`, Should)** — named presets users pick as
  a *Vorbild* then tweak: `balanced` (default `shared-auto`), `write-optimized`
  (write-weighted split), `small-io`, `metadata-heavy`, `read-streaming`
  (read-weighted split). Each preset just sets the §6.5 knobs.
- **PrimoCache-style options** each instance exposes: separate read vs. write
  cache sizing; **deferred-write latency** (ties into §6.8); cache **block/
  granularity size**; **read-ahead/prefetch**; optional **dynamic sizing** (grow
  into free host RAM, shrink under memory pressure) vs. fixed reservation;
  include/exclude rules by folder. (An **L2 SSD cache** in PrimoCache terms maps
  onto our **fast tier**, §6.7 — the same physical idea, expressed as tiering,
  not duplicated as a second cache layer.)
- **Machine-wide RAM ceiling (`SAFE-RAM-BUDGET`, Must):** the sum of all cache
  instances (global + every dedicated) is validated against a configurable host
  ceiling (`cacheHost.maxTotal`, default a % of physical RAM) and **may never be
  over-committed**. Fixed reservations are allocated first; dynamic caches share
  the remainder and shrink first under pressure. Configuration that would exceed
  the ceiling is rejected (`CFG-VALIDATE`). This protects host stability
  regardless of how many pools are mounted.
- **Lifecycle:** cache instances are created/resized without unmount where
  possible (`CFG.reload`); shrinking flushes/evicts down to the new cap first
  (never drops dirty write-buffer data — it is flushed per policy, upholding
  `SAFE-NOLOSS`).

### 6.6 Read-ahead (CMP-RA)
- **Sequential detection** (`FR-RA`, Should): detect sequential access per
  handle; prefetch up to `CFG.readAhead.maxWindow` (default 8 MiB) ahead,
  ramping from `minWindow` (default 1 MiB).
- **Adaptive** (Should): grow window on sustained sequential hits, shrink/stop
  on random access; never prefetch across EOF; prefetch respects cache cap and
  is dropped first under pressure.

### 6.7 Storage tiers & the write cascade (CMP-TIER)
Generalises landing zones into an ordered **tier stack** that data cascades down.
Each member declares a tier; the engine writes to the fastest eligible tier first
and migrates downward in the background.

| Tier | Medium | Role | Volatile? |
|---|---|---|---|
| **T0 — RAM** | the write buffer (§6.5) | absorb bursts at memory speed | **yes** — never a durable copy on its own (`SAFE-RAM`) |
| **T1 — fast** | SSD/NVMe members (`role: landing`) | absorb writes durably, fast | no |
| **T2 — capacity** | HDD members, local *or* remote (UNC/FTP/SFTP/WebDAV) | bulk storage + duplication home | no (but remote durability varies, §6.1) |

- **Cascade ingest** (`FR-TIER`, Must): a write goes to **T0 (RAM)** first; when
  the RAM write buffer approaches its cap it spills to **T1 (fast)** if a fast
  member has free space above `lowWatermark`; when T1 is full/absent it spills to
  **T2 (capacity)**. Each downward hop is chosen by placement (§6.3) and honours
  `SAFE-PHYS`.
- **Background drain** (`FR-LZ-DRAIN`, Must): the drainer moves data down the
  stack (T1→T2), creates the required shadow copies to reach the duplication
  level, then frees the upper tier — via Core `CopyToDrive`/`MoveToDrive` +
  `DuplicationManager`, all under the journal. Remote T2 backends drain
  whole-file (§6.1).
- **Watermarks** (`CFG.tiers[*].{high,low}Watermark`, defaults 90% / 75% per
  tier): drain accelerates above `high`; ingest stops using a tier below free =
  `low` and spills down.
- **RAM durability rule** (`SAFE-RAM`, Must): T0 only *accelerates*. A write is
  **never acknowledged from RAM alone** unless the folder's policy is explicitly
  `performance` *and* the user has set `acceptVolatileAck: true` (§6.8); default
  is off. `fsync` always forces data out of RAM to ≥ `minCopiesBeforeAck` durable
  copies before returning.
- **Tier durability caveat** (`SAFE-LZ`, Must): a file present only on one T1
  member with no second copy is at single-drive risk until drained/duplicated;
  `minCopiesBeforeAck` (default 2 for duplicated folders) governs whether that
  state may be acknowledged. A remote T2 member lacking `DurableFlush` cannot be
  the sole durable copy (`SAFE-REMOTE`, §6.1).

### 6.8 Write-policy state machine (CMP-WP)
Per-pool default, per-folder override. Modes:

- **write-through** (`FR-WT`, Must): `Write`/`Flush` do not return success until
  **all required copies** (per duplication level, ≥ `minCopiesBeforeAck`) are
  durably written and fsync'd. Slowest, safest.
- **write-back** (`FR-WB`, Must): return success once data is in the write
  buffer **and** `minCopiesBeforeAck` durable copies exist (default: 1 on the
  landing zone or target volume; 2 for critical folders). Remaining copies +
  migration complete asynchronously.
- **deferred** (`FR-DEF`, Should): write-back plus a coalescing delay
  (`CFG.write.deferWindow`, default 5 s) so bursts to the same file batch into
  fewer physical writes; a hard `maxDeferSeconds` (default 30 s) bounds risk.
- **performance** (`FR-PERF-MODE`, Should): the full tier cascade (§6.7) at
  maximum speed — RAM → fast → capacity — with aggressive coalescing. By default
  it still respects `minCopiesBeforeAck` (ack waits for that many durable T1/T2
  copies, *not* RAM). Only if the user opts in with `acceptVolatileAck: true`
  does it acknowledge from RAM before any durable copy exists (bypassing
  `minCopiesBeforeAck`, §8) — a deliberate speed-over-safety trade the GUI
  surfaces with a clear warning and that `fsync` still overrides (`SAFE-RAM`).
  Intended for scratch/re-creatable data.

State per dirty file: `RamBuffered → Landed(tier,nCopies) → Draining →
Replicated → Clean`. Transitions are journalled (§6.9). `fsync`/`Flush` forces
progression to at least `minCopiesBeforeAck` durable copies before returning
(`SAFE-FSYNC`, Must) — a successful `fsync` is an absolute durability promise
regardless of policy, **including `performance`/`acceptVolatileAck`**.

### 6.9 Journal / write-ahead log & crash recovery (CMP-WAL)
The heart of `G6`. A per-pool append-only journal (sidecar under the pool's
metadata area, ignorable by the original product) records the *intent* of every
non-atomic mutation **before** it touches disk, and a completion record after.

- **Journalled operations** (`SAFE-WAL`, Must): create, rename, delete,
  truncate, landing-zone drain/migrate, shadow-copy creation/removal,
  rebalance moves.
- **Ordering** (`SAFE-ORDER`, Must): intent record fsync'd → perform via
  temp-file + atomic rename (`SAFE-ATOMIC`) → completion record. Data files are
  never mutated in place in a way that can tear.
- **Recovery on mount** (`FR-RECOVER`, Must): replay the journal — roll forward
  completed-but-unacked operations, roll back/clean up incomplete ones (delete
  orphaned `*.TEMP.$DRIVEBENDER`), then run a fast integrity pass that reconciles
  the duplication invariant **and** the out-of-band `(size,mtime)` delta scan
  (§6.15) so externally-modified members are caught before serving. Mount is
  refused (or read-only) only if reconciliation cannot guarantee safety, with a
  clear diagnostic.
- **Guarantee** (`SAFE-NOLOSS`, Must): no operation that was acknowledged to the
  application (write-through success, or write-back after `minCopiesBeforeAck`,
  or successful `fsync`) may be lost or partially applied after any crash.
- **Idempotent replay** (`SAFE-IDEMP`, Must): replay is safe to run any number
  of times; interrupted recovery re-runs cleanly.

### 6.10 Background workers (CMP-BG)
A single scheduler runs cooperative, cancellable, rate-limited jobs so
background work never starves foreground I/O:

- **Drainer** — landing-zone → capacity migration (§6.7).
- **Duplicator** — bring files up to duplication level (reuses
  `DuplicationManager` / `FixMissingShadowCopies`).
- **Balancer** — free-space equalisation (reuses `Rebalancer`); only moves
  *clean, replicated* files; pauses under foreground load.
- **Scrubber** (Should) — idle-time checksum verification, bit-rot repair, and
  out-of-band-change reconciliation (§6.15; reuses/extends `IntegrityChecker`).

`FR-BG-THROTTLE` (Must): background I/O is capped
(`CFG.background.maxThroughput`, default 50% of idle bandwidth, ~0 under active
foreground load) and every job is journalled and resumable.

### 6.11 Configuration resolver (CMP-CFG)
Hierarchical, with effective value = folder override → pool → global default.
Live reload (`CFG.reload`, Should) applies non-structural changes without
unmount. See §8 for the full schema.

### 6.12 Mount host, CLI & platform invocation (CMP-HOST)
`DriveBender.Mount` picks WinFsp/FUSE by OS. Clean unmount flushes all dirty
state and quiesces workers before releasing the mount (`FR-CLEAN-UNMOUNT`, Must).
A mount is always ultimately "mount **this manifest** at **this target**", so
every invocation path resolves to `(manifest, target)`:

- **Core CLI** (`FR-MOUNT-CLI`, Must): `dbmount mount --manifest <path|poolId>
  [--target X:] [--foreground] [--read-only]`, `dbmount unmount <target|poolId>`,
  `dbmount status [--json]`, `dbmount list`. `--target` defaults to the manifest's
  `mount.target`. Exit codes and `--json` are scripting-friendly.
- **Windows — picker** (`FR-MOUNT-WIN-GUI`, Must): from the GUI/Explorer a user
  picks a `*.dbpool.json` manifest and mounts it; a file association + right-click
  "Mount DriveBender pool" is registered.
- **Windows — unattended** (`FR-MOUNT-WIN-CLI`, Must): the same CLI is the
  Task Scheduler / autorun surface — `dbmount mount --manifest C:\pools\media.json
  --target X:` runs headless at logon/boot; also installable as a **Windows
  service** (`dbmount install-service --manifest … --target …`) so the pool
  mounts before login. Credentials for remote members come from the service
  account's credential store.
- **Linux — fstab** (`FR-MOUNT-FSTAB`, Must): ship a `mount.drivebender` (a.k.a.
  `/sbin/mount.fuse.drivebender`) helper so `mount`/`fstab` work natively:
  ```fstab
  /etc/drivebenderutility/pools/media.json  /mnt/media  fuse.drivebender  defaults,_netdev,allow_other  0 0
  ```
  The device field is the **manifest path**; options pass through to the FUSE
  adapter. `_netdev` for pools with remote members. The helper answers once the pool is
  there; a pool that cannot mount is an error with its reason as soon as `dbmount` gives
  up, and one that is not there after 90 s is stopped and is an error too. `umount` ends the
  process, which flushes first.
- **Linux — boot service** (`FR-MOUNT-BOOT`, Must): `dbmount install-systemd --manifest …
  [--owner uid:gid] [--enable] [--now]` sets up an instance of the unit `drivebender-pool@`
  for a pool, `dbmount uninstall-systemd --manifest …` takes it away: the instance is stopped
  and disabled and its settings are removed. The shared unit goes with the last pool, the
  helper as well unless `/etc/fstab` still names a pool. Files and the pool's registration
  stay. The service reads the registry of the machine (`/etc/drivebenderutility`); a pool of a
  user is copied there, and setting it up again takes over newer settings.
- **Whose files** (`FR-MOUNT-OWNER`, Must): with `--owner uid:gid` the pool shows all files as
  that user's, and files and folders it creates or writes belong to that user on every member
  disk that knows owners. A disk that knows none (FAT, a share) is used as it is. Nothing
  outside the member's folder changes its owner, also where a link leads out of it.
- **One engine per pool** (`FR-MOUNT-ONE`, Must): a pool is mounted once per machine, whichever
  user and registry mount it: what the boot service has mounted, no user mounts again.

| requirement | given | when | then |
|---|---|---|---|
| `FR-MOUNT-BOOT` | an installed service | `uninstall-systemd` | stopped, disabled, settings gone; unit and helper go with the last pool |
| `FR-MOUNT-BOOT` | a service that does not stop | `uninstall-systemd` | an error, and nothing is removed |
| `FR-MOUNT-BOOT` | a dashboard of a normal user | "mount at boot" is switched on | it asks for the rights (pkexec); where that is not possible it shows the command |
| `FR-MOUNT-BOOT` | a pool the service has mounted | the dashboard is opened | the pool's card says so, and offers the service instead of "Mount" |
| `FR-MOUNT-OWNER` | `--owner 1000:1000` | that user writes a file in a new folder | both belong to 1000:1000 on every member disk |
| `FR-MOUNT-OWNER` | a link in a member folder that leads out of it | a file is written through it | the file there keeps its owner |
| `FR-MOUNT-ONE` | a pool mounted by root | a user mounts the same pool from their own registry | refused |
| `FR-MOUNT-FSTAB` | the line in `/etc/fstab` | `mount -a`, later `umount` | mounted; then the process ends and the files are on the disks |
| `FR-MOUNT-FSTAB` | a pool that cannot mount | `mount` | an error with the reason, without waiting for the limit |
- **Auto-remount** (Should): on removable/UNC member reappearance the service can
  auto-(re)mount pools flagged `automount: true`.

### 6.13 Cross-platform GUI (CMP-UI)
`DriveBender.App` — an **Avalonia** desktop app (Windows + Linux from one
codebase, MVVM) that is the primary control surface. **Everything configurable in
the manifest/config (§8) is editable here** (`FR-UI`, Must) — the GUI is a
first-class client of the same validated config layer (`CFG-VALIDATE`), never a
parallel settings store.

- **Pool dashboard** — every pool with health at a glance: mounted/target,
  member list with online/offline + physical-volume + tier badges, degraded/
  same-disk/remote-durability warnings (from `PoolHealth`, §6.0.7), free/used per
  tier, duplication coverage.
- **Create/edit wizard** — build a manifest by adding members of any kind (browse
  local folder, pick removable, type UNC, add FTP/SFTP/WebDAV with a
  **credential picker** that stores secrets in the OS keychain, never in the
  manifest); assign tier/role and `reserveBytes`; choose mount target
  (drive letter or directory); import/export/adopt (§6.0.6).
- **Tuning panels** — write policy (incl. `performance` with an explicit,
  clearly-worded volatile-ack opt-in), tier watermarks, read-ahead, per-folder
  overrides via a folder tree, background throttle, and **cache management**:
  create/size named cache instances, attach a pool to the global or a dedicated
  cache, pick the **replacement policy** (LRU/ARC/FIFO/… `FR-EVICT`), the
  **read/write split** (auto / fixed-% / separate, `FR-CACHE-SPLIT`) shown as a
  live-adjustable bar, and a profile — with a live meter of total RAM vs. the
  `cacheHost.maxTotal` ceiling so over-commit is impossible to configure. Every field shows its effective
  (inherited) value and validates live with the same rules the CLI uses; bad
  values are rejected in-form.
- **Live monitoring** (`FR-UI-LIVE`, Should) — real-time charts from the metrics
  stream (§12): cache hit rate, dirty/RAM bytes, per-tier drain lag, per-member
  throughput/latency/queue depth, background job progress; alerts for degraded
  states and single-copy risk.
- **Per-pool live activity view** (`FR-UI-MAP`, Should) — click a pool to open a
  detail screen that shows *exactly what is happening right now*, driven by the
  engine activity stream (`OPS-EVENTS`, §12):
  - **Topology / tier diagram** — RAM (T0) → fast (T1) → capacity (T2, incl.
    remote) tiers and the physical members within each, each node showing live
    used/free, temperature (hot/warm/cold), online/offline, and role.
  - **Data-placement map** — where data currently lives: a browsable folder/file
    tree *and* an aggregate treemap, each node showing which tier/member holds
    its **primary** and **shadow copies** (so a user can see, e.g., "this file is
    on the SSD landing tier, not yet duplicated to capacity"). Scales to large
    pools by aggregating to folder level and lazy-loading detail on drill-down.
  - **Animated flows** (`FR-UI-ANIM`, Should) — active operations rendered as
    animated flows along the edges between nodes: landing-zone drains (T1→T2),
    duplications (member→member), rebalance moves, reads/writes, remote transfers.
    Each flow encodes **direction, throughput, and the item** in motion; hovering
    /clicking a flow reveals file, size, source→destination, and *why* (drain /
    duplicate / rebalance / user I/O). Completed moves settle into the placement
    map so the picture stays truthful.
  - **Playback controls** — pause/resume the animation, filter by activity type,
    and a short rolling history so a burst can be reviewed after it happens.
  - **Cost guard** (`NFR-UI-LIVE`) — the view subscribes to a **sampled/
    coalesced** event feed (rate-limited server-side); it never asks the engine to
    enumerate the whole pool per frame, and rendering degrades to aggregate flows
    when activity is very high, so visualisation never perturbs I/O.
- **Mount controls** — mount/unmount, set automount, install service/systemd unit
  (`FR-MOUNT-BOOT`; whether it is set up, runs or fails is shown),
  copy the equivalent CLI command / fstab line for scripting.
- **UX bar** (`NFR-UI-UX`, Must): responsive, keyboard-navigable, light/dark
  themes, accessible (screen-reader labels, sufficient contrast), consistent on
  both OSes; no action that risks data proceeds without a clear confirmation and
  plain-language explanation. Long operations are async with progress + cancel.
- **Localisation** (`FR-I18N`, Should) — all user-facing strings in the GUI and
  CLI come from resource files (English default + German shipped), selected from
  the OS locale with a manual override; numbers, sizes, dates and times format
  per locale. No user-facing string is hard-coded (enforced by a test). The
  resource system is open to further languages (Could).
- The GUI talks to the mount daemon over a small local IPC/management API so it
  can manage running mounts without hosting the engine itself; it degrades to
  read-only status display if the daemon isn't running.

#### 6.13.1 What the dashboard answers (`FR-UI-ANSWERS`, Must)
The overview, the alarms and the analysis exist to answer the questions below. Whatever none of them
needs is not on those pages. Every answer names the time of the measurement behind it, and "not known"
is an answer of its own: it is never shown as zero, as good or as empty.

| Who asks | Question | Requirement | Measurements (table below) |
| --- | --- | --- | --- |
| administrator | Is every file protected? | `FR-UI-PROTECT` | copy count |
| administrator | What happens if this disk fails? | `FR-UI-LOSS` | copy count, free space, throughput |
| administrator | Which disk gets worse? | `FR-UI-TREND` | disk health, response time |
| administrator | When is the pool full? | `FR-UI-FORECAST` | free and total space |
| administrator | What needs attention, and since when? | `FR-UI-ALARMS` | alarms |
| administrator | What changed, and who or what changed it? | `FR-UI-CHANGES` | change log |
| analyst | How do throughput, operations, response time, cache hits, temperature and fill level develop? | `FR-UI-CHARTS` | everything in the history (§6.16) |
| analyst | How do the disks compare? | `FR-UI-COMPARE` | the same, per member |
| analyst | Where is the bottleneck? | `FR-UI-BOTTLENECK` | operations under way, held back by limits |

**Requirements** (all Must)

- **`FR-UI-PROTECT`** A file is protected when it has as many current copies as its folder asks for.
  Copies on one physical disk are one copy unless the pool allows that, and a copy that missed a write
  is none. Shown are files and bytes that are protected, that have
  too few copies, and that have no reachable copy, plus the list of the last two (the first 10,000 paths
  and the number of the others). A file still being written is counted as such. Parity, snapshots and the
  recycle bin are not copies. The files that are on one disk only are named per disk, the first 1,000.
- **`FR-UI-LOSS`** The answer is per physical disk, since all its members fail together: files and bytes
  that would be lost; those left on a single disk; bytes to copy until every file is protected again;
  whether they fit by the rules of placement (other disk, role, reserve); and how long the copying takes
  at least. The healer copies one file after another and pauses for a second after 16 of them, so the
  time is bytes / speed plus one second per 16 files. The speed is that of the slowest disk involved, its
  highest minute in the last 30 days, capped by its limits. Without a measured speed no time is given.
  Repair starts when the disk returns, at the next mount or on request, not by itself on the loss; the
  overview says so and offers it. "Left on a single disk" are the files which the loss itself brings
  down to one; what is copied are all copies owed after it, those missing before included. When not all
  of it fits, no time is given.
- **`FR-UI-TREND`** A disk gets worse when, between the first and the last reading of the last 30 days, its reallocated sectors, pending
  sectors or media errors have grown; when its spare has shrunk; when its temperature averaged over the
  last week is 5 °C or more above that of the four weeks before; or when its median response time has
  risen by two classes or more over the same periods, with at least 1000 operations counted in each (an hour in which the
  disk was measured for a minute has those of that minute). The temperature needs a day of readings in the last week
  and a week of them in the four before. Wear is answered with the date on which it reaches 100% at the
  pace of the last 90 days, given at least 14 days of it. A disk that is not connected or whose values
  cannot be read is "not known", with the reason; that it got worse stays said.
- **`FR-UI-FORECAST`** A pool is full when a new file no longer gets its copies, which is earlier than when
  no byte is free. With `D` copies and the free space `f` of each physical disk less its reserves, the room for files
  is the largest `x` for which the sum of `min(f, x)` is at least `D · x`; with fewer disks than `D`, their
  number takes its place. The growth is that of the used bytes in the last 28 days, divided by `D`. Its
  mean gives the date; the range comes from the growth over every 7 days within them, the 90th percentile
  for the earliest and the 10th for the latest date, which stays open when that one does not grow; the
  range always holds the date itself. Days without a mount count as days without growth, not as measured. Days on
  which a member was missing or the set of members changed do not count. No date is given with fewer than
  14 days of measurements, without growth, or beyond 5 years. `D` is the pool's own level; folders with
  another level make the answer approximate, which it says.
- **`FR-UI-OVERVIEW`** Each pool begins with a verdict (nothing to do, nothing to do as far as is known,
  needs attention, act now) and what it rests on. `GET /api/pool/overview?pool=` gives the whole answer,
  `GET /api/pool/overview/files?pool=[&disk=]` the names, `POST /api/pool/overview/count?pool=` counts now.
- **`FR-UI-ALARMS`** An alarm has a level (critical, warning), a beginning and an end. One that ends and
  begins again within 24 hours is one entry with a count. An acknowledged alarm is quiet until its level
  rises above the acknowledged one or it begins anew after those 24 hours. The alarms are kept across
  restarts. The process of the mounted pool judges them, a pool that is not mounted keeps them as they
  were; only the stop without an unmount is noticed by whoever next looks at the mounts. What is not known
  (no count yet, health that cannot be read) neither begins nor ends an alarm.
  `GET /api/pool/alarms?pool=` lists them, `POST /api/pool/alarms/acknowledge?pool=&id=` makes one quiet.

  | Alarm | Level | Begins | Ends |
  | --- | --- | --- | --- |
  | files without a reachable copy | critical | found by the copy count | a count finds none |
  | disk offline or silent | warning | 10 s without an answer | 60 s of answers |
  | too few copies | warning | found by the copy count and no repair under way | a count finds none |
  | disk health | warning; critical when failing | classified warning or failing | two readings in a row are better; for temperature, 5 °C below the limit |
  | disk gets worse (`FR-UI-TREND`) | warning | the trend holds | it no longer holds |
  | pool nearly full | warning; critical | full within 30 days or less than 5% room; less than 1% room | one percentage point above |
  | repair failed | critical | a damaged file has no intact copy and too little parity | it is repaired or deleted |
  | pool stopped without an unmount | critical | its process is gone, its registration is not | it is mounted again |

- **`FR-UI-CHANGES`** Each entry has the time, the pool, what was changed, the old and the new value,
  and by what: the dashboard, the command line with the account that ran it, or the pool itself. The dashboard has
  one token and no accounts, so it cannot say who. Logged are settings, roles and limits; members added,
  removed, replaced, lost and returned; mounts and unmounts; repairs with their result; snapshots taken
  and deleted; and the emptying of the bin. A secret never gets in: a credential appears by its
  name, the account and password in a member's address and everything after its `?` are cut out, and the
  value of a setting whose name speaks of a password, secret, token or key is not written. An unmount
  nobody asked for through the program has "not known" for its author. The repairs which the pool makes by
  itself are summed up, one entry a minute at most. `GET /api/pool/changes?pool=[&kind=][&limit=]` gives
  the newest first, `GET /api/pool/changes/export?pool=[&kind=]` all of them as CSV.
- **`FR-UI-CHARTS`** Ranges from one hour to everything there is, now or earlier. A gap stays a gap. A condensed point
  shows its lowest and highest value, where it was measured as it is; what is computed (response time, cache hits,
  fill level) has none. Response time is shown as median and 95th percentile, each as the
  upper bound of its class ("up to 8 ms"), on a scale that doubles; the class above 1024 ms has no bound, 2048 stands
  for it. That of the pool is that of all operations of its members, its temperature that of the hottest disk. Lost and
  returned members, repairs and changed settings are marked from the change log, the newest 1000 of the period. Every
  chart can be read with the keyboard alone: the arrows move through the points, which are spoken.
- **`FR-UI-COMPARE`** One small chart per member, side by side, with the same scale and one unit per axis. A member no
  longer in the pool is shown for the time it was.
- **`FR-UI-BOTTLENECK`** The load of a disk is its operations under way plus those its limits hold back. The bottleneck
  of a period is the disk with the highest load, if that is at least one half on average and more than half of the
  pool's. When the limits of one of its members held that back for longer than it worked, the limit of that member is
  named instead; of several such members the one held back the longest. A disk counts for as long as it was measured. Otherwise the answer is that no disk holds the pool back. Members on one physical disk count
  together. One half, because a single program copying to a disk held to 1 MiB/s was measured to keep 0.5 to 0.8
  operations waiting.
- **`FR-UI-EXPORT`** What a chart shows is exported as CSV with the same points: times in UTC (ISO 8601),
  units in the header, a decimal point in every language, and an empty field for a gap. The same rows are there as a
  table. The dashboard writes the file from the values it has drawn, so the two cannot differ.
- `GET /api/pool/analysis?pool=&from=&to=&points=` gives all of it, with the parameters of §6.16; `from=first` begins
  with the history. All lines share one row of `times`, and `null` is a gap.

**Measurements**

| Measurement | How often | Kept | Cost |
| --- | --- | --- | --- |
| Throughput, operations, response time, cache hits, free and total space, reachable | every 5 s | 5 s for 3 days, 1 min for 30 days, 1 h for 5 years (§6.16) | about 70 MB for four members |
| Disk health: temperature, wear, spare, sectors, media errors | every 5 min, repeated in the frames between | as above | one `smartctl` per member, beside the statistics |
| Response time classes: operations per second in each of 15 classes, up to 0.125 ms and doubling to 1024 ms, and above | every 5 s, zeros included | as above, without extremes | with the next row about 50 MB for four members |
| Operations under way (time spent in calls / time passed) and held back by limits, per member | every 5 s | as above | see above |
| Copy count: files, bytes and largest file per combination of physical disks and level asked for | see below | the last result; files and bytes with too few copies also in the history | lists every folder: 1.1 s per 100,000 files with two copies (SSD, names cached) |
| Alarms | judged once a second, from what is already measured | the open ones and 1000 ended ones | below 1 MB |
| Change log | on each change | the newest 8 MiB per pool, in files of 1 MiB | one line per change |

- **Why classes.** A percentile cannot be averaged, operations per class can: the 95th percentile of
  a year is as exact as that of a minute. The average response time of §6.16 is a smoothed one, made for
  placement, and cannot give a percentile.
- **The limits of §6.16 hold.** With the new values, frames of 5 s reach back less than 3 days from
  12 members on; at 24 members the levels keep about 1.4 days, 17 days and 3.5 years.
- **The copy count** runs in the process of the mounted pool, beside its I/O: a minute after the mount,
  when a member is lost or returns, when a repair has run dry, on request, and otherwise once a day. It
  rests at least ten times as long as the last one took, unless it is requested. It holds one folder at a
  time, so its memory does not grow with the pool, and a silent member ends it without a result.
- **After a loss** the files that were only on the lost disk can no longer be listed, so they are taken
  from the last count before it, until one is written anew or its member is taken out of the pool. An
  unmounted pool shows its last count, with its time.
- Alarms, change log and last count lie beside the history and follow its rules: written by whoever
  notices the change, a torn end costs that entry only, and a full disk never disturbs the pool.

**Scenarios**

| Requirement | Given | When | Then |
| --- | --- | --- | --- |
| `FR-UI-PROTECT` | a pool with 2 copies, one folder set to 1 | every file is whole | everything is protected, the files of that folder included |
| `FR-UI-PROTECT` | a copy that was deleted on its disk by hand | the next count is done | the file is in the list, with the time of the count |
| `FR-UI-PROTECT` | an unmounted pool counted yesterday | the overview is opened | yesterday's numbers with their age, no drive is walked |
| `FR-UI-LOSS` | three disks, 2 copies, one file with a single copy | its disk is asked about | one file lost; the others named as left on a single disk |
| `FR-UI-LOSS` | the answer for a disk was given | that disk is taken out of the running pool | exactly the files named cannot be read, and repair copies the bytes named |
| `FR-UI-LOSS` | two disks, 2 copies | either is asked about | nothing lost, no room to repair: there is no other disk |
| `FR-UI-LOSS` | two members on one disk | that disk is asked about | one answer covering both |
| `FR-UI-TREND` | 8 reallocated sectors for a year | the disk is judged | its health is a warning, but it does not get worse |
| `FR-UI-TREND` | `smartctl` may not open the disk | the disk is judged | "not known" and the reason, not "healthy" |
| `FR-UI-FORECAST` | 1 copy, 10 GB more each day, 600 GB free | the forecast is made | 60 days, earliest and latest the same |
| `FR-UI-FORECAST` | 1 copy, 200 GB every tenth day (three times in the 28 days), 2000 GB free | the forecast is made | 93 days, 70 at the earliest, the latest open |
| `FR-UI-FORECAST` | a pool that shrinks, or 13 days of measurements | the forecast is made | no date, and why |
| `FR-UI-FORECAST` | 2 copies, disks with 4 TB and 1 TB free | the room is asked for | 1 TB of files, not 2.5 TB |
| `FR-UI-ALARMS` | a disk that drops out ten times in an hour | the alarms are opened | one entry, count 10, with its first beginning |
| `FR-UI-ALARMS` | an acknowledged health warning | the disk is classified as failing | the alarm is back, critical |
| `FR-UI-ALARMS` | an open, an ended and an acknowledged alarm | the pool and the dashboard are started again | all three are as they were |
| `FR-UI-ALARMS` | a mounted pool whose process is killed | the dashboard looks at the mounts | critical: stopped without an unmount; it ends with the next mount |
| `FR-UI-ALARMS` | a file damaged on every copy | it is deleted, or written anew | "repair failed" ends; renaming it changes nothing |
| `FR-UI-CHANGES` | two processes write at once, and one was killed in the middle of a line | the log is read | every whole entry is there, only the torn one is missing |
| `FR-UI-CHANGES` | a share whose address holds a password | it is added and its limit is changed | both entries are there, the password is neither in the log nor in its export |
| `FR-UI-CHARTS` | a member silent for an hour | the day is shown | a gap in its line, not a zero |
| `FR-UI-CHARTS` | 990 operations of 1 ms and 10 of 200 ms in a minute | the minute is shown | median and 95th percentile up to 1 ms, and the 10 in their class |
| `FR-UI-CHARTS` | a slow disk there for a minute of an hour, beside a fast one | the hour is shown | the pool's percentiles count the operations of that minute, not an hour of them |
| `FR-UI-COMPARE` | an SSD and a hard disk | they are compared | both charts have the same scale and unit |
| `FR-UI-BOTTLENECK` | three disks, one answering ten times slower, under steady writes | the period is analysed | that disk is named |
| `FR-UI-BOTTLENECK` | a disk held to 1 MiB/s | files are copied to it | its limit is named, not the disk |
| `FR-UI-BOTTLENECK` | two members on one disk, one busy and held back a little, one held back for longer than it worked | the period is analysed | the limit of the second is named |
| `FR-UI-EXPORT` | a chart with a gap, German locale | it is exported | the same points, decimal points, an empty field in the gap |

### 6.14 Optional per-pool trash (CMP-TRASH)
`FR-TRASH` (Should): when enabled for a pool, `Unlink`/`RemoveDir` moves items to
a hidden pool trash (`.drivebenderutility/trash/…`, kept out of the mounted
namespace, `FR-HIDE`) instead of deleting all copies, so deletes are recoverable.

- **Retention** (`CFG.trash.*`): keep until an age (`retention`, default 7 days)
  and/or a size cap (`maxSize`, default 5% of pool) is exceeded, then auto-purge
  oldest-first. Trashed bytes count toward pool usage and are shown in the GUI.
- **Space relief** (`trash.dropDuplicatesInTrash`, default on): trashed items may
  be reduced to a single copy to reclaim space while still being restorable.
- **Operations**: `pool trash list|restore|purge` (CLI) and a GUI trash view;
  restore returns the item to its original path and re-establishes duplication.
- **Safety**: trash moves are journalled (`SAFE-WAL`); a same-volume move is a
  rename (cheap), cross-tier is a move; purge is a real delete of all remaining
  copies. Disabled by default → deletes are permanent (today's behaviour).
- **Non-goal for v1**: OS-native Recycle Bin integration on Windows (Could, §3.3);
  the built-in pool trash works identically on both platforms.

### 6.15 Integrity: checksum DB, scrub & out-of-band detection (CMP-SCRUB)
DriveBender stores no checksums, and — critically — a manifest pool's members are
ordinary folders/drives that may be **written to outside the driver** (mounted on
another machine, edited directly, touched by Division-M). This component both
finds silent **bit-rot** and safely reconciles **out-of-band (OOB) changes**.

- **Checksum database** (`FR-CHECKSUM`, Should): a per-pool DB (redundant sidecar
  like the manifest, `SAFE-MANIFEST`-style) records, per physical copy,
  `{ memberId, relPath, size, mtime, fastHash, verifiedAt }` (fast hash =
  xxHash3/BLAKE3; an optional `strongHash` for paranoia mode). Entries are
  written **on the write path** (the data is already in RAM at flush, so no extra
  read) and updated atomically with the file via the journal.
- **Scrubber** (`FR-SCRUB`, Should): a background/idle, throttled job
  (`CFG.background.scrubberSchedule`) re-hashes copies and compares to the DB and
  across copies. A quick pass uses `(size, mtime)` to skip unchanged files; a
  deep scrub re-hashes everything (Could, §3.3). Reuses/extends
  `IntegrityChecker`.
- **Change classification** (`SAFE-OOB`, Must) — on any detected divergence
  between a copy and its DB entry, classify **before** acting:
  1. **Bit-rot / silent corruption** — content hash differs but `(size, mtime)`
     match the DB (the FS layer never saw a write). → **Repair** from a copy whose
     hash matches the DB; quarantine the corrupt copy; alert. If *no* copy
     matches the recorded hash → mark **unrecoverable**, alert, and never
     overwrite the last data.
  2. **Legitimate out-of-band edit** — content hash differs *and* `(size, mtime)`
     advanced beyond the DB. → **Accept** the changed copy as authoritative,
     refresh the DB, invalidate caches for that path, and re-propagate the new
     content to the other copies (bringing duplication back in sync). Logged as an
     external edit, not an error.
  3. **Conflict** — two or more copies diverged *inconsistently* (both edited
     out-of-band to different content), or the heuristic is ambiguous (e.g. equal
     mtime, different hash across copies). → **Never auto-resolve destructively**:
     keep all versions (quarantine the losers under `.drivebenderutility/conflicts/`),
     surface a conflict for user/GUI resolution.
- **Mount-time reconciliation** (`FR-OOB-MOUNT`, Must): because a member may have
  been used elsewhere while unmounted, mount runs a fast `(size, mtime)` delta
  scan (full hashing deferred to the scrubber / on first access) and applies the
  same classification, so the pool converges to a correct, cache-coherent state
  before serving stale data.
- **Heuristic honesty** (`SAFE-OOB`): mtime can be spoofed or skewed (removable
  media across machines with different clocks), so classification is
  **conservative** — when unsure it treats the case as a *conflict* (keep
  everything) rather than guessing; it never deletes or overwrites the only
  remaining copy of any content.

### 6.16 Measurement history (CMP-HIST)
`FR-HISTORY` (Must): what a mounted pool measures is kept on disk, so that a trend, a comparison or
the night before a failure can be looked at afterwards.

**What is measured.** A *reading* is one value of one *metric* for one *subject*: the pool or one of
its members. A *frame* holds the readings of one moment.

| Subject | Metrics |
| --- | --- |
| pool | read and write rate, operations per second (the sum of its members'), cache hits and misses per second, files waiting to be written, files and bytes with too few copies or none in reach (as last counted), free and total space |
| member | read and write rate, operations per second (reads, writes, flushes and changes of names), response time, operations per second in each response time class, operations under way and held back by limits (§6.13.1), free and total space, reachable (1 or 0), temperature, wear used, spare left, reallocated and pending sectors, media errors |

A value that is not known is left out, never written as 0: the space of an unreachable member or of a
remote that reports none, the response time of a member nobody used since the last frame, and SMART
values a device does not report. Hits and misses are kept rather than the hit rate, because a rate of
rates cannot be averaged.

**Levels.** Each level keeps at least its span of *mounted* time and then drops its oldest part:

| Level | One frame per | Kept | Limit per pool |
| --- | --- | --- | --- |
| `5s` | 5 seconds | 3 days | 96 MiB |
| `1m` | minute | 30 days | 128 MiB |
| `1h` | hour | 5 years | 128 MiB |

The limits are hard; a pool with so many members that it reaches one keeps a shorter span. A condensed
frame has the mean, the lowest and the highest value, so a short peak is still there after years; the response time
classes have the mean only. A reading that was not in all of the measurements of its period (a member that came, went or
was away) also keeps in how many it was, so that a minute of it does not count like the whole hour.

**Files** (`SAFE-HISTORY`, Must). `<config root>/history/<pool id>/<number>.<level>.hist`, a ring of
append-only segments; the oldest segment is deleted when a new one starts.

- The mounting process is the only writer (it holds the pool's mount lock); the daemon only reads.
- Every frame carries its length and a checksum. After a crash or a power cut the torn end is cut off;
  a damaged frame costs that frame, not the rest of its segment.
- A killed process loses at most the frame under way. A power cut loses at most the last minute.
- The minute and hour under way are not lost with the process: they are rebuilt from the finer level.
- Retention counts segments, not dates, so a wrong clock never deletes the history. When the clock goes
  back a new segment starts.
- A history that cannot be written (disk full, no permission) is reported once in the log and retried;
  it never fails or delays file I/O.
- While a member hangs the statistics of its pool stand still (NFR-UI-STEADY), and so does its history: a
  gap, not a repeated value.
- Forgetting a pool keeps its history, since the pool can be recovered; deleting or purging removes it.

**Reading.** `GET /api/pool/history?pool=&from=&to=&points=&metric=&member=` answers from any level, for a
mounted or unmounted pool. `from`/`to` are Unix seconds or ISO 8601 (default: the last 24 hours),
`points` is the most points per series (default 600, at most 5000), `metric` a comma-separated list, and
`member` a member id or `pool`. The answer names its `stepSeconds`; each point is
`[unix seconds, mean, lowest, highest]`. A distance of more than two steps between points means that
nothing was measured there. The coarsest level that is fine enough is used, continued by coarser levels
where it does not reach back far enough and by finer ones for the period not condensed yet.

---

## 7. Functional requirements — filesystem semantics

| ID | Priority | Requirement (given-when-then acceptance) |
|---|---|---|
| FR-CREATE | Must | *Given* a valid parent, *when* an app creates a file, *then* it appears in the pool namespace and is placed per §6.3. |
| FR-READ | Must | *When* reading any offset/length within a file, *then* exact bytes are returned; reads past EOF return 0. |
| FR-WRITE | Must | *When* writing at any offset (incl. sparse/append), *then* the file reflects the write per the active policy; overwrites and holes handled. |
| FR-TRUNC | Must | `SetLength` grows (zero-fill) or shrinks correctly across all copies. |
| FR-RENAME | Must | **Namespace-atomic** within the pool (the name flips atomically on every member holding a copy, journalled); a cross-folder move then reconciles the *destination* folder's duplication level in the background under the journal (may transiently over/under-duplicate, never lose data). Overwrite-on-rename respects `RenameFlags`. |
| FR-DELETE | Must | Unlink removes **all** primary + shadow copies and journals it; no orphan copies remain. If pool trash is enabled (`FR-TRASH`, §6.14) the copies are moved to the hidden trash instead of purged, and are restorable until retention/size limits purge them. |
| FR-DIR | Must | mkdir/rmdir/readdir consistent across volumes; the pool presents a single merged namespace; `FOLDER.DUPLICATE.$DRIVEBENDER` and `*.$DRIVEBENDER` sidecars are **hidden** from the mounted view (`FR-HIDE`, Must). |
| FR-STAT | Must | Size = logical size (not sum of copies); timestamps preserved; `StatFs` reports pool aggregate free/total with duplication overhead accounted, `reserveBytes` subtracted, and members sharing a physical volume de-duplicated. Members whose backend cannot report capacity (some FTP/WebDAV) are excluded from the free/total aggregate with a documented convention, not counted as zero or infinite. |
| FR-ATTR | Should | Attributes/mode/timestamps settable; Win32 attributes ↔ POSIX mode mapped best-effort; xattr/ADS passthrough best-effort. |
| FR-SHARE | Should | Windows share modes & byte-range locks honoured within the mount; advisory locks on Linux. |
| FR-CONCURRENT | Must | Concurrent handles to the same file behave per platform norms; no cache incoherence (§6.5). |
| FR-BIGFILE | Must | Files larger than any single free region are still limited to one volume (whole-file model) — if no single volume fits, return `NoSpace` clearly (documented limitation). |
| FR-NOTIFY | Should | Emit filesystem change notifications so Explorer/`inotify` consumers refresh live (WinFsp notify / FUSE `inval`), for both foreground ops and background moves that alter placement (not the merged name). |
| FR-LINK | Should | Symbolic links on Linux on every kind of member, hard links refused with `EPERM` until the pool can hold them (§6.2.1). Device and FIFO files are reported as `NotSupported`, so that `pjdfstest` outcomes are deterministic. |
| FR-INODE | Must | Each node has a **stable 64-bit file id** for the mount session (consistent `st_ino` / WinFsp index number), preserved across rename and required for hardlink identity; ids survive remount deterministically. |
| FR-CASE | Must | Case sensitivity follows the mount platform (Windows case-insensitive/‑preserving, Linux case-sensitive). Cross-member **name collisions** (same relative path, distinct files, not primary/shadow) resolve by a deterministic rule (documented) and are surfaced as an integrity issue, never silently shadowing data. |
| FR-PERMS | Should | Ownership/permissions are **passed through** to the backing store: POSIX uid/gid/mode on Linux, ACLs on NTFS; FUSE `uid`/`gid`/`umask` and `allow_other` mount options supported. Where a backend can't represent perms (FTP/WebDAV/TFTP), a documented default mode is presented and set-perm returns `NotSupported` rather than lying. |
| FR-ATIME | Should | `atime` update policy configurable (`relatime` default, `noatime` for performance); `mtime`/`ctime`/`btime` preserved at the backing store's precision. |
| FR-MULTI | Must | Multiple pools mount simultaneously in one host/daemon, sharing the global cache budget and background scheduler without cross-pool interference or a shared failure. |

---

## 8. Configuration schema & tuned defaults (`CFG-*`)

Config is JSON (YAML accepted). Resolution order (lowest→highest): built-in
defaults → global file → **pool config** → per-folder override → **per-member**
overrides (`memberOverrides`, e.g. per-member `queueDepth` or `network`). For a
**manifest pool** the pool config *is* the manifest's `defaults` / `folders` /
`memberOverrides` blocks plus the `members` identity array (§6.0.1) — one file
defines membership *and* tuning; for a **native pool** it is a separate per-pool
file keyed by pool GUID/name. Machine-global keys (`cacheHost`, `caches`) live in
the **global** config file, not in a per-pool manifest; a manifest attaches to a
cache by name via `cache.use` (or defines one inline via `cache.dedicated`). All
keys optional; omitted keys inherit. Defaults below are the **performance-tuned
out-of-box** values (`CFG-DEFAULT`, Must: zero-config mount must be safe and fast
on typical HW).

```jsonc
{
  "pool": "MediaPool",                     // pool name or GUID; omit for global defaults
  "mount": {
    "target": "P:",                        // Windows drive letter, dir path, or Linux mountpoint
    "readOnly": false,
    "volumeLabel": "MediaPool"
  },
  "write": {
    "policy": "write-back",                // write-through | write-back | deferred | performance
    "minCopiesBeforeAck": 2,               // hard safety floor for duplicated folders; 1 for non-duplicated
    "deferWindow": "5s",
    "maxDeferSeconds": 30,
    "acceptVolatileAck": false,            // performance-mode only: ack from RAM before a durable copy (risky)
    "fsyncIsDurable": true,                // fsync always forces min-copies durability (cannot be disabled)
    "closeIsDurable": false                // POSIX: close returns at once, the file is durable within ~1 s; true = every close waits for disk
  },
  // ── cache scoping (global-scope keys; §6.5A) ──────────────────────────────
  "cacheHost": {
    "maxTotal": "50%"                      // machine-wide RAM ceiling for ALL caches; never over-committed
  },
  "caches": {                              // named, allocatable cache instances
    "global": {                            // the default shared instance
      "profile": "balanced",
      "size": "4GiB",                      // total RAM budget for this instance (read+write share)
      "split": { "mode": "shared-auto" },  // shared-auto | shared-fixed | separate
      "blockSize": "1MiB",
      "readEviction": "arc",               // lru|arc|fifo|lfu|clock|clock-pro|slru|2q|mru|random
      "metadataEntries": 100000, "metadataTtl": "30s",
      "metadataEviction": "lru",
      "dynamic": true                      // grow into free RAM, shrink under pressure
    },
    "media-dedicated": {                    // read-weighted, fixed split, isolated read/write
      "profile": "read-streaming", "size": "8GiB", "readEviction": "slru", "dynamic": false,
      "split": { "mode": "shared-fixed", "read": "80%", "write": "20%" }
    },
    "db-dedicated": {                        // write-optimised: fully separate read/write pools
      "profile": "write-optimized",
      "split": { "mode": "separate", "readCacheMax": "512MiB", "writeBufferMax": "4GiB" }
    }
  },
  // ── per-pool cache attachment ─────────────────────────────────────────────
  "cache": {
    "use": "global",                       // attach to a named instance…
    "weight": 1.0,                         // …fair-share weight when sharing "global"
    // — OR — define a dedicated instance inline for this pool only:
    "dedicated": null                      // e.g. { "profile": "write-optimized", "writeBufferMax": "2GiB" }
  },
  "readAhead": {
    "enabled": true,
    "minWindow": "1MiB",
    "maxWindow": "8MiB",
    "adaptive": true
  },
  "io": {
    "queueDepthPerVolume": { "hdd": 2, "ssd": 8 },
    "mirrorReadSplitThreshold": "8MiB",    // reads ≥ this may split across copies
    "elevatorOrdering": true
  },
  "placement": {
    "strategy": "most-free-space",         // most-free-space | round-robin | least-used
    "shadowNeverSamePhysical": true
  },
  "tiers": {                               // the write cascade (§6.7); RAM (T0) is the cache.writeBufferMax above
    "fast":     { "members": [],           // e.g. ["SSD-1"]; empty = no fast tier
                  "highWatermark": "90%", "lowWatermark": "75%", "drainConcurrency": 2 },
    "capacity": { "members": ["*"],        // "*" = all members not assigned to another tier
                  "highWatermark": "95%", "lowWatermark": "85%" }
  },
  "memberOverrides": {                     // per-member tuning keyed by memberId or path
                                           // (member *identities* live in the manifest `members` array, §6.0.1)
    "\\\\server\\share\\pool": {
      "scheme": "unc", "tier": "capacity", "network": true,
      "credential": "cred-ref:MyPool-server",
      "timeout": "30s", "retries": 3, "queueDepth": 4
    },
    "sftp://backup.example/pool": {
      "scheme": "sftp", "tier": "capacity", "network": true,
      "credential": "cred-ref:MyPool-sftp", "wholeFile": true
    }
  },
  "background": {
    "maxThroughput": "50%",                // of idle bandwidth; ~0 under foreground load
    "balancerEnabled": true,
    "duplicatorEnabled": true
    // scrubber schedule lives under "integrity" below
  },
  "safety": {
    "journalEnabled": true,                // cannot be false in Must-tier
    "refuseMountOnUnrecoverable": true,
    "verifyDrainWithChecksum": true
  },
  "integrity": {                           // checksum DB, scrub & out-of-band detection (§6.15)
    "checksumDb": true,
    "fastHash": "xxh3",                    // xxh3 | blake3
    "strongHash": null,                    // e.g. "blake3" for paranoia mode; null = fast only
    "onExternalEdit": "accept-newest",     // accept-newest | conflict-only | read-only-until-reconciled
    "verifyReads": "blocks",               // never | before | after | blocks — blocks: check each shard as served against its block index
    "parity": 2,                           // Reed-Solomon parity shards per stripe of 32: 0 | 1 | 2 | 4 | 8 | 16
    "blockIndexMinSize": "1",              // files from this size up get a block index (hashes + parity); 1 = every file
    "scrubberSchedule": "idle-weekly",     // (also under background); quick vs deep per §6.15
    "deepScrubSchedule": null              // e.g. "monthly"; full re-hash (Could)
  },
  "trash": {                               // optional per-pool recycle (§6.14)
    "enabled": false,                      // off = deletes are permanent (default)
    "retention": "7d",
    "maxSize": "5%",
    "dropDuplicatesInTrash": true
  },
  "locale": "auto",                        // auto | en | de … (GUI/CLI language, §6.13)
  "folders": {                             // per-folder overrides (glob or path)
    "Documents/**": { "write": { "policy": "write-through", "minCopiesBeforeAck": 2 } },
    "Scratch/**":   { "write": { "policy": "performance", "acceptVolatileAck": true }, "duplication": 0 }
  },
  "observability": {
    "logLevel": "info",
    "metrics": { "enabled": true, "endpoint": "127.0.0.1:9723" }
  }
}
```

`CFG-VALIDATE` (Must): config is validated on load; invalid values are rejected
with a precise message and the mount refuses to start rather than silently
falling back to unsafe behaviour. `CFG-SAFE-FLOOR` (Must): with duplication level
`D` (total copies, §6.3), `minCopiesBeforeAck` may never exceed `D` nor be set
below 1; for duplicated folders (`D≥2`) the effective floor is `min(2, D)`.
`acceptVolatileAck` is rejected unless `policy: performance`, never weakens
`fsync`, and — because it acknowledges before *any* durable copy exists — it
**bypasses `minCopiesBeforeAck`** (the two are mutually exclusive at ack time);
the GUI/CLI must echo an explicit volatility warning when it is enabled. Tier
membership may be expressed by a member's `role`/`tier` (§6.0.1) or by
`tiers[*].members`; all sources for a given member must agree, else reject.

`CFG-SCHEMA` (Must): manifest, config, and journal each carry a `schema` version.
A newer app reads older versions and migrates on write (atomically, keeping a
backup); an older app refuses a newer **major** version with a clear message
rather than misinterpreting it. Unknown keys are preserved on rewrite (forward
compatibility) so a future field isn't dropped by an older GUI.

---

## 9. Non-functional requirements

| ID | Priority | Requirement |
|---|---|---|
| NFR-PERF-READ | Must | Sequential read of a duplicated large file ≥ 1.6× single-drive throughput with mirror read-balancing enabled (measured, §11.4). |
| NFR-PERF-WRITE | Must | Write-back ingest to an SSD landing zone sustains ≥ 90% of that SSD's raw sequential write speed until drain backpressure. |
| NFR-PERF-META | Should | Cached `readdir`/`stat` for a 10k-entry directory returns in < 5 ms after warm-up. |
| NFR-LATENCY | Should | Cached read latency < 200 µs; uncached small read adds one physical seek+read only. |
| NFR-SCALE | Should | Correct operation with pools up to 24 volumes and 10M files; memory scales with cache caps, not file count. |
| NFR-STABILITY | Must | 72 h soak under mixed fio/Explorer load with zero leaks, zero corruption, zero deadlocks. |
| NFR-PORT | Must | Identical VFS behaviour on Windows & Linux for the shared contract (verified by a shared conformance suite). |
| NFR-RESOURCE | Should | Idle mount < 100 MB RSS excluding configured caches. |
| NFR-OBSERV | Should | Structured logs via `DriveBender.Logger`; optional metrics (cache hit rate, queue depth, dirty bytes, drain lag, per-volume IOPS/throughput). |
| NFR-PERF-RAM | Should | With `performance` mode, burst writes fitting the RAM buffer complete at ≥ memory-bandwidth-bound speed; sustained writes step down to the fast-tier rate without stalling foreground. |
| NFR-REMOTE | Should | A remote capacity backend never blocks foreground I/O to local members; remote drain proceeds within its bandwidth and retries transient errors without failing the mount. |
| NFR-UI-XPLAT | Must | The GUI builds and runs from one codebase on Windows and Linux with equivalent functionality. |
| NFR-UI-UX | Must | GUI is responsive (<100 ms UI feedback), keyboard-navigable, themed (light/dark), accessible (labels + contrast), and never risks data without a clear confirmation. |
| NFR-UI-LIVE | Should | Dashboard metrics update at ≥ 1 Hz with negligible engine overhead (< 1% CPU). |
| NFR-UI-STEADY | Must | One drive, share or remote that stops answering costs the dashboard that member only: frames keep coming at 1 Hz, the member is shown as not answering with the time it was last seen and its last known space, and every other pool stays manageable. A call that is not back within its limit (3 s for a drive, 10 s for a remote) counts as no answer, and the drive is not asked again until that call returns. What stands still says so: statistics older than 5 s carry their age, and the live indicator reports a connection that has brought no frame for 5 s. |
| NFR-UI-APPLY | Must | Saving a setting never waits for a drive walk and never interrupts the live connection: the new value is in the next frame, and a mounted pool keeps publishing its metrics while it applies the change. A manifest copy that could not be written to a silent member is reconciled at the next mount (SAFE-MANIFEST); "no answer" is never taken for "no marker". |
| NFR-HISTORY | Must | Keeping the history of a pool costs < 1% CPU and at most 352 MiB on disk (about 70 MB for four members), and never delays file I/O (§6.16). |

---

## 10. Data-safety model (`SAFE-*`) — consolidated

The safety guarantees are the product's core promise. Summary of the invariants
enforced and tested:

1. `SAFE-NOLOSS` — no acknowledged write is ever lost after any crash.
2. `SAFE-ATOMIC` — content becomes visible only via temp-write + fsync + rename;
   no torn files.
3. `SAFE-WAL` / `SAFE-ORDER` — intent journalled and fsync'd before mutation;
   completion after.
4. `SAFE-IDEMP` — recovery/replay is idempotent and resumable.
5. `SAFE-DUP` — duplication level is an invariant the system converges to and
   never violates downward during normal operation.
6. `SAFE-COHERE` / `SAFE-FSYNC` — cache is coherent; fsync is an absolute
   durability barrier.
7. `SAFE-LZ` — single-copy-in-landing-zone risk is explicit and governed by
   `minCopiesBeforeAck`.
8. `SAFE-COMPAT` — on-disk format stays DriveBender-compatible; sidecars are
   removable leaving a valid pool.
9. `SAFE-DEGRADE` — on drive loss/full/IO error, the mount stays up where
   possible, degrades read-only or errors specific ops cleanly, and never
   corrupts surviving data.
10. `SAFE-MANIFEST` — the pool manifest is stored redundantly (registry + every
    member); a pool is reconstructable from any single member marker; manifest
    writes are atomic and versioned.
11. `SAFE-PHYS` — duplicate copies never share a physical volume/failure domain,
    even when members are subfolders of the same disk.
12. `SAFE-OFFLINE` — offline/removable/unreachable members degrade gracefully,
    reroute writes, defer owed duplication, and reconcile on return; no data
    loss or corruption across member disappearance.
13. `SAFE-NONDESTRUCTIVE` — creating/adding a member never destroys pre-existing
    data in a chosen folder without explicit `--force`.
14. `SAFE-RAM` — the RAM tier never counts as a durable copy; no write is
    acknowledged from RAM alone unless `performance` + `acceptVolatileAck`, and
    `fsync` always forces RAM out to durable copies regardless of mode.
15. `SAFE-REMOTE` — a remote backend lacking durable-flush can never be the sole
    durable copy of acknowledged data; capability gaps (no atomic rename) are
    covered by journalled emulation, not silently ignored.
16. `SAFE-OOB` — out-of-band changes and bit-rot are detected via the checksum DB
    and classified conservatively (corruption vs. legitimate external edit vs.
    conflict); repair/accept/quarantine never overwrites or deletes the last copy
    of any content, and ambiguity is kept (never guessed) for user resolution.
17. `SAFE-NEST-*` — a member inside an image or archive is never written to, never
    counts as a durable copy, never brings back what the pool has replaced or deleted,
    and never gives a mixture of two versions of its outermost file (§6.0.8).

Every `SAFE-*` requirement has at least one dedicated fault-injection test
(§11.3). **A `SAFE-*` regression is release-blocking.**

---

## 11. Test strategy (`TST-*`)

Follows the house standard: TDD/BDD, ISTQB given-when-then, equivalence classes,
boundary values, exceptional cases — never happy-path-only. NUnit +
FluentAssertions + Moq, categorised (`Unit/Integration/EndToEnd/Performance/
Regression` × `HappyPath/EdgeCase/Exception`) so CI can gate the pure-unit tier
headlessly (matches existing `ci.yml` split).

### 11.1 Unit tests (`TST-UNIT`, Must)
Every engine component is unit-tested against the **`FakeVolumeIO`** in-memory
backend (`TST-FAKE`) — no real disk, fully deterministic, runs in CI's headless
tier. Coverage per component:

- **Cache**: hit/miss/evict; boundary block alignment (offset 0, blockSize-1,
  blockSize, EOF-1, EOF, past-EOF); coherency after overlapping writes;
  backpressure at hard cap; concurrent readers/writer.
- **Eviction policies (`FR-EVICT`)**: each `ICacheEvictionPolicy`
  (lru/arc/fifo/lfu/clock/clock-pro/slru/2q/mru/random) unit-tested against a
  known access trace for the expected victim order and hit-rate ordering
  (e.g. arc/slru beat lru under scan; fifo ignores recency); policy is swappable
  per instance without affecting correctness, only hit rate.
- **Cache scope (§6.5A)**: pools sharing the `global` instance evict by weighted
  fair-share; a dedicated instance is isolated from global pressure; sum of all
  instances never exceeds `cacheHost.maxTotal` (`SAFE-RAM-BUDGET`) — over-commit
  config is rejected; dynamic caches shrink before fixed reservations under
  pressure; resizing/shrinking flushes dirty write-buffer data rather than
  dropping it (`SAFE-NOLOSS`); profile presets expand to the expected knobs.
- **Read/write split (`FR-CACHE-SPLIT`)**: `shared-auto` shifts the ratio toward
  the active side under read- vs write-heavy traces yet never starves either to
  zero and always leaves the write buffer able to drain; `shared-fixed` holds the
  boundary regardless of load; `separate` keeps read and write caps fully
  independent (a write flood can't shrink the read cache); every mode's totals
  still respect `cacheHost.maxTotal`.
- **Read-ahead**: sequential ramp, random-access shrink, EOF clamp, prefetch
  drop under pressure, no over-read.
- **Placement**: most-free/round-robin/least-used; shadow-never-same-physical;
  no-space fallback; landing-zone eligibility at watermark boundaries.
- **Write-policy state machine**: every transition; write-through blocks until
  N copies; write-back acks at `minCopiesBeforeAck`; deferred coalescing &
  `maxDeferSeconds` bound; fsync forces durability in every mode; `performance`
  respects `minCopiesBeforeAck` by default and only acks from RAM when
  `acceptVolatileAck` is set — and even then `fsync` forces durability
  (`SAFE-RAM`).
- **Tier cascade**: RAM→fast→capacity spill at each watermark boundary; drain
  T1→T2 reaches duplication level then frees the upper tier; spill when a tier is
  absent/full; placement honours `SAFE-PHYS` across tiers.
- **Backends & capability adaptation**: `FakeRemoteBackend` profiles — missing
  `AtomicRename` uses journalled emulation; missing `DurableFlush` is excluded
  from `minCopiesBeforeAck` and never the sole copy (`SAFE-REMOTE`); latency /
  disconnect maps to the offline path; whole-file put/get round-trips; credential
  resolver reads by reference, never plaintext (`SEC-CRED`).
- **Integrity / OOB (`SAFE-OOB`)**: with a faked backend that mutates a copy
  behind the driver — (a) content changed, `(size,mtime)` unchanged → classified
  **bit-rot**, repaired from a DB-matching copy, corrupt copy quarantined; (b)
  `(size,mtime)` advanced → classified **external edit**, accepted as
  authoritative, DB refreshed, caches invalidated, re-propagated; (c) two copies
  diverge / ambiguous mtime → **conflict**, all versions kept, nothing
  overwritten; (d) no good copy → **unrecoverable**, last data untouched.
  Checksum DB written on the write path (no extra read) and reconstructable from
  redundancy; mount-time `(size,mtime)` delta scan applies the same rules.
- **Trash (`FR-TRASH`)**: unlink with trash on moves (not purges) all copies;
  restore returns to original path and re-duplicates; retention/size purge oldest
  first; `dropDuplicatesInTrash` reduces copies but keeps restorability; trash
  moves journalled and crash-safe; disabled → permanent delete.
- **Journal/recovery**: replay after injected crash at *every* step boundary
  (property test: crash-point sweep) → asserts `SAFE-NOLOSS`, `SAFE-IDEMP`,
  duplication reconciled, no orphan temps.
- **Path/namespace**: create/rename/delete/mkdir edge cases; sidecar hiding;
  case sensitivity per platform; long paths / Unicode.
- **Config resolver**: member>folder>pool>global precedence; validation rejects
  bad/unsafe values; `minCopiesBeforeAck` floor/ceiling.
- **Pool model / manifest**: parse/validate manifest; member resolution by marker
  content when the `path` hint is wrong (letter change); native scan → virtual
  manifest equals the equivalent explicit manifest; two members on one physical
  volume detected as one failure domain (`SAFE-PHYS`); shared-volume free-space
  de-dup + `reserveBytes` (`FR-SPACE-SHARED`); offline member → degraded open,
  write reroute, deferred duplication, reconcile-on-return (`SAFE-OFFLINE`);
  manifest redundancy — reconstruct from any single member marker, atomic
  versioned write, registry↔marker conflict resolution (`SAFE-MANIFEST`);
  UNC-member durability probe gates `minCopiesBeforeAck` eligibility; `adopt` and
  `create` are non-destructive without `--force` (`SAFE-NONDESTRUCTIVE`). The
  `FakeVolumeIO` backend models per-member physical-volume identity and
  online/offline transitions so all of this runs headless.

### 11.2 Property-based / invariant tests (`TST-PROP`, Should)
Randomised operation sequences (create/write/rename/delete/flush/crash) against
a **model oracle** (a simple in-memory reference filesystem). After each
sequence and after simulated crash+recovery, assert the mounted view equals the
oracle and all `SAFE-*` invariants hold.

### 11.3 Fault-injection tests (`TST-FAULT`, Must)
`FakeVolumeIO` can inject: power-loss at op boundary, `NoSpace`, `IoError`, slow
volume, disappearing volume, partial write, fsync failure. Each `SAFE-*`
requirement (§10) maps to ≥1 fault test. Crash-consistency uses the crash-point
sweep from §11.1.

### 11.4 Performance tests (`TST-PERF`, Should — advisory tier)
`fio`/synthetic harness measuring NFR-PERF-*: mirror-read speedup, RAM-burst and
fast-tier ingest, cascade drain throughput, remote-backend drain without
foreground stall, cache hit latency, metadata throughput. Wall-clock; advisory in
CI (matches existing Performance tier policy).

### 11.5 Platform conformance (`TST-CONFORM`, Must for GA)
Real-mount integration on both OSes (own CI job, gated like existing Integration
tier): Linux `pjdfstest` / `fsx`; Windows filesystem behaviour tests + `fsx`
port. Verifies POSIX/Win32 correctness end-to-end.

### 11.6 Soak & E2E (`TST-SOAK`, Should)
72 h mixed-load soak (NFR-STABILITY); E2E use-case scripts for UC1–UC4 including
UC3 real power-loss simulation via forced process kill mid-drain; a
manifest-pool E2E spanning local + UNC + SFTP members mounted via CLI (Windows)
and fstab helper (Linux).

`TST-BOTH` (Must): an end-to-end scenario runs on Windows and on Linux.
- *Given* a scenario one system cannot express, *then* its description names the system it runs on and why
  (`Only on Linux: …`, `Only on Windows: …`); a measurement that is not part of every run says `By hand: …`.
  `docs/EndToEndCoverage.md` prints the description, so the reason stands beside the word "skipped".
- *Given* a scenario about a member that fails or refuses writes, *then* the member stays present: its marker
  can be seen, its files cannot be opened (or not for writing). On Linux permission bits do that, on Windows an
  access rule.
- *Given* a scenario that needs a second disk on a machine without one, *then* the suite makes small volumes of
  its own where it may (`CI`, or `DBE2E_VOLUMES=1`): a `tmpfs` of fixed size on Linux, a virtual disk on Windows.
  Where such a disk has to be slow, the pool's own limit makes it slow, so the speed is known and not measured.

### 11.7 GUI tests (`TST-UI`, Should)
ViewModels are unit-tested headless (MVVM, no window needed): every settings
panel round-trips to the same validated config layer and **rejects the exact same
values the CLI rejects** (`CFG-VALIDATE` parity); the `performance` +
`acceptVolatileAck` opt-in surfaces its warning; health/metrics view binds to a
faked `PoolHealth`/metrics stream (degraded, same-disk, remote-durability
states). The **live activity view** (`FR-UI-MAP`/`FR-UI-ANIM`) is tested against
a faked `OPS-EVENTS` stream: topology/placement bind correctly, flows animate for
each op type with the right direction/source→dest, completed moves settle into the
placement map, and the view stays responsive (drops samples, aggregates) under a
flood of synthetic events without unbounded memory growth. Avalonia
headless-platform smoke tests drive mount/unmount and wizard flows. Accessibility
(labels/contrast/keyboard) checked per `NFR-UI-UX`. **i18n (`FR-I18N`)**: a test
asserts no hard-coded user-facing strings, both `en` and `de` resource sets load
and are complete (no missing keys), and locale-specific size/date formatting is
applied.

`TST-GATE` (Must): the pure-unit + fault-injection tiers (engine **and** GUI
ViewModels) are green-gating on every commit; conformance/soak/perf run on
schedule or pre-release, matching the repo's existing tiered CI.

---

## 12. Observability, security, operations

- **Logging** (`OPS-LOG`): route through `DriveBender.Logger`; structured levels;
  every background move/duplicate/drain/recovery logged with file + reason
  (mirrors existing verbose repair logging).
- **Metrics** (`OPS-METRICS`, Should): cache hit ratio (per pool + per cache
  instance, incl. the shared global cache §6.5A), dirty/RAM bytes, per-tier drain
  lag, per-member IOPS/throughput/queue depth/latency, recovery events; exposed on
  the local management API the GUI consumes (§6.13).
- **Activity event stream** (`OPS-EVENTS`, Should): a subscribable, **sampled and
  server-side rate-limited** feed of in-flight operations — reads/writes, cache
  admit/evict, landing-zone drains, duplications, rebalance moves, remote
  transfers — each event carrying `{op, path, bytes, from→to (tier/member),
  reason, progress}`. This feeds the GUI's live activity view (`FR-UI-MAP`/
  `FR-UI-ANIM`); it is derived from the same journalled operations, is
  best-effort (dropping samples under load rather than blocking I/O), and never
  requires walking the pool. A point-in-time **placement query** (`where does
  path X live`) is also exposed for drill-down without scanning.
- **Security** (`SEC-*`): honour OS ACLs on the backing volumes; the mount runs
  with the privileges required by WinFsp/FUSE and no more; no path traversal out
  of the pool root; sidecars written with restrictive perms. Admin/root needed
  only where the mount backend requires it.
- **Credentials** (`SEC-CRED`, Must): remote-member secrets (FTP/SFTP/WebDAV/UNC)
  are stored **only** in the OS credential store (Windows Credential Manager /
  Linux Secret Service) and referenced by handle from the manifest; never written
  in plaintext to the manifest, logs, or metrics. The management API is bound to
  localhost and authenticated so the GUI cannot be driven by other users.
- **Alerts**: surface degraded states (drive lost, member offline, single-copy
  risk exceeding policy, remote-durability downgrade, recovery required) to
  logs/metrics and the GUI.

---

## 13. Phased roadmap (aligned to MoSCoW)

- **M0 — Foundations.** `T-CORE-MT` (multi-target Core), new projects & solution
  wiring, `IVolumeIO` + `FakeVolumeIO`, config resolver + schema, CI tiers,
  **the pool model** (`PoolManifest`, `IManifestSource` with both the JSON and
  native-scan adapters, member self-identification/resolution, physical-volume
  identity), `pool create/import/adopt` CLI. *Exit:* engine testable end-to-end
  against the fake; a manifest pool over faked members (incl. subfolder + offline
  member) resolves and opens; native scan yields an equivalent virtual manifest.
- **M1 — Read-only mount (Must core) + mount plumbing.** `IPoolFileSystem`, both
  adapters, path→placement resolver, metadata + read cache, read-ahead,
  request-level parallelism, mirror read-balancing; the mount CLI, Windows
  picker/association, and Linux `mount.drivebender` fstab helper (§6.12). *Exit:*
  pool mounts RO on both OSes via CLI/picker/fstab, conformance read tests pass,
  NFR-PERF-READ met.
- **M2 — Write-through + journal (Must safety).** Write path, `IVolumeIO`
  atomic writes, journal/WAL, crash recovery, duplication maintenance via Core.
  *Exit:* full RW write-through, all `SAFE-*` fault tests green, no-loss proven.
- **M3 — Tiered write cascade (Must perf).** RAM write buffer, write-policy state
  machine, fast/capacity tiers + drainer, background workers + throttling.
  *Exit:* UC2/UC3 pass, NFR-PERF-WRITE met, crash-during-drain recovers.
- **M4 — Remote backends, `performance` mode, integrity & trash (Should).**
  `DriveBender.Backends` (UNC first, then SFTP/FTP/WebDAV) with capability
  negotiation + credential store; `performance` write mode with volatile-ack
  opt-in; **checksum DB + scrubber + out-of-band detection/reconciliation
  (§6.15)**; **optional trash (§6.14)**; deferred/coalesced writes, adaptive
  read-ahead, live config reload, metrics, hot drive-loss. *Exit:* a pool with a
  remote capacity member drains correctly; `SAFE-REMOTE`/`SAFE-RAM`/`SAFE-OOB`
  tests green; an external edit and an injected bit-flip are each handled per
  §6.15. (Checksum-DB write-path hooks land earlier, alongside the journal in
  M2/M3.)
- **M5 — Cross-platform GUI (`DriveBender.App`, Must).** Avalonia app: dashboard,
  create/edit wizard (incl. remote members + credential picker), tuning panels,
  live monitoring + activity view, trash/conflict resolution UI, mount controls,
  service/systemd install; **i18n (en + de, §6.13)**. *Exit:* every §8 setting
  editable in the GUI on Win+Linux; `TST-UI` (incl. i18n) green; `NFR-UI-*` met.
- **M6 — Hardening / GA.** Soak, conformance suites, perf tuning of defaults,
  docs (README mount + GUI usage), WPF-UI retirement once at parity. *Exit:*
  NFR-STABILITY, `TST-CONFORM` green.

---

## 14. Risks & mitigations
| Risk | Mitigation |
|---|---|
| WinFsp/FUSE binding gaps on `net10.0` | Spike bindings in M0; Dokan fallback for Windows; pin known-good versions. |
| Crash-consistency bugs are subtle & catastrophic | Journal-first design, crash-point-sweep property tests, model-oracle diffing, release-blocking `SAFE-*` gate. |
| Whole-file model limits single-file speed & max size | Documented non-goal; mirror read-balancing + request parallelism deliver realistic gains; clear `NoSpace` semantics. |
| Members on the same physical disk defeat duplication | `SAFE-PHYS`: key placement on physical-volume identity, not path; detect & refuse redundant copies in one failure domain; warn at mount. |
| Removable drive letters change / members go offline | Member self-identification by marker content (`FR-RESOLVE-MEMBER`); `SAFE-OFFLINE` degraded mount + deferred duplication + reconcile-on-return. |
| UNC members: weak fsync, latency, auth | Validate durable-flush per share (`SAFE-NET-DURABILITY`); exclude from `minCopiesBeforeAck` if unsafe; credentials via OS store only (`SEC-CRED`). |
| Manifest lost or divergent copies | `SAFE-MANIFEST`: redundant registry+per-member copies, atomic versioned writes, reconstruct from any one, `pool repair-manifest`. |
| Adopting a subfolder that shares a disk with foreign data | `reserveBytes` + shared-volume free-space de-duplication (`FR-SPACE-SHARED`); non-destructive create (`SAFE-NONDESTRUCTIVE`). |
| Cache incoherence / double-write races | Single write-buffer owner per file, coherency tests, backpressure over unbounded growth. |
| Format drift breaks Division-M interop | `SAFE-COMPAT` tests: round-trip a pool through the original product's expectations; sidecars removable. |
| Background work starves foreground | Hard throttle + priority queues; soak test asserts foreground latency under background load. |
| RAM tier mistaken for durable storage | `SAFE-RAM`: never a durable copy; volatile ack is opt-in per folder with a GUI warning; `fsync` always forces out of RAM; crash tests cover RAM-only dirty data. |
| Remote backend semantics (no rename/flush, latency) | Capability negotiation + journalled emulation (`FR-CAP-ADAPT`); excluded from durability role (`SAFE-REMOTE`); isolated in `DriveBender.Backends` so deps don't leak. |
| One GUI codebase drifting per-OS | Avalonia single codebase; headless ViewModel tests + CFG-VALIDATE parity with CLI; run GUI CI on both OSes. |
| fstab/service helper fragility | Ship & test `mount.drivebender` + systemd/service units in the conformance tier; `--json` status for scripting. |
| Mount-backend licensing vs project LGPL | WinFsp is GPLv3-or-commercial, macFUSE is now proprietary, Dokan LGPL, libfuse LGPL — confirm each backend is invoked as a separate process / dynamically at arm's length so LGPL distribution holds; document per-backend license; treat macOS as Could. (§15.15) |
| Change notifications missing → stale Explorer/`ls` | `FR-NOTIFY` via WinFsp notify / FUSE inval for foreground and background placement changes; conformance test that a background move is observable. |
| Out-of-band edit misread as corruption (or vice-versa) → data loss | `SAFE-OOB` conservative classification (corruption vs. edit vs. conflict); never overwrite/delete the last copy; ambiguity kept as a conflict; mtime-spoofing assumed possible. |
| Checksum DB drifts / lost | Stored redundantly like the manifest; written on the write path with the journal; rebuildable by a full scrub; a missing DB degrades to compare-copies integrity, never blocks mount. |
| Trash silently consumes pool space | Retention + `maxSize` auto-purge, `dropDuplicatesInTrash`, GUI shows trash usage; disabled by default. |

---

## 15. Open questions (to resolve before/within M0)
1. WinFsp .NET binding vs a thin P/Invoke layer — confirm during M0 spike.
2. Windows attribute ↔ POSIX mode mapping table — define precisely.
3. Journal location & format — sidecar under pool metadata dir; confirm a name
   guaranteed-ignored by the original product; binary vs append-text.
4. Does `FrameworkExtensions.Corlib` cover `netstandard2.0`, or switch Core
   polyfills to Hawkynt's Backports for the multi-target?
5. Exact default for `minCopiesBeforeAck` on *non-duplicated* folders under
   write-back (1 = landing-only risk) — confirm acceptable default vs. force 2.
6. Metrics format — Prometheus endpoint vs. log-only for v1.
7. Member-marker folder name — confirm `.drivebenderutility/` never collides with
   the `$DRIVEBENDER` namespace and is safely ignored by Division-M on
   drive-root members.
8. UNC durable-flush probe — how to reliably detect whether a given SMB share
   honours `FlushFileBuffers`/`fsync` before trusting it for `minCopiesBeforeAck`.
9. Registry-vs-member manifest conflict resolution — quorum vs. highest-version;
   behaviour when registry and markers disagree after offline edits.
10. Should manifest pools also emit a native-compatible pool GUID on drive-root
    members so Division-M can *also* see them, or stay strictly our-format?
11. Remote backend libraries — pick SFTP/FTP/WebDAV client deps (license,
    maintenance, trimming/AOT compatibility on `net10.0`).
12. Avalonia vs. an additional local web management UI — is the desktop app
    sufficient, or is a headless-server web console also Must for Linux boxes?
13. RAM-cache global-vs-dedicated accounting (§6.5A) — how to cap total RAM
    across a global cache plus per-pool dedicated caches so the machine never
    over-commits; eviction priority between pools sharing the global cache.
14. Duplication-level convention — the legacy Console `set-duplication --level`
    ("0 to disable, 1+ copies") vs. this PRD's `D` = total copies (§6.3). Confirm
    the normalisation and whether the Console CLI is migrated to match.
15. Mount-backend licensing (§14) — verify WinFsp (GPLv3/commercial), macFUSE
    (proprietary), Dokan/libfuse (LGPL) are all compatible with shipping under
    LGPL-3.0; decide whether WinFsp needs the commercial license for a bundled
    distribution or stays a user-installed dependency.
16. Name-collision resolution rule (`FR-CASE`) — the deterministic winner when
    two members hold the same relative path as genuinely different files.
17. Metrics vs management API — one localhost endpoint or two? `metrics.endpoint`
    (§8) vs the authenticated management/`OPS-EVENTS` API (§12) — unify or split.
18. OOB reconciliation default (`integrity.onExternalEdit`) — is `accept-newest`
    the right default for pools whose members are routinely edited elsewhere, or
    should shared/removable members default to `conflict-only`? Also: mtime
    granularity/skew thresholds for the classification heuristic.
19. Checksum DB storage form — embedded key-value store (e.g. LiteDB/SQLite) vs.
    a custom append-log sidecar; size at 10M files; per-member vs. per-pool.
20. Trash scope on cross-machine removable members — a trashed item on a drive
    then used elsewhere; whether trash is per-member or pool-central.

---

## 16. Acceptance criteria for "done" (v1 / GA)
- All **Must** `FR-*`, `NFR-*`, `SAFE-*`, `CFG-*` satisfied with passing tests.
- Pure-unit + fault-injection tiers green in CI on every commit; conformance,
  soak, and perf tiers green pre-release.
- Zero-config mount is safe and fast on typical hardware; every aspect in §8 is
  configurable per pool with documented tuned defaults.
- A power-loss at any instant recovers to a consistent, correctly-duplicated
  pool with no acknowledged data lost (`SAFE-NOLOSS` proven by the crash-point
  sweep and a real kill-mid-drain E2E).
- A manifest pool spanning a drive root, a subfolder, and a UNC share mounts to
  an arbitrary target; survives a member changing drive letter and a member going
  offline/returning with no data loss (`FR-MANIFEST`, `FR-RESOLVE-MEMBER`,
  `SAFE-OFFLINE`, `SAFE-PHYS` proven by tests); a native pool opens through the
  identical code path via its virtual manifest.
- The write cascade works end-to-end: a burst lands in RAM, spills to the fast
  tier, then drains to (local or remote) capacity with duplication satisfied; RAM
  is never a durable copy (`SAFE-RAM`) and a non-durable remote member is never
  the sole copy (`SAFE-REMOTE`).
- The pool mounts unattended on Windows via the CLI (Task Scheduler / service)
  and on Linux via an `fstab` line, and interactively via the Windows picker.
- A **global RAM cache** shared across pools plus at least one pool with a
  **dedicated** cache profile both work, honour their independent caps, and never
  over-commit host RAM (§6.5A).
- The **cross-platform GUI** exposes and validates every §8 setting on Windows
  and Linux, shows live health/metrics, and gates risky actions behind clear
  confirmations (`FR-UI`, `NFR-UI-*`); GUI and CLI run in English and German
  (`FR-I18N`).
- Integrity holds against the real world: an **injected bit-flip** is detected
  and repaired from a good copy, an **external edit** (member modified behind the
  driver) is detected and reconciled without loss, and an ambiguous conflict is
  preserved for resolution (`SAFE-OOB`).
- With **trash** enabled, a deleted file is recoverable within its retention
  window and permanently purged after; disabled, deletes are immediate.
- README updated with mount + GUI usage; this PRD's requirement IDs referenced
  from the implementing PRs.
