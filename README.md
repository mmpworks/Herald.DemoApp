# Herald.RestApi.FakeServer

An in-memory, no-auth REST API server that satisfies the Herald management API
contract end-to-end. Use it as a target for Dashboard development, a marketing
demo backend, and a reference implementation when porting customer Hosts to
the `Herald.RestApi.*` contract surface.

## What this package is

`Herald.RestApi.FakeServer` composes the existing in-memory doubles from
`Herald.RestApi.Contracts.Testing` + `Herald.RestApi.Contracts.Enterprise.Testing`
with the ASP.NET Core host + SSE buffer from `Herald.RestApi.Host`, and layers
the OSS Phase 1 endpoints introduced by
[`OSS-INSTALL-EXPERIENCE-PLAN.md` section 5][plan]:

- `GET /api/sinks?include=loaded,advertised` — sink catalog (what kinds exist) the CatalogRail consumes
- `GET /api/tenants/{tenantId}/pipelines/{pipelineId}/sinks` — configured sink instances (what is attached) the SinksLane consumes
- `GET /api/pipeline/catalog` — flat list of registered + advertised kinds
- `GET /api/system/edition-capabilities` — render-gate envelope the Dashboard reads on mount
- `PUT /api/tenants/{tenantId}/pipelines/{pipelineId}/draft` — stage a per-pipeline edit
- `GET /api/tenants/{tenantId}/pipelines/{pipelineId}/draft` — read the staged edit
- `POST /api/pipeline/{name}/publish` — apply the staged edit (Max M6 / Nancy C6)
- `GET /api/logs/stream` — SSE log-feed alias resolving to the demo tenant

It also satisfies the full Conformance suite from
`Herald.RestApi.Contracts.Conformance` + `Herald.RestApi.Contracts.Enterprise.Conformance`:
**75 inherited tests across 9 abstract base classes**, plus fake-specific tests
for the seed bundle, the synthetic SSE feed cadence, and the demo-flag flow.

[plan]: https://github.com/mmpworks/Herald/blob/main/Herald/wiki/OSS-INSTALL-EXPERIENCE-PLAN.md

## What this package is not

- **Not a database.** Everything lives in `ConcurrentDictionary` / `ImmutableList`.
  Restarting the host returns to the seed state.
- **Not authenticated.** Demo mode injects a static admin principal so the
  Dashboard exercises the full surface without minting JWTs. Production hosts
  never load this package.
- **Not a production server.** Use `Herald.RestApi.Host` (the reference Host) or
  a customer-built composition for anything beyond demo / dev work.

## Install

The package is not on NuGet.org yet — it ships as a `ProjectReference` against
the sibling `Herald.RestApi.FakeServer` repository. Once the alpha packages
publish, the install becomes:

```bash
dotnet add package Herald.RestApi.FakeServer
```

## One-line consumer

`samples/DemoApp/Program.cs`:

```csharp
using Herald.RestApi.FakeServer;

await FakeServerHost.RunAsync(args);
```

Run it:

```bash
dotnet run --project samples/DemoApp -- --demo
```

That command boots the server with:

- One seeded tenant (`acme`)
- One seeded pipeline (`default`, console sink + memory buffer + info-level minimum)
- A small loaded sink catalog (`herald.console`, `herald.text-file`, `herald.json-file`, `herald.otlp`)
- One advertised sink (`MMP.Herald.Sinks.Datadog`) for the install-dialog flow
- A synthetic SSE log feed emitting realistic events at 1-10 events/sec
- No authentication — every request gets an admin principal
- A startup banner naming the demo mode and what it disabled

Pass `--url http://localhost:5111` to override the bind address. The default
Kestrel binding comes from `ASPNETCORE_URLS` or the SDK defaults.

## Custom composition

If you want demo conveniences without the full bundle, register the services
directly:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeraldFakeServer(opts =>
{
    opts.EnableDemoMode = true;
    opts.Demo.EnableSyntheticLogFeed = false;
    opts.Demo.SeedTenantId = new TenantId("contoso");
});

var app = builder.Build();
app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
app.MapHeraldFakeServer();
await app.RunAsync();
```

## Dashboard dev loop

Glenn's Dashboard port targets this fake during Phase 1:

1. `dotnet run --project samples/DemoApp -- --demo --url http://localhost:5210`
2. In the Dashboard project: point `VITE_API_BASE=http://localhost:5210` and `npm run dev`
3. Operator opens the Dashboard, the CatalogRail renders against
   `GET /api/sinks?include=loaded,advertised`, the Live View renders against
   `GET /api/logs/stream`, every pipeline edit round-trips through the
   draft + publish endpoints.

The fake stays in lockstep with the contract — if a Dashboard request shape
breaks against the fake, it breaks against the real Host too.

## Running the Conformance suite

```bash
dotnet test tests/Herald.RestApi.FakeServer.Tests
```

Expected pass count:

| Suite | Count |
|---|---|
| `PipelineAdminApiConformanceTests` | 24 |
| `TenantAdminApiConformanceTests` | 7 |
| `ComponentsApiConformanceTests` | 4 |
| `SystemApiConformanceTests` | 10 |
| `AuthContextConformanceTests` | 8 |
| `EventStreamApiConformanceTests` | 4 |
| `AuditQueryApiConformanceTests` | 8 |
| `GateAdminApiConformanceTests` | 4 |
| `PolicyAdminApiConformanceTests` | 6 |
| **Conformance total** | **75** |
| Fake-specific (args, seeds, synthetic feed, endpoints) | ~22 |
| **Grand total** | **~97** |

## Repository layout

```
Herald.RestApi.FakeServer/
├── src/
│   └── Herald.RestApi.FakeServer/
│       ├── FakeServerHost.cs               // one-line entry + flag parser
│       ├── FakeServerHostExtensions.cs     // AddHeraldFakeServer + MapHeraldFakeServer
│       ├── FakeServerOptions.cs            // top-level options
│       ├── Demo/                           // demo principal + options
│       ├── Seeds/                          // DemoSeeder + default config JSON
│       ├── Sse/                            // SyntheticLogFeed background service
│       ├── Storage/                        // SinkCatalog, PipelineDraftStore, EditionCapabilities
│       └── Endpoints/                      // sink catalog, edition caps, publish, log-stream alias
├── tests/
│   └── Herald.RestApi.FakeServer.Tests/
│       ├── Conformance/                    // 9 derived classes inheriting Conformance suites
│       ├── Demo/                           // args + seed + synthetic-feed tests
│       ├── Fixtures/                       // FakeServerFactory (WebApplicationFactory wrapper)
│       └── EndpointSmokeTests.cs           // end-to-end smoke against the new endpoints
├── samples/
│   └── DemoApp/                            // three-line consumer program
├── README.md
├── LICENSE                                 // Apache 2.0
├── Directory.Build.props
├── Directory.Packages.props
└── Herald.RestApi.FakeServer.slnx
```

## License

Apache 2.0. See `LICENSE`.

Copyright (c) 2026 MMPWorks LLC.
