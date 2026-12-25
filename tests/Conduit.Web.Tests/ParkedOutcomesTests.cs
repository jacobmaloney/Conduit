using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// PARKED-OUTCOMES-KEPT-01 (security review 2026-12-25): an outcome IdentityCenter has not taken survives a restart
/// of the job server, and no key is ever written down or printed with it.
/// </summary>
public class ParkedOutcomesTests
{
    private static string Poller([CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "Conduit.Web", "Services", "IcAgentCommandPollerService.cs")).Replace("\r\n", "\n");

    [Fact]
    public void The_stored_form_round_trips_and_holds_no_key()
    {
        var entry = new ParkedOutcomes.Entry(Guid.NewGuid(), "ApplyObjectWrite", "https://ic.example.com/api/agent/commands/1/complete",
            "{\"success\":true,\"message\":\"Set\"}", null, true, "Set", 2, new DateTime(2026, 12, 25, 15, 0, 0, DateTimeKind.Utc));
        var stored = ParkedOutcomes.Serialize(new[] { entry });
        Assert.Equal(entry, Assert.Single(ParkedOutcomes.Parse(stored)));
        Assert.Contains("\"SharedKey\":false", stored);
        // Which of the endpoint's keys, never a key.
        var fields = typeof(ParkedOutcomes.Entry).GetProperties().Select(p => p.Name).ToList();
        Assert.Equal(new[] { "SharedKey" }, fields.Where(f => f.Contains("Key", StringComparison.OrdinalIgnoreCase)).ToArray());
        Assert.Equal(typeof(bool), typeof(ParkedOutcomes.Entry).GetProperty("SharedKey")!.PropertyType);
    }

    [Theory]
    [InlineData("https://ic.example.com/api/agent/commands/1/complete", "https://ic.example.com", true)]
    [InlineData("https://ic.example.com/api/agent/commands/1/complete", "https://ic.example.com/", true)]
    [InlineData("https://ic.example.com.evil.example/api/x", "https://ic.example.com", false)]
    [InlineData("https://other.example.com/api/x", "https://ic.example.com", false)]
    public void A_report_belongs_to_the_endpoint_whose_address_it_is_under(string url, string baseUrl, bool expected) =>
        Assert.Equal(expected, ParkedOutcomes.BelongsTo(url, baseUrl));

    [Fact]
    public void Unreadable_or_empty_storage_is_nothing_to_send()
    {
        Assert.Empty(ParkedOutcomes.Parse(null));
        Assert.Empty(ParkedOutcomes.Parse("{ not json"));
        Assert.Empty(ParkedOutcomes.Parse("[{\"Id\":\"00000000-0000-0000-0000-000000000000\",\"Url\":\"x\"}]"));
    }

    [Fact]
    public void The_poller_writes_on_every_change_reads_once_before_the_first_report_and_its_holder_prints_no_key()
    {
        var poller = Poller();
        Assert.Contains("private sealed class UnreportedCompletion", poller);
        Assert.DoesNotContain("record UnreportedCompletion", poller);
        Assert.Contains("public override string ToString() => string.Concat(Id.ToString(), \" (\", CommandType, \")\");", poller);

        var park = poller[poller.IndexOf("private async Task ParkAsync(", StringComparison.Ordinal)..];
        Assert.Contains("await SaveParkedAsync();", park[..park.IndexOf("private async Task SaveParkedAsync(", StringComparison.Ordinal)]);
        var report = poller[poller.IndexOf("private async Task ReportParkedAsync(", StringComparison.Ordinal)..];
        report = report[..report.IndexOf("private async Task ConcludeReportAsync(", StringComparison.Ordinal)];
        Assert.StartsWith("private async Task ReportParkedAsync(CancellationToken ct)\n    {\n        await LoadParkedAsync();", report);
        Assert.Contains("if (changed) await SaveParkedAsync();", report);

        // The written form is built field by field, and the key is not one of them.
        var save = poller[poller.IndexOf("private async Task SaveParkedAsync()", StringComparison.Ordinal)..];
        save = save[..save.IndexOf("private async Task LoadParkedAsync()", StringComparison.Ordinal)];
        Assert.DoesNotContain("ApiKey", save);
        // After a restart the key is the endpoint's own, the same one of its two as before.
        Assert.Contains("ApiKey = entry.SharedKey ? endpoint.ApiKey : endpoint.ChannelKey,", poller);
        Assert.Contains("report.SharedKey = endpoint is not null && report.ApiKey == endpoint.ApiKey && report.ApiKey != endpoint.ChannelKey;", poller);
    }
}
