using System.Text.Json;
using Conduit.Connectors.ActiveDirectory;
using Conduit.Readers.ActiveDirectory;
using Conduit.Sync.Connectors;
using Conduit.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// IdentityCenter is told where this job server will write, from the same scope the write paths enforce: reported
/// once, again only when it changes, and never when IdentityCenter did not record it.
/// </summary>
public class DirectoryWriteScopeReportJobTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly DateTime Now = new(2026, 12, 8, 18, 0, 0, DateTimeKind.Utc);
    private const string Org = "OU=Organization,DC=corp,DC=local";
    private const string Contacts = "OU=Contacts,OU=Organization,DC=corp,DC=local";

    private sealed class FakeWork : IDirectorySchemaWork
    {
        public string? ConnectionName = "corp-local";
        public Task<IReadOnlyList<DynamicGroupClockTenant>> ActiveDirectoryTenantsAsync() =>
            Task.FromResult<IReadOnlyList<DynamicGroupClockTenant>>(new[] { new DynamicGroupClockTenant(TenantA, "Lab AD") });
        public Task<string?> SourceConnectionNameAsync(Guid tenantId) => Task.FromResult(ConnectionName);
        public Task<IReadOnlyList<DirectorySchemaClass>?> ReadSchemaAsync(Guid tenantId, IReadOnlyList<string> objectClasses, CancellationToken ct) =>
            throw new InvalidOperationException("the scope report never reads a schema");
    }

    private sealed class FakePolicy : ICreationBaseDnPolicy
    {
        public CreationScope Scope = new(new[] { Org }, new[] { Contacts });
        public string? AskedFor;
        public bool ReadFails;
        public Task<CreationScope?> GetScopeIfReadAsync(string sourceConnectionName) { AskedFor = sourceConnectionName; return Task.FromResult(ReadFails ? (CreationScope?)null : Scope); }
        public Task<CreationScope> GetScopeAsync(string sourceConnectionName) { AskedFor = sourceConnectionName; return Task.FromResult(Scope); }
        public Task<(IReadOnlyList<string> Enforced, BaseDnSource Source)> GetEffectiveAsync(string sourceConnectionName) => throw new NotSupportedException();
        public IReadOnlyList<string> GetConfigBaseDns(string sourceConnectionName) => throw new NotSupportedException();
        public IReadOnlyList<string> GetConfiguredConnectionNames() => throw new NotSupportedException();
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

    private static (DirectoryWriteScopeReportJob Job, FakeWork Work, FakePolicy Policy, FakeReporter Reporter) Build()
    {
        var work = new FakeWork();
        var policy = new FakePolicy();
        var reporter = new FakeReporter();
        return (new DirectoryWriteScopeReportJob(work, policy, reporter, NullLogger<DirectoryWriteScopeReportJob>.Instance), work, policy, reporter);
    }

    [Fact]
    public async Task The_report_carries_the_enforced_scope_of_the_connection_by_its_IdentityCenter_name()
    {
        var (job, _, policy, reporter) = Build();
        await job.RunAsync(Now, CancellationToken.None);

        var report = Assert.Single(reporter.Reports);
        Assert.Equal("DirectoryWriteScope", report.CommandType);
        Assert.Equal("corp-local", policy.AskedFor);
        using var payload = JsonDocument.Parse(report.Payload);
        Assert.Equal("corp-local", payload.RootElement.GetProperty("sourceConnectionName").GetString());
        Assert.Equal(new[] { Org }, payload.RootElement.GetProperty("permitted").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(new[] { Contacts }, payload.RootElement.GetProperty("blocked").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public async Task An_unchanged_scope_is_reported_once_and_a_changed_one_again()
    {
        var (job, _, policy, reporter) = Build();
        await job.RunAsync(Now, CancellationToken.None);
        await job.RunAsync(Now, CancellationToken.None);
        Assert.Single(reporter.Reports);

        policy.Scope = new(new[] { Org }, Array.Empty<string>());
        await job.RunAsync(Now, CancellationToken.None);
        Assert.Equal(2, reporter.Reports.Count);
    }

    [Fact]
    public async Task A_report_IdentityCenter_did_not_record_is_sent_again()
    {
        var (job, _, _, reporter) = Build();
        reporter.Accept = false;
        await job.RunAsync(Now, CancellationToken.None);
        reporter.Accept = true;
        await job.RunAsync(Now, CancellationToken.None);
        await job.RunAsync(Now, CancellationToken.None);
        Assert.Equal(2, reporter.Reports.Count);
    }

    [Fact]
    public async Task Lists_that_could_not_be_read_report_nothing_and_the_real_policy_tells_a_failed_read_from_an_empty_list()
    {
        var (job, _, policy, reporter) = Build();
        policy.ReadFails = true;
        await job.RunAsync(Now, CancellationToken.None);
        Assert.Empty(reporter.Reports);

        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Conduit.Web", "Services", "CreationBaseDnPolicy.cs"));
        Assert.Contains("return (none, none, BaseDnSource.None, true);", source);   // the catch of a failed read
        Assert.Contains("return readFailed ? null : new CreationScope(enforced, blocked);", source);
    }

    [Fact]
    public async Task An_unchanged_scope_is_sent_again_after_the_resend_interval()
    {
        var (job, _, _, reporter) = Build();
        await job.RunAsync(Now, CancellationToken.None);
        await job.RunAsync(Now + DirectoryWriteScopeReportJob.ResendEvery - TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Single(reporter.Reports);
        await job.RunAsync(Now + DirectoryWriteScopeReportJob.ResendEvery, CancellationToken.None);
        Assert.Equal(2, reporter.Reports.Count);
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Conduit.Web"))) dir = Path.GetDirectoryName(dir);
        return dir!;
    }

    [Fact]
    public async Task A_connection_with_no_permitted_base_reports_empty_lists()
    {
        var (job, _, policy, reporter) = Build();
        policy.Scope = CreationScope.DenyAll;
        await job.RunAsync(Now, CancellationToken.None);

        using var payload = JsonDocument.Parse(Assert.Single(reporter.Reports).Payload);
        Assert.Equal(0, payload.RootElement.GetProperty("permitted").GetArrayLength());
        Assert.Equal(0, payload.RootElement.GetProperty("blocked").GetArrayLength());
    }

    [Fact]
    public async Task Nothing_is_reported_without_an_IdentityCenter_connection_or_for_an_oversized_list()
    {
        var (job, work, policy, reporter) = Build();
        work.ConnectionName = null;
        await job.RunAsync(Now, CancellationToken.None);
        Assert.Empty(reporter.Reports);

        work.ConnectionName = "corp-local";
        policy.Scope = new(Enumerable.Range(0, DirectoryWriteScopeReportJob.MaxEntries + 1).Select(i => string.Concat("OU=N", i.ToString(), ",", Org)).ToArray(), Array.Empty<string>());
        await job.RunAsync(Now, CancellationToken.None);
        Assert.Empty(reporter.Reports);
    }
}
