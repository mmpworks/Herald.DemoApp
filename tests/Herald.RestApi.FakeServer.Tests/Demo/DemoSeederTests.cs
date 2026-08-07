using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Seeds;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Testing;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Demo;

/// <summary>Pins the seed bundle the demo applier writes into the stores.</summary>
public sealed class DemoSeederTests
{
    [Fact]
    public async Task Apply_SeedsTenantAndPipeline()
    {
        var tenants = new InMemoryTenantStore();
        var components = new InMemoryComponents();
        var sinks = new SinkCatalog();
        var sinkInstances = new PipelineSinkInstanceStore();
        var options = new DemoOptions();

        DemoSeeder.Apply(tenants, components, sinks, sinkInstances, options);

        tenants.ContainsTenant(options.SeedTenantId).Should().BeTrue();
        var admin = new InMemoryPipelineAdmin(tenants);
        var pipeline = await admin.GetAsync(options.SeedTenantId, options.SeedPipelineId, CancellationToken.None);
        pipeline.Should().NotBeNull();
        pipeline!.Status.Should().Be(PipelineStatus.Running);
    }

    [Fact]
    public void Apply_SeedsLoadedSinks()
    {
        var tenants = new InMemoryTenantStore();
        var components = new InMemoryComponents();
        var sinks = new SinkCatalog();
        var sinkInstances = new PipelineSinkInstanceStore();

        DemoSeeder.Apply(tenants, components, sinks, sinkInstances, new DemoOptions());

        sinks.Loaded.Should().Contain(e => e.KindKey == "herald.console");
        sinks.Loaded.Should().Contain(e => e.KindKey == "herald.text-file");
        sinks.Loaded.Should().Contain(e => e.KindKey == "herald.json-file");
        sinks.Loaded.Should().Contain(e => e.KindKey == "herald.otlp");
        // The HTTP sink is a first-class loaded kind so the operator can see the
        // sink that feeds the live view in the Sinks tab and catalog rail.
        sinks.Loaded.Should().Contain(e => e.KindKey == "http_json");
    }

    [Fact]
    public void Apply_SeedsAtLeastOneAdvertisedSink()
    {
        var sinks = new SinkCatalog();
        var sinkInstances = new PipelineSinkInstanceStore();

        DemoSeeder.Apply(new InMemoryTenantStore(), new InMemoryComponents(), sinks, sinkInstances, new DemoOptions());

        sinks.Advertised.Should().NotBeEmpty();
        sinks.Advertised.Should().AllSatisfy(e => e.InstallHint.Should().NotBeNullOrWhiteSpace());
    }

    [Fact]
    public void Apply_SeedsFullSinkCatalog_LoadedPlusAdvertised_CoversNinetyKinds()
    {
        // The headline coverage proof: the catalog knows the whole sink ecosystem, not the
        // old 6. 5 loaded + 85 advertised = 90 distinct kinds (the 86 manifest packages expand
        // to 89 provider kinds; the 4 bare kinds this host loads are skipped from advertised).
        var sinks = new SinkCatalog();
        DemoSeeder.Apply(new InMemoryTenantStore(), new InMemoryComponents(), sinks, new PipelineSinkInstanceStore(), new DemoOptions());

        sinks.Loaded.Should().HaveCount(5);
        sinks.Advertised.Should().HaveCount(85);
        (sinks.Loaded.Count + sinks.Advertised.Count).Should().Be(90,
            "GET /api/sinks?include=loaded,advertised must surface the full catalog");
    }

    [Fact]
    public void Apply_AdvertisedSinks_UsePublishedPackageIds_WithoutMmpPrefix()
    {
        // The wave-3 data fix: published package ids carry NO MMP. prefix. Every advertised
        // package id starts with "Herald.Sinks." and the install hint matches the package id.
        var sinks = new SinkCatalog();
        DemoSeeder.Apply(new InMemoryTenantStore(), new InMemoryComponents(), sinks, new PipelineSinkInstanceStore(), new DemoOptions());

        sinks.Advertised.Should().AllSatisfy(e =>
        {
            e.PackageId.Should().StartWith("Herald.Sinks.");
            e.PackageId.Should().NotStartWith("MMP.", "published sink ids carry no MMP. prefix");
            e.InstallHint.Should().Contain(e.PackageId);
        });
    }

    [Fact]
    public void Apply_FixesDatadogAdvertisedEntry_ToCommunityTier_AndCorrectPackageId()
    {
        // The specific regression the harvest flagged: the old hand-entered Datadog advertised
        // entry used MMP.Herald.Sinks.Datadog + tier Pro — both wrong. The manifest sets it to
        // Herald.Sinks.Datadog + Community.
        var sinks = new SinkCatalog();
        DemoSeeder.Apply(new InMemoryTenantStore(), new InMemoryComponents(), sinks, new PipelineSinkInstanceStore(), new DemoOptions());

        var datadog = sinks.Advertised.Should().ContainSingle(e => e.KindKey == "datadog").Subject;
        datadog.PackageId.Should().Be("Herald.Sinks.Datadog");
        datadog.MinimumEdition.Should().Be("Community");
        datadog.InstallHint.Should().Be("dotnet add package Herald.Sinks.Datadog");
    }

    [Fact]
    public void Apply_ExpandsMultiKindPackages_IntoSeparateAdvertisedKinds()
    {
        // Multi-kind packages register one advertised entry per provider kind. Otlp ships three
        // kinds (otlp_json loaded → skipped; otlp_protobuf + protobuf_file advertised). The two
        // advertised kinds must both carry the Herald.Sinks.Otlp package id.
        var sinks = new SinkCatalog();
        DemoSeeder.Apply(new InMemoryTenantStore(), new InMemoryComponents(), sinks, new PipelineSinkInstanceStore(), new DemoOptions());

        sinks.Advertised.Should().Contain(e => e.KindKey == "otlp_protobuf" && e.PackageId == "Herald.Sinks.Otlp");
        sinks.Advertised.Should().Contain(e => e.KindKey == "protobuf_file" && e.PackageId == "Herald.Sinks.Otlp");
        // The loaded bare kinds are never also advertised.
        sinks.Advertised.Should().NotContain(e => e.KindKey == "http_json");
        sinks.Advertised.Should().NotContain(e => e.KindKey == "otlp_json");
        sinks.Advertised.Should().NotContain(e => e.KindKey == "text_file");
        sinks.Advertised.Should().NotContain(e => e.KindKey == "json_file");
    }

    [Fact]
    public void Apply_LoadedSinks_UsePublishedPackageIds_WithoutMmpPrefix()
    {
        // The loaded File / Otlp / HttpJson catalog entries carry the real published package
        // ids (the earlier MMP.Herald.Sinks.* prefixes were the same wrong-prefix bug as
        // Datadog). Console ships in Herald.OSS Core, not a sink package.
        var sinks = new SinkCatalog();
        DemoSeeder.Apply(new InMemoryTenantStore(), new InMemoryComponents(), sinks, new PipelineSinkInstanceStore(), new DemoOptions());

        sinks.Loaded.Should().Contain(e => e.KindKey == "herald.text-file" && e.PackageId == "Herald.Sinks.File");
        sinks.Loaded.Should().Contain(e => e.KindKey == "herald.json-file" && e.PackageId == "Herald.Sinks.File");
        sinks.Loaded.Should().Contain(e => e.KindKey == "herald.otlp" && e.PackageId == "Herald.Sinks.Otlp");
        sinks.Loaded.Should().Contain(e => e.KindKey == "http_json" && e.PackageId == "Herald.Sinks.HttpJson");
        sinks.Loaded.Should().Contain(e => e.KindKey == "herald.console" && e.PackageId == "Herald.OSS");
    }

    [Fact]
    public async Task Apply_SeedsComponentCatalog_WithSinkAndEnricherAndFilter()
    {
        var components = new InMemoryComponents();

        DemoSeeder.Apply(
            new InMemoryTenantStore(),
            components,
            new SinkCatalog(),
            new PipelineSinkInstanceStore(),
            new DemoOptions());

        var catalog = await components.GetKindsAsync(CancellationToken.None);
        catalog.Items.Should().Contain(k => k.Registry == ComponentRegistry.Sink);
        catalog.Items.Should().Contain(k => k.Registry == ComponentRegistry.Enricher);
        catalog.Items.Should().Contain(k => k.Registry == ComponentRegistry.Filter);
    }

    [Fact]
    public void Apply_IsIdempotent()
    {
        var tenants = new InMemoryTenantStore();
        var components = new InMemoryComponents();
        var sinks = new SinkCatalog();
        var sinkInstances = new PipelineSinkInstanceStore();
        var options = new DemoOptions();

        DemoSeeder.Apply(tenants, components, sinks, sinkInstances, options);
        DemoSeeder.Apply(tenants, components, sinks, sinkInstances, options);

        // Replace semantics keep counts stable across re-runs. Five loaded kinds now:
        // console, text-file, json-file, otlp, http_json.
        sinks.Loaded.Should().HaveCount(5);
        // The advertised catalog is now the full harvested manifest (86 packages → 89
        // provider kinds via multi-kind expansion) minus the four bare kinds this host
        // already loads (http_json + File's text_file/json_file + Otlp's otlp_json) = 85.
        // Replace semantics by kindKey keep the count stable across re-runs.
        sinks.Advertised.Should().HaveCount(85);
        // One tenant: the configurable seed ("acme"). The JSX prototype runs the live
        // pipeline on "acme"; the abandoned Dashboard's hard-coded "default" mirror is gone.
        tenants.TenantCount.Should().Be(1);
        // Two sink instances: console (floor) + live-feed (http_json that feeds the live view).
        // The old app-log + datadog-prod entries are no longer seeded — the bootstrap is the
        // single source of truth and it ships exactly two sinks (DefaultPipelineConfigJson).
        sinkInstances.SnapshotFor(options.SeedTenantId, options.SeedPipelineId).Should().HaveCount(2);
    }

    [Fact]
    public void Apply_SeedsTwoSinkInstances_OnDefaultPipeline()
    {
        // The seed derives instances from DefaultPipelineConfigJson (the single source of
        // truth for bootstrap sinks). That JSON ships exactly two sinks: console floor +
        // the http_json live-feed. The old app-log and datadog-prod were independent
        // literals that disagreed with the bootstrap; they are gone.
        var sinkInstances = new PipelineSinkInstanceStore();
        var options = new DemoOptions();

        DemoSeeder.Apply(
            new InMemoryTenantStore(),
            new InMemoryComponents(),
            new SinkCatalog(),
            sinkInstances,
            options);

        var seeded = sinkInstances.SnapshotFor(options.SeedTenantId, options.SeedPipelineId);
        seeded.Should().HaveCount(2);
        seeded.Should().Contain(s => s.Id == "console" && s.Status == "loaded");

        // The live-feed HTTP sink is visible in the instance list so the operator
        // can see what feeds the live view. Its SinkKind is the bare Herald.OSS
        // kind and its url field carries the {loopback} token.
        var liveFeed = seeded.Single(s => s.Id == "live-feed");
        liveFeed.SinkKind.Should().Be("http_json");
        liveFeed.Status.Should().Be("loaded");
        liveFeed.Fields.Should().Contain(f =>
            f.Id == "url" && ((string)f.Value!).Contains("{loopback}"));

        // Every seeded instance stores the CATALOG kind, never the provider class.
        seeded.Single(s => s.Id == "console").SinkKind.Should().Be("herald.console");
        seeded.Select(s => s.SinkKind).Should().NotContain(new[]
        {
            "RenderedOutputLogger", "WriterLogger", "Datadog",
        }, because: "provider class names must never leak into the stored sink kind");
    }

    [Fact]
    public void Apply_SeedsLiveViewerState_OnSeedTenant_WithSixSerilogLevels()
    {
        // The canonical seed is Serilog's 6 levels — Fatal, Error, Warning, Information,
        // Debug, Verbose. "Charles" was a debugging artifact that never shipped and was
        // removed. Probe each level by attempting a conflicting create; a ConflictException
        // confirms the level is in the seed bundle.
        var tenants = new InMemoryTenantStore();
        var options = new DemoOptions();
        DemoSeeder.Apply(tenants, new InMemoryComponents(), new SinkCatalog(), new PipelineSinkInstanceStore(), options);

        var admin = new InMemoryLiveViewerAdmin(tenants);
        foreach (var seededName in new[] { "Fatal", "Error", "Warning", "Information", "Debug", "Verbose" })
        {
            var probe = () => admin.CreateLevelAsync(
                options.SeedTenantId, options.SeedPipelineId,
                new CreateLevelRequest(seededName,
                    new LevelStyle("#000000", null, false, false, false, false)),
                System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            probe.Should().Throw<ConflictException>(because: $"level '{seededName}' must be in the seed bundle");
        }

        // "Charles" was never a real Serilog level and is not seeded.
        var charlesProbe = () => admin.CreateLevelAsync(
            options.SeedTenantId, options.SeedPipelineId,
            new CreateLevelRequest("Charles",
                new LevelStyle("#000000", null, false, false, false, false)),
            System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        charlesProbe.Should().NotThrow<ConflictException>(because: "'Charles' is not a Serilog level and must NOT be in the seed bundle");
    }

    [Fact]
    public void DefaultPipelineConfigJson_emits_fanOut_as_sole_loggers_entry()
    {
        // The SPA chain renders ONLY from bootstrap.loggers[] (no derive-from-sinks
        // path), so the default ships a single fanOut entry to draw the terminal
        // Fan-Out step. The entry is a chain-view marker — Build() skips it on the
        // documented fanOut arm because the fan-out is structural (Core builds the
        // SafeCompositeLogger from the sinks). FlightRecorder is NOT in the default;
        // it stays an addable Community catalog step (linked: false until added).
        using var doc = JsonDocument.Parse(DemoSeeder.DefaultPipelineConfigJson);
        var root = doc.RootElement;

        // Legacy root fields stay retired (the migration to the loggers array holds).
        root.TryGetProperty("flightRecorder", out _).Should().BeFalse(
            "the legacy root field is retired in favor of the loggers-array shape");
        root.TryGetProperty("flightRecorderEnabled", out _).Should().BeFalse(
            "same — replaced by per-entry fields");

        var loggers = root.GetProperty("loggers");
        loggers.GetArrayLength().Should().Be(1);
        var fanOut = loggers[0];
        fanOut.GetProperty("kind").GetString().Should().Be("fanOut",
            "matches PipelineStep.FanOut.Name so the chain renders the terminal step");
        fanOut.GetProperty("name").GetString().Should().Be("Fan-Out (Sinks)",
            "matches PipelineStep.FanOut.DisplayName and the screenshot");
        fanOut.GetProperty("enabled").GetBoolean().Should().BeTrue();

        // No flight-recorder entry in the default chain — it is added by the operator.
        loggers.EnumerateArray()
            .Should().NotContain(e => e.GetProperty("kind").GetString() == "flightRecorder",
                "FR is an addable catalog step, not a default chain step");
    }

    [Fact]
    public void DefaultPipelineConfigJson_includes_http_sink_with_loopback_token()
    {
        // The honest live-feed contract: the seed bootstrap visibly shows the HTTP
        // sink pointing at the SSE endpoint via the {loopback} token. Build()
        // resolves the token to the bound port at runtime. This is the seed half
        // of "the live view is fed by THIS visible HTTP sink", not a hidden hardcode.
        using var doc = JsonDocument.Parse(DemoSeeder.DefaultPipelineConfigJson);
        var sinks = doc.RootElement.GetProperty("sinks");

        sinks.GetArrayLength().Should().Be(2, "console floor + the visible HTTP live-feed sink");

        var http = sinks.EnumerateArray()
            .Single(s => s.GetProperty("kind").GetString() == "http_json");
        http.GetProperty("name").GetString().Should().Be("live-feed");
        http.GetProperty("config").GetProperty("url").GetString()
            .Should().Be("{loopback}/api/logs/sse-publish",
                "the seed stores a port-relative token so it survives publish + restart");
        http.GetProperty("enabled").GetBoolean().Should().BeTrue(
            "the live-feed sink must start live or the out-of-box live view goes dark");

        var console = sinks.EnumerateArray()
            .Single(s => s.GetProperty("kind").GetString() == "herald.console");
        console.GetProperty("enabled").GetBoolean().Should().BeTrue(
            "the console sink must start live so the demo shows console output on first boot");
    }

    [Fact]
    public void Apply_SeedsLiveViewerState_ZeroCategoriesAndCoreEnricherFields()
    {
        // Categories: Herald.OSS ships none. category is an application-chosen topic field
        // that the viewer's Categories panel fills from the live feed — the seed does NOT
        // pre-populate categories (project_category_is_passthrough_structured_json).
        // Any CreateCategory call must SUCCEED (not conflict) because the panel starts empty.
        var tenants = new InMemoryTenantStore();
        var options = new DemoOptions();
        DemoSeeder.Apply(tenants, new InMemoryComponents(), new SinkCatalog(), new PipelineSinkInstanceStore(), options);

        var admin = new InMemoryLiveViewerAdmin(tenants);

        // None of the old fixture categories are seeded — all creates succeed (no conflict).
        foreach (var name in new[] { "order-service", "auth", "billing", "health-check" })
        {
            var probe = () => admin.CreateCategoryAsync(
                options.SeedTenantId, options.SeedPipelineId,
                new CreateCategoryRequest(name,
                    new CategoryStyle("#000000", null, false, false, false, false)),
                System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            probe.Should().NotThrow<ConflictException>(because: $"category '{name}' is NOT seeded; the panel starts empty");
        }

        // Enrichers: the seed uses the emitted FIELD-name (snake_case) as identity —
        // machine_name / process_id / thread_id / correlation_id are active by default.
        // The old "enricher.host-id" names were a fabricated demo fixture, now removed.
        foreach (var fieldKey in new[] { "machine_name", "process_id", "thread_id", "correlation_id" })
        {
            var probe = () => admin.CreateEnricherAsync(
                options.SeedTenantId, options.SeedPipelineId,
                new CreateEnricherRequest(fieldKey,
                    new EnricherStyle("#000000", null, false, false, false, false)),
                System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            probe.Should().Throw<ConflictException>(because: $"enricher field '{fieldKey}' must be in the seed bundle (Core built-in, active by default)");
        }
    }
}
