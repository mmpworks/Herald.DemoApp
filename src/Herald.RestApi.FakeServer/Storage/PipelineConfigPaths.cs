using System.IO;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Resolves on-disk paths for per-pipeline bootstrap JSON files. Mirrors
/// <see cref="LiveViewerStatePaths"/> in shape and discipline — same id-safety regex,
/// same atomic-write expectations — but anchors under a sibling
/// <c>data/pipelines</c> directory so the bootstrap (what QuickLogBuilder produces)
/// and the chrome (what the operator styles in the SPA) live as separate files per
/// the project-pipeline-json-bootstrap-chrome-split memory rule.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a sibling directory and not a sibling file in the same directory:</b> two
/// separate top-level directories let an operator hand-edit either side without
/// accidentally clobbering the other (one <c>cp -r</c> command moves the bootstrap
/// archive; another moves the chrome archive). Tools like <c>jq</c> + <c>find</c>
/// also walk one tree at a time cleanly.
/// </para>
/// <para>
/// <b>Path-traversal defense:</b> tenant/pipeline ids are validated against
/// <see cref="LiveViewerStatePaths.RequireSafeId"/> — the same gate the chrome
/// side uses. The two stores share the safety contract so a hostile id is rejected
/// at the boundary regardless of which file we're about to write.
/// </para>
/// </remarks>
internal static class PipelineConfigPaths
{
    /// <summary>
    /// Default subdirectory under the host's content root where bootstrap files live.
    /// Sibling to <see cref="LiveViewerStatePaths.DefaultRelativeDirectory"/>.
    /// </summary>
    public const string DefaultRelativeDirectory = "data/pipelines";

    /// <summary>File extension applied to every per-pipeline bootstrap file.</summary>
    public const string FileExtension = ".json";

    /// <summary>
    /// Resolves the absolute file path for the (tenant, pipeline) pair. Validates both
    /// ids against the shared safe-id regex before constructing the path. Creates the
    /// per-tenant directory on demand.
    /// </summary>
    public static string ResolveFilePath(
        string dataDirectory,
        TenantId tenantId,
        PipelineId pipelineId)
    {
        System.ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var safeTenant = LiveViewerStatePaths.RequireSafeId(tenantId.Value, "tenantId");
        var safePipeline = LiveViewerStatePaths.RequireSafeId(pipelineId.Value, "pipelineId");
        var tenantDir = Path.Combine(dataDirectory, safeTenant);
        Directory.CreateDirectory(tenantDir);
        return Path.Combine(tenantDir, safePipeline + FileExtension);
    }

    /// <summary>
    /// Resolves the data directory from a relative or absolute path against the host's
    /// content root. Relative paths anchor under <paramref name="contentRoot"/>; absolute
    /// paths pass through (operators may point at a shared volume in a container).
    /// </summary>
    public static string ResolveDataDirectory(string contentRoot, string? configuredDirectory)
    {
        System.ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        var relativeOrAbsolute = string.IsNullOrWhiteSpace(configuredDirectory)
            ? DefaultRelativeDirectory
            : configuredDirectory!;
        return Path.IsPathRooted(relativeOrAbsolute)
            ? relativeOrAbsolute
            : Path.Combine(contentRoot, relativeOrAbsolute);
    }
}
