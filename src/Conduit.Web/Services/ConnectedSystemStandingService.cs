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
/// <see cref="KeptAfterFailure"/>) and a page that is reloaded does not ask Microsoft each time. A kept answer is
/// dropped when the credential is saved again, one connection is asked by one caller at a time (the others wait
/// and take the kept answer), and a read that takes longer than <see cref="ReadLimit"/> is given up.
/// </summary>
public sealed class ConnectedSystemStandingService(TenantRepository tenants, ConnectionCredentialRepository credentials, IEntraSecretExpiryReader expiry)
{
    public static readonly TimeSpan Kept = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan KeptAfterFailure = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(20);
    private const string EntraCredentialName = "entraid";
    private static readonly ConcurrentDictionary<Guid, (DateTimeOffset At, DateTime SavedAt, EntraSecretStanding Standing)> Cache = new();
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    public async Task<IReadOnlyList<ConnectedSystemStanding>> ListAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var all = (await tenants.GetAllAsync(includeInactive: true)).Where(t => t.Id != TenantRepository.DefaultTenantId).ToList();
        var saved = await credentials.LastSavedAsync();
        var rows = new List<ConnectedSystemStanding>(all.Count);
        foreach (var system in all.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mine = saved.Where(r => r.TenantId == system.Id).ToList();
            var isEntra = string.Equals(system.SystemType, "EntraID", StringComparison.OrdinalIgnoreCase);
            // An Entra connection's date is that of the credential the secret read uses, not of any other it holds.
            var dated = isEntra ? mine.Where(r => string.Equals(r.CredentialName, EntraCredentialName, StringComparison.OrdinalIgnoreCase)).ToList() : mine;
            DateTime? savedAt = dated.Count == 0 ? null : DateTime.SpecifyKind(dated.Max(r => r.LastSaved), DateTimeKind.Utc);
            EntraSecretStanding? secret = null;
            // Only an active Entra connection with a stored credential is asked about: nothing else has a secret to expire.
            if (system.IsActive && savedAt is not null && isEntra)
                secret = await SecretAsync(system.Id, savedAt.Value, now, cancellationToken);
            rows.Add(new(system.Id, system.Name, system.SystemType, system.IsActive, savedAt,
                secret?.Outcome.ToString(), secret?.ExpiresAt, secret is { Outcome: EntraSecretOutcome.Read, ExpiresAt: not null } ? secret.Exact : null));
        }
        return rows;
    }

    private async Task<EntraSecretStanding> SecretAsync(Guid tenantId, DateTime savedAt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (StillKept(tenantId, savedAt, now) is { } fresh) return fresh;
        var gate = Gates.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Whoever held the gate may have just asked: take that answer and do not ask Microsoft again.
            if (StillKept(tenantId, savedAt, now) is { } justRead) return justRead;
            EntraSecretStanding standing;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(ReadLimit);
            try { standing = await expiry.ReadAsync(tenantId, limit.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { standing = new(EntraSecretOutcome.NotReadable, null, false, 0); }
            catch (Exception ex) when (ex is not OperationCanceledException) { standing = new(EntraSecretOutcome.NotReadable, null, false, 0); }
            Cache[tenantId] = (now, savedAt, standing);
            return standing;
        }
        finally { gate.Release(); }
    }

    private static EntraSecretStanding? StillKept(Guid tenantId, DateTime savedAt, DateTimeOffset now) =>
        Cache.TryGetValue(tenantId, out var kept) && kept.SavedAt == savedAt && now >= kept.At
        && now - kept.At < (kept.Standing.Outcome == EntraSecretOutcome.Read ? Kept : KeptAfterFailure)
            ? kept.Standing : null;

    /// <summary>Forgets every kept answer, so the next list asks again.</summary>
    public static void Forget() => Cache.Clear();
}
