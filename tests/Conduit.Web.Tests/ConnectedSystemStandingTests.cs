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
        public override Task<Dictionary<Guid, DateTime>> LastSavedByTenantAsync() => Task.FromResult(new Dictionary<Guid, DateTime>
        {
            [Entra] = new DateTime(2026, 11, 2, 9, 0, 0), [OffEntra] = new DateTime(2026, 1, 1), [Files] = new DateTime(2026, 12, 1),
        });
    }

    private sealed class Reader : IEntraSecretExpiryReader
    {
        public List<Guid> Asked { get; } = new();
        public Func<EntraSecretStanding> Answer { get; set; } = () => new(EntraSecretOutcome.Read, Now.AddDays(20), true, 2);
        public Task<EntraSecretStanding> ReadAsync(Guid tenantId, CancellationToken cancellationToken) { Asked.Add(tenantId); return Task.FromResult(Answer()); }
    }

    private static (ConnectedSystemStandingService Service, Reader Reader) Make()
    {
        ConnectedSystemStandingService.Forget();
        var reader = new Reader();
        return (new ConnectedSystemStandingService(new Tenants(), new Credentials(), reader), reader);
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

        var files = rows.Single(r => r.Id == Files);
        Assert.NotNull(files.CredentialSavedAt);
        Assert.Null(files.SecretStanding);                                   // not an Entra connection: no secret to expire

        Assert.Null(rows.Single(r => r.Id == OffEntra).SecretStanding);      // switched off: not asked
        var bare = rows.Single(r => r.Id == BareEntra);
        Assert.Null(bare.CredentialSavedAt);                                 // nothing stored: not asked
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
    public void The_reported_shape_has_no_place_for_a_secret_and_the_endpoint_needs_authority_over_every_connection()
    {
        var names = string.Join(",", typeof(ConnectedSystemStanding).GetProperties().Select(p => p.Name));
        Assert.Equal("Id,Name,SystemType,IsActive,CredentialSavedAt,SecretStanding,SecretExpiresAt,SecretExpiryExact", names);

        var controller = File.ReadAllText(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "Conduit.Web", "Controllers", "ApiV1ConnectedSystemsController.cs"));
        Assert.Contains("[Authorize]", controller);
        Assert.Contains("if (!tenantContext.IsAdmin)", controller);
        Assert.DoesNotContain("[HttpPost", controller);
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}

[CollectionDefinition("ConnectedSystemStanding", DisableParallelization = true)]
public class ConnectedSystemStandingCollection { }
