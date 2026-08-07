using System.Threading;
using System.Threading.Tasks;

namespace Herald.RestApi.FakeServer.Versioning;

/// <summary>
/// Reports the versions running in this process and whether newer ones are published.
/// </summary>
public interface IVersionAdvisor
{
    /// <summary>
    /// Returns the version envelope. The underlying check runs at most once per
    /// process; every later call returns the same answer without further network use.
    /// Cancelling <paramref name="cancellationToken"/> abandons THIS caller's wait, not
    /// the shared check.
    /// </summary>
    Task<VersionReport> GetReportAsync(CancellationToken cancellationToken);
}
