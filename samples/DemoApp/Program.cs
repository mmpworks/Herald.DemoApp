using System;
using System.Linq;
using Herald.RestApi.FakeServer;

// Herald.DemoApp entry point.
//
// Installed as a global tool the user runs `herald-demo` with no flags and gets
// the full experience: a seeded tenant + pipeline, a live Herald.OSS pipeline
// processing synthetic log events, and the embedded Live Viewer SPA at the URL
// the startup banner prints. Demo mode IS the point of this tool, so it is on by
// default — the win-condition is a zero-flag happy path.
//
// Power-user flags still work and pass straight through to FakeServerHost:
//   --port N            bind a specific port (default: first free 5210-5230)
//   --url <url>         bind a specific URL
//   --spa <path>        serve the SPA from a dev path instead of the embedded copy
//   --no-demo           run API-only (no seed / no synthetic feed / no SPA defaults)
//   --no-update-check   skip the NuGet index read that detects a newer published version
//
// This is the OSS Community tool: single-tenant, no licensing. There is no `--pro`
// path here — the two-tenant gated demo needs the licensing engine, which the
// Community package does not ship.
//
// The embedded SPA is resolved from AppContext.BaseDirectory/spa when --spa is
// absent, so the installed tool needs no on-disk dev tree.

// Persistence anchor for the installed tool. The demo writes its pipeline +
// live-viewer config under a `data/` folder relative to the host content root.
// For a globally-installed tool the default content root is the tool-store
// install directory, which is the wrong place to write: it pollutes the store
// and the data is lost on `dotnet tool update`. Anchor the content root at the
// directory the user invoked `herald-demo` from instead — that is always
// user-writable and matches the intuition that data lands where you ran it.
// Only set when the operator has not already pinned ASPNETCORE_CONTENTROOT, and
// the embedded SPA still resolves from AppContext.BaseDirectory/spa regardless.
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_CONTENTROOT")))
{
    Environment.SetEnvironmentVariable("ASPNETCORE_CONTENTROOT", Environment.CurrentDirectory);
}

var hasNoDemo = args.Any(a => a.Equals("--no-demo", StringComparison.OrdinalIgnoreCase));
var forwarded = args.Where(a => !a.Equals("--no-demo", StringComparison.OrdinalIgnoreCase));

// Inject --demo unless the user explicitly opted out. FakeServerHost.ParseArgs
// reads --demo, so synthesizing it here keeps the host's flag contract intact.
var effectiveArgs = hasNoDemo
    ? forwarded.ToArray()
    : forwarded.Append("--demo").ToArray();

// Community tool: the packed tool scrubs the Herald.RestApi.Contracts.Enterprise*
// assemblies from its publish output, so the Enterprise surface must stay off —
// with it off, no code path loads those assemblies and the tool runs clean.
await FakeServerHost.RunAsync(effectiveArgs, opts => opts.EnableEnterpriseSurface = false)
    .ConfigureAwait(false);
