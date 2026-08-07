using System;
using System.IO;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Host;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// Pins the single-tenant invariant for the DemoApp: the tenant the live
/// Herald.OSS pipeline runs on, the tenant the JSX SPA publishes to, and the
/// tenant the JSON Pipeline tab reads back MUST all be the same string.
/// </summary>
/// <remarks>
/// <para>
/// The DemoApp is single-tenant. <see cref="LivePipelineHost"/> reads the seed
/// bootstrap for <c>DemoOptions.SeedTenantId</c>, and
/// <see cref="PipelineRebuildCoordinator"/> rebuilds the live pipeline ONLY when
/// a mutation targets that same tenant. If the SPA publishes to a different
/// tenant, the coordinator skips the rebuild and the operator's edit never
/// reaches the live runtime; and the JSON tab, if pointed at yet another tenant,
/// shows stale config. That three-way split was a real bug.
/// </para>
/// <para>
/// These tests assert the C# side (the live-pipeline tenant) against the literal
/// defaults hardcoded in the JSX SPA files, so any future edit that re-splits the
/// tenant across surfaces fails here instead of in the operator's face.
/// </para>
/// </remarks>
public sealed class TenantUnificationTests
{
    private static readonly JsonSerializerOptions Json = HeraldJson.CreateOptions();

    private static string SpaRoot =>
        Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "..",
            "herald", "Modules", "Dashboard", "ClaudeDesign", "Live Viewer"));

    private static FakeServerFactory CreateDemoFactory() =>
        new(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });

    [Fact]
    public void LivePipelineTenant_equals_SpaPublishTenant_equals_JsonTabTenant()
    {
        var liveTenant = new DemoOptions().SeedTenantId.Value;
        liveTenant.Should().Be("acme", because:
            "the live pipeline, persisted config, and SSE/conformance tests are all bound to 'acme'");

        var pipelineApi = ReadSpaFile("pipeline", "pipeline-api.jsx");
        var spaDefaultTenant = ExtractJsStringAssignment(pipelineApi, "_defaultTenant");
        spaDefaultTenant.Should().Be(liveTenant, because:
            "the SPA must publish to the same tenant the live pipeline runs on, " +
            "or PipelineRebuildCoordinator skips the rebuild");

        var pipelineApp = ReadSpaFile("pipeline", "pipeline-app.jsx");
        pipelineApp.Should().Contain("publishPipeline(\"" + liveTenant + "\"", because:
            "the Publish button targets the live tenant explicitly");

        var jsonTab = ReadSpaFile("pipeline-json", "Pipeline JSON.html");
        var jsonTabDefault = ExtractJsParamDefault(jsonTab, "tenant");
        jsonTabDefault.Should().Be(liveTenant, because:
            "opening the JSON tab with no params must address the live tenant, not a mirror");
    }

    [Fact]
    public void DashboardShell_propagates_active_tenant_to_child_tabs()
    {
        var shell = ReadSpaFile("Dashboard.html");
        var shellDefault = ExtractJsParamDefault(shell, "tenant");
        shellDefault.Should().Be(new DemoOptions().SeedTenantId.Value);
        shell.Should().Contain("withScope", because:
            "the shell must append the active scope to each child iframe src");
        shell.Should().Contain("el.src = withScope(meta.src)", because:
            "every mounted tab inherits the shell's scope");
    }

    [Fact]
    public async Task Publish_to_LiveTenant_reaches_the_persisted_config()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();
        var tenant = new DemoOptions().SeedTenantId.Value;

        var newConfig =
            "{\"name\":\"default\",\"buffer\":{\"kind\":\"memory\",\"capacity\":1024}," +
            "\"sinks\":[{\"kind\":\"herald.console\",\"name\":\"console\"}],\"filters\":[]," +
            "\"levels\":[\"Fatal\",\"Error\",\"Warning\",\"Information\",\"Debug\",\"Verbose\",\"Charles\"]," +
            "\"minimumLevel\":\"Verbose\",\"categories\":[\"order-service\",\"auth\",\"billing\",\"health-check\"]," +
            "\"enrichers\":[\"enricher.host-id\",\"enricher.request-id\",\"enricher.tenant-tag\"]," +
            "\"loggers\":[{\"kind\":\"fanOut\",\"name\":\"Fan-Out (Sinks)\",\"enabled\":false}]}";

        var draft = await client.PutAsync(
            "/api/tenants/" + tenant + "/pipelines/default/draft",
            JsonContent.Create(new { configJson = newConfig }, options: Json));
        draft.IsSuccessStatusCode.Should().BeTrue();

        var publish = await client.PostAsync(
            "/api/pipeline/default/publish",
            JsonContent.Create(new { tenantId = tenant }, options: Json));
        publish.IsSuccessStatusCode.Should().BeTrue();

        var live = await client.GetAsync("/api/tenants/" + tenant + "/pipelines/default");
        var summary = await live.Content.ReadFromJsonAsync<JsonElement>(Json);
        var cfg = JsonDocument.Parse(summary.GetProperty("configJson").GetString()!);
        var loggerKinds = cfg.RootElement.GetProperty("loggers").EnumerateArray()
            .Select(l => l.GetProperty("kind").GetString()).ToArray();
        loggerKinds.Should().ContainSingle().Which.Should().Be("fanOut");
        loggerKinds.Should().NotContain("flightRecorder");
    }

    private static string ReadSpaFile(params string[] segments)
    {
        var path = Path.Combine(new[] { SpaRoot }.Concat(segments).ToArray());
        File.Exists(path).Should().BeTrue(because: "SPA file must exist at " + path);
        return File.ReadAllText(path);
    }

    private static string ExtractJsStringAssignment(string source, string name)
    {
        var marker = "var " + name + " = \"";
        var start = source.IndexOf(marker, StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, because: "'" + name + "' assignment must be present");
        start += marker.Length;
        var end = source.IndexOf('"', start);
        return source.Substring(start, end - start);
    }

    private static string ExtractJsParamDefault(string source, string paramName)
    {
        // Match the param read regardless of the URLSearchParams var name
        // (the shell uses `p`, the JSON tab uses `params`).
        var marker = ".get(\"" + paramName + "\")";
        var idx = source.IndexOf(marker, StringComparison.Ordinal);
        idx.Should().BeGreaterThan(-1, because: "'" + paramName + "' param read must be present");
        var orIdx = source.IndexOf("||", idx, StringComparison.Ordinal);
        var quote1 = source.IndexOf('"', orIdx);
        var quote2 = source.IndexOf('"', quote1 + 1);
        return source.Substring(quote1 + 1, quote2 - quote1 - 1);
    }
}
