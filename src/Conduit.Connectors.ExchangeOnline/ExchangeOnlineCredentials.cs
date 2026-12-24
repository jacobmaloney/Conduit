using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Identity;
using Conduit.Sync.Security;

namespace Conduit.Connectors.ExchangeOnline;

/// <summary>
/// What the connection stores: the organisation, the app registration, and the THUMBPRINT of a certificate that
/// lives in the job server's own certificate store. No secret is stored at all: the private key never leaves the
/// store, and a thumbprint is public.
/// </summary>
internal sealed record ExchangeOnlineCredentials(string TenantId, string ClientId, string CertificateThumbprint);

internal static class ExchangeOnlineCredentialReader
{
    public const string CredentialName = "exchangeonline";

    public static async Task<ExchangeOnlineCredentials?> ReadAsync(CredentialProtector protector, Guid tenantId)
    {
        // The per-project credential name (source first, sink as the fallback), as every other connector reads it.
        var name = CredentialNameContext.Resolve(CredentialName, CredentialSide.Source);
        var raw = await protector.RetrieveAsync(tenantId, name);
        if (string.IsNullOrEmpty(raw))
        {
            var sinkName = CredentialNameContext.Resolve(CredentialName, CredentialSide.Sink);
            if (!string.Equals(sinkName, name, StringComparison.OrdinalIgnoreCase))
                raw = await protector.RetrieveAsync(tenantId, sinkName);
        }
        return Parse(raw);
    }

    internal static ExchangeOnlineCredentials? Parse(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            string? Get(string key) =>
                doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : null;
            var tenant = Get("TenantId");
            var client = Get("ClientId");
            var thumbprint = NormalizeThumbprint(Get("CertificateThumbprint"));
            if (string.IsNullOrEmpty(tenant) || string.IsNullOrEmpty(client) || thumbprint is null) return null;
            // The organisation id goes into an address path, so only a plain GUID is ever accepted.
            if (!Guid.TryParse(tenant, out var tenantGuid)) return null;
            return new ExchangeOnlineCredentials(tenantGuid.ToString("D"), client, thumbprint);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A thumbprint as the certificate dialog shows it may carry spaces, colons or an invisible leading mark.
    /// Returns the 40 hexadecimal characters in capitals, or null when that is not what was typed.
    /// </summary>
    internal static string? NormalizeThumbprint(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed)) return null;
        var hex = new string(typed.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        var others = typed.Count(c => !Uri.IsHexDigit(c) && !char.IsWhiteSpace(c) && c != ':' && c != '-' && c != '\u200e' && c != '\u200f' && c != '\ufeff');
        return hex.Length == 40 && others == 0 ? hex : null;
    }
}

/// <summary>Gives a sign-in token for one service. The real one signs in with the certificate; a test hands back a fixed word.</summary>
internal interface IExchangeTokenSource
{
    Task<string> GetTokenAsync(string scope, CancellationToken cancellationToken);
}

/// <summary>
/// App-only sign-in with a certificate (never a client secret). The certificate is found by thumbprint in the
/// computer's Personal store, then the service account's. The credential object caches tokens and renews them,
/// so asking before every request costs nothing and a long read never outlives its token.
/// </summary>
internal sealed class CertificateTokenSource : IExchangeTokenSource, IDisposable
{
    private readonly X509Certificate2 _certificate;
    private readonly ClientCertificateCredential _credential;

    public CertificateTokenSource(ExchangeOnlineCredentials credentials)
    {
        _certificate = FindCertificate(credentials.CertificateThumbprint);
        _credential = new ClientCertificateCredential(credentials.TenantId, credentials.ClientId, _certificate);
    }

    public async Task<string> GetTokenAsync(string scope, CancellationToken cancellationToken)
    {
        var token = await _credential.GetTokenAsync(new TokenRequestContext(new[] { scope }), cancellationToken);
        return token.Token;
    }

    internal static X509Certificate2 FindCertificate(string thumbprint)
    {
        var foundWithoutKey = false;
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            try
            {
                using var store = new X509Store(StoreName.My, location);
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                foreach (var candidate in store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false))
                {
                    if (candidate.HasPrivateKey) return candidate;
                    foundWithoutKey = true;
                    candidate.Dispose();
                }
            }
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
            {
                // This store does not exist on this machine or cannot be opened by this account: try the next.
            }
        }

        throw new InvalidOperationException(foundWithoutKey
            ? "The certificate with that thumbprint is in the job server's certificate store, but without its private key, or the service account may not read the key."
            : "No certificate with that thumbprint is in the job server's Personal certificate store (computer or service account).");
    }

    public void Dispose() => _certificate.Dispose();
}
