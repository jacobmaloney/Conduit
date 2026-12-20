using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using static Conduit.Connectors.EntraID.GraphRead;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// MFA-REGISTRATION-01 (class "mfaregistration"): one row per user from
/// <c>/reports/authenticationMethods/userRegistrationDetails</c>: whether the person can do multi-factor sign-in, has
/// registered for it, can sign in without a password, can reset their own password, which methods they registered, and whether they hold an admin role. SourceId is the user's Entra object id, so the row
/// joins to the person. Needs AuditLog.Read.All and Entra ID P1 or P2; refused, it warns and emits nothing.
/// </summary>
internal sealed class EntraMfaRegistrationSource
{
    public const string ObjectClassName = "mfaregistration";
    public const string Scope = "AuditLog.Read.All";

    private readonly GraphServiceClient _client;
    private readonly ILogger _logger;

    public EntraMfaRegistrationSource(GraphServiceClient client, ILogger logger)
    {
        _client = client;
        _logger = logger;
    }

    public async IAsyncEnumerable<ConnectorObject> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        UserRegistrationDetailsCollectionResponse? page = null;
        if (!await TryAsync(_logger, ObjectClassName, "reports/authenticationMethods/userRegistrationDetails", Scope,
                () => _client.Reports.AuthenticationMethods.UserRegistrationDetails.GetAsync(cancellationToken: ct),
                x => page = x))
            yield break;

        while (page?.Value != null)
        {
            foreach (var r in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                var o = Build(r);
                if (o != null) yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await _client.Reports.AuthenticationMethods.UserRegistrationDetails
                .WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    internal static ConnectorObject? Build(UserRegistrationDetails r)
    {
        if (string.IsNullOrEmpty(r.Id)) return null;
        var a = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = ObjectClassName,
            ["id"] = r.Id
        };
        Set(a, "displayName", r.UserDisplayName);
        Set(a, "userPrincipalName", r.UserPrincipalName);
        Set(a, "userSourceUniqueId", r.Id);                 // the person's Entra object id
        Set(a, "userType", IntuneSource.Enum(r.UserType));
        Set(a, "isAdmin", r.IsAdmin);
        Set(a, "isMfaCapable", r.IsMfaCapable);
        Set(a, "isMfaRegistered", r.IsMfaRegistered);
        Set(a, "isPasswordlessCapable", r.IsPasswordlessCapable);
        Set(a, "isSsprCapable", r.IsSsprCapable);
        Set(a, "isSsprRegistered", r.IsSsprRegistered);
        if (r.MethodsRegistered is { Count: > 0 }) a["methodsRegistered"] = string.Join(";", r.MethodsRegistered);
        Set(a, "lastUpdatedDateTime", Utc(r.LastUpdatedDateTime));
        return new ConnectorObject { SourceId = r.Id, ObjectClass = ObjectClassName, Attributes = a };
    }
}
