using System;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Versioning;

namespace Herald.RestApi.FakeServer;

/// <summary>
/// Top-level configuration for <see cref="FakeServerHost"/>. Operators construct one via the
/// fluent <see cref="FakeServerBuilder"/> surface and pass it to <c>FakeServerHost.Run</c>.
/// </summary>
public sealed class FakeServerOptions
{
    /// <summary>
    /// When true, the host wires the no-auth static principal, seeds tenant + pipeline + components,
    /// and starts the synthetic SSE log feed. Marketing demos and the Dashboard dev loop run with
    /// this set; tests typically don't.
    /// </summary>
    public bool EnableDemoMode { get; set; }

    /// <summary>
    /// Demo-mode tunables. Ignored when <see cref="EnableDemoMode"/> is false.
    /// </summary>
    public DemoOptions Demo { get; set; } = new();

    /// <summary>
    /// When true (the default), the host wires and maps the Enterprise contract
    /// surface (policy / audit / gate) through the reference in-memory doubles.
    /// The OSS DemoApp sets this false: its published package scrubs the
    /// <c>Herald.RestApi.Contracts.Enterprise*</c> assemblies from the publish
    /// output, so the Community demo path must never touch an Enterprise type —
    /// with this off, those assemblies are never loaded.
    /// </summary>
    public bool EnableEnterpriseSurface { get; set; } = true;

    /// <summary>
    /// License-activation host configuration — the trusted-key map and accepted
    /// products the <c>POST /api/system/license/activate</c> endpoint verifies a
    /// submitted token against. Defaults to an empty trusted-key map, so the
    /// server boots waiting (tenancy locked) until a host supplies a key and a
    /// client submits a matching token.
    /// </summary>
    public LicenseActivationOptions LicenseActivation { get; set; } = new();

    /// <summary>
    /// Update-availability check configuration. Enabled by default: the host reads the
    /// public NuGet index once per process to tell the user whether a newer Herald.OSS /
    /// Herald.DemoApp is published. Fail-soft and disableable; see
    /// <c>docs/design/version-visibility.md</c> for the privacy posture.
    /// </summary>
    public UpdateCheckOptions UpdateCheck { get; set; } = new();

    /// <summary>
    /// Optional URL the host binds to. Null leaves Kestrel defaults (whatever ASP.NET Core picks
    /// from launchSettings.json / appsettings.json / the ASPNETCORE_URLS env var).
    /// </summary>
    public string? Url { get; set; }

    /// <summary>
    /// Optional filesystem path to the SPA's root directory (the folder containing
    /// <c>Dashboard.html</c>). When set, the host serves static files from this
    /// directory and falls back to <c>Dashboard.html</c> for unmatched GET requests
    /// so the SPA loads at <c>/</c>.
    /// </summary>
    /// <remarks>
    /// Dev usage: <c>--spa "E:\dev\herald\Modules\Dashboard\ClaudeDesign\Live Viewer"</c>.
    /// For packaged distribution (Max's lane), the files will be embedded and this
    /// field will point at the extracted or embedded-resource path.
    /// </remarks>
    public string? SpaContentRoot { get; set; }
}
