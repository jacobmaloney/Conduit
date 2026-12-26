using System;
using System.IO;
using System.Runtime.CompilerServices;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// AUDIT-DAYS-UTC-01 (walk 2026-12-26): two list saves made at 01:24 and 01:25 UTC were in AuditLogs but not on the
/// Audit Log page. Its default range ended at the server's own midnight (DateTime.Today) while entries are stamped
/// in UTC, and a picked end day was read up to its first instant, so that day showed nothing.
/// </summary>
public class AuditLogDaysTests
{
    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    [Fact]
    public void The_last_day_counts_in_full_and_the_first_from_its_start()
    {
        var (from, before) = AuditLogService.UtcDays(new DateTime(2026, 12, 19, 15, 30, 0), new DateTime(2026, 12, 26));
        Assert.Equal(new DateTime(2026, 12, 19), from);
        Assert.Equal(new DateTime(2026, 12, 27), before);   // an entry at 2026-12-26 01:24 UTC is inside

        var (none, open) = AuditLogService.UtcDays(null, null);
        Assert.Null(none);
        Assert.Null(open);
    }

    [Fact]
    public void The_read_ends_before_the_next_day_and_the_page_counts_days_in_utc()
    {
        var repository = Source("Conduit.DataAccess/Repositories/AuditLogRepository.cs");
        Assert.Equal(5, System.Text.RegularExpressions.Regex.Matches(repository, @"Timestamp < @EndDate\)").Count);
        Assert.DoesNotContain("Timestamp <= @EndDate", repository);

        var service = Source("Conduit.Web/Services/AuditLogService.cs");
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(service, @"var \(from, before\) = UtcDays\(startDate, endDate\);").Count);

        var page = Source("Conduit.Web/Pages/AuditLog.razor");
        Assert.Contains("private DateTime? startDate = DateTime.UtcNow.Date.AddDays(-7);", page);
        Assert.Contains("private DateTime? endDate = DateTime.UtcNow.Date;", page);
        Assert.DoesNotContain("DateTime.Today", page);
    }
}
