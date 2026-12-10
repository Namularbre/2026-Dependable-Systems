using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MyShop.Web.Infrastructure;

/// <summary>Writes <c>/health</c> as JSON: the overall status, then each check with its description and data.</summary>
public static class HealthJson
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        var body = new
        {
            status = report.Status.ToString(),
            instance = context.RequestServices.GetRequiredService<InstanceInfo>().Name,
            checks = report.Entries.ToDictionary(
                e => e.Key,
                e => new { status = e.Value.Status.ToString(), description = e.Value.Description, data = e.Value.Data }),
        };
        return JsonSerializer.SerializeAsync(context.Response.Body, body, Options, context.RequestAborted);
    }
}
