using MerkleLog.Logging;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MyShop.Web.Infrastructure;

/// <summary>
/// Reports the audit trail: Degraded while logs cannot be delivered to the Merkle Log Service (they wait in the disk
/// buffer) or when some were dropped. Never Unhealthy: the shop keeps selling while the log cluster is down.
/// </summary>
public sealed class MerkleLogHealthCheck(MerkleLoggerProvider provider) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        MerkleLogStatus s = provider.Status;
        var data = new Dictionary<string, object>
        {
            ["source"] = s.Source ?? "",
            ["buffered_bytes"] = s.BufferedBytes,
            ["last_acknowledged_sequence"] = s.LastAcknowledgedSequenceId,
            ["delivered"] = s.Delivered,
            ["rejected"] = s.Rejected,
            ["dropped"] = s.Dropped,
        };

        HealthCheckResult result =
            !s.Enabled ? HealthCheckResult.Healthy("Merkle log shipping is off (MerkleLog:Url is empty).") :
            s.Dropped > 0 ? HealthCheckResult.Degraded($"{s.Dropped} log entry(ies) dropped: the disk buffer was full.", data: data) :
            s.FailingSince is { } since ? HealthCheckResult.Degraded($"Logs buffered since {since:O}: {s.LastError}", data: data) :
            HealthCheckResult.Healthy("Logs are delivered to the Merkle log.", data);

        return Task.FromResult(result);
    }
}
