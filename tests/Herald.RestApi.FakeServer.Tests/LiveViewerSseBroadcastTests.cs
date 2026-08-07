using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi;
using Herald.RestApi.FakeServer.Sse;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Host.Sse;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// Pins the live-viewer-port-plan §4 (B3) SSE-on-PATCH contract: every successful
/// <see cref="ILiveViewerAdminApi"/> mutation publishes one <see cref="ConfigChangeEventEnvelope"/>
/// into the shared <see cref="EventStreamBuffer"/>. Asserts envelope fields match the wire shape
/// Nancy's SPA cross-tab subscriber matches against.
/// </summary>
public sealed class LiveViewerSseBroadcastTests
{
    [Fact]
    public async Task SetLevelStyle_PublishesConfigChange_WithUpdateVerb()
    {
        await using var factory = new FakeServerFactory(opts =>
        {
            opts.EnableDemoMode = true;
            // Quiet the synthetic feed so it doesn't drown the channel with log events.
            opts.Demo.EnableSyntheticLogFeed = false;
        });
        using var subscription = SubscribeFresh(factory);
        using var client = factory.NewClient();
        var body = new UpdateLevelStyleRequest(
            new LevelStyle("#11AAFF", null, false, false, false, false));

        // Per the NAME-bound identity rule (project_pipeline_json_bootstrap_chrome_split
        // memory doc), the level id IS the canonical seed name "Error".
        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/Error/style", body);
        response.EnsureSuccessStatusCode();

        var envelope = await ReadOneConfigChangeAsync(subscription);
        envelope.ResourceKind.Should().Be("level");
        envelope.Verb.Should().Be("update");
        envelope.ResourceId.Should().Be("Error");
        envelope.TenantId.Should().Be(new TenantId("acme"));
        envelope.PipelineId.Should().Be(new PipelineId("default"));
        envelope.EventId.Should().StartWith("cfg-");
        // Style update does not bump the levels-list ETag.
        envelope.ETag.Should().BeNull();
    }

    [Fact]
    public async Task CreateLevel_PublishesConfigChange_WithCreateVerb_AndETag()
    {
        await using var factory = new FakeServerFactory(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });
        using var subscription = SubscribeFresh(factory);
        using var client = factory.NewClient();
        var body = new CreateLevelRequest("AuditEvent",
            new LevelStyle("#888888", null, false, false, false, false));

        var response = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels", body);
        response.EnsureSuccessStatusCode();

        var envelope = await ReadOneConfigChangeAsync(subscription);
        envelope.ResourceKind.Should().Be("level");
        envelope.Verb.Should().Be("create");
        envelope.ResourceId.Should().Be("AuditEvent");
        // Create bumps the levels-list ETag and carries the new token.
        envelope.ETag.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task SetCategoryActive_PublishesConfigChange_WithCategoryResourceKind()
    {
        // Categories are ZERO seeded — Herald.OSS ships none. Create one first so the
        // active-toggle PATCH has a target. The create itself publishes a "create" envelope;
        // we subscribe BEFORE the create so we drain that envelope then assert on the
        // "update" envelope emitted by the active-toggle PATCH.
        await using var factory = new FakeServerFactory(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });
        using var subscription = SubscribeFresh(factory);
        using var client = factory.NewClient();

        // Create the category (fires a "create" envelope — drain it below).
        var createBody = new CreateCategoryRequest("billing",
            new CategoryStyle("#FFD166", null, false, false, false, false));
        var createResp = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/categories", createBody);
        createResp.EnsureSuccessStatusCode();

        // Drain the "create" envelope before the toggle.
        await ReadOneConfigChangeAsync(subscription);

        // Now toggle active — this fires the "update" envelope we assert on.
        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/categories/billing/active",
            new SetCategoryActiveRequest(false));
        response.EnsureSuccessStatusCode();

        var envelope = await ReadOneConfigChangeAsync(subscription);
        envelope.ResourceKind.Should().Be("category");
        envelope.Verb.Should().Be("update");
        envelope.ResourceId.Should().Be("billing");
    }

    [Fact]
    public async Task FailedPatch_DoesNotPublishConfigChange()
    {
        await using var factory = new FakeServerFactory(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });
        using var subscription = SubscribeFresh(factory);
        using var client = factory.NewClient();
        // Unknown level id -> NotFound -> no broadcast.
        var body = new UpdateLevelStyleRequest(
            new LevelStyle("#FFFFFF", null, false, false, false, false));

        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/no-such-level/style", body);
        response.IsSuccessStatusCode.Should().BeFalse();

        // Wait briefly to ensure no envelope arrives.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var arrived = false;
        try
        {
            while (await subscription.Reader.WaitToReadAsync(cts.Token))
            {
                while (subscription.Reader.TryRead(out var entry))
                {
                    if (entry.Envelope is ConfigChangeEventEnvelope)
                    {
                        arrived = true;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected — no event published, the wait timed out.
        }

        arrived.Should().BeFalse("the failed PATCH must not publish a config-change envelope");
    }

    [Fact]
    public async Task PatchWithOriginTab_PublishesEnvelope_CarryingOriginToken()
    {
        // Per Jared wave-2 intent-confirmation A1: SPA stamps X-Herald-Origin-Tab on its PATCHes
        // so the originating tab dedups its own SSE echo without re-hydrating. The broadcaster
        // captures the header into ConfigChangeEventEnvelope.OriginToken.
        await using var factory = new FakeServerFactory(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });
        using var subscription = SubscribeFresh(factory);
        using var client = factory.NewClient();
        var body = new UpdateLevelStyleRequest(
            new LevelStyle("#22BBCC", null, false, false, false, false));

        const string originTab = "tab-abc-123";
        var request = new HttpRequestMessage(
            HttpMethod.Patch,
            "/api/tenants/acme/pipelines/default/levels/Error/style")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add(LiveViewerConfigChangeBroadcaster.OriginTokenHeader, originTab);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var envelope = await ReadOneConfigChangeAsync(subscription);
        envelope.OriginToken.Should().Be(originTab,
            "the broadcaster must capture X-Herald-Origin-Tab into the envelope so the originating SPA tab can dedup its own echo");
    }

    [Fact]
    public async Task PatchWithoutOriginTab_PublishesEnvelope_WithNullOriginToken()
    {
        // The header is optional. Non-SPA callers (CLIs, batch jobs, tests) don't stamp it; the
        // envelope must tolerate that. SPA subscribers fall back to (kind, resourceId, scope)
        // pending-queue match when OriginToken is null.
        await using var factory = new FakeServerFactory(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });
        using var subscription = SubscribeFresh(factory);
        using var client = factory.NewClient();
        var body = new UpdateLevelStyleRequest(
            new LevelStyle("#33CCDD", null, false, false, false, false));

        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/Warning/style", body);
        response.EnsureSuccessStatusCode();

        var envelope = await ReadOneConfigChangeAsync(subscription);
        envelope.OriginToken.Should().BeNull(
            "the envelope must carry null when the inbound PATCH lacked the X-Herald-Origin-Tab header");
    }

    /// <summary>
    /// Creates an SSE subscription that only sees events published AFTER the subscribe call.
    /// Without this we'd race against the DemoSeeder's own startup work (no broadcasts today,
    /// but the test stays robust against future seeder additions).
    /// </summary>
    private static EventStreamBuffer.Subscription SubscribeFresh(FakeServerFactory factory) =>
        factory.Services.GetRequiredService<EventStreamBuffer>().Subscribe();

    /// <summary>
    /// Reads one <see cref="ConfigChangeEventEnvelope"/> from the subscription, draining and
    /// ignoring any other envelope kinds (heartbeats, log events) that arrive in the meantime.
    /// </summary>
    private static async Task<ConfigChangeEventEnvelope> ReadOneConfigChangeAsync(
        EventStreamBuffer.Subscription subscription)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (await subscription.Reader.WaitToReadAsync(cts.Token))
        {
            while (subscription.Reader.TryRead(out var entry))
            {
                if (entry.Envelope is ConfigChangeEventEnvelope cfg)
                {
                    return cfg;
                }
            }
        }
        throw new InvalidOperationException("No ConfigChangeEventEnvelope arrived inside the 2-second window.");
    }
}
