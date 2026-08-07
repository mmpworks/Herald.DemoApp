using System;

namespace Herald.RestApi.FakeServer.Versioning;

/// <summary>
/// Tunables for the update-availability check. Defaults are the shipped DemoApp
/// answers; a different host (the Herald Dashboard, a paid host) reuses the same
/// advisor by supplying its own package ids and command.
/// </summary>
public sealed class UpdateCheckOptions
{
    /// <summary>
    /// When false the advisor makes no network call at all and every package reports
    /// <c>feedReachable: false</c> with its running version. Set by <c>--no-update-check</c>
    /// for an air-gapped run.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Per-request timeout for the feed lookup. Two seconds: long enough for a healthy
    /// connection, short enough that an offline box notices nothing.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The engine package whose version the user is really watching.</summary>
    public string CorePackageId { get; set; } = "Herald.OSS";

    /// <summary>The installed tool package. Its delta drives the top-level update flag.</summary>
    public string ToolPackageId { get; set; } = "Herald.DemoApp";

    /// <summary>
    /// The exact command a user runs to update, surfaced verbatim so it can be copied.
    /// A dotnet global tool cannot replace its own files while running, so showing the
    /// command is the whole of "allow for an update".
    /// </summary>
    public string UpdateCommand { get; set; } = "dotnet tool update -g Herald.DemoApp";
}
