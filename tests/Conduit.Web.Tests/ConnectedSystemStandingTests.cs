using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Connectors.EntraID;
using Conduit.Core.Models;
using Conduit.DataAccess;
using Conduit.DataAccess.Repositories;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>CONDUIT-CREDENTIAL-EXPIRY-01: what the job server reports about each connected system's credential.</summary>
[Collection("ConnectedSystemStanding")]
public class ConnectedSystemStandingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Entra = Guid.NewGuid(), Files = Guid.NewGuid(), OffEntra = Guid.NewGuid(), BareEntra = Guid.NewGuid();

    private sealed class Tenants : TenantRepository
    {
        public Tenants() : base(new DatabaseConfig()) { }
        public override Task<List<Tenant>> GetAllAsync(bool includeInactive = false) => Task.FromResult(new List<Tenant>
        {
            new() { Id = DefaultTenantId, Name = "Default", SystemType = "LocalDirectory" },
            new() { Id = Files, Name = "People file", SystemType = "CSV" },
            new() { Id = Entra, Name = "Contoso Entra", SystemType = "EntraID" },
            new() { Id = OffEntra, Name = "Old Entra", SystemType = "EntraID", IsActive = false },
            new() { Id = BareEntra, Name = "New Entra", SystemType = "EntraID" },
        });
    }

    private sealed class Credentials : ConnectionCredentialRepository
    {
        public Credentials() : base(new DatabaseConfig()) { }
        public DateTime EntraSaved { get; set; } = new(2026, 11, 2, 9, 0, 0);
        public override Task<List<(Guid TenantId, string CredentialName, DateTime LastSaved)>> LastSavedAsync() => Task.FromResult(new List<(Guid, string, DateTime)>
        {
            (Entra, "entraid", EntraSaved), (Entra, "another", new DateTime(2026, 12, 20)),
            (OffEntra, "entraid", new DateTime(2026, 1, 1)), (Files, "csv", new DateTime(2026, 12, 1)), (BareEntra, "another", new DateTime(2026, 12, 2)),
        });
    }

    private sealed class Reader : IEntraSecretExpiryReader
    {
        public List<Guid> Asked { get; } = new();
        public Func<EntraSecretStanding> Answer { get; set; } = () => new(EntraSecretOutcome.Read, Now.AddDays(20), true, 2);
        public Task<EntraSecretStanding> ReadAsync(Guid tenantId, CancellationToken cancellationToken) { Asked.Add(tenantId); return Task.FromResult(Answer()); }
    }

    private static (ConnectedSystemStandingService Service, Reader Reader) Make() { var made = MakeAll(); return (made.Service, made.Reader); }

    private static (ConnectedSystemStandingService Service, Reader Reader, Credentials Credentials) MakeAll()
    {
        ConnectedSystemStandingService.Forget();
        var reader = new Reader();
        var credentials = new Credentials();
        return (new ConnectedSystemStandingService(new Tenants(), credentials, reader), reader, credentials);
    }

    [Fact]
    public async Task Only_an_active_Entra_connection_with_a_stored_credential_is_asked_about_its_secret()
    {
        var (service, reader) = Make();
        var rows = await service.ListAsync(Now, CancellationToken.None);

        Assert.Equal(new[] { "Contoso Entra", "New Entra", "Old Entra", "People file" }, rows.Select(r => r.Name));   // the built-in tenant is left out
        Assert.Equal(new[] { Entra }, reader.Asked);

        var entra = rows.Single(r => r.Id == Entra);
        Assert.Equal(("Read", Now.AddDays(20), true), (entra.SecretStanding, entra.SecretExpiresAt!.Value, entra.SecretExpiryExact!.Value));
        Assert.Equal(DateTimeKind.Utc, entra.CredentialSavedAt!.Value.Kind);
        Assert.Equal(new DateTime(2026, 11, 2, 9, 0, 0), entra.CredentialSavedAt.Value);   // the Entra credential's date, not a newer one of another name

        var files = rows.Single(r => r.Id == Files);
        Assert.NotNull(files.CredentialSavedAt);
        Assert.Null(files.SecretStanding);                                   // not an Entra connection: no secret to expire

        Assert.Null(rows.Single(r => r.Id == OffEntra).SecretStanding);      // switched off: not asked
        var bare = rows.Single(r => r.Id == BareEntra);
        Assert.Null(bare.CredentialSavedAt);                                 // no Entra credential stored (only one of another name): not asked
        Assert.Null(bare.SecretStanding);
    }

    [Fact]
    public async Task A_good_answer_is_kept_for_fifteen_minutes_and_a_failed_one_for_two()
    {
        var (service, reader) = Make();
        await service.ListAsync(Now, CancellationToken.None);
        await service.ListAsync(Now.AddMinutes(14), CancellationToken.None);
        Assert.Single(reader.Asked);
        await service.ListAsync(Now.AddMinutes(16), CancellationToken.None);
        Assert.Equal(2, reader.Asked.Count);

        var (failing, failingReader) = Make();
        failingReader.Answer = () => throw new InvalidOperationException("the directory did not answer");
        var rows = await failing.ListAsync(Now, CancellationToken.None);
        Assert.Equal("NotReadable", rows.Single(r => r.Id == Entra).SecretStanding);   // a failed read never fails the list
        await failing.ListAsync(Now.AddMinutes(1), CancellationToken.None);
        Assert.Single(failingReader.Asked);
        await failing.ListAsync(Now.AddMinutes(3), CancellationToken.None);
        Assert.Equal(2, failingReader.Asked.Count);
    }

    [Fact]
    public async Task Saving_the_credential_again_drops_the_kept_answer_and_callers_at_once_ask_Microsoft_once()
    {
        var (service, reader, credentials) = MakeAll();
        await service.ListAsync(Now, CancellationToken.None);
        credentials.EntraSaved = new DateTime(2026, 12, 25, 11, 0, 0);       // a new secret was saved
        await service.ListAsync(Now.AddMinutes(1), CancellationToken.None);
        Assert.Equal(2, reader.Asked.Count);

        var (together, togetherReader) = Make();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => together.ListAsync(Now, CancellationToken.None))));
        Assert.Single(togetherReader.Asked);
    }

    [Fact]
    public void A_secrets_hint_is_read_in_one_file_only()
    {
        var src = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src"));
        var readers = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(string.Join("\n", File.ReadLines(f).Where(line => !line.TrimStart().StartsWith("//"))), @"\bp\.Hint\b|Credential[A-Za-z]*\.Hint\b"))
            .Select(Path.GetFileName).ToList();
        Assert.Equal(new[] { "EntraSecretExpiry.cs" }, readers);
    }

    [Fact]
    public void The_reported_shape_has_no_place_for_a_secret_and_the_endpoint_needs_authority_over_every_connection()
    {
        var names = string.Join(",", typeof(ConnectedSystemStanding).GetProperties().Select(p => p.Name));
        Assert.Equal("Id,Name,SystemType,IsActive,CredentialSavedAt,SecretStanding,SecretExpiresAt,SecretExpiryExact", names);

        var controller = File.ReadAllText(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "Conduit.Web", "Controllers", "ApiV1ConnectedSystemsController.cs"));
        Assert.Contains("[Authorize]", controller);
        Assert.Contains("if (User.Identity?.AuthenticationType != \"ApiToken\") return Forbid();", controller);
        Assert.Contains("if (!tenantContext.IsAdmin)", controller);
        Assert.DoesNotContain("[HttpPost", controller);
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}

[CollectionDefinition("ConnectedSystemStanding", DisableParallelization = true)]
public class ConnectedSystemStandingCollection { }
