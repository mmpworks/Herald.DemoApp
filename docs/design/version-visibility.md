# Version visibility + update availability

**Status:** accepted, implemented v1
**Date:** 2026-08-01
**Scope:** `Herald.DemoApp` (the `herald-demo` global tool) and the `Herald.RestApi.FakeServer` library it hosts.

## Problem

A user installs `Herald.DemoApp` once and runs it for months. Nothing in the tool tells them
which Herald.OSS they are watching, and nothing tells them a newer one exists. A dotnet global
tool cannot update itself, so "allow for an update" means: **detect** a newer published version
and **surface the exact command** the user runs, copy-friendly.

## Decision

Add a small `VersionAdvisor` service that reports the running versions and, when the public
NuGet index is reachable, the latest published versions of `Herald.OSS` and `Herald.DemoApp`.
It is consumed in two places in v1:

1. **Console banner** at startup - one version line, printed immediately; an update line printed
   later only when an update actually exists.
2. **`GET /api/system/version`** - the machine-readable envelope, for the SPA and for scripts.

## Where the version shows

| Surface | v1 | Notes |
|---|---|---|
| Console banner | yes | `Herald.OSS 0.12.11  -  Herald.DemoApp 0.12.11`, then an optional second line with the update command. |
| `GET /api/system/update-check` | yes | Full envelope (below). Reads the cached advisor result. **Not** `/api/system/version` - that route belongs to the Contracts' `ISystemApi` surface and is conformance-tested; shadowing it collides at routing time. |
| SPA badge | **deferred** | The Live Viewer SPA is not source in this repo - it is a prebuilt JSX tree in the sibling Herald umbrella (`Modules/Dashboard/ClaudeDesign/Live Viewer`), pulled in at pack time by `samples/DemoApp/spa-payload.props`. Editing it from here would edit another repo. The endpoint is live and shaped for a footer badge; whoever owns that SPA adds the badge with one `fetch`. |

## Running-version source

Read, never hardcoded:

- **Herald.OSS** - `MMP.Herald.HeraldVersion.Version`, which reads the loaded Herald.OSS
  assembly's `AssemblyInformationalVersion`. This is the version actually in the process, so a
  local dev build binding the sibling project reports the sibling's version, not a stale pin.
- **Herald.DemoApp** - the entry assembly's `AssemblyInformationalVersion`. Falls back to the
  FakeServer assembly when there is no entry assembly (test hosts).

## Update-availability rules

The envelope reports **both** packages independently and classifies each delta:

```json
{
  "product": "Herald.DemoApp",
  "updateAvailable": true,
  "updateCommand": "dotnet tool update -g Herald.DemoApp",
  "packages": [
    { "package": "Herald.OSS",     "current": "0.12.11", "latest": "0.12.12", "updateAvailable": true, "delta": "patch", "feedReachable": true },
    { "package": "Herald.DemoApp", "current": "0.12.11", "latest": "0.12.12", "updateAvailable": true, "delta": "patch", "feedReachable": true }
  ]
}
```

`packages` is a list, not a map: the host JSON options camel-case dictionary *keys*, which
would put `herald.OSS` on the wire and make the package id useless as a lookup. Each entry
carries its own `package` field, and `VersionReport.Find(id)` is the server-side accessor.

- **Any newer version counts as an update.** Steve asked about the patch number; the classifier
  reports `patch` / `minor` / `major` / `none` so the UI can phrase a patch update as safe and a
  major one as worth reading the notes first.
- **Top-level `updateAvailable` mirrors the *tool* package**, because `dotnet tool update` is
  what fixes it. If Herald.OSS ships 0.12.12 but the tool bundling it has not been republished
  yet, the `Herald.OSS` entry's `updateAvailable` is `true` while the top-level flag stays `false`
  - the honest answer, because running the command would get the user nothing.
- **Prerelease posture.** A stable running version only ever sees stable versions as candidates;
  a prerelease running version also considers prereleases. Nobody gets nudged onto a prerelease
  by accident. Comparison follows semver: a prerelease sorts below its release.
- **`delta`** compares the numeric core. A difference that is prerelease-only classifies as
  `patch`.

## Failure posture

Offline demo boxes are normal, so the check is fail-soft by construction:

- **2 s timeout** per feed request (`UpdateCheckOptions.Timeout`).
- **Never blocks startup.** The banner prints the version line synchronously and fires the check
  in the background; the update line appears when (and only when) the check completes with an
  update. The endpoint awaits the same cached task.
- **Cached for the process lifetime.** One fetch per package per process, no polling, no
  background timer.
- **An unreachable feed is not an error.** `feedReachable: false`, `latest` equals `current`,
  `updateAvailable: false`. Nothing is printed to the console - a failed check is not news to a
  user who is offline on purpose. No exception escapes the advisor.
- **Opt-out.** `--no-update-check` (or `FakeServerOptions.UpdateCheck.Enabled = false`) skips the
  network entirely; the version envelope still reports the running versions with
  `feedReachable: false`.

## Privacy posture

The only network call is an unauthenticated `GET` of the public NuGet flat-container index:

```
https://api.nuget.org/v3-flatcontainer/{package-id}/index.json
```

That is the same request `dotnet tool update` itself makes. **No telemetry, no phone-home, no
identifiers.** Nothing about the user, the machine, the tenant, or the pipeline leaves the
process - the request body is empty and the only outbound information is the package id being
asked about, which is a constant. The check is disableable, so an air-gapped run stays silent.

## Shape (AIF seam)

```
Versioning/
  SemanticVersion.cs         parse + semver compare + delta classification (pure)
  VersionReport.cs           VersionDelta, PackageVersionAdvice, VersionReport (records)
  UpdateCheckOptions.cs      enable flag, timeout, package ids, update command
  IVersionAdvisor.cs         Task<VersionReport> GetReportAsync(ct)
  VersionAdvisor.cs          composes running versions + feed lookups; caches for process life
  INuGetVersionFeed.cs       Task<IReadOnlyList<string>?> GetPublishedVersionsAsync(id, ct)
  NuGetFlatContainerFeed.cs  HttpClient implementation; returns null on any failure
  RunningVersions.cs         assembly-informational-version reads
Endpoints/VersionEndpoints.cs
```

The advisor takes no ASP.NET Core dependency - it is a plain service over `INuGetVersionFeed`,
so the Herald Dashboard (`Modules/Dashboard`) can reuse the same shape by registering its own
package descriptors and its own feed. **The dashboard integration is not built here**; the seam
is the public interface pair plus the descriptor list, nothing more.

The functional core (`SemanticVersion`, delta classification, latest-selection) is pure and is
where the tests live. The imperative shell (`NuGetFlatContainerFeed`) is one method wide and is
covered by a fake in tests rather than by hitting the network.

## Alternatives considered

- **Self-update.** Rejected: a global tool cannot replace its own files while running, and
  shelling out to `dotnet tool update` on the user's behalf is a surprising action for a demo
  tool to take. Show the command; let the user run it.
- **Poll periodically.** Rejected: a demo process is short-lived and a background timer buys
  nothing but a second failure mode. One check per process.
- **Check only the tool package.** Rejected: Steve asked to see the Herald.OSS version, and the
  two can legitimately diverge between a core release and the tool repack.
