using MerkleLog.Logging;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MyShop.Web.Infrastructure;

namespace MyShop.Web.Areas.Backoffice.Controllers;

/// <summary>What the audit trail page shows.</summary>
/// <param name="Instance">The pod that rendered the page.</param>
/// <param name="Provider">The log provider of that pod: what it buffered and delivered.</param>
/// <param name="Window">The latest entries of the Merkle log, summarised per source, or <see langword="null"/> when unreadable.</param>
/// <param name="Error">Why the log could not be read.</param>
public sealed record AuditTrailViewModel(string Instance, MerkleLogStatus Provider, LogWindow? Window, string? Error);

/// <summary>
/// Dashboard of the audit trail: which pods write to the Merkle log, how many entries, and whether some were lost
/// (gaps in a pod's sequenceId). Reads the log's public API; the shop only writes to it otherwise.
/// </summary>
[Area("Backoffice")]
[Authorize(Roles = Roles.Admin)]
public sealed class AuditTrailController(
    MerkleLoggerProvider provider,
    IOptions<MerkleLogOptions> options,
    IHttpClientFactory httpClients,
    InstanceInfo instance) : Controller
{
    /// <summary>Name of the HTTP client that reads the log.</summary>
    public const string HttpClientName = "merkle-log-reader";

    /// <summary>How many of the most recent entries are read and analysed.</summary>
    private const int WindowSize = 2000;

    public async Task<IActionResult> Index(CancellationToken ct)
    {
        MerkleLogStatus status = provider.Status;
        if (string.IsNullOrWhiteSpace(options.Value.Url))
            return View(new AuditTrailViewModel(instance.Name, status, null, "Shipping is off: MerkleLog:Url is empty."));

        try
        {
            var reader = new MerkleLogReader(httpClients.CreateClient(HttpClientName));
            LogWindow window = await reader.ReadLatestAsync(WindowSize, ct);
            return View(new AuditTrailViewModel(instance.Name, status, window, null));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return View(new AuditTrailViewModel(instance.Name, status, null, $"Cannot read the Merkle log: {e.Message}"));
        }
    }
}
