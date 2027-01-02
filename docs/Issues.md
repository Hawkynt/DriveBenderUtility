# Open issues

Verified against the working tree, not inherited from an older audit. Each item names the file it
lives in so the next pass can start from evidence instead of prose.

## Closed since the last audit

The whole former "Tier 0 / Tier 1" set is gone. Real fsync barriers and streaming whole-file
operations (`6fdcd8c`), staged-write supersede and cache coherence (`f5c6d18`), marker checks on
destructive paths (`dc597b3`), XSS escaping, MSI signature verification and the channel-directory
ACL (`51e5076`), rename-onto-self and the smartctl pipe deadlock (`d29d3fa`), stale journal mirrors
(`8b3ad3a`), the journal no longer mirrored to whole-file remotes (`d6186f5`), the remote object
read cache (`d065e93`), per-member serialization of non-thread-safe stores (`f85cf3b`), physical-disk
failure domains (`48f3339`), manifest highest-version-wins on mount (`fc64352`), the daemon
robustness pass (`053e9a6`), and the background-job locking pass (`d590351`).

Closed in the current pass:

- **Mounting on Windows was impossible.** WinFsp's mount-point grammar has no trailing separator
  (`X:`), while the manifest and CLI hold `X:\`; WinFsp rejected it with STATUS_OBJECT_NAME_INVALID
  and `winfsp.net` then called `FspFileSystemSetMountPointEx` on a filesystem it had never created,
  killing the process with an access violation and no message. Normalised, with `Preflight`
  consulted first so a bad mount point is a sentence rather than a crash.
- **Every newly written file stayed on disk as `*.TEMP.$DRIVEBENDER`** and was swept as an
  incomplete write by the next mount. Staged publication hung off WinFsp's `Close`, but `Cleanup`
  is "the application closed its last handle" while `Close` is "the kernel released the file
  object", which the FSD defers — often to unmount. A non-delete cleanup now flushes.
- **The end-to-end harness raced the Linux mount.** On Linux the mountpoint is a directory the
  harness creates, so it exists and is writable before FUSE attaches to it; a readiness check that
  only looked for the path passed immediately and the test then wrote into the plain directory
  UNDERNEATH the mount. The data read back perfectly and no member ever saw it, which is exactly
  the "written data never reaches the members" failure this file previously recorded as a product
  defect. It was the harness. Readiness now requires the kernel to report a mount at that path.

- **A recursive delete skipped files and then failed as "not empty".** Directory enumeration
  resumed by SEARCHING for the marker entry, which the caller had just deleted, so the whole
  listing was consumed and enumeration ended early. Resumption is by name order now.

- **A read could report an acknowledged write as a 0-byte file — and cache that.**
  `GetAttributes` derived the logical length from two reads (the durable stat of one copy plus the
  write buffer's overlay of the bytes still owed to the others) while holding no lock, so a
  `FlushPath` in between yielded a length *shorter* than an acknowledged write. This was the root
  cause of the intermittent `ConcurrencyFuzzTests` read-your-writes failure, which reproduced about
  once in twenty-four full-suite runs. Both reads now happen under a shared path lease.
- **Directory listings ignored the write buffer entirely**, so a file with owed bytes listed at its
  stale on-disk size even with nothing racing.
- **A copy that was merely BEHIND silently truncated the file**: the length came from `copies[0]`,
  whatever member resolved first. Metadata now resolves to the newest copy by last-write time.
- **A lagging copy's short block was cached and served**, hiding the lag behind a cache hit for the
  whole TTL. The read path fails over, and a short answer is never cached.
- **A remote whose transport dropped reported its files as ABSENT** (`_TryQuery` swallowed every
  exception into `false`), so `Unlink` skipped that member's copy — a ghost that resurrects.
- **A member that dropped out DURING a delete kept its copy with nothing recorded**; every member
  that fails a delete is now tombstoned for replay on its return.
- **A whole-pool cache invalidation could be undone by an in-flight prefetch** — `InvalidatePool`
  replaced the shard, restarting the epoch at zero and letting a captured epoch-zero `PutIfCurrent`
  through.
- **Performance**: folder config resolution cost 16.9 KB and 110 µs *per call*, twice per write
  (now 136 B / 248 ns); glob matching rebuilt a regex per call; block routing allocated per block;
  `ResolveCopies` rebuilt its list on every cache hit; the activity feed took a process-wide lock on
  the drop path of every read and write; the page cache served all pools from one lock.
- **Blocking remote I/O ran on the shared thread pool**, so a burst of cloud reads starved the rest
  of the process — including the management daemon. It now has its own bounded, on-demand threads.
- **Media surgery, purge and driver install ran inline in the HTTP handler** for up to thirty
  minutes. They join the job model, with progress on the SSE frame and cancellation.


### Resolved this pass: files written by a long-running application were never drained or healed

One defect, two symptoms, and two wrong diagnoses on the way to it.

**The defect.** `HandleTable.IsOpen` counted kernel file objects. WinFsp sends CLEANUP when the
application closes its last handle and CLOSE only when the kernel releases the file object, and the
FSD defers CLOSE for a long time — often until unmount. The drainer and the healer both skip open
files, on the sound principle that a file someone is actively writing should converge through the
write path. So an ordinary file, written and closed by a program that keeps running, stayed
permanently "open": never drained to capacity, and — with duplication on — never given its owed
second copy. That is a durability loss and not a delay. The window is the lifetime of the writing
application, which for a service is forever.

`Cleanup` in the WinFsp adapter now tells the engine the application is done
(`IPoolFileSystem.MarkApplicationClosed`), while the handle stays valid for whatever the kernel
still sends against it. FUSE's `release` is already a prompt close, so the Linux adapter needs
nothing; `Close` implies the same thing where no cleanup ever arrives.

**How the diagnosis went wrong.** First it was recorded as "the drainer does not move data down"
with the landing role itself in doubt — the role was fine. Then, after reproducing the drain
working five different ways outside the test suite, it was recorded as "the drainer was never
broken; the suite is at fault". That second claim was also wrong, and worse, because it blamed the
tests for being right. Every one of those probes wrote from a SHORT-LIVED process (or from Python,
which behaves the same way here), and process exit forces the file object down — which is exactly
the condition that hides the bug. The reproducer that finally settled it was a .NET
`File.WriteAllBytes` from a process that stays alive: never drained, outside the suite, every time.
The lesson is specific and worth keeping: when a probe disagrees with a test, the probe is a
hypothesis too, and the difference between them IS the evidence.

Closed by this: the two landing-zone drain scenarios, the owed-copy heal on member return, and the
member-returns-while-io-is-in-flight scenario — all four were held back and all four now pass. The
end-to-end suite also dropped from 5m09s to 2m25s, because those tests no longer sit out two-minute
timeouts.

### Bit-rot: two of three fixed, and the remaining one is a format decision

The battery had no bit-rot scenario at all, which was a striking gap for a product whose central
promise is holding two copies. `BitRotEndToEndTests` adds one: the bytes of ONE copy are altered on
the member behind the pool's back and the timestamps are then restored, because real rot does not
update mtime — so a pool that resolves conflicts by comparing times cannot tell the good copy from
the rotten one, and only content can.

The classification in `IntegrityService` turned out to be sound already — it separates rot (content
changed, metadata did not) from an edit (both changed) and repairs the former from a
checksum-verified copy. Every branch of it hangs on one condition: the copy must HAVE a recorded
checksum. It never did.

**Fixed — a deep health check now establishes the baseline it needs.** Checksums for ordinary files
are not written by the write path, and the baseline recording in the scrub was guarded by
`if (!detectOnly)`, so `pool-health --deep` computed every hash and then threw them away. A pool
that was only ever health-checked could therefore never acquire a baseline, and rot stayed
indistinguishable from an edit forever. The baseline is now recorded on a detect-only pass too, but
ONLY when every copy of a file agrees — the one moment its content is not in question — and it
touches the checksum sidecar, never pool data. With that in place, `--fix` repairs a rotted copy
from the good one, and rot on EVERY copy is reported as unrecoverable instead of `healthy (deep
scan)`. Both scenarios pass.

**Closed — a scrub of a MOUNTED pool lost its baseline.** `pool-health` ran in its own process and
the mounted engine saved its own view of the checksum sidecar over it on unmount. `ChecksumDatabase.Save`
now merges with what is on disk instead of overwriting it (`7860a1c`, `ChecksumStalenessTests`), and a
scrub of a mounted pool is relayed into the pool's own process anyway.

**Now a setting — `integrity.verifyReads`.** Trusting reads stays the default (`never`), for the
reason below. `before` checks the copy that is about to serve a read against its recorded checksum
before any of its bytes go out: a damaged copy is passed over for an intact one and repaired from it
in the background, and the read fails only when no copy matches. `after` serves at full speed and
checks in the background, logging a warning that damaged data may already have been handed out, and
repairs it. Both check a COPY once per version of it — the first read after a file changes pays one
streamed hash, every later read of that version pays nothing — because the database holds whole-file
hashes and a block cannot be checked on its own. A copy with no baseline that still describes it is
served, since refusing a file the database never saw would make the setting unusable on a pool that
has not been scrubbed. `BitRot_GivenOneCopyIsSilentlyDamaged_…`, held back since the start, now runs
under `before`; it had also been rotting a copy that was never the one serving the read, so it
passed with checking switched off, and it now damages the primary.

**The default — reads are trusted and are not verified.** Hashing every block served would
trade the pool's throughput away for a check that nearly always passes. The bargain instead is:
writes record what they can and MARK what they cannot, and a scheduled sweep re-baselines the marks
and finds the damage. Marking rather than deleting is what makes the write side cheap — a
positional write cannot rehash a whole file without making random access cost O(file) per
operation, and a file rewritten continuously marks its entry ONCE instead of dirtying the checksum
database on every write. A stale entry is read as no entry at all, because trusting a hash that
predates a known write would report a good file as rotted and the "repair" would then overwrite
newer content with older — an integrity check turning into data loss.

A checksum also stops being trustworthy WITHOUT the engine seeing a write: an external edit, a
restored backup, a sync tool. The entry then looks perfectly fresh while its hash describes content
that no longer exists. A scan now infers that from the file's size and mtime no longer matching what
the entry recorded, and flags the entry in the database as well as ignoring it — so the conclusion
is stored rather than re-derived by every later scan, and a scan interrupted before it reconciles
leaves nothing behind that still looks authoritative.

The entry is still handed to the classifier for that pass, though, and that is deliberate: it is
what distinguishes "this copy changed behind our back" from "we never had a baseline", and that
distinction is what PRESERVES A CONFLICT. Withholding it turned two copies edited externally to
different content — which are kept for the user to resolve — into "newest timestamp wins,
overwrite the other". Measured, not theorised: `Scrub_GivenDivergentEditsOnBothCopies_...` caught it.

Measured cost of the whole arrangement, on a 2112 MiB file through a real mount: 424 MiB/s written,
2326 MiB/s read, and the last 128 MiB of the file writes as fast as the first (0.30s against
0.35s) — a per-write cost that scaled with file size, which is what rehashing on every write would
produce, would show up exactly there.

`integrity.scrubberSchedule` and `deepScrubSchedule` now have a job behind them (`ScrubJob`);
before this they were decoration, with nothing in the scheduler that read them. Cadences accept the
`idle-weekly` forms the default configuration uses and plain durations alike, an unreadable value
degrades to sweeping rather than to silence, and `off`/`never`/`manual` disable it.

**Known consequence of that decision.** A silently damaged copy is served to the application even
though an intact one sits on the other member, and the caller gets no error, so it believes the
bytes and writes them onward. This is not a quick fix and should not be treated as one: the
database holds WHOLE-FILE hashes while a read serves a BLOCK, so there is nothing to check a block
against without per-block checksums — a format change with a real throughput and space cost. What
exists today is detect-and-repair at scrub time, and the exposure is the window before a scrub
runs. Pinned by `BitRotEndToEndTests.BitRot_GivenOneCopyIsSilentlyDamaged_...`, held back rather
than weakened.

### Measured, and one of the numbers is a problem: cached random reads do not scale with threads

`PerformanceMatrixEndToEndTests` prices the pool per tier, per concurrency, per file size through a
real mount, and writes `docs/Performance.md`. Most of it reads well — around 700 MiB/s sequential
write and 2-3 GiB/s sequential read, small-file reads scaling roughly five-fold across twenty
threads. One row does not.

**Cached random 4 KiB reads go BACKWARDS with concurrency**: about 69,000 IOPS on one thread and
about 53,000 across twenty, on a twenty-CPU host. Reads that all hit RAM should scale close to
linearly, so this is threads queueing on something rather than a hardware limit.

Ruled out: the per-file read-ahead map, which was a `Dictionary` behind `lock (File.ReadAhead)`
taken on EVERY read and shared by every handle open on that file. It is now a
`ConcurrentDictionary` — worth doing regardless, and it moved nothing measurable, so it was not the
bottleneck. The remaining suspect is `HandleTable`: every read takes the table's single global lock
to resolve the path, then the file's `ReaderWriterLockSlim`. At tens of thousands of operations a
second across twenty threads, one global monitor per read is enough to explain this. Not yet
isolated with a profiler, which is what the next pass should do rather than guessing again.

*Profiled since:* it was five locks, not one. See "The engine's read path: cached reads now scale
with threads" below. The engine now scales; the mount row has not been re-measured.

The benchmark itself was wrong first time round and is worth remembering: it opened a `FileStream`
per operation, so it measured open+read+close and reported it as read IOPS — the read path looked
four times slower than it is (15,000 rather than 69,000). Each worker now takes its handle before
the clock starts.


### The engine's read path: cached reads now scale with threads, and writes stop making garbage

Measured without a driver: `EngineHotPathBenchmarks` (explicit, never asserts a timing) and a
scratch harness, both building the pool the way `dbmount` does — `PoolFileSystem` over
`MeasuredVolumeIO(LocalVolumeIO)` members in temp folders. Before and after were run alternately,
three times each, on a shared 20-CPU machine with other work running. The single-thread rows swing
by nearly 2x between runs, so only differences well outside that are claimed.

| Cached random 4 KiB reads, one file, one handle per thread | before | after |
| --- | ---: | ---: |
| 1 thread | 0.6–1.1M/s | 0.6–1.1M/s (no change) |
| 4 threads | 1.3–1.8M/s | 2.1–2.8M/s |
| 20 threads | 0.7–1.4M/s | 2.2–3.1M/s |
| allocated per read | 416 B (552 B two folders deep) | 240 B |

**The engine reproduced the mount's symptom**: twenty threads were slower than four, and sometimes
slower than one. The earlier note in this file ("`HandleTable`'s single global lock is NOT the
limiter") measured the table on its own. Profiled on the real read path, it was one of five monitors
every read went through, and each profile showed the next one once the previous was gone:

1. **Metadata cache**: ~80% of the read at twenty threads. Every read looks up the placement and
   the stat under one lock, which a hit also takes to move an LRU node.
2. **Page cache**: the pool's shard lock, taken by every hit to bump counters and the eviction order.
3. **Handle table**: four acquisitions per read (resolve the handle, pin, re-check, unpin).
4. **Write buffer**: "is anything owed on this path?", asked two or three times per read.
5. **The per-file `ReaderWriterLockSlim`**: its internal spin lock, taken on every enter and exit,
   serialised readers of one file. That was ~60% of the path once the global locks were gone.

What changed. Every guarantee is kept by construction, not by timing:
- **Caches**: hits read a concurrent map and take no lock. Every change to a map still pairs with
  its policy change under the lock. A hit records recency only while the lock is free, and only for
  the entry still under that key (SLRU/ARC re-admit on access). A single caller always records it,
  so uncontended eviction is exactly as before. Hit counters are per-CPU.
- **Handle table**: both maps are concurrent and are written only under the lock. A lease on a
  path that is already pinned adds its pin with a CAS that never goes up from zero, so it cannot
  land on a state being retired. Reaching zero and unkeying still happen together under the lock.
  The canonical-state re-check (the replacing-rename guard) and the `ReferenceEquals` removal guards
  are unchanged.
- **`FileLock`** replaces `ReaderWriterLockSlim` for the per-file lock. It keeps the same contract
  and the same exceptions: shared readers, one writer, writers preferred, no recursion, released
  only by its holder. An uncontended enter or exit is one atomic operation. Its tests were each
  shown to fail when the rule they guard was removed: writer preference, waking readers when a
  waiting writer gives up, and the reader-exit wake-up (the stress test hangs without it).
- **Write buffer**: the clean-path checks read a concurrent map; buffered contents are still
  touched only under its lock.
- **Allocation**: the prefetch closure in `Read` was allocated at the top of the method on every
  read, whether or not a prefetch started. `PoolPaths.Normalize` split every path into an array
  plus one string per folder level.

**Not verified: whether the mount's 69k → 53k row moves.** At 53k reads/s the engine is far below
the ~1M/s one thread of it sustains, so the mount's limit may be the driver path rather than the
engine. The performance matrix was not run in this pass, so that row is unchanged.

**Writes: `data.ToArray()` is now taken only where the bytes are kept.** Those places are the RAM
ack and a copy that can be owed. The write buffer keeps its array as it is, and the caller reuses
its own buffer the moment `Write` returns. When no copy can be owed, the ack quorum is every copy:
the write lands on all of them or throws. A stripe session writes every block to its disks before
returning and keeps only the block map. So in both cases the bytes now go through a pooled buffer
that is returned on the way out. The disks are written from a span of it, so no stream can hold on
to the pooled array. `Write_GivenACopyIsOwed_…` fails if the owed path ever gets the pooled buffer.
It fails, together with a concurrency fuzz case, when that guard is removed.

| Sequential 8 MiB writes, 6 s, default config (striped new file, then in place) | before | after |
| --- | ---: | ---: |
| allocated per MiB written | 1,051 KiB | 3–9 KiB |
| gen-2 collections | 140–279 | 1 |
| throughput | 58–935 MiB/s | 278–1,013 MiB/s |

The throughput row is the machine's disk under other tenants, not a result. It is included only so
nobody reads a claim into it.

**Looked at, not changed:**
- **Small-file create**: ~200 files/s on one thread and ~500 on twenty, before and after. It is
  fsync- and journal-barrier-bound, as the section above describes.
- **Uncached listing** of a 2,000-entry folder: ~300–400/s. Two thirds of it is the OS directory
  enumeration on each member. At twenty threads, a third of the time queued on `ShadowNamespace`'s
  lock, which each listing took once per entry. Recording a listing under one acquisition was built
  and measured: 449–535 → 489–624/s at twenty threads, inside the noise. It was reverted. Cached
  listings did move with the metadata cache: ~1.4M → 3.5–4.5M/s at twenty threads.
- **Still allocated per read (240 B)**: the path lease and three cache keys. The keys are classes
  because `ICacheEvictionPolicy<TKey>` requires `class`.

### Resolved (found by CI on Linux): a timed wait for a file's lock could become a wait for ever

`FileLock` computed a waiter's remaining time as `deadline - now` and passed it to `Monitor.Wait`,
treating `-1` as "no deadline". But `-1` is also what a wait that overran its deadline by exactly one
millisecond computes. A coarse timer or a busy runner makes that overrun ordinary, and the waiter then
slept until something else released the lock. On the Linux runner a reader asked to wait 100 ms slept
through the waiting writer's whole 10-second timeout, then got in ahead of the writer it was meant to
yield to. In the engine, a lease with a timeout (the drainer's swap window, the heal's commit) could
have hung the same way. An infinite wait is now decided by the deadline itself, never by the number.
`FileLock` takes an optional clock, so the test places the wake-up exactly one millisecond late; it
hung for the test's full 30 seconds before the change.

### Why writes look slow, and how much of it is deliberate

The write rows in `docs/Performance.md` were all within a few percent of each other — around
700 MiB/s whether the pool's cache was 3 GiB or 32 MiB. That is the tell: **cache size makes no
difference to a write because a write never touches the cache.** By default an acknowledgement
means the bytes are on a disk (SAFE-NOLOSS), so the rate is the device's, minus the engine.

Measured, so the trade-off is priced rather than argued:

| | Sequential write, 1.5 GiB |
| --- | ---: |
| Raw device, buffered, one fsync at the end | 1,920 MiB/s |
| Raw device, WRITE_THROUGH (what a member handle uses) | 1,930 MiB/s |
| Pool, default (ack means on disk) | ~660 MiB/s |
| Pool, `write.policy: performance` + `acceptVolatileAck` | ~1,100 MiB/s |

Three things fall out of that:

1. **WRITE_THROUGH is free on this device** — 1,930 against 1,920 buffered. It is not the cost, and
   an NVMe that ignores the distinction is the common case now.
2. **The RAM-ack path is worth roughly 1.4–1.7x** and already exists as an explicit per-folder
   opt-in. Nothing needs building for a user who wants it; it needs documenting so they know the
   choice is theirs.
3. **A gap to the device remains even with the ack from RAM** — 1,100 against 1,920. That is engine
   overhead on the write path, and it is worth chasing.

Ruled out while looking, so the next pass does not repeat it:
- **Not transfer chunking.** WinFsp delivers the application's writes whole — instrumented and
  counted: 64 callbacks averaging exactly 8 MiB for a 512 MiB write, not the 64 KiB fragments that
  would explain this.
- **Not WRITE_THROUGH**, per the table above.

The strongest remaining suspect is `PoolFileSystem.Write`, which begins `var bytes = data.ToArray()`
— a full copy of every write before anything else happens, so an 8 MiB write allocates 8 MiB on the
large object heap and a 512 MiB transfer produces 512 MiB of garbage. The copy exists so the write
buffer can take ownership when copies are owed; when nothing is owed it is pure waste. Making it
conditional touches the ack-quorum and journalling path, which is the most safety-critical code in
the product, so it is written down rather than attempted in passing.

*Done since*, with guard tests on the owed path: see "The engine's read path…" below. The copy is
now taken only where the bytes are kept. The throughput effect through a mount is not yet measured.

### The storages behind a tier were taking turns instead of working together

`CFG.io.queueDepthPerVolume` was decoration. `ConfigValidation` checked the numbers in it and
nothing ever read them, so §6.4's "HDD default 2, SSD/landing 8+" described a setting that did
not exist. `io.elevatorOrdering` is in the same state and still is — it is a PRD "Could".

What that cost is bigger than a missing knob. A read that spanned several blocks loaded them ONE
AT A TIME unless the file was duplicated AND the read was over `mirrorReadSplitThreshold`
(8 MiB) — so the ordinary case ran a device at queue depth one.

**And on Linux that threshold can never be met.** Measured through a real mount with libfuse's own
tracing (`DBMOUNT_FUSE_DEBUG=1`), reading a 64 MiB file with an 8 MiB application buffer: 512 READ
requests, every one of them exactly 131,072 bytes. The kernel splits a read into 128 KiB requests
and the adapter sets no `max_read`/`max_pages` to change that — writes arrive whole at 1 MiB
(`max_write=0x100000`), which is why the write path looked fine and the read path did not. So
`count >= 8 MiB` was false for every read FUSE has ever delivered, and mirror read splitting has
never engaged on that target at all. It was not tuned badly; it was unreachable.

Which also says where the win on Linux actually comes from. A 128 KiB request touches at most two
1 MiB blocks, so fanning out WITHIN one request buys little there — the lever is the read-ahead
window, the one thing on the read path whose entire job is to keep the device busy, and it fanned
out to `copies.Count`, which on an unduplicated file is one. That is the queue depth of one, and
it is what the measurement below moves.

Now: any multi-block request loads its missing blocks concurrently, `VolumeQueues` sizes the
fan-out from the summed queue depth of the DISTINCT devices the copies sit on (two members on one
spindle are one queue, not two), and each device has a cap it is admitted through. Defaults are
asymmetric on purpose — 2 for rotating media, 4 for a member whose operations park the caller for
a network round trip, and a host-scaled depth for anything solid or unrecognised, because a cap
that binds on a fast local device costs throughput to protect against nothing. Media is
classified from sysfs on Linux; every other platform answers Unknown, so `hdd`/`ssd` keys do not
bind there and a member name, a role or `default` does. Guessing at the Windows seek-penalty
ioctl untested would mis-tune every pool on that platform silently.

**Measured, on this host** (16 CPUs, `/tmp` on tmpfs, so this is the RAM path rather than an SSD):
cold sequential read of 512 MiB through a real mount, same pool, same cache, only the queue depth
differing. The benchmark carries that control row permanently
(`Scatter_OverlappedIoAcrossStorages`), because it needs no second device to mean something —
queue depth 1 IS what the engine used to do.

| | 512 MiB cold sequential read |
| --- | ---: |
| queue depth 1, before single-flight (the old engine) | 1,313 MiB/s |
| queue depth 1, with single-flight | 1,379 / 1,422 MiB/s |
| overlapped | 1,601 / 1,631 / 1,663 MiB/s |
| overlapped, two copies on one device | 1,551 / 1,596 MiB/s |

Read it as: overlapping is worth about **1.15x** over the serial path as it now stands, and about
**1.22x** against the engine as it was. Repeat samples are given rather than one number because
this host drifts ±7% run to run and a single figure would be a claim the measurement does not
support. Single-flight is what lifted the serial control from 1,313 to ~1,400 and did nothing
measurable to the overlapped figure — which fits: at queue depth 1 the reader constantly outran
its read-ahead and re-fetched the block it was already loading, and with a wide fan-out the
read-ahead is far enough ahead that there was little duplication left to remove.

The `2 copies` row sits slightly BELOW the single-copy overlapped number, which is the honest
result when both copies share one device: the split costs a few percent and can only pay for
itself on hardware that actually has two.

**Whole-file transfers were single-buffered.** `WholeFilePublisher.CopyCounted` alternated
read-chunk / write-chunk on one thread, and every caller that matters moves bytes BETWEEN TWO
STORAGES — a landing-zone drain to capacity, a duplication heal, a media move. So the two devices
took turns and each sat idle for the other's half of every chunk. It is double-buffered now:
chunk N+1 is read while chunk N is written, so the transfer costs max(read, write) rather than
their sum. Two details that a review should not have to rediscover — an outstanding read OWNS a
rented buffer, so the copy waits for it before returning either array to the pool even when it is
unwinding from an exception; and the read-ahead goes through a fill-completely helper, because
one `Read` may return short at any point and "short chunk means exhausted" is only true after
that. Without the helper the overlap would have turned every dribbling network read into its own
thread, and treating the first short read as EOF would have truncated files silently.

**A dying storage was being asked first, over and over.** Failover tried copies in a fixed order,
so a member whose reads error was tried FIRST for every block of every read, with a healthy copy
beside it. On real hardware each of those is a driver timeout measured in seconds. A member that
throws is now parked at the back of the readiness order for five seconds — never removed, because
one bad sector is not a dead disk and failover has to stay a fallback rather than a fork in the
code. The device cap has a matching escape: admission waits at most five seconds and then goes
anyway, so a member that hangs while holding a permit cannot turn a tuning knob into a hang.

**The same block was being fetched twice, and the read-ahead could not pipeline.** Two callers
who wanted the same uncached block issued two device reads — so a reader that outran its own
read-ahead re-fetched the very block the prefetch chain had in flight. And there was exactly ONE
read-ahead chain per path, so the chain that would fetch window N+1 was not allowed to start
until the chain fetching window N had finished: the moment the application caught up with the
frontier it waited at device latency instead of at cache latency, which is precisely the stall a
read-ahead exists to prevent.

`_LoadBlock` now single-flights. The interesting part is what makes sharing SAFE, because the
naive version is a stale read:

- **Only an identical question is shared.** The `expectedLength` a caller passes is what decides
  whether a short block means "this copy is behind, fail over" or "this is the end of the file".
  Two callers with different expectations are asking different things, so they do not share.
  Getting that direction wrong hands a lagging copy's short block to a caller that asked for it
  to be verified — the class of bug recorded twice above.
- **A failure is never inherited.** The leader may simply have been unlucky in which copy it
  tried; a caller whose own attempt might succeed has to make it.
- **A background read-ahead runs without the path lease**, so its bytes may predate a write that
  has since landed. A lease-holding reader may take them only if the pool's invalidation epoch is
  still what the leader captured before reading — the epoch moves in one direction, so equality
  proves the whole interval was quiet. That epoch is POOL-wide, so an unrelated write costs an
  adoption that was in principle keepable. Conservative in that direction is free; wrong in the
  other is a stale read.

With duplicates gone, a second chain is safe, and there are now two. The read-ahead also skips
blocks that are already IN FLIGHT rather than queueing behind them — a chain's job is the bytes
nobody is fetching yet.

Pinned by two guards that need no clock: eight threads racing for one uncached block must cost
the storage exactly ONE read, and a 48-block file read end to end must cost exactly 48 — anything
above that is the reader and the read-ahead, or two chains, fetching the same block twice.
Mutation-checked: disabling single-flight fails both.

Honest limit: the SECOND chain's benefit is latency, and latency is the one thing those two
guards cannot see. It is reasoned above and visible end to end; there is no unit test that fails
if the chain limit goes back to one.

### Three crash scenarios were betting on the host being slow

`Crash_GivenStagedWritesWereInterrupted_...`, `Crash_GivenARenameWasInFlight_...` and
`Crash_GivenAnOverwriteWasInFlight_...` all needed the power to go off WHILE something was
happening, and each arranged that by racing a fixed amount of work against a fixed sleep. That is
a bet on the machine. On a 16-CPU host with `/tmp` on tmpfs the work finishes first and the
scenario silently becomes "crash after everything completed" — which is why two of the three
tripped their own `or this tests nothing` guard, one per full run. They were right to refuse to
report green, and raising the workload would only move the goalposts until the next machine.
Making the I/O path faster makes it worse, so this had to be fixed alongside.

The two that failed now run an UNBOUNDED loop: there is no amount of work to finish, so being
mid-flight when the power is cut is structural rather than lucky, and the only thing left to
establish is that the workload got far enough to be worth interrupting — an observation, not a
race. The rename scenario gained something from it: instead of one sweep through twelve files it
now renames back and FORTH without end, reading each file's current name off the disk so an
interrupted sweep never leaves it moving a name that is not there. The third was passing with a
comfortable margin and kept its structure — a single overwrite through ONE held-open handle,
which is the case the staged-write lifecycle has to survive and which closing per chunk would
make easier — but it now cuts the power on OBSERVED progress instead of after a fixed wait.

None of this was a product defect and none of it was a data-loss finding: every assertion about
surviving bytes passed on every run, before and after.

**A fourth test was racing the host in the same way, and it took longer to see because it looked
like a product bug.** `LongOperation_GivenTheDriverInstallEndpoint_...` starts an un-stoppable job
and then asserted that cancelling it comes back `ok: false`. `JobRegistry.Cancel` checks
`IsFinished` before `Cancellable`, so on a machine where the prerequisite is ALREADY satisfied the
installer finishes in microseconds and the answer is the equally honest `already finished`
(`ok: true`). The daemon is right and the assertion was too specific: which of the two honest
answers arrives depends on the host, and the invariant that actually matters is that an
un-stoppable job never claims to be STOPPING. That is what it asserts now.

**And the four `WebUi` failures were the environment, verified rather than assumed.** Playwright
1.49 wants Chromium build 1148; this machine's cache held build 1234 from a newer Playwright, so
`OneTimeSetUp` refused — correctly, because `DBE2E_REQUIRE_DRIVER=1` says a missing browser is a
failure and not a skip. Installing the pinned build turned all four green. Worth recording because
"it is the environment" is exactly the claim that should not be made without checking.

### Linux end-to-end was RED in CI, I did not look, and two of the three were platform asymmetries

Every "suite green" in this file and in my reporting came from a local Windows run. The Linux
end-to-end job has been failing since at least 13 August across many commits, and nothing here said
so. Local runs are not CI, and a claim of green that was never checked against the second target is
worth nothing on that target. Three distinct failures, all reproduced on `main` and none caused by
the commit they happened to land on:

1. **A torn read through FUSE — and it was the TEST that was wrong.**
   `DriverEndToEndTests.Concurrency_GivenManyReadersAndWriters...` required every read to come back
   either empty or exactly 32768 bytes, and reported short reads such as 4096. That was recorded
   here as the most serious of the three, on the reasoning that a reader observing a
   partially-written file is the corruption the concurrency design exists to prevent.

   It is not a pool defect. `File.WriteAllBytes` truncates and then writes, and a whole-file read is
   not atomic against that on ANY filesystem. Measured rather than argued: the same four writers and
   four readers against a plain tmpfs directory produce 1-6 short reads per run, and against btrfs
   2-4 — the pool is doing exactly what the bare kernel does. Content is not promised either; a
   plain filesystem occasionally returns a full-length BLEND of two versions, because the reader
   took some pages before the overwrite and some after. The scenario "passed" on Windows only
   because share violations there turn the same race into an IOException the test already tolerates,
   so the platform difference was never evidence of a platform defect.

   The scenario now asserts what a pool genuinely owes and a filesystem cannot excuse: no read may
   be longer than any version, every file settles on ONE WHOLE version once the contention stops,
   and — the part only a pool can get wrong — **no read may contain a block belonging to a
   DIFFERENT FILE**. Payloads are random per file and per round, so a 16-byte fingerprint identifies
   its owner beyond coincidence, and a cache keyed so two paths collide, a placement resolved to the
   wrong member or a handle reused across names would all fail it. That is strictly stronger than
   the length check it replaces, and it passes nine runs in a row where the old one failed two in
   nine.

   One caution for whoever writes the next oracle of this kind: the first version of it fired
   immediately, and the cause was the fixture, not the engine. All four files were seeded with the
   same initial payload, so their blocks were indistinguishable and each file's own data was
   reported as another's. Seeds are distinct per file now.
2. **Two names differing only in case cannot both exist. FIXED.** The engine compared paths with
   `OrdinalIgnoreCase` everywhere, on both platforms. On POSIX that is not cosmetic: the handle
   table, the page and metadata caches, the write buffer, the staging map, the trash, the checksum
   database, the shadow namespace and the directory merge all folded the two names onto one entry,
   so copying a case-sensitive tree into a pool lost whichever file landed second — silently, with
   one name's bytes serving the other's reads. `LocalVolumeIO`'s pooled handles collided the same
   way, which would have served one file's content for the other even had the rest been correct.

   `PoolPaths.PathComparison`/`PathComparer` is the single authority now — insensitive on Windows,
   sensitive elsewhere — and every path-keyed structure uses it. Deliberately NOT changed: the
   comparisons that key on a physical volume id, a member display name, a config key or a fixed
   marker name, none of which are pool paths.

   **The fix has a hazard of its own, and closing it is the more interesting half.** The platform is
   an approximation of what the STORAGE does: an NTFS volume or an SMB share mounted under Linux is
   case-insensitive on a case-sensitive host. There, "delete the old target, then rename onto it"
   deletes the file being renamed — the engine would have destroyed data in a configuration where
   the old code was safe. So `IVolumeIO.IsCaseSensitive` asks the member instead of assuming, and
   the rename path skips the overwrite-delete when the two names differ only in case and that member
   does not tell them apart. `LocalVolumeIO` answers it by probing, and without writing anything:
   every member carries `.drivebenderutility/member.json`, so asking whether the SHOUTED spelling of
   that same path also exists settles it. This is what the engine unit suite caught the moment the
   comparison changed, on a fake whose namespace is case-insensitive.
3. **The mount detached during eject/restore. FIXED, and it was worse than "the scenario fails".**
   Pulling a member out from under a live mount killed the FUSE session: everything the user had
   open on the pool failed with `Transport endpoint is not connected`, from ONE disk going away,
   which is the exact opposite of what a redundant pool is for. Two causes, both asymmetries where
   the Windows path had been hardened and the Linux one had not:

   - `LocalVolumeIO.BytesFree`/`BytesTotal` raise `DriveNotFoundException` on Linux when the member
     path is gone. The Windows branch of the same method raises the engine's own `PoolFsException`,
     which every catch in the engine is written against; the raw System.IO exception sailed through
     all of them. They now answer 0 — the documented FR-STAT convention for "capacity unknown" —
     because these are PROPERTIES, read from LINQ pipelines, from placement on the write path and
     from a background timer, and a member disappearing is the ordinary event this product exists to
     survive rather than something that should arrive as an exception from a size.
   - The FUSE host's pump timer had no try/catch, and an unhandled exception in a `Timer` callback
     kills the process. The WinFsp host has carried exactly that guard, with exactly that comment,
     for some time. The same timer was also PERIODIC, so a slow tick overlapped the next one and ran
     `Pump()`/metrics/reload concurrently against the engine; it is single-shot and re-armed at the
     end of each tick now, again matching Windows.

None of the three is still open. What made all three hard to see is worth keeping: two of them were
platform asymmetries where one host had been fixed and the other silently had not, and the third was
a test asserting a guarantee no filesystem makes.

### Small-file creation: measured against the floor, and a target of mine was wrong

Small-file creation was the worst number in the product, and it is now roughly 70% faster. More
usefully, it has been measured against what the operating system can actually do, which turns out
to matter more than any of the guesses about it.

The pool's durability shape for one small file is: stage to a temp, flush, atomically rename, once
per copy. Doing exactly that from plain .NET, with nothing else in the way:

| | 1 thread | 20 threads |
| --- | ---: | ---: |
| Raw NTFS, 2 copies, fsync (the floor) | 322 files/s | 480 files/s |
| The engine, no driver | 162 | 322 |
| Through the mount | 113 | 148 |

Two things follow, and the second corrects a target I set:

1. **The engine sits at about half the floor single-threaded and two thirds of it at twenty
   threads.** The remaining gap is journal barriers: a create still costs two, and each is fsynced
   to every member, so a two-member pool pays four journal flushes against the floor's two data
   flushes.
2. **The 20-thread target of >1,000 files/s was not achievable and should not have been written.**
   The operating system itself only reaches 480 with this durability shape — fsync and
   single-directory metadata serialise inside NTFS, which is why the raw floor scales just 1.5x
   across twenty threads. Any figure above that requires giving up either the fsync or the
   per-member copy, which is a durability decision and not a tuning one.

**Ruled out along the way, with numbers, so nobody re-walks it:** `HandleTable`'s single global
lock is NOT the limiter. It sustains ~1.8M acquisitions/s under twenty-way contention and the read
workload needs about 110k/s — and critically, twenty threads on DIFFERENT paths scale no better
than twenty on the same path, which rules out the per-file lock too. This was the leading suspect in
the plan and the profile refuted it before any code was changed.

The one clear remaining lever is the journal mirror: every barrier is fsynced to EVERY member, so
halving that to a durable quorum with the mirror written behind it would remove two of the five
flushes a create pays. That is a genuine durability trade — a journal on one disk is a journal that
one disk loss destroys — so it belongs to whoever owns the risk, not to a performance pass.

### A file that lost its disk was reported as EXISTING AND EMPTY, and the read succeeded

Found by putting pool members on genuinely different physical devices for the first time — a fast
internal disk in front of a 119 MiB SD card — and then pulling one of them at an awkward moment.
The scenario that caught it interrupts a landing-zone drain, but the defect has nothing to do with
tiering and everything to do with what `retain-metadata` remembers.

**The defect.** `PoolFileSystem.Create` records the new path in the shadow namespace with a length
of ZERO, which is true at that instant. The only thing that ever refreshed it was a stat that MISSED
the metadata cache (`_GetAttributesLocked`), because the cache-hit path returns before the record is
touched. So a file that is written, closed and never stat'd again keeps a remembered length of zero
for its whole life. That number is invisible while any copy is reachable — and it is exactly the one
`retain-metadata` answers with when none is (§10 SAFE-DEGRADE). Lose the disk under such a file and
the pool reports it as existing and empty, so `File.ReadAllBytes` returns NO BYTES AND SUCCEEDS.

That is the worst shape this product can fail in. An error tells the application something is wrong;
a short success tells it the file is simply that small, and the emptiness gets written onward.

Observed through a real mount as the sequence `FileNotFoundException, FileNotFoundException,
FileNotFoundException, 0, 8388608` while a disk came back under an 8 MiB file — the zero sitting
between the honest refusals and the correct answer.

**Why the existing cover did not catch it.** `RetainMetadata_GivenMemberHoldingOnlyCopyLost_...`
lists the directory before pulling the member, under the comment `// warm the shadow namespace`.
That warm-up is load-bearing: it forces the uncached stat that records the real length, and without
it the same assertion reads 0 instead of 3. The test was documenting the workaround rather than the
behaviour.

**Fixed** by refreshing the remembered size when a WRITE handle closes (`Close` and
`MarkApplicationClosed`, so the Windows deferred-close path is covered too). Once per write handle
rather than once per write is what keeps it off the hot path — a close already flushes and may
publish a staged file, so one stat beside that is noise. Pinned from both sides: a unit guard that
writes a file, never stats it, pulls its only member and refuses a length of zero; and an end-to-end
guard that fails if any read SUCCEEDS with fewer bytes than the file holds while a disk returns.

### `dbmount unmount` refused a pool that was plainly mounted, and left it mounted

Reproduced 8 times out of 8, then 0 out of 6 after the fix.

Mount a pool and unmount it straight away, and the unmount answers `No mounted pool matches '<name>'`,
exits 2, and the pool STAYS MOUNTED with its process still serving it. `dbmount status` does not
list it either. Wait a second and both work.

**The cause is a platform asymmetry, the third of that shape in this file.** Both verbs look the pool
up in the cross-process mount registry. The Windows host registers its entry INLINE, the moment its
`Mount()` call returns. The Linux host cannot — libfuse offers no "you are mounted now" callback — so
it registers from the background pump the first time it sees the mount in `/proc/mounts`, and that
pump first fired one second after start. Between "the filesystem works" and "the tooling knows it
exists" there was therefore a window of up to a second, and mount-then-unmount is the shortest script
anyone writes. The pump now polls at 50 ms until it has registered and reverts to one second
afterwards, so the window is a twentieth of what it was and no longer straddles a plausible command.

**What it cost, which is the part worth keeping.** The end-to-end harness hit this on nearly every
pool it built: its teardown asked for a clean unmount, DISCARDED the failure, then waited out the
full 60-second timeout and killed the process. So the defect presented as "some tests are slow" and
nothing else — the same 17 scenarios take **1m0s where they took 9m53s**, and the whole battery
dropped from about 46 minutes to under 20. Two lessons, both cheap:

- The harness now reports a teardown that drags AND the exit code of the unmount it asked for. A
  discarded error is how a product defect hides inside a test harness for a whole session.
- Every killed mount process leaves its `.mountlock` (which relies on `DeleteOnClose`) and its
  `.metrics.json` behind, because nothing gets to clean up. This machine had accumulated **874** such
  files. `MountRegistry.List` globs `*.json` in that directory, which also matches every
  `<pool>.metrics.json` snapshot, so each one was read off disk and thrown at a deserializer that
  could only fail — several hundred file reads and as many exceptions per `status`, and per each of
  the hundred polls one `unmount` makes. It now only considers files named for a pool id.

### Resolved: the trash can take a file and now give it back

`trash.enabled` moves a deleted file's bytes into a hidden per-member trash tree instead of destroying
them (FR-TRASH, §6.14), and that half works — newly covered end to end: the file leaves the namespace,
its bytes are kept whole on a member, its name is free again at once, and with the setting off (the
default) a delete really is permanent and leaves nothing behind.

The other half is not reachable. `PoolFileSystem.RestoreFromTrash` and `PoolTrash.List` exist and are
unit-tested, and **nothing in the shipped binary calls either** — no CLI verb, no daemon endpoint, no
UI. The only production callers of the trash are the delete path that fills it and the maintenance job
that purges it on a retention policy. So an operator who turns it on gets a feature that consumes disk,
quietly ages its contents out, and offers no way to recover anything; and they turned it on precisely
because they wanted an undelete.

Reported rather than built, because it is a user-facing surface rather than a fix: the engine work is
already done and tested, so what is missing is a list-and-restore endpoint and somewhere in the
dashboard to show it.

**That has since shipped, on all three surfaces**, and this entry was left claiming otherwise —
re-verified against the working tree rather than taken on trust:

- CLI: `pool-trash-list`, `pool-trash-restore`, `pool-trash-purge` (`CommandLineOptions.cs:155`+,
  dispatched in `Program.cs`).
- Daemon: `GET /api/pool/trash`, `POST /api/pool/trash/restore`, `POST /api/pool/trash/purge`
  (`ServeCommand.cs:294`+).
- Dashboard: a **Recycle bin** button on every pool card opening `trashDialog`
  (`WebAssets/app.js:600`, `:828`) — a table of deleted files with their size and age, a Restore
  button each, and an "Empty now" that applies the retention and size policy.

Covered end to end at both levels: `ManagementApiEndToEndTests` drives the list and restore
endpoints, and `WebUiEndToEndTests` clicks the Recycle bin button in a real browser. The recorded
symptom — an operator who turns the feature on and cannot recover anything — no longer holds.

### Per-kind I/O limits, so a disk can be left usable for everything else

`maxThroughput` was one number covering every operation, which is the right default and a blunt
instrument. The three kinds of work a pool does compete for a disk on completely different terms: a
READ is what an application is blocked on, a WRITE is what it is blocked on to be safe, and
BACKGROUND — a landing-zone drain, a duplication heal, a media exchange — moves far more data than
either and nobody is waiting for it. Holding the last one down while leaving the first two alone is
most of what "leave some of this disk for something else" means, and it could not be expressed.

Three shapes now, and the advanced dialog offers exactly those: **none**; **simple**, one rate for
everything including the pool's own copying; or **advanced**, a separate rate for reads, writes and
healing/exchanging. Operations per second sits alongside them, because a seek-bound disk runs out of
those before it runs out of bandwidth.

**Time limits, in the same three shapes**, and they mean something narrower than the word usually
does: a limit is a target, and the time limit is the promise that honouring it costs no more than
this. Past it the operation proceeds having paid what it could. That is deliberate — it means a rate
typed in wrong can slow a pool down and can never wedge it, and an operator who mistypes a number has
a way back that does not involve unmounting. It bounds the QUEUEING only; device I/O already in
flight cannot be cancelled on a synchronous handle, and claiming otherwise would be a guarantee the
engine cannot keep.

Two details worth keeping:

- **Each kind gets its own token bucket, and every bucket refills whether or not it is being spent.**
  A shared bucket would make three rates meaningless the moment more than one was set — a heal at its
  own generous rate would spend the credit a read was about to need. And refilling only the bucket in
  use would make a kind that goes quiet pay for its own idleness when it came back.
- **Older manifests keep meaning what they meant.** `maxIops`/`maxThroughput` read as the simple
  shape, the detailed block is written beside them rather than instead of them, and the two are kept
  in step so nothing that only knows the old shape can read a manifest and be misled by it.

Settable from the dashboard per member, applied to a RUNNING pool — which is the situation the whole
setting exists for, since the disk you need to ease off is rarely one you can take offline.

### Withdrawn: "a landing zone absorbs nothing on Windows" was the host, not the product

Recorded in this file one pass ago as an open defect, on measurements that were real and a conclusion
that was wrong. Withdrawn here rather than quietly deleted, because how it was settled is the useful
part.

The measurement stands: on the Windows runner a tiered pool absorbed a burst at its capacity tier's
pace across four pairings, where Linux showed a 4-6x gain. What was missing was WHY, and a rate
cannot say — so a companion scenario was added that needs no clock and asks a different question:
where did the data physically land? It answered `fast tier: False, capacity: True`.

That is `ChoosePrimaryTarget` doing exactly what it should. It offers a new file to the fast tier only
while that tier is below its own low watermark (75% by default) and falls back to capacity otherwise,
because filling a nearly-full fast tier is how a landing zone stops working. A GitHub Windows runner's
system disk sits past that mark, so the pool declined to use the landing zone and wrote straight to
capacity — correctly, and with no defect anywhere in it.

Both scenarios now state that precondition and skip when it is absent, on any platform, with the
used fraction in the reason. The blanket "held back on Windows" they carried was a wrong diagnosis
wearing the clothes of a known issue.

**And the rate half is now `[Explicit]`, like the rest of the benchmarks.** A 32 MiB burst takes a
second or two, and at that size the driver, the journal and the fsync are most of it — so on a shared
runner the number says more about the machine than about the tier. Across several CI runs the same
comparison read 115, 46 and 17 MiB/s against controls of 30, 30 and 23; the last puts the tiered pool
BELOW a single slow member, which is not something the pool did. Chasing that with ever-looser bars
was fitting a test to a machine. The half that needs no clock — that new data lands on the fast tier —
stays in the battery, where it is worth having.

**What the episode did surface, and it is worth keeping**:
`TieringEndToEndTests.Tiering_GivenAFileIsWritten_ThenItLandsOnTheFastTierAndDrainsToCapacity` has
been green on Windows throughout, and could not have caught any of this. It computes
`landedOnFastTier` and then only ever ASSERTS `drainedToCapacity`, mentioning the first in the
failure message of the second. A file that went straight to capacity and never touched the landing
zone satisfies it. The scenario that found this is the first to assert where new data actually goes.

### The pool's own bulk copies ignored the rate limit set on the disk they were writing to

Found by trying to build a race against the drainer and failing to: a 24 MiB file copied onto a
member held to 1 MiB/s finished in under six seconds.

`maxThroughput` is applied in `VolumeQueues.Enter`, which the engine's BLOCK paths call.
`WholeFilePublisher` streams straight into the member and never went near it — so the drain, the
heal, the media move and every other whole-file transfer bypassed the limit completely. That is
precisely backwards: the setting exists because "a pool is rarely the only thing using a disk", and
the pool's own background copying is the largest thing it ever does to one. An operator who told the
pool to go easy on a member still had it saturated by drains and heals.

`CopyCounted` now takes an admission hook and the drain and heal paths pass it, so a bulk chunk waits
out the destination's limit exactly as a block write does. Pinned from both sides by the scenarios
below, which could not exist before it: they need the copy to still be RUNNING when the foreground
operation lands, and it never was.

### A scenario asserted a zero-width window and measured the scheduler instead

`Unmount_GivenItIsAskedForTheMomentThePoolIsUsable` failed once on a loaded Windows runner and
passed on a re-run of the same commit — flaky, and in a suite whose entire purpose is trust, which
makes it a defect of its own.

The window it guards is real but not zero. On Windows the mounting process writes its registry entry
immediately after the driver returns a usable volume, and the harness learns the volume is usable
from the operating system — two processes, so "immediately after" is not "atomically with". The
scenario took no settling wait on purpose and therefore asserted a window of zero, which is stricter
than the product needs to be and is decided by how busy the machine is.

It now allows two seconds. That still catches the fault it exists for — an entry that never arrives,
leaving a mounted pool the tooling can neither see nor unmount — without the suite's own result
depending on runner load. Registering BEFORE the mount would close the window outright, and was not
done: it would put an entry in the registry for a pool that is not yet usable, and an unmount racing
an in-progress mount is a worse failure than a sub-millisecond blind spot nothing real can hit.

### chmod answered "done" and threw the mode away

The worst shape a gap can take. `ChMod` returned Success and stored nothing, while `GetAttr` reported
a hardcoded 0644 for files and 0755 for directories. A caller that sets a mode and then checks it was
told twice that all was well.

Every general-purpose copy does exactly that — `cp -p`, `rsync -a`, `tar -x`, restic, borg all chmod
after writing — so restoring from this pool handed back private files with world-readable modes and
nothing anywhere reported a problem. `chmod 600 secret.key` succeeded and the file was 0644
immediately, not merely after a restart.

Permissions now live where the bytes already live: on the member's own filesystem. That is what makes
them survive a remount, show up correctly if an operator looks at a member directly, and cost no new
metadata store. The mode is applied to EVERY copy — private on one member and readable on another is
private only until a read is served by the other one — carried across whole-file copies beside the
timestamps, and reported by `GetAttr` in place of the fixed default, which is only used where the
member genuinely cannot keep a mode.

`ChOwn` is honest rather than implemented: a request that changes nothing succeeds, which is what
keeps `cp -p` and `tar -x` working, and a request to hand the file to somebody else is refused with
EPERM — the answer any filesystem gives an unprivileged caller, and one a backup tool reports rather
than a success it will believe.

**The bug inside the fix, which is the part worth remembering.** The new interface members were given
default no-op implementations so backends with no notion of permissions — object stores, WebDAV —
were unaffected. `MeasuredVolumeIO` decorates every member, forwards `Caps` from the volume it wraps,
and inherited that default. So the member advertised that it keeps a mode and silently discarded
every one it was given, and the symptom was identical to the chmod never arriving at all. A default
interface implementation plus a decorator that forwards capabilities is a silent-failure generator:
the capability is the wrapper's answer and the behaviour is the default's.

### Every drain and every heal silently reset the file's modification time

Found by asking what a BACKUP needs that a filesystem test does not usually check.

A publish writes bytes and renames, and a file created that way is stamped now. Nothing carried the
source's timestamps across, so every whole-file copy the pool makes on its own schedule — a drain
down a tier, a duplication heal, a media replace, a recovery resync — quietly reset the modification
time of a file nobody had touched. Measured: a file stamped March 2019 came back stamped today,
**2732 days out**, purely because the pool had moved it between tiers.

That is disqualifying for the stated purpose. Everything that asks "what changed since last time" —
an incremental backup, rsync, a build, a sync client — reads a whole rebalanced pool as changed. And
`utimens` was wired, so the pool would faithfully hold a timestamp right up until it decided to
relocate the file.

It is also a correctness gain inside the engine, which resolves authoritative metadata and reconciles
divergent copies by NEWEST mtime. A freshly healed copy used to win that comparison against the very
original it had been copied from, on the strength of a timestamp that only meant "the pool touched
this last".

`PublishStream` now carries the source's creation and modification times, stamped on the staging file
so the rename publishes something already correct rather than leaving a window under the real name
with the wrong time. Gated on `BackendCaps.Timestamps` and tolerant of a backend that declines: a
store that cannot hold a modification time is a limitation of that store, and failing the whole copy
over it would trade a metadata gap for a data one.

### Administrative verbs ran a second engine over a mounted pool's members

Mounting takes a cross-process lock because "two engines over one member set race and corrupt each
other", and a second mount is refused by it. Every administrative verb opens those same members and
rewrites those same files, and none of them went near that lock.

`dbmount pool-restore` against a live, mounted, serving pool ran to completion and reported success —
a second engine relocating copies, journalling to the same log, and invalidating caches the first one
could not see. `pool-remove-media`, `pool-replace-media` and `pool-health --fix` were the same.

They take the lock now, for the whole operation rather than as a check, so a mount cannot start half
way through either. Refusing names the pool, says why, and points at the two ways to proceed: unmount
it, or run the operation from the manager, which files it through the process that already owns the
pool. A plain `pool-health` still runs against a mounted pool, because reading a member while the
mount serves from it is what the mount is doing anyway.

### The coverage matrix could not converge, because a skip was decided by a benchmark

The merge blocked on it, which is how it was noticed. The HeterogeneousDevice rows flipped between
`skipped` and `pass` on Windows from one run to the next — and the matrix is GENERATED from the
results, so every run rewrote it, every rewrite was a commit, and every commit started another run.

The cause is that the SKIP DECISION was itself a measurement. Those scenarios need a second,
genuinely slower device; without `DBE2E_DEVICES` the suite goes looking for one. On a hosted runner
what it finds is transient — there or not depending on what the previous job left behind — and its
speed on shared hardware swings across the threshold that decides whether it counts as slow. So the
scenarios ran on some runs and skipped on others, for reasons that had nothing to do with the code
under test.

On CI it no longer guesses. A runner that genuinely has a second device says so with
`DBE2E_DEVICES`, which is exactly what that override was documented for; without it the answer is
"this machine has none", deterministically, every run. The cost is real and worth stating: eight
scenarios that were occasionally running on CI now never do there. They were not dependable coverage
— they ran when a stray volume happened to be present and fast enough — and they still run in full
on a developer machine with an SD card or a spinning disk plugged in, which is what they were written
for. A suite that cannot converge is a worse failure than coverage that was already accidental.

This is the third time this class has bitten in this work: a test identity that embedded a measured
rate, a premise guard whose skip depended on host speed, and now a device search. The pattern is the
same each time — anything the matrix records must not be decided by a measurement.

### A tiering benchmark whose bar was a round number, not the property

`Tiering_GivenTheCapacityDiskIsGenuinelySlow` failed on Windows CI at 87.8 MiB/s against a required
93.8 — a pool absorbing a burst at 1.87x the slow device's own rate, and missing an arbitrary 2x by
six percent.

The property is that the slow disk is BEHIND the write rather than in it: a pool writing through
lands at roughly the device's own rate, so anything well clear of 1x separates the two. Twice was
picked as "deliberately generous" and is not, because the ratio carries the noise of both
measurements — the device is timed once and the pool once, on a runner shared with whatever else is
running. Half again still cannot be reached by a write-through pool, and is not decided by the
neighbours.

### A throttle applied by live reload was a bet on the pump, not a setting

`Read_GivenTheFileIsMidDrain` failed on Windows CI reporting that the drain never started. It was
right, and the reason was in the setup rather than the product.

Those scenarios held a member's background rate down by editing the manifest, asking the running
mount to reload it, and sleeping 2500ms. That sleep is a bet on the pump getting to the request, and
on a loaded runner it loses: the limit was not in force when the file was written, the drain ran at
full speed and was over before anything could observe it mid-copy. The scenario then failed saying
the drain had not started — true, and not the fault it exists to find.

They set the limit with the pool DOWN now. The mount reads the manifest as it comes up, so the limit
is simply in force by the time the helper returns; there is no window to widen and no sleep to tune.
Removing a race beats making it less likely, and a fixed sleep in a setup step is a race with the
evidence hidden in a failure message about something else.

### Removing a member destroyed its recycle bin

Found while writing the snapshot design, by checking a claim rather than asserting it. The design
says a snapshot store must relocate when its member leaves; the trash is that store's existing
analogue, so the same question was asked of it.

`ScatterAndRemove` walks the visible namespace, and that walk skips the pool's hidden tree. Skipping
it is right for almost everything under there — the member's journal, its manifest mirror, its
checksums are bookkeeping that belongs to the disk and must not be scattered. The recycle bin is the
exception: it is user data, kept precisely so somebody can still ask for it. So `pool-remove-media`,
whose entire promise is that a member's data is scattered over the others before it leaves, silently
destroyed every recoverable file that happened to live on the member being removed. Reproduced: the
bin listed the file, the member was removed, the bin came back `{"entries":[]}`.

The bin now moves with everything else — copied before the original is dropped, like the rest of the
scatter, so an interruption leaves a version on one member or both and never on neither. Where there
is nowhere to put it, that is logged rather than swallowed, because the bin is the one thing in this
operation with no second copy anywhere.

Worth noting how it was found. The design document had to state which engine paths a snapshot store
would touch; writing "the media operations relocate whole files, so a pinned version must relocate
too" is the kind of sentence that is easy to write and easy not to check. Checking it took one grep
and turned up a live data-loss bug in a feature shipped two changes earlier.

### Resolved: a replace-media that stopped part-way lost every file it had moved

`pool-replace-media` MOVES each file (copy to the new disk, delete from the old) and added the new
disk to the pool only once every file had gone across. Anything that stopped it part-way left the
files moved so far on a folder the pool did not know about, and no longer on the old disk. That
includes a read error on the old disk (the very disk being replaced because it is failing), a new
disk too small, a power cut, or Ctrl+C. Reproduced end to end on an unduplicated pool: one file
unreadable, the command failed, and the files it had already moved were gone from the mounted pool.

The new disk now joins the pool before a single file moves, so a failure at any point leaves every
file on a member, and running the same command again resumes the swap (an existing membership of
the new folder is taken up rather than refused). The migration's journal intents now name the
member id the manifest actually records; they used to name a throwaway id.

### The recycle bin, finished: API and screen

The CLI verbs made the bin reachable; they did not make it usable, because a backup target is
mounted and the person who needs it is looking at the manager, not a terminal.

Three endpoints — list, restore, purge — routed through `_PoolOp`, which already knew how to do the
one thing that matters here: a MOUNTED pool executes the work in its own process over the op channel,
an unmounted one gets a transient worker. The dialog is written once and works either way.

The relayed restore is also the better one. It calls the ENGINE's `RestoreFromTrash`, which puts the
file back and then re-establishes its duplication level, where the offline CLI path can only return
it as a single copy and has to say so. Recovering a file into a state one bad sector from losing it
again is half a recovery.

Two things the screen had to get right, both of which are failure modes rather than features. An
empty bin says so in words: a panel that renders nothing is indistinguishable from one that failed to
load, and "the recycle bin is empty" is what the browser scenario asserts. And a missing `?path` is
answered in the SAME envelope as everything else — the first cut threw outside `_PoolOp`'s guard, so
the caller got an empty body and the dialog would have shown nothing at all rather than the reason.

### Snapshots: not built, and not mocked up either

Asked for alongside the recycle bin UI. There is no snapshot capability in this codebase — every
occurrence of the word is the unrelated metrics snapshot, and there is no copy-on-write or versioning
anywhere. A screen over that would be a screen backed by nothing.

That is the same shape as the two worst defects found in this work: `chmod` answering Success and
storing nothing, and `ChOwn` doing the same. Both were dangerous precisely because the surface said
one thing and the storage did another, and a snapshot list that cannot restore a snapshot is that
mistake made deliberately, on the feature where being wrong costs the most.

What it needs before a UI is worth drawing: a version-addressed layer under the current
path-addressed one, block sharing with per-snapshot reference counts, a reserve that placement
understands and that the drainer and healer respect, and recovery semantics for each of those. That
is a design, then an engine, then a screen — in that order.

### Resolved (found by CI on Linux): a file deleted while still open went to the bin as `.fuse_hidden…`

On Linux, deleting a file that is still open is not an unlink. FUSE renames the file to
`.fuse_hiddenNNNN` in the same folder and unlinks that name when the last handle closes. A read handle
counts: `File.ReadAllBytes` followed at once by `File.Delete` is enough, because the kernel sends the
read's `release` asynchronously. The recycle bin recorded the hidden name, so the deleted file was in
the bin under a name nobody deleted, would recognise, or could restore by.
`TamperEndToEndTests.Trash_GivenASidecarIsDatedInTheFuture_…` listed exactly that, one entry named
`.fuse_hidden0000000200000001`, and failed.

The engine now remembers what a file was called when it is renamed to a `.fuse_hidden` name, and a
delete of that name bins the file under its earlier name. A user's own rename is left alone: only the
kernel's set-aside name is undone. The memory is dropped on every delete, binned or not.

### The recycle bin was built and unreachable

`PoolTrash` has been there since deletes were first journalled: a delete moves the file aside instead
of unlinking it, a sidecar records where it came from, and a background job applies the retention and
size policy. `PoolFileSystem` exposes `RestoreFromTrash` and `PurgeTrash`. There was no verb, no
endpoint and no screen — so the bin could be filled and never opened, which is a disk-space cost with
no benefit, and for a pool used as a backup target it is the one thing an operator needs in a hurry.

`pool-trash-list`, `pool-trash-restore` and `pool-trash-purge` now exist. Listing is read-only and
works against a mounted pool; the two that write take the engine lock like every other mutating verb,
so restoring is done with the pool unmounted and says so plainly when it is not. A restore comes back
as a single copy and the output says that too, rather than leaving the operator to discover their
recovered file is not yet redundant.

### A failed publish stranded a new file under its temp name for good

Third instance of one shape, found by looking for it deliberately: state that exists in exactly one
place, discarded on an error path before the work that needs it has succeeded.

A staged create writes its content under a temp name and renames every copy to the final one, and
`_staging` is the only record that a path has a temp waiting to become real. `_PublishStagedLocked`
removed that entry BEFORE the rename loop — so a rename that threw took the record with it. Some
copies could already carry the final name and some still the temp, the create's journal intent stayed
open, and nothing in the running pool would ever finish the job. Demonstrated end to end: a create
whose renames fail once is not published even by a subsequent CLEAN UNMOUNT, because the publish list
no longer mentions it.

The entry goes back on failure now, so the next Close or the unmount tries again. The retry needs no
bookkeeping of its own — `ResolveCopies` lists the copies that still HAVE the staged name, so the
ones already renamed are simply absent from it, which is why the cache is dropped there too.

Where the same shape was looked for and NOT found, since that is worth as much:

* **Tombstone replay** does it correctly, and is worth reading as the model. It applies the change,
  removes the member from the owed list only on success, catches per-member failures, and rewrites
  the log with whatever is still owed — "a change that cannot be applied right now stays owed and
  retries later", which is exactly the invariant the other three were missing.
* **The heal scan's enumerator** could not be made to throw: the walk catches `PoolFsException` per
  folder and `LocalVolumeIO` materialises its listing inside its own guard, so a drive yanked
  mid-enumeration already arrives as the handled kind. It is guarded anyway, because the failure
  mode is out of all proportion to the risk — the enumerator is the only record of where the scan
  had reached, and a broken one left in place makes every later call throw on the same object, so
  the healer stops for the life of the mount with `HealPending` stuck true. Dropping it costs a
  rescan. It is also now disposed, which it never was.

### A failed flush threw away the only record of what a copy still owed

The same drop-instead-of-retry fault as the heal queue's, one layer down, and this one loses bytes
rather than a copy.

`FlushPath` drains the write buffer and then writes the drained ops to each copy. `Drain` is
destructive — it removes the entry and releases its cache reservation — and there was no try/catch
between the two. So one unwritable member took the owed writes with it: a full disk, a bad sector,
or a member that dropped between `ResolveCopies` and `OpenWrite`. Nothing re-queued them. The copies
were left disagreeing, and the pool went on reporting itself fully duplicated, which is the state it
is least equipped to notice — the healer only creates copies that are MISSING, and a stale copy that
is present and the right length is invisible to it until the next scheduled scrub.

The buffer now takes the drained ops back on failure, carrying `FirstStagedUtc` over rather than
resetting it, so a write that keeps failing still ages towards its `maxDefer` cap instead of having
the clock wound back on every attempt. Partial success needs nothing special: an op is an offset and
its bytes, so a copy that already took them takes them again, and the buffer keeps covering reads in
the meantime exactly as it does for any owed write.

The journal intent opened for the failed attempt goes back with them rather than being completed. It
has to stay open — the write did not reach every copy, which is what it records — but handing it to
the restored buffer is what gets it CLOSED later. Left behind, each failed attempt would strand one
more intent that nothing ever completes, so the journal would grow without bound and every future
mount would replay them.

Two false starts on the way to seeing it, both worth remembering: a member going offline and coming
back does not exercise this, because the quick scan its return triggers repairs the divergence
anyway; and neither does a closed file, because `Close` flushes. It takes three members at
duplication three — where the ack floor of two leaves the third genuinely owed — with the handle
still open.

### The heal re-queue turned a clean unmount into a hundred thousand wasted rounds

Introduced by the previous fix and caught before it shipped, which is the only reason it is written
up here rather than as a defect found later.

Putting a busy file back on the heal queue is right — dropping it was the bug. But `HealStep`
returned true for anything it dequeued, so a deferral counted as PROGRESS, and `BackgroundScheduler.
Quiesce` pumps until every job runs dry. One open file was therefore enough to keep it pumping. Not
a wedge, because Quiesce has a hundred-thousand-round safety limit and escapes through it — but it
burns all of them to achieve nothing and then reports that work is still pending, on every clean
unmount that happens to meet an open handle.

The signal is now "did the QUEUE ADVANCE", which is not the same as "was a copy made". Deciding a
file needs nothing is progress: it leaves the queue one shorter. Only a path that was put back
reports false. The first attempt at this returned false for both, which let Quiesce stop with
sixty-odd paths of a freshly enumerated batch still waiting — caught by the churn test, which
noticed the pool reporting itself settled while it was not.

Pinned by a test that asserts Quiesce's RETURN VALUE rather than its timing: true means the jobs ran
dry, false means the safety limit stopped them, and nothing else distinguishes the two.

### The drain invalidated its copy list after letting go of the lease

The promote's fault again, one line long. The drainer deletes the landing original inside the swap
lease and then invalidates the placement cache after releasing it, so between those two a reader can
resolve a list naming a file that was deleted a statement ago. The window is a few statements rather
than the promote's minutes, which is a reason to think it harmless and not a reason to leave it: the
read that lands in it fails just as completely. The invalidation now happens under the lease, beside
the delete that makes it necessary.

### Media operations on a mounted pool: looked for the same fault, did not find it

`MediaLifecycle` talks to the volumes directly and knows nothing about the engine's caches, and the
daemon runs it against a MOUNTED pool from the UI — `_RunPoolOp` starts a restore or a health fix on
a background thread while reads are being served, and there is no invalidation call anywhere in that
path. `PoolFileSystem` does not even expose one. Given what the promote turned out to be, that looked
like the same defect with a wider blast radius.

It is not. Two scenarios — scattering a member off a live pool, and a restore promoting a shadow
whose primary had been lost — both leave the file readable and correctly sized through the mounted
filesystem afterwards. Recorded as a negative result with the tests kept, because the reasoning that
predicted a bug here was sound and the next person will have it too.

### Reading a file the healer was duplicating waited for the whole copy

The same fault as the drainer's, in the other background copier, and found by looking for it there
once the first one was fixed. `_HealOne` took the path's exclusive lease for its whole promote/copy
sequence; a foreground read takes a read lease on that path. So every read of a file blocked for
exactly as long as the pool took to duplicate it — **17.4 seconds** on a 24 MiB file to a member held
to 1 MiB/s, with a complete untouched copy on another member the entire time.

The drainer's fix does not transfer, though. There the lease was belt-and-braces over a re-validation
that already existed; here it genuinely protects something — a file deleted, renamed or overwritten
mid-copy must not have the old image published on top of it. Dropping the lease and nothing else
turned three passing safety scenarios into failures, which is exactly what should have happened.

What splits the two concerns is the staging file, which was already there. `WholeFilePublisher` now
takes a COMMIT GATE: the copy streams into the temp unlocked, and immediately before the rename the
caller is asked for the lock to publish under. The healer's gate re-checks that the path has not gone
active and that the source has not changed size, mtime, or vanished; if any of that fails, the staged
copy is discarded and the file heals later. Only the rename — instantaneous — happens while anything
is excluded. Backends without atomic rename have no such split available, so the gate is taken before
the copy there and held throughout, which is the old behaviour and the only safe one when the
destination cannot stage.

17.4s to 0.0s, with all four background races still passing.

### The promote left the copy list describing a copy it had just deleted

This is the one that was actually dangerous, and it only became visible once reads were allowed to
run during a heal.

When no primary survives, the healer promotes: it copies the surviving shadow to a primary on the
same member and deletes the shadow. `ResolveCopies` is CACHED, and `_HealOne` invalidated it at the
very end of the method — after a cross-member duplication copy that can run for minutes at a limited
member's rate. In between, the cached list said "one copy, in the shadow container", the shadow had
been deleted a few lines earlier, and the newly created primary was not in the list at all. A read
landing there asked every copy it knew about, found none, and failed — with the complete file sitting
right beside it on the same disk.

Two fixes, because either alone leaves the class of fault open. The promote now invalidates as soon
as it has rearranged the copies, rather than at the end of the heal. And `_ReadBlockThroughCopies`,
on exhausting every copy it was given, re-resolves once and retries before failing: a read resolves
its copy list once and then works through a whole file, while the pool is free to rearrange those
copies underneath it — a promote, a drain freeing a tier, a media move. A reader holding the previous
list should look again, not give up.

### A file that was open when the healer reached it was never healed

`_HealOne` skips a file that is staged, dirty or open — correctly, since the write path owns it. But
it dropped it from the heal queue on the way out, and nothing enumerates it again until the next full
scan: a mount, or a member changing state. So a file that merely happened to be busy at the moment
the healer got to it stayed below its duplication level indefinitely, silently.

It is put back now. The re-queue cannot grow without bound — one entry out, one back — and the guard
is a few dictionary lookups, so a permanently open file costs one cheap check per pump tick. The same
applies when the commit gate declines: losing the race is not a reason to stop owing the copy.

### An error the application saw as EIO was written down nowhere

Every FUSE handler caught `PoolFsException` and translated it, and translated silently. Most errors
have a specific errno; the rest collapse into EIO, which tells an application only that the
filesystem could not do the thing. With nothing logged, the reason was simply gone — during the work
above, reads were failing through the mount while the mount log showed a healthy pool, and finding
out why needed a debugger and a stack trace bolted on by hand.

Non-routine outcomes are now logged with their real cause. Routine ones — a missing file, one that
already exists, a non-empty directory — stay silent, because they are answers rather than faults.

Separately, none of the sixteen operation handlers caught anything BUT `PoolFsException`. Anything
the engine did not wrap — an `IOException` from a member's own handle, a disposed object, a null
reference on a path the tests have not reached — was thrown straight back through the libfuse
callback into native code, which is an exception crossing a boundary that cannot carry it: undefined
behaviour, no errno, nothing written down. A dying disk surfacing an IOException mid-read is not an
exotic scenario. They all have a last-resort handler now that logs and answers EIO.

### The overwrite race scenario never ran its own race

`Overwrite_WhileTheHealerIsCopyingTheOldContent` passed for four rounds without testing what it
claimed. The ack floor is min(2, D) reachable copies, and the scenario deliberately leaves the pool
owing a copy — so at duplication two that is ONE reachable copy, and the pool refuses the write
outright rather than acknowledge something it cannot make durable twice. Correct, and it meant the
overwrite could only land once the heal had finished and the lease was released: what the test
actually exercised was an overwrite AFTER a heal.

It only became visible when the lease stopped serialising it, at which point the write started
failing with the refusal it had always deserved. Three members at duplication three now, where the
two survivors satisfy the floor while the third is still being healed — the only state in which "a
write lands mid-heal" is a thing that can happen at all.

### The limit bound the disk being written to, and not the one being read

Follow-up to the above, and the same mistake one level down. `_AdmitBulkTo(target)` charged the
receiving member for every chunk and the source for nothing — so a limit set on a member bounded
what could be written *to* it, and said nothing about what could be read *from* it.

That is the wrong half. An operator does not cap a member to protect its write path; they cap it to
leave the disk some capacity for everything else on the machine. And in the operations that move the
most data, the limited member is usually the source: the landing zone a drain empties, the tired
member an exchange is evacuating. Under the old accounting, telling the pool to go easy on a dying
disk and then asking it to replace that disk read the disk flat out anyway.

`WholeFilePublisher.Pace` now charges both ends, so a copy runs at the slower of the two allowances
and a limit on either end is a real bound. A copy whose ends are the same member — promoting a
shadow in place — is charged once; charging it twice would silently halve the rate that was asked
for, on the operation where the accounting is least visible.

### Reading a file the pool was moving waited for the whole move

Tiering is documented as transparent — "a file stays readable AND writable throughout, including
while the mover is relocating it" — and there is a scenario asserting it. It passed because a drain
of a small file on tmpfs is over in milliseconds.

It is not transparent. `DrainOneLandingFile` took the path's exclusive WRITE lease and held it
across the entire copy; a foreground read takes a READ lease on the same path. So every read of a
file blocked for exactly as long as the pool took to relocate it. Eight megabytes down a member held
to 64 KiB/s: **126.8 seconds during which the file could not be read through the mount.** The same
shape arrives without any limit at all — a large file onto a slow capacity disk — which is the
ordinary case this feature exists for.

Safety never rested on that lease. It rests on the TOCTOU guard after the copy, which re-validates
size, mtime, dirty and open state and throws the copy away if anything moved; holding the lease
across the copy only made that guard look like belt-and-braces. What has to be exclusive is the
window between re-validating and deleting the landing original, and that is now exactly what is
held: the pre-image is taken under a lease, the copy runs under none, and a fresh lease covers the
swap. Failing to get that second lease is itself a reason to discard, so the file simply drains on a
later pump.

126.8s before, 0.0s after, deterministic both ways. The three background races — delete, rename and
overwrite against the drainer and healer — are what would catch a safety regression here, and all
three still pass.

A note on how this was nearly got wrong, because it cost an hour: the first round of before/after
measurements ran against a **stale binary**. The harness runs the shipped `dbmount`, and building
only the test project left the previous one in place, so a revert appeared to change nothing and the
diagnosis looked disproven. It was not; every measurement above was retaken after a full solution
build. Incremental builds are not evidence when the thing under test is a separate executable.

### A throttled member made the pool impossible to unmount cleanly

Two independent causes, found by a scenario that starved background work and then simply shut down.

The first is the one that mattered. The stop request was checked at the END of the background pump
tick, and that tick is deliberately non-reentrant — it re-arms only once it finishes. One unit of
the pump's work is a whole file, so a drain down a member held to 64 KiB/s kept a single tick busy
for minutes, and the unmount request was not *noticed* until the copy the operator had throttled
completed. `dbmount unmount` waited twenty seconds, reported the mount still active, exited 1, and
the process had to be killed — throwing away the clean shutdown and making the next mount replay the
journal. A rate limit is a statement about how fast a disk may be worked, not about whether the pool
may stop. The check now lives in a dedicated watcher that the pump cannot starve.

The second is `Quiesce`, which clean unmount uses to settle housekeeping and which had no time bound
at all. A deadline alone does not fix it — it is only checked between units, and a unit is a whole
file — so the budget expiring also signals the copy in flight to stop at its next chunk. Abandoning
is safe and is preferred over finishing at full speed, which would be bounded only by the size of
the file and would ignore the limit that was set. What is dropped is journalled: the intent stays
incomplete, the staging file is orphaned, and the next mount reconciles both — the same state a
power cut mid-drain leaves, which the scenarios above cover. Nothing acknowledged is involved;
durability is `PoolFileSystem.Unmount`, which runs afterwards on the foreground path this does not
touch.

Measured: 98 seconds with a forced kill, then 18 seconds with a clean unmount. The unmount itself
went from refused-after-20s to 0.8s.

### The brownout placement scenario asked for a burst and did not arrange one

Failed once on Windows with a dead heat, 6 / 6, having passed 2 / 10 on the same platform a run
earlier. Two things made it fragile, neither of them the product.

Its own comment says the load term only means anything while writes are IN FLIGHT together — but
the burst used `Parallel.For` with the default degree of parallelism, which is sized from the core
count. On a two-core runner barely two files overlap, the load signal has almost nothing to weigh,
and the outcome tracks the shape of the host instead of the behaviour under test. The degree is now
stated explicitly, so the burst is a burst everywhere.

The file count was also even, against a strict "the healthy member must take more" assertion, so a
tie failed while showing placement doing nothing wrong. Odd count now; a dead heat is not a possible
outcome.

That was still not enough, and the next Windows failure said why. It came back 7 / 6 — but the
BEFORE split on that runner was 12 / 1, so collapsing the busy member had moved five files' worth of
work off it, which is exactly the effect the scenario exists to observe. The assertion was asking for
an absolute majority on the healthy member, and where the baseline starts is a property of the host —
free space, and which member won the first few ties. From 12 / 1 no amount of correct behaviour
reaches a majority inside thirteen files. It now asserts the SHIFT: the healthy member's share must
grow by at least three.

And the run after THAT one showed the burst itself was wrong, in a way I had introduced. Setting the
degree of parallelism to the file count looked like the way to guarantee concurrency, but placement
chooses a target when a file is CREATED — so starting every file at once makes every decision before
any work is in flight, and the load term has nothing to weigh. It came back 7 / 6 then 6 / 7, a shift
of one file, on a run where the throttle was demonstrably biting (the burst took 13.5s).

Four at a time out of twenty-one is the shape that exercises it: the first few go out blind and the
rest are placed while a collapsed member is visibly struggling with what it already has. Shifts of
+12, +13, +12 locally, against a threshold of three.

### Resolved: placement could latch onto one member and never use the others

The brownout placement scenario failed on Windows CI with its HEALTHY baseline at 0 / 21: every new
file on one member of two, with nothing wrong with either. Earlier lopsided baselines in the same
scenario (12 / 1, above) had been put down to the host. They were this.

Placement ranks members by `(work in flight + 1) × (cost per operation)`, the cost coming from each
member's measured latency. Two things let the measurement decide what it cannot tell apart:

- **Sub-millisecond differences were ranked strictly.** Whichever member saw a cold first call at
  mount read a quarter of a millisecond slower, and that decided every file. The free-space
  tiebreak that is meant to spread an idle pool never got a turn. Latency below the 1 ms floor now
  counts as the floor.
- **A measurement nobody refreshes never expired.** A latency average only moves when its member is
  used, so the member not chosen kept its first reading forever and was never chosen again to
  correct it. On real hardware that first reading can be a spun-down disk waking (half a second),
  which kept a healthy disk out of rotation for the life of the mount. The same score routes reads
  between duplicate copies, so a copy measured slow once was never read from again either. A
  reading not refreshed within 1 s is now ignored: the member takes the next file and is measured
  honestly, and a member that really is slow shows it again at once and is avoided again.

The effect on a pool of separate disks was one disk's throughput, however many it had. Engine
tests reproduce both (0 / 20 before), with the staleness window pinned on both sides (0.5 s still
avoided, 1.5 s tried again) and a genuinely slow member still avoided. Removing either rule fails its
own test. On the real driver the brownout baseline is now 11 / 10, and a collapsed member still
sheds new files (2 / 19). A first cut ignored readings after 5 s; the Windows CI runner still
came back 21 / 0, because on its slow disk the whole burst finished inside that window and a
mount-time reading decided every file. The window is 1 s.

Still open: the opt-in `lowest-latency` strategy ranks by measurement alone and ranks unmeasured members last, so it can latch the same way; it is left as it is, being an explicit choice to trust the measurement.

### The drainer scenarios tested the runner, not the drainer

All three failed on Windows CI with the same complaint: no staging file ever appeared. Not a defect
— placement declines a landing zone once it is past its low watermark, and a CI runner's nearly-full
disk is past it permanently, so every write went straight to capacity and there was never a drain to
catch.

The first fix was to skip on that basis, which is wrong for a reason worth writing down: it makes
the suite's own results depend on the host's free space, and a skip that flips between runs is
exactly what stopped the generated coverage matrix from converging earlier in this work. These pools
now raise the fast tier's watermarks in their own defaults, so the landing zone is chosen on any
host and the scenario tests the drainer instead of the runner. The premise guard stays as a net that
should never fire.

### Nothing cut the power under the drainer

The durability suite kills the mount under foreground writes, and thoroughly. Nothing killed it
under the pool's own relocation, which fails differently: a drain copies a whole file down a tier
and only then removes the original, so a crash lands either mid-copy (a half-written staging file on
capacity, the good one still on the fast tier) or between the copy and the delete (one path, two
members, identical bytes). The second is where recovery has to choose, and choosing wrong either
drops the data or leaves the pool showing the file twice for good.

Three scenarios now cover it. Both crash cases hold the landing zone's BACKGROUND rate — and only
that rate — to 1 MiB/s before anything is written, which is what makes them assertable rather than
hopeful: eight megabytes at one per second is eight seconds on any machine, so unlike a race against
the host there is no runner fast enough to close the window. First attempt did it the other way
round, limiting after the write, and both scenarios passed in five seconds having crashed after the
drain had already finished — green, and testing nothing. They take twelve seconds now and a
half-written file is observed every time.

The third does not race at all. One path present on two members is a state every relocation the pool
performs passes through, so it is simply built with the pool unmounted rather than won by timing.

The engine handled all three; no defect here. Worth having because the alternative was believing it.

### …and the administrative copies were not metered at all

`MediaLifecycle` (scatter, replace, restore), `PoolRecovery`, `PoolTrash` and the integrity
quarantine each built their own copies with no queue to hand. This was written up as a deliberate
deferral — "operator-initiated one-off operations rather than continuous background load, so they
matter less" — and that reasoning does not survive contact with what the setting is for.

An exchange is the largest thing this software ever does to two disks: it reads one end to end and
writes another flat out, for hours, while the pool stays mounted and in use. It is not a lesser case
than a drain, it is the case. And the spec the limits were built to (§6.4) says the simple rate
covers "all operations, even heal and exchange" — so the one shape an operator can express in a
single number was the one shape the code did not honour. Worse, `PoolOpsCommand` runs these verbs
against an *unmounted* pool, where there is no engine to borrow a limiter from: the CLI, which is
where a replace is usually started, ignored the limit even after the mounted daemon respected it.

All four now take an admission callback. The mounted paths get the engine's; the CLI builds one from
the same manifest the mount would read, so `dbmount pool replace-media` is held to the same rate the
UI shows. Pinned by unit tests that count the bytes charged to each end of a real `Replace`.

### Three races against the pool's own background work, none of which could be tested before

The drainer and the healer copy a whole file while the application is free to delete it, rename it or
overwrite it. Every one of those is a chance to resurrect something the user deleted, leave a file
under two names or none, or finish a copy of the OLD content over a newer write and call the pool
converged. The engine handles all three correctly — and that could not be shown until the throttle
fix above made the copies slow enough to interrupt.

Each scenario asserts its own premise before racing: the destination must NOT yet hold the complete
file, or the copy it means to interrupt has already finished and the test proves nothing. The first
version of the file had exactly that fault — a 12 MiB copy against a 6 MiB/s limit whose bucket
holds a second of credit was over in about a second, and all three scenarios passed while testing a
pool with nothing in flight.

- **Deleted mid-drain**: stays deleted, with no trace left on any member. A copy the pool still
  believes in is a file that comes back on the next mount.
- **Renamed mid-drain**: ends under exactly one name, with its content intact — not under both.
- **Overwritten mid-heal**: both copies end on the NEW content. This is the one that would actually
  lose data: a healer finishing after an overwrite leaves the older version on the member it was
  healing, the pool believes it is fully duplicated so nothing reconciles it, and which version a
  read gets is a coin toss.

### SMART said every disk was FAILING on any machine without root

`smartctl` cannot open a raw device unprivileged, which is the ordinary case for a daemon a user
starts. It still answers with well-formed JSON — an error in `smartctl.messages`, a non-zero
`exit_status`, and no `smart_status` object at all — and the parser read that missing field as
`passed: false`, i.e. as the drive having FAILED its own self-assessment. So every member of every
pool on such a machine was reported as a dying disk.

That is the worst direction for a health signal to be wrong in: indistinguishable from the real
thing, fired on hardware that is fine, and once it has cried wolf nobody believes the one that
matters. A drive that could not be ASKED is now `Unknown`, carrying smartctl's own words so "no
smartctl" can be told from "not allowed".

**And NVMe was invisible.** Health lived entirely in ATA attribute ids 5 and 197, and NVMe keeps
none of it there — it has `nvme_smart_health_information_log`. A drive at 96% of its rated endurance,
below its own spare threshold and logging media errors parsed as perfectly `Healthy`, which on
modern hardware is most drives. `percentage_used`, `available_spare` against the drive's own
`available_spare_threshold`, `media_errors` and `critical_warning` are all read now, and the drive's
stated thresholds are used where it states them.

`DiskHealth` gained an `Aging` step between `Healthy` and `Warning`, so the four-colour ramp the
dashboard needs is a real distinction rather than a UI invention: aging is wear that is normal and
worth watching, warning is degradation that has already happened, failing is get-the-data-off-it.

### Storage health is now visible where a user would look

The dashboard drew one dot per member, green for online and red for not — so a disk answering every
request while its spare blocks ran out looked exactly like a healthy one until it stopped answering
at all, which is far too late to be told.

Each member now carries ONE state, resolved in the daemon so the precedence is stated once rather
than reinvented in the browser: being evacuated or detached outranks anything SMART has to say about
a disk that is on its way out anyway. Green healthy, yellow aging, orange degraded, red failing (with
a slow pulse, and none for anyone who has asked for reduced motion), grey detached, violet being
replaced, and a hollow ring for unknown — deliberately an outline rather than a fill, so "we cannot
tell" never looks like "we checked and it is fine". A one-line reason from the drive's own counters
sits under any row that is not green, the tooltip carries the model and smartctl's verdict, and a
legend appears only when something is not healthy.

Three things make it trustworthy rather than decorative:

- **SMART is sampled off the hot path.** The metrics snapshot publishes every second and a smartctl
  query is a process launch allowed ten seconds; sampling on that path would put one fork per member
  per second in front of the timer the drain, the heal, the reload and the unmount request all share,
  so one unresponsive drive would stall pool maintenance. `MemberSmartCache` samples every five
  minutes on its own thread, never runs two sweeps at once, skips members that are offline, and turns
  any failure into `Unknown` rather than letting it reach the pool.
- **The state and the stylesheet cannot drift apart.** A state with no CSS rule would render as the
  default dot — a healthy-looking green for a drive that may be failing — and neither half's tests
  would notice. A scenario asserts every state the daemon can emit has a rule in the SERVED
  stylesheet.
- **The false alarm is pinned end to end.** A browser scenario asserts that on this machine, where
  SMART genuinely cannot be read, no member renders as failing.

**Verified against real drives, and the whole ramp end to end.** `smartctl -j -i -H -A` output
captured from this machine's NVMe is kept as a parser fixture, because it settled two things the
hand-written JSON could not: the drive has no `ata_smart_attributes` object AT ALL, so the old
parser had literally nothing to read on hardware of this kind, and `model_name` appears only when
`-i` is passed — which the query did not do, so every member was nameless in the report and the
tooltip. Replaying that captured output through the shipped daemon walks the whole ramp:

| what the drive reports | the dashboard shows |
| --- | --- |
| new, 0% used, 28 °C | healthy (green) |
| 80% of rated endurance, 52 °C | aging (yellow) — "80% of rated endurance used; running at 52 °C" |
| 93% used, 4 media errors | warning (orange) — "4 media error(s); 93% of rated endurance used" |
| 4% spare against a 10% threshold | failing (red) — "…; 4% spare blocks left" |
| member unplugged | detached (grey), which correctly outranks the failing reading underneath it |

**A deployment limit worth stating plainly: SMART needs privileges.** `smartctl` cannot open a raw
device unprivileged, so a daemon a user starts reports `Unknown` for every member — honestly, and
with the reason in the tooltip, but it is still no health data. Getting real readings needs the
service run with privilege, a capability granted to smartctl, or a udev rule; none of that is the
pool's to arrange, and the honest Unknown state is what makes the limit visible instead of silently
green. The three "could not read" cases now say WHICH they are — smartctl missing, not permitted, or
timed out — because they call for three different actions and all three used to arrive as the same
bare "SMART not available".

**Not built, deliberately: the blue "online spare".** There is no spare concept in the product — no
role, no manifest field, nothing that holds a disk in reserve and no rebuild that would claim one —
so a blue dot would have been a colour with nothing behind it. It is a real feature (a role that
placement must never target, and a trigger that promotes it when a member fails) and belongs in its
own change.

### A file could not be created when the chosen disk had gone read-only

The failure real filesystems produce: ext4 hits a write error and remounts itself read-only. Such a
member is not gone, so the online probe keeps it; it does not fail everything, so the fault cooldown
never parks it; it reads perfectly and refuses every write.

`Create` chose ONE placement target and failed outright if that member would not take the file, so
roughly half of all new files died with a bare "access denied" while a perfectly writable member sat
beside them. The write path has redirected around a storage that fails mid-write for some time
(SAFE-DEGRADE); creation had no such path. It now retries, noting the fault — which sinks that member
in the readiness order placement itself chooses by, so the retry lands elsewhere and so does every
create after it until the member recovers. Mutation-checked: pinning the retry back to one attempt
fails the scenario.

**Still open, and it is a durability decision rather than a bug.** A DUPLICATED pool still refuses
new files while a member is read-only, because it cannot make the second copy. The degraded-write
path that exists for exactly this — "one lost drive degrades redundancy, not availability" — keys on
a member being UNREACHABLE, and a read-only member is reachable. Extending it would mean accepting
writes at a lower duplication than configured whenever a member merely refuses them, which weakens a
guarantee under a condition the product currently treats as fatal. That is the owner's call, not a
passing fix; the current behaviour is pinned so the decision is made deliberately.

### A member that goes SLOW was almost invisible to the engine that was slowing it

The resilience work so far breaks members cleanly: the disk vanishes, or it errors on every request.
Both are easy to handle well because both are unambiguous. A drive that is merely DYING does neither
— a controller retrying internally, a link renegotiated down, a NAS behind a saturated uplink. It
answers every request correctly, eventually, so it never errors, never cools down, and nothing about
it looks wrong except that it takes a hundred times longer. That case was not covered at all, and
three separate things were wrong with it.

**1. A live reload ignored the rate limits.** `maxIops`/`maxThroughput` were read once, when the
engine built its members. A live reload re-read the config, the member roles and the duplication
level, so everything else in the manifest could be changed under a mounted pool and this one thing
silently could not — the setting whose entire purpose is the situation you cannot unmount for ("the
pool is taking too much of that disk, ease off"). `UpdateMemberLimits` now applies them, beside the
existing `UpdateMemberRoles`.

**2. The pool could not see a member it was itself holding back.** The throttle waits in
`VolumeQueues.Enter`, BEFORE the volume is touched, so a limited member performs each operation as
briskly as ever and only the queue knows better. `MeasuredVolumeIO`'s latency EWMA therefore saw a
perfectly healthy member. A genuinely slow DEVICE was always visible, because its latency is real and
lands inside the measurement — but a member the pool was deliberately limiting was not, which made
the documented promise beside that code ("a throttled member simply receives less work, and new files
go elsewhere") false. `VolumeQueues` now keeps a decaying per-member average of what the limit is
costing, and `_LoadScore` counts it.

**3. The readiness score treated one queued operation as one second.** `inflight * 1000 + latency`
made "one request outstanding on a healthy member" score exactly the same as "every operation on this
member takes a full second". On a healthy pool that is harmless and it is what spreads load. With one
member sick it is the whole problem: the fast member scored 1000 whenever it was momentarily busy,
the permanently-slow one scored about the same, and a duplicated read kept being handed back to the
slow copy. The score is now `(inflight + 1) x per-operation cost`, which keeps the load-spreading
(idle members still separate by queue depth) and makes a slow member lose to a busy fast one.

Measured through a real mount, 48 MiB read of a duplicated file with the member holding the PRIMARY
copy collapsed to 1 MiB/s — serving it entirely from the sick member would take about 48s:

| | 48 MiB duplicated read |
| --- | ---: |
| both members healthy | 0.04 s |
| one member collapsed, as found | 8.02 s |
| after ordering non-split reads by readiness | 7.00 s |
| after the throttle became visible, and the score multiplied | **1.03 s** |

So the answer to "do we recover using the other storage, or drop hard?" is: we now recover, and we
did not before. Placement moved the same way and more sharply — a burst of 12 files split 6/6 across
a healthy and a collapsed member before the fix and **11/1** after, the burst itself dropping from
11.0 s to 1.1 s.

**Writes are a different answer, and it is a deliberate one.** A duplicated write IS paced by its
slowest copy: 8 MiB took 7.01 s with one member at 1 MiB/s, which is exactly that member's rate.
That is `write.minCopiesBeforeAck` defaulting to 2 — an acknowledgement means the bytes are on both
disks (SAFE-NOLOSS) — and it cannot be configured away, because the pool refuses to mount with an ack
floor below the duplication level. The sanctioned escape is the RAM-ack opt-in
(`write.policy: performance` + `acceptVolatileAck`), which took the same write in **0.01 s**. All
three are pinned: the pacing, the refusal, and the opt-in.

### What a failing member actually costs, measured across the whole matrix

Six failure modes against seven kinds of storage — RAM, a simulated SSD, HDD, SD card and cloud
endpoint, and the host's real devices — 42 cells, all green. The invariant in every cell is the same
and holds: nothing acknowledged is lost, the mount survives, the cost is bounded. The numbers are the
point, though, because "the pool survives a disk going" is a claim and "the worst operation cost
72 ms" is an answer:

| Failure | Worst single operation, across every storage kind |
| --- | ---: |
| member pulled, reads served from the survivor | 11–14 ms |
| member pulled mid-write | 2 ms simulated, **72 ms** on the real SD card |
| member present but erroring on every request | 18–21 ms |
| power cut, pool restarted | 18–20 ms |
| power cut with a member also missing | 18–22 ms |

Two things are worth drawing out. **Failover costs milliseconds, not seconds** — well under the
five-second fault cooldown, because a member that has genuinely gone is filtered out by the online
probe and never tried at all; the cooldown is for the harder case where the disk is still THERE and
failing, and even that costs about 20 ms per read. And **the storage underneath barely moves the
number**: the only cell above 22 ms is the real SD card taking a write when it was pulled, which is
the one case where slow hardware genuinely had more work in flight when it went.

### A member reached through a symlink reported the WRONG disk as its failure domain

Found while trying to measure two devices, and it is the reason the first attempt measured one.

`HostEnvironment._GetPhysicalVolumeId` started from `Path.GetFullPath`, which does not follow
reparse points, and then matched that path against `/proc/mounts`. A member reached through a
symlink or a junction therefore reports the disk the LINK sits on rather than the storage it names.
Two members linked from one filesystem onto two genuinely different disks collapse into a single
failure domain, and everything keyed on that identity follows: placement declines to spread
redundant copies across them (over-conservative, so safe but wasteful), the health report counts one
independent domain where there are two, and — the part that costs throughput — `VolumeQueues` hands
the pair the queue depth of ONE device, so the two disks take turns instead of working at once
(§6.4, FR-PAR). Observed directly as `! Members '…/m0', '…/m1' share one physical volume` for a pool
with one member on each NVMe drive.

Fixed by resolving the reparse point before deriving the identity, on both platforms. The engine
suite is unmoved by it (641 pass either way) because its members are ordinary directories; what it
changes is any pool whose members are linked, which is exactly how removable and multi-disk layouts
tend to be wired.

### Measured on two real devices, which is what the scatter work could not do

`docs/Performance.md` prices overlapped I/O honestly and says where it stops: its "2 copies" row
shares one device, so it "prices the split's overhead rather than the gain", and the split "can only
pay for itself on hardware that actually has two". Also worth stating plainly, because it changes how
every earlier number reads: on this host **`/tmp` is tmpfs**, so a pool with both members in the temp
directory has both of them in RAM. Those runs price the code path, not a disk.

With members on two independent NVMe devices, 384 MiB read cold through a real mount, host page cache
evicted per file with `posix_fadvise(DONTNEED)`, and the failure-domain fix above in place so the
engine can actually see two devices — the same comparison, three times:

| 384 MiB cold sequential read | spread over two devices | both copies on one |
| --- | ---: | ---: |
| quiet machine | 2,428 MiB/s | 2,260 MiB/s |
| quiet machine, after the failure-domain fix | 2,714 MiB/s | 2,481 MiB/s |
| inside the full battery, machine loaded | 1,508 MiB/s | 1,972 MiB/s |

**So the honest answer is that this host cannot separate the two arrangements.** +7%, +9%, −24%: the
sign tracks what else the machine was doing rather than which arrangement was used. Both figures sit
at or below the engine's own cached-read ceiling (~2,470 MiB/s in the matrix), so neither is
device-bound and the split is not what limits either of them. The first two runs, taken alone, would
have gone into this file as "the split pays for itself by 1.09x" — which the third refutes.

The scenario therefore asserts no ratio at all and is `[Explicit]`, like the performance matrix: it
prints the numbers for someone running it deliberately on a quiet machine. An assertion tuned until
all three of those runs passed would have been measuring nothing and reporting it in green.

A write burst across a two-device tier DOES reach both disks, and that one IS asserted, because it
does not depend on a clock: 8 files of 48 MiB landed 5 on one device and 3 on the other. Where the
files land is the claim underneath the throughput and is the half a loaded machine cannot distort.
An earlier version asserted the rate instead, read 156 MiB/s against a device probe that fluctuated
between 125 and 171 MiB/s on the same hardware within the hour, and would have recorded "the tier
does not combine" from what was really a noisy probe and an unlucky split.

**The harness was leaving the machine littered, which is worth recording because it hid nothing and
cost real disk anyway.** Killing a mount process does not remove the kernel's FUSE entry: the
mountpoint stays in `/proc/mounts` answering "transport endpoint is not connected" until something
detaches it, and only the deliberate-crash path ever did. A day of runs left **94** dead mounts and
94 undeletable temp roots behind. `Dispose` now runs the same lazy detach, and a full battery
finishes with zero of either.

The eviction is not taken on trust: the same machinery measures the SD card at **14.4 MiB/s read**
where an unevicted read of the same file reports 5.6 GB/s. A 400x gap is what a working eviction
looks like, and without it every number above would be memory bandwidth.

Genuinely different devices also make two things testable that a one-disk host cannot reach, and both
behave correctly: a 119 MiB member filled right up refuses further writes cleanly, keeps the mount
alive and leaves everything already stored byte-identical; and a member that is present but FAILS
every operation (permissions revoked on its storage root, so the online probe still sees it) is routed
around rather than waited on, which is the case the five-second fault cooldown exists for and which
nothing exercised end to end before.

## Still open

Two items that stood here are closed; they moved to "Closed, kept as a record" below rather than
being deleted, because what they cost is the point.

1. **Withdrawn: "a file replaced by rename keeps serving its OLD content to new readers — Windows".**
   It never served stale content. The scenario stopped its readers after a fixed 800 rounds each.
   Windows refuses a rename over a file that has open handles (WinFsp's `FspFileNodeRenameCheck`
   answers `STATUS_ACCESS_DENIED` unless the rename is POSIX, which this mount does not enable),
   and four readers nearly always hold one. Under load the readers therefore finished every round
   while each replacement was being refused, and the replacements landed afterwards. That is
   exactly what was measured: "16 replacements landed, all 3,200 reads returned version 1, and the
   read taken afterwards returned version 60". Reproduced this pass under CPU load, with timestamps:
   31 replacements, 3,200 reads of version 1, and **0 of those reads started after any replacement
   had completed**.

   The earlier lead does not hold either. The Windows cache manager is not involved on this mount:
   WinFsp sets `FO_CACHE_SUPPORTED` only when `FileInfoTimeout` is infinite (`create.c`), and ours
   is 1000 ms, so every read reaches the adapter's `Read` callback.

   The scenario (`SharedFile_GivenWritersReplacingItByRename_ThenEveryReadIsAWholeCurrentVersion`)
   is un-ignored. Its readers now run until the last writer finishes. It also has an oracle that can
   tell a stale read from an early one: a read that starts after a replacement returned must not
   see a version already superseded before that replacement began. Proved sensitive by making the
   adapter serve the target from the first bytes it ever read: fails 2 of 2. Passes 6 of 6 under
   18 busy CPU threads (about 54,000 judged reads, none stale) and 5 of 5 unloaded.
2. **Narrowed: `_RenameFolder` holds no lease on any child file.** The window this entry described
   (a write landing between the rename's flush and the member-level move) is closed, not by child
   leases but by the namespace gate added with "renaming a folder while a file in it was being
   written" below. Every operation that writes, creates, moves or publishes under a path holds the
   gate shared, and a folder rename holds it exclusively from its flush to the end of the move.
   Checking that claim against every caller this pass found one that did not hold it, and three kinds
   of per-path state the move left behind. All four are fixed, each with a test that fails without
   the fix:
   - **`MarkApplicationClosed` published without the gate — a closed file could be lost.** It is
     where a new file is published on Windows. The publish takes the file off the staging list
     before renaming the temp on each member, so a folder rename landing in between moved the temp
     with the folder, and the publish then failed. The file stayed a temp under the new folder, which
     the next mount's recovery deletes. It takes the gate now, as `Close` does
     (`FolderRenameRaceTests`, deterministic: the publish is held at its rename while the folder
     moves).
   - **Snapshots lost the files of a renamed folder.** A file rename preserves a pinned source
     first; a folder rename did not, so the snapshot's paths named nothing, and the first edit of a
     moved file overwrote the only copy of the snapshot's version. Pinned children are now preserved
     before the move (`SnapshotTests`).
   - **A folder moved away and back served blocks cached before it left.** Cached blocks are keyed
     by path, and a folder rename dropped the metadata cache but not the page cache. The children's
     blocks are now dropped under both names; the target side is what also catches a read that was
     in flight during the move and cached old-path bytes after the drop (`PoolFileSystemWriteTests`,
     two cases).
   - **An edit session under the old name was never completed.** The close that ends a session
     looks it up under the file's new name, so a Write intent stayed open in the journal for every
     later mount's recovery. Children's sessions are completed before the move; no write is in flight
     under the exclusive gate.

   Still outside the gate, looked at and not changed: reads, which may fail against a moving file
   but do not mutate it, and `Open` for writing, whose snapshot preservation copies a pinned file
   and could fail the open if the folder moves mid-copy. Neither is known to lose data; neither is
   covered by a test.
3. **A snapshot taken while a file is being overwritten does not name that file.** An overwrite
   moves the old file aside and writes the new one under a hidden temp until its last close, so the
   namespace a snapshot records has no file at that name. The old content is kept for the snapshots
   that already named it, and in the bin where it is on, but not for the new snapshot.
4. **Hard links, clones and deletes do not flush their folder.** Renames and publishes do (see
   "Resolved: data-loss audit" below). A power cut can still undo a just-made hard link or clone,
   which only costs the space saving, or bring back a just-deleted file.
5. **The legacy console cannot run a real repair or skip moving data.** `--dry-run` and
   `--move-data` are switches that default to true, so `repair` is always a dry run and
   `remove-drive` always moves data. Safe, but `repair` tells the user to pass `--dry-run false`,
   which the parser does not accept.

6. **An image mounted through a loop device counts as a disk of its own.** The failure domain of a
   member there is `/dev/loop0`, not the disk that holds the image file, so two such images on one disk
   pass for two disks and may get both copies of a file (`HostEnvironment._LinuxWholeDisk`; read in the
   code, not run, since it takes root). Linux names the file in `/sys/class/block/loop0/loop/backing_file`.
   A VHD mounted on Windows has not been looked at. Required by `SAFE-NEST-DOMAIN` (PRD § 6.0.8).

The three throughput items that stood here — sync-over-async across the providers, the absence of
provider-level range reads, and the whole-object RAM spikes — are closed above.

## Closed, kept as a record

An earlier revision of this file claimed "nothing known" under "Still open". That was wrong — it
dropped the two UI items below. A capability gap that is merely WRITTEN DOWN reads as a decision,
and these two sat there through several passes looking like ones, so they are kept here rather
than deleted.

1. **Jobs relayed into a MOUNTED pool's own process could not be cancelled. FIXED.** Pool work
   never runs inside the manager — the manager is a reload-safe UI shell and a mounted pool owns
   its engine — so a scan or a restore on a mounted pool is FILED as a request and executed over
   there. That relay was one-way: once filed, the manager had nothing more to say. Such jobs
   reported `cancellable: false`, which was honest and useless, because it meant a deep scrub of a
   mounted pool could not be stopped for however many hours it took.

   `MountRegistry` now carries the other two directions in the same channel directory and with the
   same file-drop shape as the request: a stop marker going in, a progress file coming back. The
   pool's process polls the stop marker BETWEEN ITEMS via `OperationContext`, never inside one — a
   scrub abandoned mid-repair, or a restore abandoned mid-copy, is precisely the torn state those
   operations exist to fix. A stopped pass answers `cancelled`, which is a distinct outcome from a
   failure because everything it managed first is real work that was kept: the checksum baseline is
   persisted in a `finally`, so cancelling a scrub means "stop here", not "throw away what you
   learned on the way".
2. **Progress was per-job, not per-item. FIXED.** The only thing a job could report was its
   worker's most recent line of output. That cannot be drawn as a bar, cannot say whether an
   hours-long pass is a tenth or nine tenths through, and cannot tell "still working" from "wedged
   on one enormous file" — which is most of what the person watching it wants to know.

   `IntegrityService` and `MediaLifecycle.RestorePool` now materialise their work list up front and
   report `(completed, total, item)`; `HealthService` threads it through; the job ticket and the SSE
   frame carry the counts; the modal draws a bar. `Total` stays 0 while the pass is still finding
   out how much there is, reported honestly rather than guessed — a denominator that grew as the run
   went would make the bar fill and reset, which is a lie about progress rather than a report of it,
   and for the same reason the bar only appears once the total is known. Publishing is rate-limited
   to one channel write a second, because a scrub steps once per file and a pool has millions.

   **Both verified end to end through the shipped binary**, not only in unit tests: a deep scan of a
   mounted 21,300-file pool reported `cancellable: true` (it reported `false` before), streamed
   `20,977 / 21,300 — big/g322.bin` to the HTTP API the browser polls, accepted a cancel with
   `"cancelling"`, ended as `{"ok": false, "error": "cancelled"}`, and a second scan afterwards
   completed normally with no issues — so stopping one left the pool and its baseline intact.

## Closed in the provider pass

- **No provider-level range reads.** Every remote read fetched a whole object, so the engine's
  block-by-block reads either re-downloaded the file per block or (behind the object cache) once
  per file — 1 GiB transferred to serve 128 KiB either way. `ICloudStore` now carries
  `OpenReadRange`, implemented natively by twelve of the thirteen providers (S3, Azure Blob, Azure
  Files, GCS, Google Drive, OneDrive, Box, Yandex, HiDrive, WebDAV via the HTTP `Range` header;
  FTP via the REST restart offset; SFTP by seeking). Dropbox's SDK exposes no ranged download, so
  it keeps the whole-object fallback and says so through `CloudCaps`. `WholeFileVolumeIO` serves
  reads from a windowed range reader where the capability is present, and from the object cache
  where it is not — the fallback is still correct, just not cheap, which is the whole point of
  declaring the difference.
- **Whole-object RAM spikes.** `Upload`/`Download` were `byte[]`-only, so a subtree move
  (`_MoveTree`) held each file whole in memory and a shrink held the pre-truncation object. Both
  stream now; a shrink spools its surviving prefix (to disk past 8 MiB) because the read and the
  write target the same object and must not overlap. The write-staging buffer streams out on flush
  instead of being copied with `ToArray()`, which had briefly held the object twice.
- **Sync-over-async.** Every blocking SDK call now goes through one audited bridge that escapes a
  captured `SynchronizationContext` before waiting — `GetAwaiter().GetResult()` on a task whose
  continuation is posted back to the blocked thread deadlocks outright rather than merely being
  slow. True async end to end remains impossible while the driver callbacks (WinFsp/Dokan/FUSE)
  are synchronous; what is fixed is that the wait is safe, contained, and off the shared thread
  pool (`BlockingIoScheduler`).

## Known limits, deliberately

- **A remote member whose provider can neither range-read nor stream cannot hold a file over ~2 GiB.**
  Such an object has to pass through a `byte[]`, and .NET caps one just above 2 GiB. The engine now
  says exactly that — naming the file, its size and the missing capability — instead of surfacing an
  OutOfMemoryException from inside a provider SDK. Providers that stream are no longer capped: the
  whole-file read path uses the stream when ranges are unavailable, and the interface's ranged-read
  default skips forward through a stream rather than slicing an array. Local members, and any
  provider with range or streaming support, have no such limit.

## Standing guards

These now fail the build rather than needing to be re-found:

- `ConcurrencyStressTests` — many readers against many writers on the same paths, opposing renames,
  create/delete churn; a self-describing content scheme detects a torn read, per-reader monotonicity
  detects a vanished write, a watchdog names any stuck worker and the operation it was inside, and
  budgets bound retained heap, allocation, idle pump work and CPU-per-wall-clock.
- `CrashConsistencyTests` — write, delete, rename and create each interrupted at **every** volume
  operation they perform, with a guard that fails if a case sits past the operation's real length
  and therefore tests nothing.
- `LargeFileEndToEndTests` — a 2 GiB + 64 MiB file through a real mount: the length is reported in
  full, reads land correctly on both sides of `int.MaxValue` and 2 GiB, an append extends the true
  end rather than wrapping to the start, a positional write past 2 GiB touches only its own region,
  and the file streams end to end. The fixture caps the pool's cache at 256 MiB on purpose: the
  default global cache is 4 GiB, so a 2 GiB file fits in it entirely and the mount's memory would
  sit near the file size for a perfectly good reason — with a small cache, memory has to track the
  BUDGET, which is the property SAFE-BIGFILE actually claims. Measured 469 MiB peak for a 2112 MiB
  file at 2333 MiB/s. It self-skips, with the reason, when the machine lacks ~6 GiB free.
- `RentedBufferSafetyTests` — every pooled-buffer site run against a DELIBERATELY DIRTIED
  `ArrayPool`, so each rented array arrives full of a poison byte, and read through a stream that
  dribbles a few bytes per call. A clean pool hands out zeroed arrays and would pass all three of
  the mistakes this guards: trusting `buffer.Length` as "how much data there is", trusting one
  `Read` to fill the buffer, and letting a rented array escape after return. Mutation-checked —
  writing one byte too many from the buffer fails three of the four. A fifth guards the mistake the
  poison cannot catch, because it produces CORRECT output: a rent returns an array at least as big
  as asked for and usually bigger, so reading its `Length` transfers a size chosen by the pool's
  bucket rather than by the caller. The test asserts its own premise first — that the pool really
  does round up — so it cannot pass vacuously.
- `EnginePerformanceTests` — allocation budgets for folder-config resolution, block routing, the
  activity-feed drop path, cached reads and write staging.
- `ScatterIoTests`, `DoubleBufferedCopyTests`, `VolumeQueueTests` — the overlap itself, which no
  assertion about returned bytes can see: a serial engine gives the same answer as a fan-out one,
  and an engine that retries a dead disk once per block gives the right answer too, just far too
  late. The engine is driven through a member that COUNTS what happens to it — peak concurrent
  reads, and read ATTEMPTS including failures. Each claim is pinned from both sides, so the probe
  cannot pass vacuously: a multi-block read must exceed one in flight, the same read with
  `queueDepthPerVolume: 1` must never exceed one, and a read inside a single block must cost
  exactly one. Two more count DUPLICATED work, which is the other half of using a device well:
  eight threads racing for one uncached block cost the storage exactly one read, and a 48-block
  file read end to end costs exactly 48. Mutation-checked — forcing the fan-out back to one and
  dropping the failure note fails three of them; disabling single-flight fails the other two.
- `BlockingIoSchedulerTests`, `JobRegistryTests`, `MetadataCoherenceTests`, `DataSafetyTests`,
  `PageCacheTests` — the isolation, UI-responsiveness, coherence and accounting invariants above.
- `RemoteRangeReadTests` — counts what actually crosses the store boundary: a partial read of a
  large object moves a fraction of it with ranges and all of it without, a block-by-block read
  never asks for the whole object, a subtree move streams every file, a shrink never fetches the
  pre-truncation object, and the range-free fallback stays correct.
- `SyncBridgeTests` — blocking under an installed single-threaded synchronization context
  completes instead of deadlocking, and a provider failure surfaces as itself rather than wrapped.
- `MemberFailureLatencyEndToEndTests` — what losing a disk COSTS, as opposed to whether it is
  survived. A pool that answers correctly after a thirty-second pause has lost no data and is still
  unusable. A member pulled mid-stream must leave every remaining chunk bounded; a member that is
  still PRESENT and fails every operation (its storage root's permissions revoked, so the online
  probe cannot simply drop it) must be routed around rather than waited on, which is the case the
  five-second fault cooldown exists for and which nothing exercised end to end; a drain interrupted
  by losing its target must leave the file on one tier or the other and never on neither, and no
  read may SUCCEED with fewer bytes than the file holds while the disk comes back.
- `BrownoutEndToEndTests` — the member that goes SLOW rather than away, applied LIVE without a
  remount because that is how it happens. Reads must be served from the healthy copy instead of
  crawling with the sick one; new files must stop being placed on it; throughput must come BACK when
  it recovers, rather than the degradation latching. Its first scenario is the premise — a limit
  lowered under a mounted pool has to take effect at all — and the write scenarios pin the durability
  trade from all three sides: the pacing, the refusal to weaken the ack floor, and the RAM-ack opt-in
  that is the sanctioned way out.
- `StorageFailureMatrixEndToEndTests` — the cross product of every way a member can fail against
  every kind of storage it can fail on: pulled and gone, pulled mid-write, pulled and returned,
  present but erroring on every request, power cut, and power cut WITH a member also missing —
  each against RAM, a simulated SSD/HDD/SD-card/cloud, and whatever real devices the host has. The
  failures a product has to survive are not independent of the storage under them: a disk pulled
  from a rate-limited tier has far more work still in flight when it goes. One invariant in every
  cell — nothing acknowledged is lost, the mount survives, the cost is bounded — and the timings are
  PRINTED, because "what happens when a disk goes" is a question with a number for an answer.
- `SimulatedDeviceEndToEndTests` — the same tiering questions on storage of KNOWN speed, using the
  product's own `maxIops`/`maxThroughput` member limits. Real devices are the honest evidence and a
  poor experiment (a host has whatever disks it has, and CI has one); a limit is identical on every
  machine and models hardware nobody has to hand. Its first two scenarios are the PREMISE, pinned
  from both sides: a limited member really is held to its rate, and the same pool unlimited really is
  far faster. Without both, every scenario built on a limit would pass while measuring an unlimited
  disk.
- `HeterogeneousDeviceEndToEndTests`, `MultiDeviceThroughputEndToEndTests` — pools spread over
  storage of genuinely different speed, which is the only way the tiering claims can be falsified at
  all. They self-ignore on a machine with one disk, and the slow device is found by MEASURING
  candidates rather than by guessing from paths, because a second internal NVMe and a card reader
  are both mounted under `/run/media` and are indistinguishable by name. Two things only real
  hardware reaches: a member filled right up refuses further writes cleanly and keeps everything
  already stored byte-identical, and a removable disk that comes and goes repeatedly leaves every
  file whole with reads still bounded.
- **`DriveBender.EndToEnd.Tests`** — the SHIPPED `dbmount` binary, with no project reference to the
  engine, on both targets in CI: a real pool mounted through WinFsp/Dokan or FUSE and driven
  through `System.IO`; the management API over HTTP; and the page itself in Chromium. This tier
  exists because the engine suite drives an in-memory fake and therefore stayed green through
  `5b67a05`, in which mounting any local pool was impossible. `DBE2E_REQUIRE_DRIVER=1` makes a
  missing driver a failure, so the suite cannot report green by skipping everything.

### Resolved (Linux cause): `RemoveMedia…ThenTheyAreStillRecoverable` failed intermittently under battery load

`RemoveMedia_GivenTheMemberHoldsSnapshotVersions_ThenTheyAreStillRecoverable`
(`SnapshotEndToEndTests`) failed twice: once on the Linux runner (run `35323450800`) and once in a
local Windows battery.

**The Linux failure was the harness, and the log says so.** The note above guessed that the restored
content was wrong. The run's own log shows otherwise: `pool-snapshot-restore` exited 1 with "Pool …
is not mounted", straight after the scenario remounted the pool to retire a disk. The FUSE mount
registers itself on a pump tick *after* the kernel mount appears, because libfuse has no "mounted"
callback. The harness counted the pool as ready as soon as the mountpoint answered, and every verb
that relays into the mount process (the snapshot verbs, `health --fix`) says "not mounted" until
the registration lands. The harness now waits for both. Under load (six writers churning the temp
disk) the fixture passed 3 of 3 afterwards; it also passed before, which is expected for a race this
narrow, so this is not proof of the fix.

The product-side gap remains, and is small: on Linux a script that waits for the mountpoint and then
calls a snapshot verb can hit the same window, at most one 50 ms pump tick wide. On Windows the mount
registers after the driver returns. A test trying to catch that window there did not fail even with
the gap artificially widened to 500 ms, so nothing was changed on that path.

**The local Windows failure is not explained.** Its output was not kept, and it did not recur here.

**Found on the way: retiring a disk could separate a snapshot version from its sidecar.** The store
only sees a version whose `.snapinfo` sits beside it on the same member. `_ScatterHiddenTree` sent
each file to whichever member had the most free space at that moment, and moving the version lowered
its target's free space, so the sidecar could go elsewhere. The version stayed on disk and the
snapshot could no longer find it (the restore failed with "that copy is not available"). The recycle
bin's `.trashinfo` had the same exposure. An item and its sidecar now move together, the sidecar
deleted first from the leaving disk. This cannot have caused the E2E failures, because the E2E members
share one disk and always tie on free space. `DataMovementCrashTests.RemoveMedia_GivenTheDiskHoldsASnapshotVersion_…`
uses three disks, and fails without the change.

**The product-side gap is closed too, and it was wider than one pump tick.** The FUSE mount
registered itself on its background tick AFTER `scheduler.Pump()`, so the registration waited for the
pool's background work. With a member throttled to a crawl one pump call takes minutes: the
starved-unmount scenario's remount stayed unregistered past the harness's 90 s on the Linux runner
(found once the harness started waiting for registration). A pump that threw skipped registration
for that tick as well. Registration now comes first, and the pump's failures are its own.

### Resolved: copying a folder tree failed with "directory does not exist"

Reported from real use: copying many files into the pool with Explorer failed over and over with
write errors and "directory does not exist", and retrying got a few seconds further each time.

Copy engines stamp every folder they create with the source folder's attributes and times —
Explorer, robocopy, `cp -a` and `rsync -a` all do. That arrives as `SetBasicInfo` on Windows and
`utimens`/`chmod` on Linux, and all of them land in `PoolFileSystem.SetAttributes`, which looked the
path up among **file** copies only. A folder has none, so every folder stamp was answered NotFound —
about a folder that had just been created. Explorer reports that as the folder not existing; each
retry got one folder further.

Nothing covered it because no scenario copied a *tree*. `BulkCopyEndToEndTests` now does, with the
reporter's own pool settings, both file by file and with robocopy on eight threads — robocopy
failed on its very first folder before the fix and copies 157 folders and 1,800 files cleanly
after it. `SetAttributes` now falls back to stamping the folder on every member that holds it, and
still answers NotFound when the path is neither a file nor a folder (`FolderAttributesTests`).

### Small files: durability moved to where it means something

Profiled with the reporter's own settings (two members on one disk, duplication 2, `performance`),
engine alone: 100 small files per second, and 41% of that time was forcing data to disk that could
not be kept. A file being written lives under a temp name that recovery deletes after any crash, so
every barrier paid *while* it was staged — journaling its create, flushing each write, journaling
each owed copy, even building its duplicate through a full publish with its own flush and rename —
made nothing durable. What must be durable is the content before the rename that makes it visible.

So a staged file now pays for durability once: at publish, each copy is flushed (in parallel), then
renamed. Its create is journaled only when the publish would REPLACE a visible file — the one case
where a crash between two copies' renames could leave them disagreeing, and the one the intent
exists for.

Measured, same tree, same copy tool, alternating builds: **63 → 105 files/s through the WinFsp
driver**, and 100 → 240 in the engine alone. The rest of the per-file cost through the driver is
the driver's own traffic (directory listings, pre-sizing the file, volume queries), not the engine.

Two safety nets had to be made honest first, because neither could see the bug this change risks.
The fake member treated a *rename* as making content durable, which no real filesystem promises;
it now persists only what was flushed, and removing the publish flush fails 25 crash cases where it
failed none before. And nothing ever lost power *after* an acknowledged close — every crash case
interrupts an operation part-way. `Crash_GivenAFileWasWrittenAndClosed_…` now does, under every
write policy, and fails in all six variants without the publish flush.

### Directory listings cost in proportion to the whole pool, not the folder

Profiled during a tree copy through the driver: the destination folder is re-listed constantly
(every new file invalidates its listing), and each listing asked the shadow namespace for the
folder's remembered children — which it found by scanning EVERY path the pool had ever surfaced,
under the one lock the whole namespace shares. `Remove` and `Rename` did the same to find a subtree,
even for a single file. So on a large pool every listing, every delete and every rename paid for the
size of the pool. The namespace now keeps a parent→children index, and a file's remove or rename
skips the subtree walk entirely. Pre-sizing a staging temp (which Windows' copy engine does for every
file) no longer journals a truncate either, for the same reason as every other staged write.

Measured with the same copy as above, alternating builds: **114 → 165 files/s** on top of the
publish change — **63 → 165 against `main`**. A half-second free-space cache was tried as well and
dropped: it bought 6% and made the reported free space lag behind what had just been written, which
two capacity scenarios rightly caught.

### Resolved: on Windows, a file that had only been READ was never healed

`Tree_GivenAWholeTreeIsWritten_…` had been an intermittent failure for a long time, written off as a
flake and once proved to fail without any change of mine. It turned out to fail on every run on this
machine, on `main`, which made it finally debuggable — and it was never a flake.

WinFsp was configured with `PostCleanupWhenModifiedOnly`, so it sends CLEANUP — "the application has
closed the file" — only for a file that was MODIFIED. An application that merely read a file never
said so; the close that eventually arrives is the kernel's, which the cache manager defers for any
file it has cached data for, often until unmount. The pool counts a file as open until the
application is done with it, and the healer and the landing-zone drainer skip open files. So after a
member loss, every file that had been read since the mount stayed one copy short, silently — the
healer considered each of them 23 times in three minutes and put each one back as busy. Only 0- and
1-byte files, with nothing to cache, escaped, which is exactly what the scenario showed.

WinFsp now reports every close. A handle that was never writable skips the flush on close, so the
extra callback stays cheap. `Heal_GivenTheFileWasOnlyReadThroughTheMount_…` covers it directly, and
fails with the old setting. Linux was never affected: FUSE always sends `release`.

### Resolved: the management daemon died minutes into ordinary use: the dashboard's "lost connection"

Reported as: "I opened pool settings, randomly clicked buttons and entered stuff until I lost the
connection." Reproduced the same way: a UI fuzzer drives the real dashboard in a headless browser,
clicking and typing at random through the pool card and its dialogs (pool settings above all). It
lost the daemon within 45 seconds, and the daemon's last words were:

    Unhandled exception. System.DllNotFoundException: Unable to load DLL 'dokan2.dll'
       at DokanNet.Dokan.Dispose(Boolean disposing)
       at DokanNet.Dokan.Finalize()

Nothing about the settings. The dashboard checks the prerequisites every 15 seconds, and asking
"is the Dokan driver installed?" constructed a `Dokan` object to find out. On a machine without
Dokan (every WinFsp user) the constructor threw for the missing DLL, which was caught. But .NET still
finalizes an object whose constructor threw, and the `using` never held it to dispose it. When the
garbage collector later ran its finalizer, that finalizer called into the same missing DLL, and an
exception on the finalizer thread ends the process. The more the page was used, the sooner a
collection came, so it looked random, and like the clicking caused it.

The check now asks whether the native library can be loaded at all before constructing anything. A
daemon polled for its prerequisites died after 71 checks (under a second) before, and now answers
23,000 in 40 seconds.

The fuzzer stays as a test. It runs against a daemon with a registry of its own (the new
`DBMOUNT_CONFIG_ROOT`), so it can never touch the machine's real pools. It never types a drive letter
or a slash, and never presses buttons that reach outside its sandbox (folder pickers, adding members,
creating or deleting pools, installing prerequisites). It fails on a lost live connection, a request
that never finishes, the daemon not answering, or any uncaught script error, and prints its seed
(`DBE2E_FUZZ_SEED` replays it; `DBE2E_FUZZ_SECONDS` sets how long it runs). After the fix, the seed
that crashed it and three more ran two minutes each (about 3,100 actions) clean.

### Resolved: snapshots and the recycle bin against stripes, owed copies, idle disks and links

An audit of the two stores against everything built after them. Each defect was reproduced by a
failing test before it was fixed (`SnapshotInteractionTests`, `TrashInteractionTests`,
`SnapshotCloneTests`, `SnapshotScheduleTests`), and each test was run against the old code to prove
it catches it.

Snapshots:

- **A closed file whose publish was pending was left out of a snapshot.** Under the performance
  policy a striped file is published in the background; until then it is a hidden temp, and the
  snapshot records published names. Its content was then not kept when overwritten. A snapshot now
  publishes closed-but-pending files first.
- **Writes through a handle opened before the snapshot were not preserved.** Preservation hung off
  opening for writing. `Write` and `SetLength` now preserve first when the path is still pinned (a
  lock-free lookup; `ConcurrentDictionary.IsEmpty`, which takes every lock of an empty dictionary,
  is no longer on that path).
- **A version could miss an acknowledged write.** It is made from one copy, and under write-back a
  copy can still be owed bytes; a delete then discarded them. Owed bytes are now applied first.
- **New times on a pinned file broke the snapshot's read of it** ("preserved, and that copy is not
  available"): the live file is proved unchanged by its modification time. `SetAttributes` now
  preserves first.
- **A create over a name still being written for the first time made a second file.** The only file
  there was a staged temp, which `ResolveCopies` does not see: a restore — or any create — staged a
  second temp under the same name and replaced the first stripe session. Both were published: two
  primaries of one path. `O_EXCL` answered success over a file that existed. It now joins the file.
- **A version set aside in the same clock tick as the snapshot was not the snapshot's.** Instants
  are compared strictly; a coarse or frozen clock made them equal, a clock stepped backwards made
  them wrong. Snapshot and aside instants are now strictly increasing, seeded from the store.
- **Smaller:** a rename refused for an existing target copied that target into the store first;
  restoring an unchanged file copied it and kept a duplicate version; a second snapshot of an
  existing name was unreachable in `.snapshots/`, and a name with a separator could not be a folder.
  All fixed.

Recycle bin:

- **A binned file could miss an acknowledged write** — the same owed-copy cause: the bin keeps one
  copy, and it was simply the first. Owed bytes are applied before a copy is binned.
- **Deleting a closed file whose publish was pending bypassed the bin.** It took the "never finished
  writing" branch and was dropped. With the bin on it is now published first, then binned.
- **Restore renamed over whatever held the name by then** — replacing a newer file outright on the
  same disk, or leaving two primaries on two disks, without a lease. It is now refused (`Exists`)
  under the path's lease, including over a name still being written.
- **Restore put the file back on an idle or read-only disk.** The entry now moves (file and sidecar
  copied, then the originals dropped, sidecar first) to where a new file would be placed, and is
  restored there; with nowhere to go it is refused and stays in the bin. Crash-tested at every step.

Retiring a disk:

- **A snapshot version and its sidecar could land on different disks** — each file went to whichever
  member had the most room at that moment, and moving the first changed the answer. The store only
  sees a version with its sidecar beside it, so the snapshot reported its content lost; a bin entry
  lost its deletion date. The scatter now moves each kept file with its sidecar.

Verified, no change needed: the space optimizer never walks `.drivebenderutility`, so nothing in the
bin or the store is linked, cloned, sparsified or re-timed; and a binned file or a version that shares
its data with a live file through a hard link is never reached by a write, truncate, new times or a
restore of that live file — the live file is separated first (`SpaceSavingInteractionTests`: three
of the four link cases fail with the separation removed, and both optimizer cases fail when it is
made to walk the utility folder).

Faster: keeping a version for an in-place change is now a verified block clone where the member can
clone (ReFS, Btrfs, XFS), and a copy only where it cannot. On a 1 MiB file the bytes written drop from
the whole file to the journal record and the sidecar. The bin's shadow-copy move uses the same path.

Added: scheduled snapshots (`snapshots.schedule`, off by default) — see docs/Snapshots.md, slice 8.

! Not changed, only noted: a stripe session chooses its helper disks by the roles the engine was
built with, not the roles a live reload set (`UpdateMemberRoles`), so a disk made idle while mounted
can still receive a new file's temporary blocks until the next mount. Placement of the file itself
already honours the live role.

### Resolved: a retried striped publish could put a copy with holes under the real name

Completing a stripe session fills each final and returns the ones that are whole; only those are
published. A final that could not be filled is deleted, and if that delete fails too, the temp is
left for the next mount's sweep. When the publish itself then failed (a rename refused), it was
retried later from "every temp that still has the staged name", which includes that unfilled final.
The retry renamed it into place. The file then had one whole copy and one with holes, and reads
routed to the second returned zeros.

The whole finals are now remembered until the publish succeeds, and a retry publishes only those
that still wait for their rename. Found by reading the publish path. Covered by
`StripeCrashTests.Stripe_GivenAFinalCouldNotBeFilledNorRemovedAndThePublishIsRetried_…`, which
fails without the change: three injected faults (the fill, the delete, one rename).

### Added: limits on what the bin takes: per-file interval for replaced versions, file size, free room

Keeping replaced versions made the bin's intake depend on how often files are saved. A log appended by
rewriting, or a database saved every few seconds, would fill the bin with near-identical versions;
one large file would fill it at once; and a disk running out of room keeps spending it on an undo.

- `trash.replacedInterval` (default 15m): a REPLACED version is kept only when the bin has none of
  that file from within the interval. Ten saves in five minutes are one version. `0` or `off` keeps
  every version. Deletes ignore it, being deliberate. The check is a dictionary lookup per save: the
  bin's last version of each path is remembered, and a path not yet asked about is looked up once in
  the single bin folder that holds all of its versions, by its sidecars, so a remount does not reset
  the interval.
- `trash.maxFileSize` (a size or a percentage of the member; no limit by default): larger files skip
  the bin, deleted or replaced.
- `trash.minFreeSpace` (default 10%): while the member that would keep the version has less usable
  room than this (free space less its reserve), nothing new goes to its bin.

A file that skips the bin is logged (as a warning for a delete, since that delete is final) and
published to the activity feed. All three are validated with the setting's name in the message.
`BinPolicyTests` covers each limit with its boundaries, a remount, files sharing a folder, and
rejected values; without the policy, the limiting cases fail.

### Added: the recycle bin keeps replaced versions; and a rename over a file could lose the renamed content

With the bin on, a version that is REPLACED goes to the bin, as a deleted one does: an overwrite's
old content at its publish, and the file a rename lands on. Saving over the wrong file and renaming
over the wrong file are what a bin is for, and the bin used to see deletes only. On a disk that can
hard-link the entry is a second name for the old data (no bytes copied); elsewhere it is a clone or
a copy. The live name is untouched until the replacement's atomic rename, so a power cut leaves at
worst a bin entry of a version that is still live. With the bin off nothing changes.

Restoring had to change with it: it refused while the name was taken, and a replaced version's name
is ALWAYS taken. A restore over a closed file is now a swap: that file goes to the bin in its place
(by an ordinary binned delete), and the version chosen before the swap comes back, so restoring
again swaps back. A name still being written, or one where the bin is off, is still refused.

**Found by the crash matrix written for it, and older than the bin: a rename over an existing file
could lose the renamed content.** The rename deleted every copy of the old target, then renamed the
source onto the name on each member. Recovery decided whether to finish an interrupted rename by
looking for the target name. A power cut after the journal intent but before anything moved left both
names on every member; recovery read that as "moved elsewhere, this source is a leftover" and
DELETED THE SOURCE, keeping the old file and throwing away the one being renamed (bin on or off, at
step 2). A power cut after the deletes but before the renames left the name empty, read as "never
started". Now only target copies with no source copy to replace them are deleted, and first; each
remaining one is replaced by the atomic rename, so the name always holds a version. Recovery finishes
the move where both names are still there and differ, and drops the source only where it holds the
same bytes as the target (a copy-based move that got as far as the copy). The bin entry is made
BEFORE the rename's intent: once the intent is durable, recovery finishes the rename, and a version
not yet binned would be replaced without reaching the bin.

Tests: `BinKeepsReplacedTests` (overwrite and rename-over, bin on and off, a failed overwrite adds
nothing, hard link versus copy measured in bytes written, and power cut at every step of an
overwrite and of a rename-over, bin on and off, requiring the renamed content under one of its two
names and the replaced version in the bin). `TrashInteractionTests` restore-over-a-taken-name now
asserts the swap.

### Resolved: an overwrite that ran out of room lost the file it was updating, and a reserve was only half kept

Found by questioning a test rather than the code. `TamperPhysicalEndToEndTests` had two "out of
space" scenarios, and neither could fail in the way that mattered:

- **"Every member reserved to the brim"** accepted either answer: the write refused, or "the reserve
  treated as advisory and the write allowed". It printed `accepted` on every run. A reserve is room
  the pool must NEVER consume (the manifest says so), and the pool kept it only when placing a new
  file: a write that grew an existing file went straight through it.
- **"Runs out mid-stream"** set the reserve by editing the manifest under a mounted pool. A live
  reload updated member roles and rate limits but not reserves, so the pool never saw it. The
  scenario wrote all 40 chunks and asserted only that the result was self-consistent.

Enforcing the reserve then exposed the textbook loss underneath. An overwrite truncated the file in
place before writing the new content (`File.WriteAllBytes` over an existing file, `>` in a shell, an
`O_TRUNC` open), so when the write was refused the file was neither version: an engine test found
the 4 KiB original reduced to nothing. A real full disk does the same without any reserve.

- **Overwrites are staged.** Truncating an existing file to nothing now begins a replacement: an
  empty temp beside each copy, on the same disk and side, which the last close renames over exactly
  the copy it replaces. Until then reads and writes go to the replacement, as they would to a
  truncated file; the old copies are untouched. Files a snapshot pins keep their earlier path (the
  store already keeps the old version), as do members that cannot rename atomically.
- **A file that could not be written whole is not published.** The engine records the byte ranges
  whose write failed and clears them when they are written successfully later; a truncate cuts away
  what failed beyond the new end. At the last close a file with a range still missing is discarded:
  an overwrite leaves the old file, a new file never appears. A first version discarded on ANY
  failure, which would have thrown away the save of a writer that made room and retried; a test now
  pins the retry.
- **The reserve is kept for growth too**, refused with `NoSpace` before any byte lands, counting
  members that share a volume together as the free-space report does; a member without a reserve
  pays nothing. **A changed reserve applies live** (`UpdateMemberReserves`, called by the reload).
- **Both scenarios assert the contract now**, with the whole volume reserved rather than "free space
  plus 1 GiB" (the shared disk was seen to free a gigabyte within a second): the update is refused
  and the old file is intact; a new file never appears; mid-stream, the reserve reaches the mounted
  pool live, the write is refused after exactly the five chunks written before it, nothing
  half-written is published, and the neighbouring file is untouched.

**Found by CI on Linux while this was in review: the healer's half-copy published as a copy of the
file.** The background copy jobs (healer, drainer, media moves, bin and snapshot clones) wrote their
temp under `<name>.TEMP.$DRIVEBENDER`, the very name an overwrite now stages its replacement under, and
the overwrite's publish renames whatever it finds under that name on every disk. An overwrite landing
while the healer was copying onto a third disk therefore renamed the healer's half-written temp into
place: a full-length copy holding neither version, on a pool that believed itself fully duplicated
(`Overwrite_WhileTheHealerIsCopyingTheOldContent_…`, Linux runner; reproduced on its first loaded run
in WSL). The copy jobs now write to `<name>.COPY.TEMP.$DRIVEBENDER`, still swept as a temp. Eight loaded
runs in WSL pass since. An engine-level test was tried and dropped: on the simulated disks it passed
with the old name too, and a test that cannot fail on the defect is not kept.

Tests: `SafeOverwriteTests` (both platforms' overwrite shapes, retry, partial retry, delete and rename
mid-overwrite, a reader, power cut at every step), `MemberReserveTests` (growth, truncate, rewrite
within the file, overwrite, live raise and lower). Without the changes the overwrite and reserve
tests fail; the snapshot-restore crash matrix is two steps shorter (30), since a restore no longer
truncates in place.

### Resolved: a file renamed onto a name still being written was lost at the writer's close, and an old handle could write into a newer file

A file being written has no copy under its name yet, only a temp, which its last close publishes.
A rename onto that name while it was open (`rename x t` on Linux; Windows refuses a rename over an
open file) replaced nothing, and the writer's close then renamed its temp over the file just renamed
in. `x`'s bytes were gone, after the rename had been acknowledged. Until the close, reads of `t`
also returned the writer's data rather than the renamed file's. The fix for the pending-publish case
above covered closed files only, because an open file cannot be published.

A replacing rename now moves the file being written aside first, to `t (displaced <when>).bin` in the
same folder, and only then takes the freed name. The writer's handle follows the file as it follows any
rename, so everything it writes afterwards and its close land in the displaced file. The renamed file
is never touched. This applies whether the target is a new file still being written or an existing
file being edited in place, and only to files open for WRITING: replacing a file that is merely open
for reading is the atomic-save pattern, and nothing is displaced. A non-replacing rename onto the name
is still refused with `Exists`, and a second displacement in the same second gets its own name.

An earlier version of this fix discarded the file being written instead, as a delete of it does. A
delete is deliberate; a rename over a file is not a decision about the writer's data, so that version
traded one loss for another and was replaced. `CrashConsistencyTests` now cuts the power at every one
of the 26 steps of the move, the rename and the close (measured; the matrix was 15 steps before the
move existed). It requires the renamed content to be whole under exactly one name, a kept-aside copy
to be the writer's content whole, and every copy of each to agree. `RenameWhileWritingTests` covers
the rest; without the move, 15 of the affected tests fail.

**A handle outliving its file could write into the next file at that name.** That was still open
here, and it was real. A deleted file's state stayed bound to the NAME while its handles were open,
so the next file created at that name was given the same state, and the old writer's next byte landed
in the new file (`05 06 05` where `05 05 05` was written). A rename over an edited file did the same
before the move above. A delete now frees the NAME and leaves the file to the handles still open on it, which is what a
POSIX delete means: the application that holds it goes on reading and writing it until it closes,
and the next file at that name is its own. The copies move to a hidden name beside it (or, with the
bin on, the open handles follow the file into the bin), and the last close removes them; a power cut
first leaves temps the next mount sweeps. A first version refused those handles instead, with a
stale-handle error. That stopped the corruption, but on Linux, replacing a file someone is reading
makes the kernel delete the old one once its readers let go, and under load that delete reaches the
pool while a reader's close is still in flight: its next read failed, and the application saw "access
denied" in the middle of an ordinary replace (`SharedFile_GivenWritersReplacingItByRename_…`, 1 run
in a few on a loaded runner; reproduced under load in WSL, with the pool logging the stale handle).
A file still being written for the first time has no data worth keeping, and is still detached.

Also audited this pass, with no defect found: the drainer's and the healer's commit paths
(`_CommitDrainedCopy`, `_CommitHealedCopy`: check, rename and copy-list refresh all under one lease),
`_CompleteStripe`'s own failure path (the session is put back), and `_RehomeStripe`. No new crash
matrix was added for them; the existing ones (drain 21 steps, heal 21, striped write and close 19
and 27) still pass.

### Resolved: with one required copy, a power cut could lose an acknowledged write

`write.minCopiesBeforeAck` below the number of copies (the Settings dialog offers it) acknowledges a
write once ONE copy has it and owes the rest. Which copy takes the acknowledgement rotates by block,
for throughput. So two acknowledged writes to different blocks could sit on different copies, each
still owing the other — and after a power cut recovery crowned one whole copy the winner (newest
mtime) and overwrote the other with it, discarding an acknowledged write. A new crash scenario lost
the first of two writes exactly that way. Newest-mtime could not have been fixed as a rule either:
the owed-copy sync later applies OLDER writes to the lagging copy, which makes it look newest.

A write intent now names the copy that took the acknowledgement (member and namespace; a failover to
another copy logs a corrected intent before acknowledging). Recovery replays each file's open writes
by byte range from their own copies, oldest first — reading every range before writing any, because
a newer wide write on one copy must not have an older narrow one from the other put back on top.
Where the named copy is gone it falls back to the whole-file rule. The default of 2 required copies
was never affected: every acknowledged write already sat on both.

Also added: "saved means saved" for every way an existing file is saved — edit in place, overwrite
with truncate, temp-then-rename-over, append — plus completed renames, deletes and folder creation,
each under every write policy and checked on every copy. All held; the tests were proved sensitive
by removing the per-write barrier, which fails nine of them.

### In-place writes: one journal intent per edit session, not two records per write

With as many required copies as there are copies (the default), every write lands on every copy,
flushed, before it returns. The intent logged before each write and completed after it guarded only
one thing — copies disagreeing if the power fails DURING a write — and cost two thirds of an
in-place write: each record is a durable append on every member. One intent now guards a whole edit
session: logged durably before the first write, completed at the next flush, the last writer's
close (under the file's write lease, so no write is still in flight), a delete, or the unmount.
Recovery of an open session is the same whole-file reconcile as before, and every acknowledged
write is already on every copy. Where copies can be owed, each write keeps its own intent naming its
copy, because range replay needs exactly that.

Measured, random 4 KiB writes to an existing file, engine only: **232 → ~720 per second** under
every policy. Inside a session a write is now two storage operations — its two copies — where it
was six. Removing the session intent fails six cases of the step-interrupted write scenario; a new
scenario interrupts the third write of a session and requires the first two to survive.

### Resolved: a power cut while deleting into the recycle bin could lose the file

Found by interrupting a delete-into-the-bin at every storage step. The move renames the file into the
bin first and writes its `.trashinfo` sidecar second; the bin only listed files that HAD a sidecar.
A power cut between the two left the file neither in place nor listed — so neither restorable nor
ever purged, lost to the user while its bytes sat on the disk — and recovery then finished the move
for the other copy too. A sidecar deleted or mangled by hand stranded its file the same way.

The bin no longer depends on the sidecar to find a file that is physically in it: a trashed file
without a usable sidecar is listed and restored from its own name, which carries its original path.
Its only known date is then the content's mtime, which says nothing about when it was deleted — a
document last edited years ago and deleted today would be purged at once — so a purge first gives
it a real sidecar dated now, and it gets its full retention from there.

### Resolved: retiring a disk left its files below their duplication level

`pool-remove-media` deleted each copy on the leaving disk as soon as ONE copy survived elsewhere, and
made no new ones, though it is given the duplication level. With duplication 2 and a disk to spare,
every file the retired disk held was left with a single copy until some later mount's healer caught
up — protection quietly halved at the very moment somebody was changing hardware. It now tops each
file up to its duplication level (or every independent disk left) on the members that stay, copying
before deleting as before; with nowhere to put another copy it keeps the survivor, warns, and
leaves the rest to the healer. An existing test asserted the old behaviour ("no relocation needed")
and now asserts the new one, with the no-spare-disk case pinned beside it.

### Crash coverage for everything that moves data in bulk

Interrupted at every storage step, power lost, remounted — each must leave every file whole and
under exactly one name: landing-zone drain (21 steps), healing a lost copy (21), promoting the only
surviving shadow (33), folder rename (12), delete into the bin (16), restore from the bin (22),
snapshot restore (32), retiring a disk (45). All pass. The delete-into-the-bin case found the loss
above at step 6.

### Resolved: renaming a folder while a file in it was being written could lose an acknowledged write

With duplication and an ack after one copy (`minCopiesBeforeAck: 1`), a write acknowledges once one
copy has it and owes the other from the write buffer. A folder rename flushed its children's owed
copies, then moved the tree, but it held no lease on any file inside. So a write could land in
between: its acknowledged copy was already on disk and moved with the folder, while the copy it
owed sat in the buffer under the OLD path. When that flushed there was nothing there any more, and
it was dropped. The two copies then disagreed for good. Reads served from the stale one returned
the old bytes, and losing the other disk lost the write.

Found by a new crossing test: a writer streams distinct blocks into an open file while its folder is
renamed, and every acknowledged block must be in the file under its final name. It failed in about
one trial in forty (the shadow held the block, the primary did not, nothing left dirty). It asserts
that the rename genuinely crossed the writes in most trials, so it cannot pass by missing the window.

Leasing each child cannot close this, because a handle opened after the rename looked is a child it
never saw. Foreground writes and truncates now hold a pool-wide gate SHARED, and a folder rename
holds it EXCLUSIVELY from its flush until every open child follows the move. Both sides take it
before any file lease, so it cannot invert against the rename's own flush. A write pays one
uncontended shared acquire. 15 consecutive runs are clean, and the concurrency stress suite finds
no deadlock.

### Resolved: a copy into a folder being renamed split between the new name and a resurrected old one

The write race above was the first case of a wider one. Every operation that put something under a
path resolved the parent first and placed the file after, so a folder rename could land in between.
A CREATE then recreated the old folder to hold its file, and from that moment every later create in
the same copy saw the old folder exist and went into it too. A copy into a folder the user renamed
part-way through ended up split between the new name and a resurrected old one, with a stranded
`.TEMP` in the duplicated case. Found by a crossing test (files created in a loop while their folder
is renamed): the old folder came back in about one trial in forty, holding the rest of the copy.

The pool's own movers did the same on their target disk. The landing-zone drainer copied a file whose
folder was renamed mid-copy into a recreated old folder. Its re-validation threw the stale copy away
but left the folder, so the old name came back, empty, beside the new one (8 of 30 trials). The
healer had the same shape with the shadow folders it creates. Cleaning such folders up afterwards is
not safe: renaming "New folder" and immediately making another "New folder" produces exactly that
shape on purpose, and a cleanup would delete it.

Now every operation that writes, creates, moves or removes under a path holds the namespace gate
SHARED, foreground and background alike: create, mkdir, rmdir, unlink, file rename, attributes,
write, truncate, flush, close, trash restore, the drainer, the healer and the repair a failed read check triggers. A folder rename holds it
EXCLUSIVELY. The gate is taken before any file lease everywhere, the folder rename included (it used
to take its two folder leases first), so no order can invert. A rename cannot know it is a folder
rename until it holds its leases, so it guesses before and confirms after, going round again with
the gate held exclusively if a "file" turned out to be a folder.

The drainer and the healer hold the gate for a whole file, which on a throttled member can be
minutes, so a waiting folder rename makes them abandon their copy at the next 1 MiB chunk. That is
always safe, because the original is untouched until the copy is complete. They delete their temp,
and retry after the rename under the new name.

### Added: idle members, for swapping a disk without the pool filling the new one first

A disk can join the pool with the role `idle`. It takes no new files or copies of them, and neither
the landing-zone drainer nor the healer puts anything on it. Retiring another disk
(`pool-remove-media`) fills idle members FIRST, preferring them by role rather than free space, then
the others. So a new disk can be joined ahead of time and receive exactly the old disk's files.

While wiring this in, the moving service turned out to ignore roles entirely: it chose targets by
free space alone, so retiring a disk could fill a READ-ONLY member (and restoring duplication could
too). It now never gives a read-only member a copy, and restoring duplication never uses an idle one.

### Removed: the automatic landing zone

`placement.autoLandingZone` let the mount promote the measured-fastest disk to landing zone, and swap
it later, by rewriting the manifest. A landing zone is a role the operator gives a disk; the pool no
longer assigns one by itself. The latency measurement stays, because placement and read routing weigh
it. An old manifest that still sets the key keeps loading; the key is ignored.

### Added: stripe sessions: a new file is written across its whole group

How an incoming file travels is now written down, with a diagram, in `docs/IncomingFiles.md`. In
short: where a new file goes (landing zone if one is configured and the file fits, storage
otherwise) is decided once, before its first block. While it is written, its blocks go to whichever
disks of that group can take them first, into temps, tracked by a block map. At close the disks that
keep the file are filled to whole copies (in parallel, one per disk), made durable, and only then
renamed. A disk never holds a correctly named file with missing blocks, and a power cut at any step
leaves the file whole or absent.

- **Ack floor kept.** Each block goes to as many disks as the folder's ack count, so striping never
  weakens it (2 for duplicated folders).
- **Refusal is not loss.** A disk that refuses a write (full, above all) gets no new blocks, but
  what it already holds stays valid. An early version forgot those blocks and could lose the first
  bytes of a file on a full disk.
- **Close fills every copy.** In the safe default, close fills every copy the folder asks for, not
  just the ack count's worth. The fills run in parallel, so this costs about what one would, and a
  published file is fully duplicated from the moment it has its name. Leaving the extra copies to
  the healer left a window with too few copies, which a clean unmount did not close.
- **Landing zone overflow.** A file whose announced size does not fit the landing zone goes straight
  to storage. One that outgrows it while being written moves to storage and continues there; its
  blocks on the landing zone are copied across by the same fill. A landing-zone file always gets a
  session for this, even on a single landing disk or with `write.striping: false`.
- **Measured and fixed along the way.** Dispatch first scored every queued block as a whole
  operation, which sent blocks to a disk measured at 500 ms once a few hundred small blocks were
  queued elsewhere. Filling copied block by block, which was six seconds per small file on a slow
  final. Blocks now cost transfer time, and filling copies contiguous runs.

Coverage: a power-cut matrix at every step of a striped write and close (30 steps single-copy,
38 duplicated; the measured lengths), the same across a move out of the landing zone, and controls.
Publishing without filling fails all of them. With striping on, the engine suite runs at the same
speed as without, and the real-driver battery passed 211/211.

### Resolved: a file replaced while its previous version's publish was still pending came back

Under the performance policy a closed file's publish is deferred. Saving a new version by writing a
temp and renaming it over the name, while the old version was still pending, let the old version's
publish land afterwards and put it back over the new one. Found by the save-shape crash matrix once
striping made deferral common. A pending publish now always happens before anything else replaces
that name: a rename over it, or a new create of it.

### Resolved: `tiers.fast.drainConcurrency` was validated and never used

The setting (default 2) existed, was checked for being at least 1, and the drainer ignored it,
moving one file at a time. A drain pass now moves up to that many files at once, each to a
different storage disk; claimed files and claimed target disks keep two drains from colliding.
Removing the target claim sends both moves to the same disk, and the test catches it.

### Resolved: the drainer could delete a storage copy it had already published under the real name

Moving a file off the landing zone copied it to storage, published that copy under the file's real
name, and only then checked whether the file had been opened or changed in the meantime. If it had,
the drainer deleted the copy it had just published: sometimes without the file's lease, and always
without dropping the cached list of the file's copies. So an application that had been told about
that copy could be sent to a file that no longer existed.

CI showed the symptom once on Linux: a file being written while the mover relocated it reported
"Could not find file". An engine-level test that opens, writes and reads the file the moment its
storage copy appears passes both before and after this change (the engine's write path fails over
around a missing copy), so that CI failure is not proven to be this; the FUSE adapter's own open
path is the next place to look if it recurs.

What changed regardless: the check now comes first, under the lease, through the same commit gate
the healer uses. The rename and the freeing of the landing copy happen under that one lease, and the
copy list is refreshed before the lease is released. A copy that must not be kept is only ever a
temp, and a visible copy is never deleted by the drainer. The drain is still 21 storage steps, and
its power-cut matrix still covers every one.

### Resolved: healing a missing copy while the file was rewritten could roll back an acknowledged write

Two faults, both in how the healer publishes the copy it made without holding the file. Found by
healing a file whose second copy was missing while four writers rewrote it: acknowledged writes read
back old (2 of 5 runs).

- **The copy list was refreshed after the lease was released.** The healer renamed its new copy into
  place under the file's lease, released the lease, and only then dropped the cached list of the
  file's copies. A write landing in between went by the old list, updated the old copy only, and
  never reached the new one. Reads split across copies then returned the new copy's old bytes.
  Now the list is refreshed before the lease goes. Removing that ordering fails 6 of 10 runs.
- **"Unchanged" was judged by size and modification time.** A rewrite that keeps the length and
  lands within one step of the disk's clock changes neither. FAT32 keeps modification times in
  two-second steps and exFAT in ten-millisecond ones, and SD cards and USB sticks are pool members
  too. The healer and the drainer now watch the path from before they read it: every write,
  truncate, rename, unlink or publish reports itself once its bytes have landed, and a counter that
  moved blocks the commit. Only watched paths are counted, so a write pays one read when nothing is
  being copied. Simulated by pausing a heal after its copy and putting the source's time back after
  a same-length rewrite: without the watch the stale copy is published.

### Resolved (found by CI on Linux): striped publishes touched every disk of the group, and `cp -p` lost its times

- **Deletes of temps that never existed.** Publishing a striped file deleted the temp of every helper
  disk, including helpers that never took a block and had none: one pointless operation per disk per
  file. Being quick, those deletes also taught placement that an idle slow disk was fast (its average
  sank to the 1 ms floor), so it won ties again. Seen only on Linux, where `Thread.Sleep(3)` really
  sleeps 3 ms rather than Windows' 15 ms: half of twenty files went to the slow disk, and the test
  took 8 s. Only temps that exist are deleted now (200 ms), and the test spends an exact 3 ms per
  operation on both platforms.
- **`cp -p` times lost.** GNU `cp -p` stamps the file's times while it is still open, then closes it.
  Filling the finals at close wrote to them after the stamp, so the published file carried the time
  of the fill. The session now keeps what was stamped (times and mode) and puts it back on every
  finished copy before the rename. A write after the stamp clears the stamped time, because then the
  write's time is the right one.
- **Blocks handed out one at a time.** With two disks costing the same, blocks alternated between
  them, so nothing coalesced: a 3 MiB striped write took about 2,400 storage operations. Measuring
  per kind (below) exposed it. Blocks now go out in contiguous units of at least 1 MiB, and a write
  that starts inside a unit already begun joins that unit's disk; unaligned writes had kept the old
  behaviour. The same write now takes 17 operations, and the striped power-cut matrices cover the
  whole operation at 19 and 27 steps.
- **Latency measured per kind.** One average blended every operation, so a disk slow at moving data
  but quick at renames and truncates could sink under placement's 1 ms floor when its recent work was
  mostly metadata, and win ties. Striping shifted exactly that mix (a final does a few long fill
  writes and a tail of quick metadata), and a CI runner split twenty files 10 / 10 with a disk three
  times slower. Latency is now averaged per kind (data, flush, metadata) and reported as their mean.
  The test's slow disk also turned out to be slow only at opening files, because the fake's
  operation hook never sees stream writes. It now slows through a new `Delay` knob that every
  operation passes.

### Resolved (found by CI on Windows): a burst of new files was kept on one of two identical disks

With striping, a new file's blocks go to whichever disk is free first, so while a burst is written
both disks carry the same in-flight load, and placement's load term could no longer tell them apart. On two members sharing one device (same free
space) the tie-break then kept all 21 files of a burst on the first disk, 0 / 21. The disks that keep
a file must still receive every block of it, so placement now counts each open file a disk will keep
as work queued there. Block routing does not count it, which would only make the fill copy more. A
burst of four open files now splits 2 / 2; without the change it was 4 / 0.

### Added: space savings with the health scan: shared identical files, released zeros

The scheduled scrub of a mounted pool, and `pool health --fix`, now save space where a member's
filesystem allows it (`docs/SpaceSavings.md`). Different files with identical content on one disk
come to share their data: by block cloning where the filesystem has it (ReFS, Btrfs, XFS), otherwise
by a hard link, and a hard link only when the two files' times, attributes and mode already match.
Long runs of zeros are released (sparse files). Both are on by default (`space.deduplicate`,
`space.sparsify`).

- **Copy-on-write for hard links.** Before the engine changes a linked file in place (a write, a
  truncate, new times or attributes, a copy the write buffer owes, a journal replay), it gives the
  file data of its own through a temp and an atomic rename. A power-cut matrix proves the other file
  never changes.
- **Never a file's own copies.** A primary and its shadow on one disk are identical by design and are
  never paired; sharing them would undo the duplication.
- **Nothing is held while it works.** The first version locked both files for the whole byte
  compare, so an application opening a large file waited for the pass. Now it watches instead: the
  engine reports every change to a watched path, and a filesystem watcher on each member reports
  changes made outside the pool. Hashing, comparing and preparing a clone hold nothing. Only the
  final link and rename (or the hole punches) take the file's lease, without waiting, and only when
  it is closed, clean and unchanged. The size and time are compared once more in that window,
  because filesystem notifications can come late. Anything else is left for the next health scan.
  A test has an application write, stamp and delete mid-compare. With the old locking, each of those
  waited on the pass.
- **Two changes the pool did not report.** Setting a file's times, and a second copy that the write
  buffer wrote later, changed a file without telling the jobs that watch it. Both report now.
- **Emptying a shared file copied it first.** A truncate of a hard-linked file copied all of it before
  cutting; it now copies only what survives the cut, and nothing for a truncate to zero.
- **A pooled read handle blocked the link.** A hard link's temp is the kept file itself, and a
  rename on Windows needs delete access to the whole file. The handle the member kept pooled on the
  kept name (from hashing it) has no delete sharing, so every link failed "being used by another
  process". Linking now retires pooled handles on the existing name first.
- **Limit:** a program writing straight into a member's folder, bypassing the pool, writes into both
  names of a hard link. Block-cloned files are not affected.

### Resolved: data-loss audit — engine, media operations and the legacy tools

A pass over every path that deletes, overwrites or moves data, with each finding reproduced by a test
that failed before its fix. Engine tests are in `DataLossAuditTests` unless named otherwise; the
legacy tier's are in `DataLossSafetyTests`.

**Engine**

- **An fsync after a truncate was not durable.** A truncate owes the write buffer nothing, so the
  fsync that followed found nothing to flush. After a power cut some copies had the old length and
  some the new, with no open intent left to reconcile them. The truncate now reaches the disk
  before its intent completes.
- **A file named like a staging temp was deleted at the next mount.** `notes.TEMP.$DRIVEBENDER`
  could be created, written and fsynced, and recovery then swept it as an abandoned write. Names
  the pool reserves (staging temps, shadow-copy folders, the utility folder, pool info files)
  cannot be created or renamed to through the mount any more.
- **A save was lost when the bin could not take the version it replaced.** The publish took the
  file off the staging list before keeping the old version in the bin, outside the code that puts
  it back on failure. One failed bin copy, or one failed journal append, and the next mount swept
  the new content as an abandoned temp. Both now sit inside the retry.
- **A crash between the per-copy renames of an overwrite left copies disagreeing for good.** The
  publish journaled the temp's name, so recovery reconciled temps it was about to sweep, not the
  real copies. It journals the final name now. Only pools without a checksum database showed it,
  because the mount's quick scan otherwise converged them.
- **A rename was not durable** (`LocalVolumeIOTests`, `FakeVolumeFaultTests`). On Linux the folder
  was never fsynced and on Windows the move was not write-through, so a power cut inside the
  filesystem's commit window left the fsynced temp under its old name, and recovery deleted it.
  Renames and publishes flush their folders on Linux and use `MOVEFILE_WRITE_THROUGH` on Windows.
- **The journal could skip an intent** (`JournalTests`). An append counts once any mirror takes it,
  but reads used only the mirror with the highest sequence, so an intent that reached a different
  mirror was never replayed. Reads now take every mirror, trusting only checkpoint holders below the
  newest compaction, so a completed intent cannot come back.
- **Restoring over a taken name could destroy the live file.** The swap sends the file holding the
  name to the bin, but only checked that the bin was on, not that it would take this file. A file
  over `trash.maxFileSize`, or on a disk short of `trash.minFreeSpace`, was deleted for good. The
  restore now refuses instead.
- **A deleted single-copy file a snapshot named never reached the bin.** The snapshot took the only
  copy by rename, so the file lived only as long as the snapshot. With the bin on, the snapshot now
  copies and the file goes to the bin.
- **Deleting a snapshot left the others unprotected while the pins were rebuilt.** The set was
  emptied first and then refilled from every index, and a write in between went unpreserved. It is
  only added to now; a stale pin costs one lookup at its next write.
- **A snapshot taken while a version was being preserved lost its protection.** The preserve ended
  by dropping the path's pin, which removed the new snapshot's pin as well. Taking a snapshot now
  excludes preserves.
- **On Windows, a write could change a file the optimizer had hard-linked to another.** The
  "links already separated" flag lived as long as the kernel's handle, which outlives the
  application's, so a reopen skipped copy-on-write. It is dropped when the last application handle
  goes.
- **A scrub of a mounted pool repaired copies under the application's writes.** It quarantined a
  copy and renamed a repaired one over it with nothing held, so a write in between was lost on that
  copy, and a copy merely behind on owed bytes was overwritten. A repairing pass now holds the
  namespace gate and the file's lease per file, skips files open for writing, staged or owed bytes,
  and drops the file's caches before it lets go.
- **A failed quarantine did not stop the overwrite** (`IntegrityTests`). The copy is now left as it
  is and reported as `RepairDeferred`. With several differing edits, every copy about to be
  overwritten is preserved, not only the losing edits.
- **The bin refused a replaced version because of one it no longer held** (`BinPolicyTests`). The
  remembered time of the last kept version outlived a restore or a purge of it.

**Media operations** (`MediaLifecycleTests`, `MountedMediaOpTests`)

- **`pool-restore` and `pool-health --fix` on a mounted pool copied behind the engine.** Promoting a
  lone shadow could publish an image taken before a write and then delete the copy holding it. A
  mounted restore now goes through the engine's healer.
- **Remove-media and replace-media did not reconcile first.** A member that missed an edit kept the
  stale copy while the edited one was deleted, and a write acknowledged only on the leaving member
  was lost with it. Both now run recovery and the tombstone replay first, and bring every copy to
  the newest version before the leaving one goes. A copy that differs is preserved under `conflicts/` before it is
  overwritten, and if that fails the retire stops rather than delete the newer version with the
  leaving member.

**Legacy tools** (`DriveBender.Core`)

- Disabling or lowering duplication deleted shadow copies without a primary (the file's only copy),
  and recursively deleted the shadow folders whole. A shadow now goes only when a primary with the
  same content exists, and a folder only when empty.
- Integrity repair kept the newest of two different copies and deleted the other. Copies are now
  removed only when a fresh hash matches the kept one. A backup that fails stops the repair (it was
  written to a drive-relative path on Windows). A promoted primary is written into the pool folder,
  and a corrupt copy is replaced through a temp rather than deleted first.
- `delete-pool` picked the first pool whose name matched, and deleted every pool's info file on the
  disk. An ambiguous name is refused, and only that pool's info files go. Creating a pool no longer
  overwrites another pool's info file.
- Remove-drive never matched a drive (a name was compared with a path). Behind that, it moved only
  top-level files, could put both copies on one disk, and wiped the disk when not moving data. It now
  moves every file, keeps copies on different disks, and detaches the drive only when no file has its
  only copy there.
- Copies made before a source is deleted are flushed and size-checked first. A whole-pool walk failed
  at the pool root, so whole-pool integrity checks and repairs found nothing; it works now.
- A cloud member's folder rename checks the copy's length before deleting the source.

**Found on the way: one hung mount on the host stopped every pool from mounting.** Discovery asks
every drive whether it is ready, which is a statfs, and a stalled gvfs session on the test machine
never answered it. `dbmount mount` waited for good before serving anything, with nothing in its
output. Each probe now has three seconds, and a drive that does not answer is skipped and logged.

### Changed: a close no longer waits for the disk (POSIX), and the journal is durable on two mirrors

**A close returns at once** (`write.closeIsDurable`, now `false` by default). Making every close
durable meant one flush and one rename per copy, in series, before the application could open its
next file. A copy tool writing small files spent nearly all its time waiting on disk barriers one at a
time. Now a pool of publishers takes closed files the moment it is free, flushes each copy and then
renames it, and overlapping flushes share journal commits in the filesystem. The cost is POSIX's
bargain and nothing more: a power cut within about a second of a close loses that file's new content,
leaving the previous version (or no file for a new one), never a torn one. An fsync is durable at once,
as before. `closeIsDurable: true` restores the old behaviour. A closed file still waiting for its
publish is settled before anything else touches it (open, delete, rename, restore, snapshot, new
times), so it is never mistaken for a file being written for the first time.

**Renames into one folder share their folder flush.** A flush covers every change made in the folder
before it started, so writers arriving while one runs share the next. Without that, the folder flushes
added for durable renames halved small-file throughput.

**Journal appends are durable on two mirrors.** The rest receive every line behind, in order, without
the caller waiting. One slow disk in a pool of fast ones no longer sets the cost of every create,
rename and delete. Mirrors are caught up before any of them is read or rewritten, so a late line can
never land after a compaction. Two durable mirrors survive the loss of any one disk; losing the two
that took an intent before the others caught up loses that intent. With two disks or fewer, nothing
changes: every mirror is the quorum.

**Measured** with `EngineHotPathBenchmarks.SmallFiles_CreateWriteClose` (4 KiB files,
duplication 2, two members on one NVMe drive, btrfs), before the host became heavily loaded:

| | 1 writer | 16 writers |
| --- | ---: | ---: |
| Durable close, before | 216 files/s | 1,072 files/s |
| POSIX close: closes returned | 556 files/s | 1,578 files/s |
| POSIX close: durable on both disks | 554 files/s | 1,095 files/s |
| POSIX close, folder flushes shared: durable | 588 files/s | 1,288 files/s |

Without any folder flush at all, 16 writers reach about 2,050 durable files/s. That gap is the price of
renames that survive a power cut.

**Found on the way: saving over a snapshotted file failed with duplication 2.** The snapshot store
keeps one copy of the old content; the other copies stayed at the name, so the save truncated them,
one short of the duplication level, and its first write was refused. The other copies now go with the
preserved version and the replacement is a new file at full duplication. It failed the same way before
this change; the snapshot tests all used duplication 1.

**Found on the way: an open could report a just-written file missing.** A publish takes the file off
the staging list before renaming it, and an open in between saw neither name. It asks again under the
path's lease before reporting "not found".

### Added: block indexes — per-shard hashes and Reed-Solomon parity, checked on every read

The whole-file checksums could only tell that a copy had changed, and checking a read against them
meant hashing the whole file first, which is why read checks were off by default. Silent damage on
one copy was served to applications until a scrub found it; damage on every copy was unrecoverable.

**What exists now.** Every copy of a file from `integrity.blockIndexMinSize` (64 KiB) up has a block
index beside it on the same member, under `.drivebenderutility/blocks/`. The data file is never
touched, so a pool stays readable without this. The index holds a hash per shard and Reed-Solomon
parity per stripe of up to 32 shards. Full stripes use 64 KiB shards; short ones (a file's tail, or a
small file) use the smallest power of two that fits them in 32 shards, so parity costs about the
configured share. `integrity.parity` sets the parity shards per stripe: 1, 2, 4, 8 or 16 — about 3,
6, 12, 25 or 50 percent of the file — default 2. The codec is a port of Backblaze's
JavaReedSolomon (MIT), verified byte for byte against the Java original, with AVX2/SSSE3 paths
(6–16 GB/s per core encoding 32+2).

**Reads.** `integrity.verifyReads: blocks`, now the default, checks every shard as it is loaded from a
member; a cache hit costs nothing. A damaged shard sends the read to the next copy. If every copy is
damaged there, each copy's own parity is tried, and only content that matches the recorded hashes is
served. The damaged copies are then repaired in place, under the file's lease, keeping their time. A
read that cannot be repaired fails, never serving wrong bytes. Measured on a 256 MiB file: 3.2–4.6
GB/s checked against 3.0–4.2 GB/s unchecked. Files below the minimum keep the whole-file check, and
a large file not indexed yet is served unchecked and queued.

**Building.** A low-priority indexer indexes a file once its writer is done and it has settled: every
copy is read whole, without holding the file, and the indexes are committed under its lease only if
nothing changed meanwhile. Copies that disagree get no index; one of them is damaged or behind, and
an index built then would enshrine whichever was read. A file that is read and has no index is
queued, and the scrub queues every file, so an existing pool acquires indexes as it is used.

**The invariant.** An index is believed only while it describes the copy: same length, same time,
and the engine has not changed the path since. Every change drops the path's indexes under its write
lease before any reader can see the new bytes, and recovery drops the indexes of every path an
interrupted intent names. This is what makes repair safe: a rewrite at the same length within one
timestamp tick leaves an index that LOOKS current, and repairing from its parity would write the old
content back over an acknowledged write. `Write_GivenARewriteThatKeepsLengthAndTime_…` reproduces
exactly that and fails, serving the old bytes, with the drop disabled.

**Scrub.** Rot on every copy was the end of the line for a copy-against-copy scrub. The scrub now
tries the file's parity first and reports what it rebuilt as repaired.

**Not covered.** Files below the minimum size (whole-file checks only), files not yet indexed, and
damage beyond a stripe's parity on every copy, which is detected and refused, not repaired.

### Resolved: an independent review of the close, journal and block-index changes

The code above was reviewed afresh by someone who had not written it. Each finding is reproduced by a
test that failed before its fix (`BlockAndJournalReviewTests`, `BlockIntegrityTests`).

- **The scrub re-indexed files that already had a current index.** A copy that rotted after it was
  indexed got a new index built from the rot, and the parity that could repair it was thrown away. A
  current index is never replaced now; content that contradicts one is repaired. A full scrub also
  repairs from the block indexes first, so a copy rotted after its whole-file checksum went stale is
  not taken for an edit and propagated. A repair tells the watches, so an index build that read the
  copy before the repair cannot commit.
- **One failing journal mirror failed unrelated operations after they had happened.** A full disk
  raises a plain IOException, which escaped the mirror's background append and poisoned its chain. The
  next compaction threw inside whatever operation had triggered it: a rename was reported as failed
  after it had renamed, leaving a ghost name, and in a pool down to two disks every write was refused.
  A mirror's failure now stays with that mirror, in appends, rewrites and reads.
- **A closed file could drop out of the publish queue.** The publisher decided outside the file's
  lease, so a publish another thread was running and then failed left the file staged and in no queue.
  It decides under the lease now, and a failed publish requeues the file.
- **An old index could outlive its content.** A rename or a publish dropped the target's indexes only
  after the move, so a crash in between left them. They go first now. A lookup racing a drop no longer
  caches what it read, and a path whose index could not be deleted on every member keeps its stale mark.
- **A repair could still be writing after the unmount.** The unmount waits for repairs under way, and a
  repair does nothing once its engine is unmounted.
- **The repair test failed now and then on CI.** It assumed the read would go to the damaged copy,
  but the pool picks the readiest copy, and the intact one sometimes served everything. The test now
  makes the intact copy refuse its first read.

### Closed: a file in use when its disk came back kept the old copy, or mixed two versions

CI caught `Eject_GivenAMemberReturnsWhileIoIsInFlight_…` with a copy that differed from what had been
written: it held, byte for byte, the version from before the disk was pulled. Two defects, both older
than the change they showed up on, and neither visible in the pool's state.

- **The stale copy stayed for good.** The scan a return triggers skips a file that is being written,
  and nothing looked at it again: the healer counts copies, and the stale one counted. Reads could be
  served from it (`Overwrite_GivenTheMemberReturnsWhileTheFileIsBeingWritten_…`).
- **An acknowledged write could be lost.** A file held open across the return took its next write on
  the returned copy too, which lacked the writes made in between. That copy was then a version that
  never existed, with the newest timestamp, so "newest wins" could put it over the good one
  (`Write_GivenAnOpenFileAcrossTheMembersReturn_…`; through the mount, on the old binary, 6 runs of 6:
  `Eject_GivenAFileStaysOpenAcrossTheReturn_…`).

The engine now remembers which member missed a write to which file (`MissedWrites`). Such a copy is
left out of reads, writes and the copy count until it is set aside under `conflicts/` and replaced from
a current one, which happens on the return or, for a file in use, once it is closed. A member that goes
and comes back between two polls is noticed by the writes that missed it. A rename over an existing
file while a member is away is covered too: the replaced file no longer wins there for being newer.

A stale copy that resists is covered as well. One that cannot be set aside moves along with a rename and
goes with a delete, where it used to reappear under the old name
(`Namespace_GivenAStaleCopyThatCannotBeSetAside_…`). A replacement that breaks off on a store without an
atomic rename is removed, or stays known as stale; it used to count as a copy, and being the newest it
overwrote the good one (`Return_GivenReplacingTheStaleCopyBreaksOffHalfWay_…`).

Open: the record is in memory. A copy that missed writes in an EARLIER mount is recognised by its age
alone, by the scan on mount or on return; a file open for writing at that very moment is skipped by it.

### Changed: every file gets a block index, and the repair strength is a slider

Files under 64 KiB had whole-file checksums only: rot was detected and repaired from another copy,
but a file with no other copy (duplication 1, or a disk lost) could not be restored. Every file with
content is now indexed by default (`integrity.blockIndexMinSize` 1), so even a single small copy is
rebuilt from its own parity (`Read_GivenASmallFileWithNoOtherCopyThatRotted_…`, 1 byte to 60 KB).
The price is one small index file per file and the indexer reading each new file once: on 4 KiB
files, sustained durable throughput fell from about 590 to about 425 files/s with one writer
(measured on a loaded host). Pools of many tiny files can raise the minimum.

The dashboard's Settings has sliders for `integrity.parity` and `integrity.blockIndexMinSize`, each
saying what the position costs and buys, and both now follow a live reload: indexes built from then
on use the new strength, and existing ones keep the parity they record.

### Open: a lost disk's copies are not restored until it returns or the pool is mounted again

Found while writing the questions of the dashboard (PRD § 6.13.1). The healer looks for missing copies at a
mount, when a member returns, when settings are applied and on request, but not when a member is lost. Measured with
three disks, 2 copies and 1000 files: 30 s after one disk had gone, all 1000 still had one copy and no repair
was pending; requested, it restored all of them. README says that the pool heals itself back in this case.
Until that is decided (copying at once would also answer a cable that was loose for a moment with hours of
copying), `dbmount pool health <pool> --fix` or a new mount starts the repair.

### Open: raising the number of copies makes files unwritable until the healer has reached them

Found while looking at the overview. A pool of two connected disks went from 1 to 2 copies while unmounted. Right
after the mount, overwriting 40 files that still had one copy failed 40 times with an I/O error: "Only 1 of the
required 2 copies of '…' are reachable — refusing to acknowledge (minCopiesBeforeAck)". 20 s later, after the healer
had made the second copies, all 40 could be written. On a large pool that takes hours. Not looked into further: whether
the write should make the missing copy itself, and what a file holds after such a failed overwrite.

### Resolved: a program that reserves room for a file first had it written in single bytes (Linux)

`File.WriteAllBytes` of .NET, and everything else that calls `posix_fallocate`, asks the pool to reserve the size. The
pool answered that it cannot, and glibc then wrote one byte into every 4 KiB, each of them an operation on every copy.
The pool takes the room on every copy now, or refuses for lack of space (`FR-RESERVE-ROOM`, `ReserveRoomTests`,
`Fallocate_…`). Members that cannot reserve (FAT, remote ones) still get the single bytes. Holes inside a file count as
growth: they are held against `reserveBytes`, and a refusal on one copy makes them holes again on the others.

### Resolved: no symbolic links in a pool on Linux

`ln -s` was refused, so a git checkout lost its links and package managers and build trees failed. Links are kept as
small files that every kind of member can hold (`FR-SYMLINK`, `SymbolicLinkTests`, `LinuxFileSystemEndToEndTests`).

### Open: no hard links and no extended attributes in a pool on Linux

`ln a b` answers `EPERM` and `setfattr` "not supported". Hard links need one identity for two names where the engine
knows a file by its path (handles, caches, journal, repair). Extended attributes need callbacks that the library
LTRData.FuseDotNet 1.0.0.14 declares but leaves empty.

### Resolved: a rising response time was not part of a disk's trend

`FR-UI-TREND` also asks for it, but the history had no operations per response time class. It keeps them since the
analysis view, so a median that rises by two classes makes a disk "gets worse" in the overview and among the alarms
(`Trend_GivenASlowerWeek_…`). It takes two weeks of use with the new version until the first answer.

### Resolved: the health check ignored a folder's own duplication level

It compared every file with the level of the pool. With 2 copies for the pool, 1 for one folder and 3 for another, five
whole files in the first folder were reported as having too few copies, and a file of the third folder that had lost
one of its three copies was not. The offline restore made copies by the same rule. Both now ask for the level of the
file's folder, as the engine and the copy count of the overview do
(`RestorePool_GivenFoldersWithTheirOwnLevel_WhenRestored_ThenEachGetsWhatItAsksFor`).
Replacing and removing a member still check with the pool's level whether enough copies would remain.

### Resolved: one drive that stopped answering froze the dashboard for every pool

Reproduced with a pool that has a member on a mount whose process is stopped (`SIGSTOP`): the frames
stood still for as long as it hung, and saving a setting of that pool never returned. The sampler that
builds the frames walked the drives itself, and a save read and wrote every member directly.

- **The manager gives up on a silent drive** after 3 s (10 s for a remote) and does not ask it again
  until that call is back (`PatientHostEnvironment`, `PatientRemoteResolver`). Creating, extending,
  recovering and deleting a pool still wait: cutting them off would leave them half done.
- **The drive walk runs beside the sampler**, which takes its latest result. Settings, roles and limits
  come from the registry, so a saved value is in the next frame and finding a pool needs no drive.
- **Drives are asked for readiness all at once.** Each hung mount used to cost 3 s on each walk, and its
  type was asked for outside that limit.
- **One slow remote held up every other**: they were opened under one lock. Each has its own now.
- **Statistics are published by a loop of their own.** They came from the background pump, which stands
  still while a reload flushes or a drain copies a large file.
- **The page says what stands still**: "not answering, last seen 12 s ago" with the last known space,
  "statistics from 12 s ago", and "no update for 7 s" on a connection that is open but silent.
- **A member row kept a stale fill level** until some text near it changed, and was then rebuilt together
  with every button, losing the focus or a click under way. Rows and buttons now stay and are updated.
- **On Windows a save could fail on a reader**: `ReplaceFile` needs every reader to share deletion (from
  its documentation, not seen failing).

`HangingDriveEndToEndTests` fails on the old binary and passes now; `HangingDriveTests` covers the parts.

**The reported disconnect while saving was not reproduced** on Linux: eight saves on an idle mounted pool,
four under writes, and 90 s of the UI fuzzer dropped no stream. The Dokan cause above stays the only one
found.

**Not covered.** Mounting a pool still waits for its members, so a mount started while one hangs does not
come up until it answers.

### Resolved (found by CI on Windows): saving deeply nested JSON in the settings did nothing

The UI fuzzer (seed 2313779) typed ten thousand nested arrays into the advanced editor and pressed Save.
The browser reads such a document but overflows its stack writing it back, so the script died: no message,
and a dialog that did not react. The editor now sends the text as typed, once it is known to be JSON, and
the daemon's answer (at most 64 levels) appears in the dialog. `Settings_GivenJsonNestedTooDeeply` fails
on the old page with the Chromium that CI uses; newer ones no longer overflow.

### Resolved (found by CI on Windows): the test for placement on identical disks depended on the machine

`MeasuredVolumeIO` took a clock but timed its operations on the machine's own. One hiccup of a busy runner
made a member slow for the second a measurement counts, longer than the whole test: 3 / 17. A 20 ms pause
put into one flush reproduced it (2 / 18). Operations are timed on the clock that was passed in, and the
test uses one that stands still. How a pool in use places files has not changed.

### Resolved: 47 end-to-end scenarios ran on one system only, or on none (#145)

- Free space and size of a pool were not checked on Linux because `DriveInfo` was said to report the disk behind a
  FUSE mount. It reports the pool; the four scenarios run there now. The disk behind it may book what was written
  late (btrfs), so the cost of a second copy is asked for after a `sync`.
- Members that fail or refuse writes existed on Linux only, by permission bits. On Windows an access rule does it.
  `SuiteRulesTests` checks the fault itself, without a pool.
- The hanging drive is a stopped mount process on both systems now, and a fast tier takes files however full the
  disk of the CI machine is.
- Scenarios that need a second disk get two small volumes the suite mounts itself, in CI or with `DBE2E_VOLUMES=1`.
- What is left says why in its description (`Only on …`, `By hand: …`), and `SuiteRulesTests` fails without it.

### Resolved (found by CI on Windows): the log did not say why the pool refused an operation

On Linux every error that is not an ordinary answer goes into the log with its reason. The adapters for WinFsp and
Dokan only translated it: with too few copies reachable a user saw "The device is not ready", and the log did not
say that `minCopiesBeforeAck` was the reason. All three adapters use `PoolFsException.LogFault` now.

### Resolved (found by CI on Windows): a storage made read-only for a test still let files be renamed

Git Bash, which starts the suite there, switches on `SeBackupPrivilege` and `SeRestorePrivilege`, and all it starts
inherits them. They pass every access rule when a file is listed, renamed or deleted, not when it is read or
written. The suite gives them up before the first test, for the mount processes too.

### Open: on Linux no end-to-end scenario has a member that stays present and fails

Without root only the member's folder can be closed. Its marker cannot be seen then either, and the pool takes the
member for unplugged within a second. Closing the files instead changes the mode the pool shows for them, so the
kernel refuses the user before the pool is asked. On Windows the member stays present. On Linux it would take a
device that returns errors (`dm-error`), as root.

### Resolved: a file restored with its old time was accepted as edited on every scrub
When a file was replaced behind the pool's back by a version with an older time (a restored backup, `cp -p`),
the scrub accepted it, but the new checksum never reached the disk: saving merges with the file there, and the
entry with the newer time won, which was the outdated one. So each scrub reported the edit again, and the file
had no valid checksum by which rot could be told from an edit. What an instance records now wins as long as the
entry it replaced is still the one on disk. A test found it on 2027-01-01, the date it had used for "later than
now"; the other tests with such a date use 2099.

### Open (seen once by CI on Windows): a copy on a returned disk did not converge within two minutes

`Eject_GivenAMemberReturnsWhileIoIsInFlight` failed once on commit `cb32a07`, which has the repair of the
stale copy above: the copy of `churn3.bin` on the returned member still differed from the file after two
minutes. It passed in the CI runs after that and on Linux; the cause is not known.

### Resolved: stopping the boot service on Linux killed the pool instead of unmounting it

`systemctl stop`, and so every shutdown, sends SIGTERM, which the .NET runtime answers by ending the process.
Nothing was flushed, and the target stayed behind as a dead mount ("Transport endpoint is not connected").
The package test did not see it, as `mountpoint -q` says no to a dead mount as well. SIGTERM now unmounts and
flushes like `dbmount unmount`. Where somebody has a file open the mount is detached, and after five seconds
what is there is written and the process ends. The tests ask `/proc/mounts`.

### Resolved: a pool could be mounted twice on Linux, by root and by a user

The lock against two engines over the same disks lay in the folder of the registry, and root and every user
have one of their own. A pool the boot service had mounted could be mounted again, repaired or purged from a
user's dashboard. The lock is now a name of the whole machine as well (an abstract socket).

### Resolved: a user's pools were gone from the dashboard once root had set up a boot service

`/etc/drivebenderutility` was taken for everybody's registry as soon as it existed, also by users who cannot
write it, and the first boot service creates it. A user with pools of their own now keeps them.

### Resolved: a pool mounted at a path with a blank was never registered (Linux)

`/proc/mounts` writes a blank as `\040`, and the path was compared as it stands there. Such a pool worked, but
`dbmount status`, `unmount` and the dashboard did not know it.

### Open: a pool with default settings does not mount on a machine with less than 8 GB of memory

The read cache has 4 GiB by default, and all caches together may have half of the memory. Below that the mount
ends with "over-commit the 'cacheHost.maxTotal' ceiling". Setting a smaller cache helps.

### Open: a purge from the dashboard shows no progress

`/api/pool/purge` wraps the ticket of its job once too often, so the page takes the purge for finished at once
and shows neither its progress nor its failure. Read in the code, not repaired.

### Open: a restore with `sudo` while the pool is not mounted makes root's copies (Linux)

`--owner` belongs to the mount. `sudo dbmount pool-restore` on a pool that is not mounted writes the missing
copies as root. The pool shows them as the user's all the same; on the disk they are root's until the file is
written again. Read in the code, not repaired.
