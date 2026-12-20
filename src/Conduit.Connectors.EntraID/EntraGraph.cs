using System;
using System.Threading.Tasks;
using Azure.Identity;
using Conduit.Sync.Security;
using Microsoft.Graph;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// The Graph client for a Conduit tenant's stored 'entraid' credential. One place, so the sink and the Intune writer
/// build it the same way. Null when no credential is stored; the caller decides whether that is a failure.
/// </summary>
internal static class EntraGraph
{
    public static async Task<GraphServiceClient?> TryCreateClientAsync(CredentialProtector protector, Guid tenantId)
    {
        var creds = await EntraIDCredentialReader.ReadAsync(protector, tenantId);
        if (creds is null) return null;
        var credential = new ClientSecretCredential(creds.TenantId, creds.ClientId, creds.ClientSecret);
        return new GraphServiceClient(credential, new[] { "https://graph.microsoft.com/.default" });
    }
}
