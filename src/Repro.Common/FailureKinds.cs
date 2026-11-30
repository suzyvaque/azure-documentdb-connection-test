using System.Net.Sockets;
using MongoDB.Driver;

namespace Repro.Common;

/// <summary>
/// The production symptom: MongoConnectionException / EndOfStreamException or the 30 s connect timeout.
/// Only these count as "REPRODUCED"; other failures (bad config, DNS NXDOMAIN, auth errors) are reported but
/// make a run INCONCLUSIVE at most.
/// </summary>
public static class FailureKinds
{
    public static bool IsTarget(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is MongoConnectionException or EndOfStreamException or TimeoutException or SocketException or MongoExecutionTimeoutException)
                return true;
            if (e is IOException && e.GetType() == typeof(IOException)) return true;
        }
        return false;
    }
}
