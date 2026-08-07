using System.Reflection;

namespace Herald.RestApi.FakeServer.Versioning;

/// <summary>
/// Reads the versions actually loaded in this process. Nothing here is hardcoded:
/// a local dev build binding the sibling Herald.OSS project reports the sibling
/// version, not a stale package pin.
/// </summary>
public static class RunningVersions
{
    /// <summary>
    /// The Herald.OSS version in this process, from the loaded Herald.OSS assembly's
    /// informational version (Herald.OSS reads it for us).
    /// </summary>
    public static string HeraldCore => MMP.Herald.HeraldVersion.Version;

    /// <summary>
    /// The installed tool version, from the entry assembly's informational version.
    /// Falls back to this assembly when there is no entry assembly (a native host).
    /// </summary>
    /// <remarks>
    /// Under a test runner the entry assembly is the runner, so this reports the
    /// runner's version. That is correct-by-construction for the shipped tool, where
    /// the entry assembly IS the tool, and harmless in a test host where nobody is
    /// being offered an update.
    /// </remarks>
    public static string Tool =>
        ReadInformationalVersion(Assembly.GetEntryAssembly())
        ?? ReadInformationalVersion(typeof(RunningVersions).Assembly)
        ?? "0.0.0";

    /// <summary>
    /// Pulls the informational version off an assembly and drops any <c>+build</c>
    /// metadata suffix, so a source-linked build reports "0.12.11" rather than
    /// "0.12.11+9a3f2c1".
    /// </summary>
    private static string? ReadInformationalVersion(Assembly? assembly)
    {
        var informational = assembly
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (string.IsNullOrEmpty(informational))
        {
            return assembly?.GetName().Version?.ToString(3);
        }

        var plus = informational!.IndexOf('+');
        return plus >= 0 ? informational.Substring(0, plus) : informational;
    }
}
