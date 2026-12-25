using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Sync.Security;
using Microsoft.Graph.Models.ODataErrors;

namespace Conduit.Connectors.EntraID;

/// <summary>What was learned about the expiry of the client secret a connection signs in with.</summary>
public enum EntraSecretOutcome
{
    /// <summary>The application's secrets were read.</summary>
    Read,
    /// <summary>No Entra credential is stored for the connection.</summary>
    NoCredential,
    /// <summary>Entra did not let the application read its own record, or the read failed.</summary>
    NotReadable,
}

/// <summary>
/// <see cref="ExpiresAt"/>: when the secret stops working; null when Entra holds none with an end date.
/// <see cref="Exact"/>: true when exactly one of the application's secrets was matched to the stored one, so the
/// date is that secret's; false when it is the earliest end date among several candidates.
/// </summary>
public sealed record EntraSecretStanding(EntraSecretOutcome Outcome, DateTimeOffset? ExpiresAt, bool Exact, int SecretCount);

/// <summary>
/// CONDUIT-CREDENTIAL-EXPIRY-01. An Entra connection signs in with a client secret, and every such secret has an
/// end date set in Entra. When it passes, every sync and every write through that connection fails at once, and
/// nothing warned anyone. This reads the application's own record (the one this connection signs in as) and
/// finds the end date of the secret in use.
///
/// Which secret is in use: Entra keeps a three character hint for each secret. It is compared here, in memory,
/// with the start of the stored secret. This is the ONE place in the job server that reads a hint (a test
/// holds that); the sync's credential metadata still never reads or stores it. This is the ONE place in the job server that reads a hint (a test
/// holds that); the sync's credential metadata still never reads or stores it. The stored secret, the hint and the application id never leave this
/// class: the result carries a date, a flag and a count only, and nothing is logged.
/// </summary>
public static class EntraSecretExpiry
{
    public static async Task<EntraSecretStanding> ReadAsync(CredentialProtector protector, Guid tenantId, CancellationToken cancellationToken)
    {
        try
        {
            var creds = await EntraIDCredentialReader.ReadAsync(protector, tenantId);
            if (creds is null) return new(EntraSecretOutcome.NoCredential, null, false, 0);
            var made = await EntraGraph.TryCreateClientWithAppIdAsync(protector, tenantId);
            if (made is null) return new(EntraSecretOutcome.NoCredential, null, false, 0);
            var app = await made.Value.Client.ApplicationsWithAppId(creds.ClientId)
                .GetAsync(r => r.QueryParameters.Select = new[] { "id", "passwordCredentials" }, cancellationToken);
            var secrets = (app?.PasswordCredentials ?? new())
                .Select(p => (p.Hint, p.EndDateTime)).ToList();
            return Pick(secrets, creds.ClientSecret);
        }
        catch (ODataError)
        {
            return new(EntraSecretOutcome.NotReadable, null, false, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(EntraSecretOutcome.NotReadable, null, false, 0);
        }
    }

    /// <summary>
    /// Chooses the end date to report. One secret whose hint starts the stored secret: that secret's date, exact.
    /// Several, or none (Entra gave no hints): the earliest end date among the candidates, not exact, so the
    /// warning can only come early and never late.
    /// </summary>
    internal static EntraSecretStanding Pick(IReadOnlyList<(string? Hint, DateTimeOffset? End)> secrets, string storedSecret)
    {
        if (secrets.Count == 0) return new(EntraSecretOutcome.Read, null, false, 0);
        var matched = secrets.Where(s => !string.IsNullOrEmpty(s.Hint) && storedSecret.StartsWith(s.Hint!, StringComparison.Ordinal)).ToList();
        if (matched.Count == 1) return new(EntraSecretOutcome.Read, matched[0].End, true, secrets.Count);
        var candidates = matched.Count > 1 ? matched : secrets.ToList();
        var ends = candidates.Where(s => s.End is not null).Select(s => s.End!.Value).ToList();
        return new(EntraSecretOutcome.Read, ends.Count == 0 ? null : ends.Min(), false, secrets.Count);
    }
}
