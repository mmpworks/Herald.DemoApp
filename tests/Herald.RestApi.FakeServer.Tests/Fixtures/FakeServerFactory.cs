using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Herald.RestApi.FakeServer.Tests.Fixtures;

/// <summary>
/// In-memory test host that wires the fake server through <see cref="TestServer"/> without the
/// <see cref="Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory{TEntryPoint}"/> entry-point
/// discovery dance. The fake ships as a library — there is no <c>Program.Main</c> to point at —
/// so the test host builds the request pipeline directly.
/// </summary>
/// <remarks>
/// <b>Per-test data isolation:</b> each factory instance gets its own temp directory for the
/// bootstrap + chrome JSON files. This prevents xUnit's parallel runner from cross-polluting
/// tests via the shared default <c>data/</c> dir. The temp directory is removed on
/// <see cref="DisposeAsync"/> so the test artifacts don't accumulate under <c>%TEMP%</c>.
/// </remarks>
public sealed class FakeServerFactory : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly TestServer _server;
    private readonly string _dataRoot;

    /// <summary>Creates the factory with the supplied option override.</summary>
    public FakeServerFactory(Action<FakeServerOptions>? configure = null)
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), "herald-fakeserver-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);

        _host = new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddHeraldFakeServer(opts =>
                    {
                        opts.Demo.PrintStartupBanner = false;
                        // Per-test isolated directories so xUnit's parallel runner doesn't
                        // see another test's persisted bootstrap or chrome on boot.
                        opts.Demo.LiveViewerDataDirectory = Path.Combine(_dataRoot, "live-viewer");
                        opts.Demo.PipelineConfigDataDirectory = Path.Combine(_dataRoot, "pipelines");
                        configure?.Invoke(opts);
                    });
                    services.AddRouting();
                });
                web.Configure(app =>
                {
                    app.UseExceptionHandler();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapHeraldFakeServer());
                });
            })
            .Build();

        _host.Start();
        _server = _host.GetTestServer();
    }

    /// <summary>Access to the host's service container for assertions that need a service instance.</summary>
    public IServiceProvider Services => _host.Services;

    /// <summary>Creates an <see cref="HttpClient"/> backed by the in-process test server.</summary>
    public HttpClient NewClient() => _server.CreateClient();

    /// <summary>
    /// The temporary data root this factory persists bootstrap + chrome files under.
    /// Useful for tests that want to assert file contents on disk after a CRUD mutation.
    /// </summary>
    public string DataRoot => _dataRoot;

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _server.Dispose();
        await _host.StopAsync().ConfigureAwait(false);
        _host.Dispose();
        // Best-effort cleanup. If a still-open file handle blocks the delete we leave the
        // dir behind — preferable to throwing on test teardown.
        try
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
        catch (IOException)
        {
            // Ignore — the temp dir will be reclaimed by the OS eventually.
        }
        catch (UnauthorizedAccessException)
        {
            // Same disposition.
        }
    }
}
