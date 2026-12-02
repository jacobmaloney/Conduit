using System.Text.Json;
using Conduit.Connectors.ActiveDirectory;
using Conduit.Sync.Connectors;
using Conduit.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// The directory's own schema reaches IdentityCenter from the agent that holds the bind: what a class may carry is
/// worked out from the schema's own rows, and the report goes once and again only when the schema changed. A read
/// that fails or comes back short reports nothing, so the schema already held is never replaced by a partial one.
/// </summary>
public class DirectorySchemaReportJobTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly DateTime Now = new(2026, 12, 2, 18, 0, 0, DateTimeKind.Utc);

    private sealed class FakeWork : IDirectorySchemaWork
    {
        public string? ConnectionName = "corp-local";
        public IReadOnlyList<DirectorySchemaClass>? Schema;
        public bool Throws;
        public int Reads;
        public Task<IReadOnlyList<DynamicGroupClockTenant>> ActiveDirectoryTenantsAsync() =>
            Task.FromResult<IReadOnlyList<DynamicGroupClockTenant>>(new[] { new DynamicGroupClockTenant(TenantA, "Lab AD") });
        public Task<string?> SourceConnectionNameAsync(Guid tenantId) => Task.FromResult(ConnectionName);
        public Task<IReadOnlyList<DirectorySchemaClass>?> ReadSchemaAsync(Guid tenantId, IReadOnlyList<string> objectClasses, CancellationToken ct)
        {
            Reads++;
            if (Throws) throw new InvalidOperationException("the directory is down");
            return Task.FromResult(Schema);
        }
    }

    private sealed class FakeReporter : IAgentWriteReporter
    {
        public readonly List<(string CommandType, string Payload, string Message)> Reports = new();
        public bool Accept = true;
        public Task<bool> ReportAsync(string commandType, string payloadJson, string resultJson, bool success, string message, CancellationToken ct)
        {
            Reports.Add((commandType, payloadJson, message));
            return Task.FromResult(Accept);
        }
    }

    private static DirectorySchemaClass Class(string name, params string[] attributes) =>
        new(name, attributes.Select(a => new DirectorySchemaAttribute(a, "String", true, false)).ToList());

    private static IReadOnlyList<DirectorySchemaClass> Full(params string[] extraUserAttributes) =>
        DirectorySchemaReportJob.Classes.Select(c => c == "user" ? Class(c, new[] { "sAMAccountName", "mail" }.Concat(extraUserAttributes).ToArray()) : Class(c, "cn")).ToList();

    private static (DirectorySchemaReportJob Job, FakeWork Work, FakeReporter Reporter) Build()
    {
        var work = new FakeWork { Schema = Full() };
        var reporter = new FakeReporter();
        return (new DirectorySchemaReportJob(work, reporter, NullLogger<DirectorySchemaReportJob>.Instance), work, reporter);
    }

    // ── What a class may carry ───────────────────────────────────────────────

    [Fact]
    public void A_class_carries_its_own_attributes_its_superclasses_and_every_auxiliary_classes_on_the_way()
    {
        var classes = new Dictionary<string, ActiveDirectorySchemaReader.ClassRow>(StringComparer.OrdinalIgnoreCase)
        {
            ["top"] = new("top", "top", Array.Empty<string>(), new[] { "cn", "objectGUID" }),
            ["person"] = new("person", "top", Array.Empty<string>(), new[] { "sn" }),
            ["organizationalPerson"] = new("organizationalPerson", "person", Array.Empty<string>(), new[] { "title" }),
            ["user"] = new("user", "organizationalPerson", new[] { "securityPrincipal", "mailRecipient" }, new[] { "userPrincipalName", "undefinedByTheSchema" }),
            ["securityPrincipal"] = new("securityPrincipal", "top", Array.Empty<string>(), new[] { "sAMAccountName" }),
            ["mailRecipient"] = new("mailRecipient", "top", new[] { "extended" }, new[] { "mail" }),
            ["extended"] = new("extended", "top", Array.Empty<string>(), new[] { "extensionAttribute8" }),
            ["group"] = new("group", "top", Array.Empty<string>(), new[] { "member" }),
        };
        var attributes = new[] { "cn", "objectGUID", "sn", "title", "userPrincipalName", "sAMAccountName", "mail", "extensionAttribute8", "member" }
            .ToDictionary(n => n, n => new DirectorySchemaAttribute(n, "String", true, false), StringComparer.OrdinalIgnoreCase);

        var user = ActiveDirectorySchemaReader.Resolve(classes, attributes, "user").Select(a => a.Name).ToList();

        Assert.Equal(new[] { "cn", "extensionAttribute8", "mail", "objectGUID", "sAMAccountName", "sn", "title", "userPrincipalName" }, user);
        Assert.DoesNotContain("member", user);                 // another class's
        Assert.DoesNotContain("undefinedByTheSchema", user);   // named by the class, not defined
        Assert.Empty(ActiveDirectorySchemaReader.Resolve(classes, attributes, "noSuchClass"));
    }

    [Theory]
    [InlineData("2.5.5.12", "String")]
    [InlineData("2.5.5.1", "DN")]
    [InlineData("2.5.5.8", "Boolean")]
    [InlineData("2.5.5.9", "Integer")]
    [InlineData("2.5.5.16", "LargeInteger")]
    [InlineData("2.5.5.11", "DateTime")]
    [InlineData("2.5.5.10", "Binary")]
    [InlineData("2.5.5.17", "Sid")]
    [InlineData("2.5.5.99", "Other")]
    [InlineData(null, "Other")]
    public void A_syntax_is_named_in_the_products_words(string? oid, string expected) =>
        Assert.Equal(expected, ActiveDirectorySchemaReader.SyntaxOf(oid));

    // ── The report ───────────────────────────────────────────────────────────

    [Fact]
    public async Task The_schema_is_reported_once_with_every_class_and_attribute_and_not_again_while_it_is_the_same()
    {
        var (job, work, reporter) = Build();

        await job.RunAsync(Now, CancellationToken.None);

        var report = Assert.Single(reporter.Reports);
        Assert.Equal("DirectorySchemaCensus", report.CommandType);
        var root = JsonDocument.Parse(report.Payload).RootElement;
        Assert.Equal("corp-local", root.GetProperty("sourceConnectionName").GetString());
        Assert.Equal(DirectorySchemaReportJob.Classes, root.GetProperty("classes").EnumerateArray().Select(c => c.GetProperty("objectClass").GetString()));
        var mail = root.GetProperty("classes")[0].GetProperty("attributes").EnumerateArray().Single(a => a.GetProperty("name").GetString() == "mail");
        Assert.Equal("String", mail.GetProperty("syntax").GetString());
        Assert.True(mail.GetProperty("single").GetBoolean());
        Assert.False(mail.GetProperty("constructed").GetBoolean());

        // Within the re-read interval nothing is read; after it the same schema is read and not reported again.
        await job.RunAsync(Now.AddMinutes(5), CancellationToken.None);
        Assert.Equal(1, work.Reads);
        await job.RunAsync(Now + DirectorySchemaReportJob.RereadEvery, CancellationToken.None);
        Assert.Equal(2, work.Reads);
        Assert.Single(reporter.Reports);
    }

    [Fact]
    public async Task An_extended_schema_is_reported_at_the_next_read()
    {
        var (job, work, reporter) = Build();
        await job.RunAsync(Now, CancellationToken.None);

        work.Schema = Full("contosoBadgeNumber");
        await job.RunAsync(Now + DirectorySchemaReportJob.RereadEvery, CancellationToken.None);

        Assert.Equal(2, reporter.Reports.Count);
        Assert.Contains("contosoBadgeNumber", reporter.Reports[1].Payload);
    }

    [Fact]
    public async Task A_read_that_fails_or_comes_back_short_reports_nothing_and_is_tried_again_next_tick()
    {
        var (job, work, reporter) = Build();

        work.Throws = true;
        await job.RunAsync(Now, CancellationToken.None);
        work.Throws = false;
        work.Schema = Full().Select(c => c.ObjectClass == "group" ? new DirectorySchemaClass("group", Array.Empty<DirectorySchemaAttribute>()) : c).ToList();
        await job.RunAsync(Now.AddMinutes(5), CancellationToken.None);
        work.Schema = null;   // the connector has no reader
        await job.RunAsync(Now.AddMinutes(10), CancellationToken.None);
        Assert.Empty(reporter.Reports);

        work.Schema = Full();
        await job.RunAsync(Now.AddMinutes(15), CancellationToken.None);
        Assert.Single(reporter.Reports);
        Assert.Equal(4, work.Reads);
    }

    [Fact]
    public async Task A_report_that_was_not_recorded_is_sent_again_next_tick_and_a_connection_with_no_name_waits()
    {
        var (job, work, reporter) = Build();

        reporter.Accept = false;
        await job.RunAsync(Now, CancellationToken.None);
        reporter.Accept = true;
        await job.RunAsync(Now.AddMinutes(5), CancellationToken.None);
        await job.RunAsync(Now.AddMinutes(10), CancellationToken.None);
        Assert.Equal(2, reporter.Reports.Count);

        var (unnamed, unnamedWork, unnamedReporter) = Build();
        unnamedWork.ConnectionName = null;
        await unnamed.RunAsync(Now, CancellationToken.None);
        Assert.Empty(unnamedReporter.Reports);
        Assert.Equal(0, unnamedWork.Reads);
    }
}
