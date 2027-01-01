# CI/CD Pipeline — DriveBenderUtility

> Everything in this folder is the automated pipeline. Workflows live here, scripts live in `scripts/`.

## Files

| File            | Trigger                                                        | Purpose                                       |
|-----------------|----------------------------------------------------------------|-----------------------------------------------|
| `ci.yml`        | pull request to `main`, `workflow_call`, dispatch, weekly cron | Build, tests, end-to-end drivers, benchmark   |
| `release.yml`   | tag push `v*`                                                   | GitHub Release (Console + App zips)           |
| `nightly.yml`   | CI success on `main`                                            | `nightly-YYYYMMDD` + GFS prune                |
| `_build.yml`    | `workflow_call` (internal)                                      | Publish + zip the shipped artifacts           |
| `scripts/*`     | invoked by workflows                                            | version, changelog, prune, matrix, annotations |

## What `ci.yml` runs

| Job            | Runner           | What it covers                                                     |
|----------------|------------------|--------------------------------------------------------------------|
| `test`         | `windows-latest` | Build and unit tests                                                |
| `e2e-windows`  | `windows-latest` | End-to-end against the WinFsp driver and the UI                     |
| `e2e-linux`    | `ubuntu-latest`  | End-to-end against the FUSE driver and the UI                       |
| `e2e-matrix`   | `ubuntu-latest`  | Collates both end-to-end legs and publishes `docs/EndToEndCoverage.md` |
| `benchmark`    | `windows-latest` | Performance run publishing `docs/Performance.md`                     |

The benchmark does not gate a pull request. It is far too heavy for that, and a number nobody
regenerates is worse than no number, so it runs on the weekly cron or on an explicit dispatch.

## Where each target framework goes

The applications — the app, `dbmount`, the engine and backends behind them, and their test suites —
are `net11.0` (`net11.0-windows` for the Windows mount). `DriveBender.Console` builds for `net481`
and `net11.0`, and the unit test assembly beside it for `net481`. `DriveBender.Core` stays
`netstandard2.0;net47`.

The one NuGet package, `Hawkynt.CloudStorage`, targets every runtime its cloud SDKs still reach:
`net11.0` down to `net5.0`, `netcoreapp3.1`, `netstandard2.1`, `netstandard2.0` and `net47`
(FrameworkExtensions.Backports fills in what the older ones lack; .NET Framework 3.5 to 4.5 are out
because the AWS, SSH.NET, FluentFTP and Google SDKs need 4.6.2 at the least). Its suite,
`Hawkynt.CloudStorage.Tests`, runs on `net11.0` and `net10.0` on every runner and on `net481` on
Windows.

Publishing framework-dependent `net481` output needs the .NET Framework targeting pack, which exists
only on Windows runners, so the Console artifact is built there. The driver work is not
Windows-only: the pool mounts through WinFsp on Windows and FUSE on Linux, and both are exercised
end to end on their own runners.

## Release artifacts

| Artifact                                    | Produced by       | Runtime requirement           |
|---------------------------------------------|-------------------|-------------------------------|
| `DriveBender-Console-win-<version>.zip`     | release + nightly | .NET Framework 4.8.1          |
| `DriveBender-App-win-<version>.zip`         | release + nightly | .NET 11 desktop runtime       |
| `DriveBender-Console-<rid>-<version>.tar.gz` | release + nightly | none                         |
| `DriveBender-App-<rid>-<version>.tar.gz`    | release + nightly | none; fuse3 to mount, WebKitGTK 4.1 for the window |

`<rid>` is `linux-x64` or `linux-arm64`. The Linux packages bring .NET along, as no distribution ships
.NET 11 yet. `package-linux.sh` builds them and `test-linux-package.sh` uses them: it installs the boot
service, mounts a pool and reads and writes it as a normal user, on every pull request and before every
nightly and release.

Versions come from files rather than git tags: `scripts/version.pl` derives them from the commit
count, so a checkout at any commit knows its own version without needing the tags fetched.
