using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Herald.RestApi.FakeServer.Versioning;

/// <summary>
/// Reads the list of published versions for a package. The one impure seam in the
/// update check, so tests substitute a fake rather than reaching the network.
/// </summary>
public interface INuGetVersionFeed
{
    /// <summary>
    /// Returns every published version string for <paramref name="packageId"/>, or
    /// <see langword="null"/> when the feed could not be read.
    /// </summary>
    /// <remarks>
    /// Null is the ONLY failure signal: implementations never throw for a timeout, a
    /// DNS failure, an error status, or an unparseable body. An offline demo box is a
    /// normal state, not an exception.
    /// </remarks>
    Task<IReadOnlyList<string>?> GetPublishedVersionsAsync(string packageId, CancellationToken cancellationToken);
}
