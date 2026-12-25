using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Connectors.EntraID;
using Conduit.DataAccess.Repositories;
using Conduit.Sync.Security;

namespace Conduit.Web.Services;

/// <summary>
/// One connected system as the governance layer may see it. No credential, client id or hint is here: only when
/// the stored credential was last saved and, for an Entra connection, when its client secret stops working.
/// <see cref="SecretStanding"/>: Read, NoCredential or NotReadable for an Entra connection; null for any other.
/// </summary>
public sealed record ConnectedSystemStanding(Guid Id, string Name, string SystemType, bool IsActive,
    DateTime? CredentialSavedAt, string? SecretStanding, DateTimeOffset? SecretExpiresAt, bool? SecretExpiryExact);

/// <summary>Reads one Entra connection's secret expiry; a seam so the service is tested without a tenant.</summary>
public interface IEntraSecretExpiryReader
{
    Task<EntraSecretStanding> ReadAsync(Guid tenantId, CancellationToken cancellationToken);
}

public sealed class EntraSecretExpiryReader(CredentialProtector protector) : IEntraSecretExpiryReader
{
    public Task<EntraSecretStanding> ReadAsync(Guid tenantId, CancellationToken cancellationToken) =>
        EntraSecretExpiry.ReadAsync(protector, tenantId, cancellationToken);
}

/// <summary>
/// CONDUIT-CREDENTIAL-EXPIRY-01: the connected systems with what is known about their credentials. An Entra
/// connection costs one call to Microsoft, so its answer is kept for <see cref="Kept"/> (a failed read for
/// <see cref="KeptAfterFailure"/>) and a page that is reloaded does not ask Microsoft each time.
/// </summary>
public sealed class ConnectedSystemStandingService(TenantRepository tenants, ConnectionCredentialRepository credentials, IEntraSecretExpiryReader expiry)
{
    public static readonly TimeSpan Kept = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan KeptAfterFailure = TimeSpan.FromMinutes(2);
    private static readonly ConcurrentDictionary<Guid, (DateTimeOffset At, EntraSecretStanding Standing)> Cache = new();

    public async Task<IReadOnlyList<ConnectedSystemStanding>> ListAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var all = (await tenants.GetAllAsync(includeInactive: true)).Where(t => t.Id != TenantRepository.DefaultTenantId).ToList();
        var saved = await credentials.LastSavedByTenantAsync();
        var rows = new List<ConnectedSystemStanding>(all.Count);
        foreach (var system in all.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateTime? savedAt = saved.TryGetValue(system.Id, out var at) ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
            EntraSecretStanding? secret = null;
            // Only an active Entra connection with a stored credential is asked about: nothing else has a secret to expire.
            if (system.IsActive && savedAt is not null && string.Equals(system.SystemType, "EntraID", StringComparison.OrdinalIgnoreCase))
                secret = await SecretAsync(system.Id, now, cancellationToken);
            rows.Add(new(system.Id, system.Name, system.SystemType, system.IsActive, savedAt,
                secret?.Outcome.ToString(), secret?.ExpiresAt, secret is { Outcome: EntraSecretOutcome.Read, ExpiresAt: not null } ? secret.Exact : null));
        }
        return rows;
    }

    private async Task<EntraSecretStanding> SecretAsync(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (Cache.TryGetValue(tenantId, out var kept) && now - kept.At < (kept.Standing.Outcome == EntraSecretOutcome.Read ? Kept : KeptAfterFailure) && now >= kept.At)
            return kept.Standing;
        EntraSecretStanding standing;
        try { standing = await expiry.ReadAsync(tenantId, cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { standing = new(EntraSecretOutcome.NotReadable, null, false, 0); }
        Cache[tenantId] = (now, standing);
        return standing;
    }

    /// <summary>Forgets every kept answer, so the next list asks again.</summary>
    public static void Forget() => Cache.Clear();
}
