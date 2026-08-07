using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Microsoft.Playwright;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.E2E;

/// <summary>
/// Playwright E2E tests for the Pipeline page's catalog rail. These tests
/// boot the DemoApp with the canonical JSX SPA (the Vue SPA was retired at
/// Dashboard 0e90ad8), launch a headless Chromium browser, navigate to the
/// pipeline entry page, and verify the served surface.
///
/// <para>
/// <b>Prerequisites:</b>
/// <list type="bullet">
///   <item>The Dashboard's <c>wwwroot/</c> (JSX SPA) must be present at the fixture's probe path.</item>
///   <item>Playwright browsers must be installed (<c>pwsh playwright.ps1 install chromium</c>).</item>
///   <item>The SPA's catalog fetcher must hit an endpoint the FakeServer serves. Currently the SPA
///         calls <c>GET /api/pipeline/catalog</c> but the server exposes
///         <c>GET /api/pipeline/loggers/catalog</c> with a different response shape. Until these
///         are aligned, the catalog rail renders empty.</item>
/// </list>
/// </para>
/// </summary>
/// <remarks>
/// Tests are gated by <c>[Trait("Category", "E2E")]</c> so they can be excluded
/// from <c>dotnet test</c> runs that don't have Playwright browsers installed:
/// <c>dotnet test --filter "Category!=E2E"</c>
/// </remarks>
[Trait("Category", "E2E")]
public sealed class PipelineCatalogE2ETests : IAsyncLifetime
{
    private PlaywrightServerFixture? _server;
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public async Task InitializeAsync()
    {
        _server = new PlaywrightServerFixture();
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true,
        });
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
        _playwright?.Dispose();
        if (_server is not null) await _server.DisposeAsync();
    }

    /// <summary>
    /// Returns true when the built SPA is not found on disk. Tests should
    /// guard with <c>if (ShouldSkip()) return;</c> to pass silently when
    /// the Vue build step has not run.
    /// </summary>
    private bool ShouldSkip() => _server is null || !_server.HasSpa;

    // =====================================================================
    //  Test 1: Pipeline page loads
    // =====================================================================

    /// <summary>
    /// Navigate to the JSX SPA's pipeline entry page. The Vue SPA (and its
    /// <c>/#/pipeline</c> route with <c>h1.oss-page-title</c>) was retired
    /// when the JSX SPA became canonical (Dashboard 0e90ad8); the pipeline
    /// surface now ships as <c>pipeline/Pipeline Config.html</c>. The page
    /// pulls React from a CDN and compiles JSX at runtime, so this smoke
    /// test asserts only what the server itself serves — the document
    /// title and the React mount node — keeping it deterministic offline.
    /// </summary>
    [Fact]
    public async Task PipelinePage_Loads()
    {
        if (ShouldSkip()) return;

        var page = await _browser!.NewPageAsync();
        await page.GotoAsync($"{_server!.BaseUrl}/pipeline/Pipeline%20Config.html");

        var title = await page.TitleAsync();
        title.Should().Be("Herald — Pipeline configuration",
            "the server must serve the canonical JSX pipeline page shell");

        var mountNode = page.Locator("#root");
        (await mountNode.CountAsync()).Should().Be(1,
            "the React mount node must be present in the served shell");
    }

    // =====================================================================
    //  Test 2: Catalog rail renders sections
    // =====================================================================

    /// <summary>
    /// Navigate to <c>/#/pipeline</c>. Wait for the catalog rail to populate.
    /// Assert at least one <c>.oss-catalog-section</c> element is present,
    /// indicating the server-driven catalog fetch succeeded and the SPA
    /// rendered the section groups.
    /// </summary>
    /// <remarks>
    /// This test is currently expected to fail because the SPA's catalog
    /// fetcher calls <c>GET /api/pipeline/catalog</c> (returning
    /// <c>{ entries: [...] }</c>) while the FakeServer serves
    /// <c>GET /api/pipeline/loggers/catalog</c> (returning
    /// <c>{ loggers: [...], filterTemplates: [...] }</c>). When the wire
    /// contract is aligned, this test will pass.
    /// </remarks>
    [Fact(Skip = "SPA catalog fetcher path does not match FakeServer endpoint yet")]
    public async Task CatalogRail_RendersSections()
    {
        if (ShouldSkip()) return;

        var page = await _browser!.NewPageAsync();
        await page.GotoAsync($"{_server!.BaseUrl}/#/pipeline");

        // Wait for the catalog to load (the server fetch is async).
        var section = page.Locator(".oss-catalog-section");
        await section.First.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });

        var count = await section.CountAsync();
        count.Should().BeGreaterOrEqualTo(1,
            "at least one category section should render from the server catalog");
    }

    // =====================================================================
    //  Test 3: Catalog items have kind keys
    // =====================================================================

    /// <summary>
    /// Each catalog item in the left rail should have a <c>data-kind-key</c>
    /// attribute (set by <c>CatalogItem.vue</c>). This attribute is the
    /// drag-and-drop payload and the test anchor for verifying specific
    /// logger presence.
    /// </summary>
    [Fact(Skip = "SPA catalog fetcher path does not match FakeServer endpoint yet")]
    public async Task CatalogItems_HaveKindKeyAttributes()
    {
        if (ShouldSkip()) return;

        var page = await _browser!.NewPageAsync();
        await page.GotoAsync($"{_server!.BaseUrl}/#/pipeline");

        var items = page.Locator(".oss-catalog-item");
        await items.First.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });

        var count = await items.CountAsync();
        count.Should().BeGreaterOrEqualTo(1);

        for (var i = 0; i < count; i++)
        {
            var kindKey = await items.Nth(i).GetAttributeAsync("data-kind-key");
            kindKey.Should().NotBeNullOrWhiteSpace(
                $"catalog item at index {i} must have a data-kind-key attribute");
        }
    }

    // =====================================================================
    //  Test 4: No Pro/Enterprise badges in Community
    // =====================================================================

    /// <summary>
    /// In a Community deployment, no catalog items should display a "Pro"
    /// or "Enterprise" edition badge. The <c>.oss-catalog-item-tier</c>
    /// span in <c>CatalogItem.vue</c> should only show "Community".
    /// </summary>
    [Fact(Skip = "SPA catalog fetcher path does not match FakeServer endpoint yet")]
    public async Task NoPaidBadges_InCommunityDeployment()
    {
        if (ShouldSkip()) return;

        var page = await _browser!.NewPageAsync();
        await page.GotoAsync($"{_server!.BaseUrl}/#/pipeline");

        var tiers = page.Locator(".oss-catalog-item-tier");
        await tiers.First.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });

        var count = await tiers.CountAsync();
        for (var i = 0; i < count; i++)
        {
            var text = await tiers.Nth(i).TextContentAsync();
            text.Should().Be("Community",
                $"catalog item at index {i} should not show a paid edition badge");
        }
    }
}
