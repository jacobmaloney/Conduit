using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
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
/// <param name="ReadMailboxAccess">
/// The connection's own choice to also read what only Exchange PowerShell answers (full access and send-as,
/// litigation hold and archive, list owners), which leaves plain HTTPS for PowerShell on the job server. Off
/// unless ticked. The stored key keeps its first name.
/// </param>
internal sealed record ExchangeOnlineCredentials(string TenantId, string ClientId, string CertificateThumbprint, bool ReadMailboxAccess = false);

internal static class ExchangeOnlineCredentialReader
{
    public const string CredentialName = "exchangeonline";
    public const string ReadMailboxAccessKey = "ReadMailboxAccess";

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
            var readAccess = doc.RootElement.TryGetProperty(ReadMailboxAccessKey, out var flag)
                && (flag.ValueKind == JsonValueKind.True
                    || (flag.ValueKind == JsonValueKind.String && string.Equals(flag.GetString(), "true", StringComparison.OrdinalIgnoreCase)));
            return new ExchangeOnlineCredentials(tenantGuid.ToString("D"), client, thumbprint, readAccess);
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
        try
        {
            var token = await _credential.GetTokenAsync(new TokenRequestContext(new[] { scope }), cancellationToken);
            return token.Token;
        }
        catch (AuthenticationFailedException ex)
        {
            // The library's own message ends at a colon; the reason is one level down. Say it.
            throw new ExchangeReadException(SignInFailure.Describe(ex));
        }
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

/// <summary>
/// One sentence for a sign-in Microsoft refused: its reason code, and for the codes an administrator can act
/// on, what to do. The service's full text is not passed on (it carries trace and correlation identifiers and
/// runs to several lines); the code is enough to look it up.
/// </summary>
internal static class SignInFailure
{
    private static readonly Regex Code = new(@"AADSTS(\d{5,7})", RegexOptions.Compiled);

    public static string Describe(Exception failure)
    {
        for (Exception? e = failure; e is not null; e = e.InnerException)
        {
            var match = Code.Match(e.Message ?? string.Empty);
            if (match.Success) return ForCode(match.Groups[1].Value);
        }

        // No service code anywhere: the innermost message that says something (a network or certificate fault).
        string? last = null;
        for (Exception? e = failure; e is not null; e = e.InnerException)
            if (!string.IsNullOrWhiteSpace(e.Message)) last = e.Message;
        var said = (last ?? failure.GetType().Name).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (said.Length > 240) said = said[..240];
        return $"Exchange Online: the sign-in failed before Microsoft answered. {said}";
    }

    internal static string ForCode(string code)
    {
        var what = code switch
        {
            "700027" => "This certificate is not on the app registration. Upload its public half under Certificates & secrets, or check the thumbprint.",
            "700016" => "No application with this Application (client) ID exists in that directory. Check both IDs.",
            "90002" or "900023" => "No directory with this Directory (tenant) ID was found. Check the ID.",
            "7000222" or "700024" or "700030" => "The certificate is outside its validity dates, or the job server's clock is wrong.",
            "7000215" or "7000216" => "The app registration expects a different kind of credential. This connection signs in with a certificate only.",
            "500011" or "65001" or "7000112" or "500341" =>
                "The app registration is disabled, or the permission or admin consent for this service is missing.",
            "53003" => "A Conditional Access policy blocked the sign-in.",
            _ => "Look the code up in Microsoft's sign-in error reference."
        };
        return $"Exchange Online: Microsoft refused the sign-in (AADSTS{code}). {what}";
    }
}
