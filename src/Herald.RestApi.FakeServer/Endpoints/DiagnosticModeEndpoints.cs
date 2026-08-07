using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Herald.RestApi.FakeServer.Endpoints;

// 2026-05-23: dashboard-push — added by Richard during the OSS Dashboard
// build-push. The OSS SPA's LiveViewPage.onSimulationToggle PUTs to
// /api/pipeline/{name}/diagnosticMode { enabled, customLevelWeight?,
// speed?, jitter? }. Prior to this commit FakeServer had no handler;
// the Toolbar's Simulate pill flipped optimistically but the round-trip
// never landed and useStreamingStore.settleSimulating() never resolved.
//
// Per OSS scope rules (project_oss_dashboard_scope_rules, 2026-05-23):
// the PUT routes through FakeServer to the "secondary data port" in
// Herald.OSS. Full plumbing through to pipeline/sink health is a
// follow-up; this endpoint is a stub that accepts + 200s + structured
// logs so the SPA path resolves cleanly. The synthetic feed continues
// to emit at its base cadence — the stub does NOT yet modulate rate.
/// <summary>
/// Maps <c>PUT /api/pipeline/{name}/diagnosticMode</c> — accepts the
/// SPA's simulator toggle + tuning hints and returns 200. Future work
/// flows the hints into <c>SyntheticLogFeed</c> (rate boost, jitter, custom
/// level weight) so the operator sees a visible change when toggling.
/// </summary>
internal static class DiagnosticModeEndpoints
{
    internal static IEndpointRouteBuilder MapDiagnosticModeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPut("/api/pipeline/{name}/diagnosticMode", (
            string name,
            DiagnosticModeRequest body,
            ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger("DiagnosticModeEndpoints");
            logger.LogInformation(
                "diagnosticMode PUT — pipeline={Pipeline} enabled={Enabled} speed={Speed} jitter={Jitter} customLevelWeight={CustomLevelWeight}",
                name,
                body.Enabled,
                body.Speed,
                body.Jitter,
                body.CustomLevelWeight);
            return Results.Ok(new
            {
                pipeline = name,
                enabled = body.Enabled,
                speed = body.Speed,
                jitter = body.Jitter,
                customLevelWeight = body.CustomLevelWeight,
            });
        }).WithTags("DiagnosticMode");

        return app;
    }
}

/// <summary>
/// Body shape for the SPA's simulator toggle. Matches the Vue side's
/// <c>setPipelineDiagnosticMode</c> in <c>usePipelineAdminApi.ts</c>.
/// All three tuning fields are optional — when absent the server keeps
/// whatever the current values are.
/// </summary>
internal sealed record DiagnosticModeRequest(
    bool Enabled,
    double? Speed,
    double? Jitter,
    int? CustomLevelWeight);
