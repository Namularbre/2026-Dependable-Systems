using System.Net;
using Microsoft.Extensions.Logging;

namespace MerkleLog.Logging.Tests;

public class ProviderTests
{
    private static MerkleLogOptions Options(string dir) => new()
    {
        Url = "http://merkle-log:8080",
        ApiKey = "secret-key",
        SpoolDirectory = dir,
        HostName = "web1",
        AppName = "MyShop.Web",
        MinRetryDelay = TimeSpan.FromMilliseconds(5),
        MaxRetryDelay = TimeSpan.FromMilliseconds(50),
        FlushInterval = TimeSpan.FromMilliseconds(50),
        ShutdownDrainTimeout = TimeSpan.FromSeconds(2),
    };

    private static MerkleLoggerProvider Provider(string dir, FakeMerkleLog fake, List<string>? diagnostics = null) =>
        new(Options(dir), fake, TimeProvider.System, m => { lock (diagnostics ?? []) diagnostics?.Add(m); });

    [Fact]
    public async Task Ships_entries_in_order_with_the_api_key_and_the_source()
    {
        using var dir = new TempDir();
        var fake = new FakeMerkleLog();
        using var provider = Provider(dir.Path, fake);
        var logger = provider.CreateLogger("MyShop.Application.CheckoutService");

        for (int i = 1; i <= 5; i++) logger.LogInformation("Order {Number} placed", i);

        await Wait.Until(() => fake.Stored.Count == 5);
        var entries = fake.Requests.ToList();
        entries.ShouldAllBe(e => e.ApiKey == "secret-key" && e.Source == "web1/MyShop.Web");
        for (int i = 0; i < 5; i++) entries[i].Text.ShouldContain($"[meta sequenceId=\"{i + 1}\"]");
        provider.Status.BufferedBytes.ShouldBe(0);
        provider.Status.Delivered.ShouldBe(5);
    }

    [Fact]
    public async Task Retries_with_the_same_client_id_until_the_service_accepts()
    {
        using var dir = new TempDir();
        var fake = new FakeMerkleLog();
        fake.Then(HttpStatusCode.ServiceUnavailable, retryAfter: TimeSpan.Zero);
        fake.ThenNetworkError();
        fake.Then(HttpStatusCode.InternalServerError);
        var diagnostics = new List<string>();
        using var provider = Provider(dir.Path, fake, diagnostics);

        provider.CreateLogger("Test").LogWarning("important");

        await Wait.Until(() => fake.Stored.Count == 1);
        fake.Requests.Count.ShouldBe(4);
        fake.Requests.Select(r => r.ClientId).Distinct().Count().ShouldBe(1);
        lock (diagnostics)
        {
            diagnostics.ShouldContain(d => d.Contains("cannot deliver"));
            diagnostics.ShouldContain(d => d.Contains("delivery resumed after 3 failed attempt(s)"));
        }
    }

    [Fact]
    public async Task Skips_an_entry_the_service_refuses_and_keeps_it_in_rejected_log()
    {
        using var dir = new TempDir();
        var fake = new FakeMerkleLog();
        fake.Then(HttpStatusCode.BadRequest);
        using var provider = Provider(dir.Path, fake);
        var logger = provider.CreateLogger("Test");

        logger.LogInformation("refused");
        logger.LogInformation("accepted");

        await Wait.Until(() => fake.Stored.Count == 1);
        fake.Stored.Values.Single().Text.ShouldContain("accepted");
        provider.Status.Rejected.ShouldBe(1);
        File.ReadAllText(Path.Combine(dir.Path, "web1", "rejected.log")).ShouldContain("refused");
    }

    [Fact]
    public async Task Keeps_entries_on_disk_while_the_service_is_down_and_sends_them_after_a_restart()
    {
        using var dir = new TempDir();
        var down = new FakeMerkleLog();
        for (int i = 0; i < 1000; i++) down.Then(HttpStatusCode.ServiceUnavailable);

        using (var provider = Provider(dir.Path, down))
        {
            var logger = provider.CreateLogger("Test");
            for (int i = 0; i < 3; i++) logger.LogInformation("while down {I}", i);
            await Wait.Until(() => provider.Status.FailingSince is not null);
            provider.Status.LastError.ShouldNotBeNull().ShouldContain("503");
        } // shutdown: the service is still down, so the entries stay on disk

        var up = new FakeMerkleLog();
        using var restarted = Provider(dir.Path, up);
        restarted.CreateLogger("Test").LogInformation("after restart");

        await Wait.Until(() => up.Stored.Count == 4);
        up.Requests.Select(r => r.Text).Last().ShouldContain("sequenceId=\"4\"");
    }

    [Fact]
    public async Task Drains_the_buffer_on_shutdown()
    {
        using var dir = new TempDir();
        var fake = new FakeMerkleLog();
        var provider = Provider(dir.Path, fake);
        var logger = provider.CreateLogger("Test");
        for (int i = 0; i < 20; i++) logger.LogInformation("entry {I}", i);

        provider.Dispose();

        fake.Stored.Count.ShouldBe(20);
        await Task.CompletedTask;
    }

    [Fact]
    public void Does_nothing_without_an_url()
    {
        using var dir = new TempDir();
        using var provider = new MerkleLoggerProvider(new MerkleLogOptions { SpoolDirectory = dir.Path }, new FakeMerkleLog(), TimeProvider.System, _ => { });
        provider.CreateLogger("Test").IsEnabled(LogLevel.Critical).ShouldBeFalse();
        provider.Status.Enabled.ShouldBeFalse();
        Directory.EnumerateFileSystemEntries(dir.Path).ShouldBeEmpty();
    }

    [Fact]
    public void Never_ships_its_own_logs()
    {
        using var dir = new TempDir();
        using var provider = Provider(dir.Path, new FakeMerkleLog());
        provider.CreateLogger("MerkleLog.Logging.Anything").IsEnabled(LogLevel.Critical).ShouldBeFalse();
    }
}
