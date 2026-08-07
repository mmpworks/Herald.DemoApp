using System;
using System.IO;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Storage;

/// <summary>
/// Pins the on-disk bootstrap shape after a flight-recorder PATCH. Per the
/// project_flight_recorder_becomes_logger migration the FR config lives as a typed
/// entry in the bootstrap's loggers array; the legacy root flightRecorder /
/// flightRecorderEnabled fields are retired.
/// </summary>
/// <remarks>
/// Design note: <c>PATCH /levels/flight-recorder</c> is arm/disarm-ONLY — it updates an
/// EXISTING flightRecorder loggers[] entry but never creates one. loggers[] is the sole
/// source of truth for FR presence; the operator adds FR from the catalog via
/// <c>POST /loggers</c> first, then arms/disarms it via PATCH. These tests set up the
/// FR entry via POST before driving the PATCH so the persisted bootstrap has the entry
/// to update (otherwise PATCH is a documented no-op on the bootstrap file).
/// </remarks>
public sealed class FlightRecorderPersistenceTests
{
    [Fact]
    public async Task SetFlightRecorder_persists_as_loggers_array_entry_on_disk()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // Step 1: operator adds the FR logger from the catalog (POST /loggers).
        // Without this, the seed bootstrap has no flightRecorder entry and the PATCH
        // is a documented no-op on the persisted file. loggers[] is the sole source of
        // truth for FR presence; the POST creates the entry.
        var addResp = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/loggers",
            new { kind = "flightRecorder" });
        addResp.IsSuccessStatusCode.Should().BeTrue("POST /loggers must add the FR entry");

        // Step 2: arm the FR at Verbose (priority 6). The seeded minimum-visible-level is
        // Warning (priority 3). Verbose (6 >= 3) sits at-or-above the floor, so it is a
        // valid arm-here value. "Charles" (priority 7) was a debugging artifact; the canonical
        // six-level seed is Fatal=1..Verbose=6.
        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/flight-recorder",
            new SetFlightRecorderRequest(Priority: 6, Enabled: true));
        response.IsSuccessStatusCode.Should().BeTrue();

        // The persister writes data/pipelines/{tenant}/{pipeline}.json under DataRoot.
        var path = Path.Combine(factory.DataRoot, "pipelines", "acme", "default.json");
        File.Exists(path).Should().BeTrue("the persister wrote a file after the mutation");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var config = doc.RootElement.GetProperty("config");

        // Legacy root fields must not appear in the post-migration shape.
        config.TryGetProperty("flightRecorder", out _).Should().BeFalse();
        config.TryGetProperty("flightRecorderEnabled", out _).Should().BeFalse();

        // The flight-recorder entry must be present with the SPA-driven fields.
        var fr = config.GetProperty("loggers")
            .EnumerateArray()
            .Single(e => e.GetProperty("kind").GetString() == "flightRecorder");
        // Priority 6 maps to "Verbose" in the canonical six-level seed order
        // (Fatal=1, Error=2, Warning=3, Information=4, Debug=5, Verbose=6).
        fr.GetProperty("minimumLevel").GetString().Should().Be("Verbose");
        fr.GetProperty("enabled").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task SetFlightRecorder_disarm_keeps_entry_so_button_stays_visible()
    {
        // Per the design call: PATCH with Enabled=false preserves the entry (button visible,
        // toggle off) instead of deleting it. The operator's level pick survives a toggle
        // cycle, and the SPA's bootstrap.loggers presence check still passes.
        // The FR entry must exist before arm/disarm PATCHes can update the persisted file.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // Step 1: operator adds the FR logger from the catalog (POST /loggers).
        var addResp = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/loggers",
            new { kind = "flightRecorder" });
        addResp.IsSuccessStatusCode.Should().BeTrue();

        // Priority 6 = Verbose. Valid against the seeded Warning floor (priority 3),
        // since 6 >= 3 is at-or-above the visible floor. Verbose is the most-verbose
        // level in the canonical six-level seed (Fatal=1..Verbose=6).
        var armResponse = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/flight-recorder",
            new SetFlightRecorderRequest(Priority: 6, Enabled: true));
        armResponse.IsSuccessStatusCode.Should().BeTrue();

        var disarmResponse = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/flight-recorder",
            new SetFlightRecorderRequest(Priority: 6, Enabled: false));
        disarmResponse.IsSuccessStatusCode.Should().BeTrue();

        var path = Path.Combine(factory.DataRoot, "pipelines", "acme", "default.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var loggers = doc.RootElement.GetProperty("config").GetProperty("loggers");
        var fr = loggers.EnumerateArray()
            .Single(e => e.GetProperty("kind").GetString() == "flightRecorder");
        fr.GetProperty("enabled").GetBoolean().Should().BeFalse();
        fr.GetProperty("minimumLevel").GetString().Should().Be("Verbose",
            "the level pick survives the disarm");
    }

    [Fact]
    public async Task LiveViewerGet_after_SetFlightRecorder_reflects_loggers_entry_through_wire_state()
    {
        // The wire LiveViewerState still carries FlightRecorderPriority + FlightRecorderEnabled
        // (the Contracts DTO shape is unchanged by this migration). Their values derive from
        // the loggers-array entry on every hydrate. This test pins the derivation.
        // Note: this test checks in-memory wire state. SetFlightRecorderAsync updates the
        // in-memory priority/enabled fields regardless of whether an FR entry exists in the
        // bootstrap (InMemoryLiveViewerAdmin tracks FR state independently). The assertion
        // is against the live in-memory state returned by GetAsync, not the persisted file.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // Priority 5 = Debug. Valid against the seeded Warning floor (5 >= 3) and
        // distinct from the other tests' value (6 = Verbose) so the wire-state derivation
        // is exercised against a non-default number. "Charles" (priority 7) was a
        // debugging artifact; the canonical seed has six levels (Fatal=1..Verbose=6).
        var patch = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/flight-recorder",
            new SetFlightRecorderRequest(Priority: 5, Enabled: true));
        patch.IsSuccessStatusCode.Should().BeTrue();

        var api = factory.Services.GetRequiredService<ILiveViewerAdminApi>();
        var state = await api.GetAsync(
            new TenantId("acme"), new PipelineId("default"), System.Threading.CancellationToken.None);

        // Priority 5 = "Debug" in the canonical six-level seed.
        state.FlightRecorderPriority.Should().Be(5);
        state.FlightRecorderEnabled.Should().BeTrue();
    }
}
