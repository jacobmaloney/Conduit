using Microsoft.Graph.Models;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// ENTRA-READ-GAPS-01 (Jacob 2026-12-25: "compare to what microsoft uses"). Compared with Microsoft's documented
/// properties, the sync asked for 11 of an application's 42, 10 of an enterprise application's 37, 14 of a device's
/// 32 and 6 of a domain's 12. The ones that say something about access, ownership or risk are read here. A value the
/// directory did not send is left out, so an absent one never reads as "No" or as empty.
/// Names: <see cref="Names"/> is every attribute this file can emit per class; the template, the migration that adds
/// them to existing steps and the tests all read it.
/// </summary>
internal static class EntraReadGaps
{
    internal static readonly IReadOnlyDictionary<string, string[]> Names = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["application"] = new[]
        {
            "requestedPermissions", "requestedDelegatedPermissionCount", "requestedApplicationPermissionCount", "requestedResourceAppIds",
            "appRoleNames", "exposedScopeNames", "redirectUris", "homePageUrl", "logoutUrl",
            "implicitAccessTokens", "implicitIdTokens", "isFallbackPublicClient", "verifiedPublisherName", "notes",
            "serviceManagementReference", "disabledByMicrosoftStatus", "groupMembershipClaims", "applicationTemplateId",
            "isDeviceOnlyAuthSupported", "samlMetadataUrl"
        },
        ["servicePrincipal"] = new[]
        {
            "appRoleAssignmentRequired", "tags", "homepage", "loginUrl", "logoutUrl", "replyUrls", "notes",
            "notificationEmailAddresses", "preferredSingleSignOnMode", "verifiedPublisherName", "disabledByMicrosoftStatus",
            "signInAudience", "description", "alternativeNames", "applicationTemplateId", "appRoleNames", "exposedScopeNames"
        },
        ["device"] = new[]
        {
            "deviceOwnership", "enrollmentType", "enrollmentProfileName", "deviceCategory", "profileType", "isRooted",
            "mdmAppId", "complianceExpirationDateTime", "onPremisesSyncEnabled", "onPremisesLastSyncDateTime",
            "systemLabels", "deviceVersion"
        },
        ["domain"] = new[]
        {
            "availabilityStatus", "isAdminManaged", "isRoot", "passwordNotificationWindowInDays", "passwordValidityPeriodInDays",
            "stateStatus", "stateOperation", "stateLastActionDateTime"
        },
    };

    internal static void Apply(Dictionary<string, object?> attrs, Application a)
    {
        if (a.RequiredResourceAccess is { Count: > 0 } required)
        {
            // Scope is a delegated permission (on behalf of a signed-in person); Role is an application permission
            // (the application acting as itself). The ids are Microsoft's; the counts are what a reader needs first.
            var perResource = required.Select(r => new
            {
                resourceAppId = r.ResourceAppId,
                delegated = r.ResourceAccess?.Count(x => string.Equals(x.Type, "Scope", StringComparison.OrdinalIgnoreCase)) ?? 0,
                application = r.ResourceAccess?.Count(x => string.Equals(x.Type, "Role", StringComparison.OrdinalIgnoreCase)) ?? 0,
                permissionIds = r.ResourceAccess?.Where(x => x.Id.HasValue).Select(x => x.Id!.Value.ToString()).ToList() ?? new List<string>()
            }).ToList();
            attrs["requestedPermissions"] = System.Text.Json.JsonSerializer.Serialize(perResource);
            attrs["requestedDelegatedPermissionCount"] = perResource.Sum(r => r.delegated);
            attrs["requestedApplicationPermissionCount"] = perResource.Sum(r => r.application);
            Join(attrs, "requestedResourceAppIds", perResource.Select(r => r.resourceAppId));
        }
        Join(attrs, "appRoleNames", a.AppRoles?.Where(r => r.IsEnabled != false).Select(r => r.Value ?? r.DisplayName));
        Join(attrs, "exposedScopeNames", a.Api?.Oauth2PermissionScopes?.Where(s => s.IsEnabled != false).Select(s => s.Value));
        Join(attrs, "redirectUris", (a.Web?.RedirectUris ?? Enumerable.Empty<string>())
            .Concat(a.Spa?.RedirectUris ?? Enumerable.Empty<string>())
            .Concat(a.PublicClient?.RedirectUris ?? Enumerable.Empty<string>()));
        Text(attrs, "homePageUrl", a.Web?.HomePageUrl);
        Text(attrs, "logoutUrl", a.Web?.LogoutUrl);
        Flag(attrs, "implicitAccessTokens", a.Web?.ImplicitGrantSettings?.EnableAccessTokenIssuance);
        Flag(attrs, "implicitIdTokens", a.Web?.ImplicitGrantSettings?.EnableIdTokenIssuance);
        Flag(attrs, "isFallbackPublicClient", a.IsFallbackPublicClient);
        Text(attrs, "verifiedPublisherName", a.VerifiedPublisher?.DisplayName);
        Text(attrs, "notes", a.Notes);
        Text(attrs, "serviceManagementReference", a.ServiceManagementReference);
        Text(attrs, "disabledByMicrosoftStatus", a.DisabledByMicrosoftStatus);
        Text(attrs, "groupMembershipClaims", a.GroupMembershipClaims);
        Text(attrs, "applicationTemplateId", a.ApplicationTemplateId);
        Flag(attrs, "isDeviceOnlyAuthSupported", a.IsDeviceOnlyAuthSupported);
        Text(attrs, "samlMetadataUrl", a.SamlMetadataUrl);
    }

    internal static void Apply(Dictionary<string, object?> attrs, ServicePrincipal sp)
    {
        Flag(attrs, "appRoleAssignmentRequired", sp.AppRoleAssignmentRequired);
        Join(attrs, "tags", sp.Tags);
        Text(attrs, "homepage", sp.Homepage);
        Text(attrs, "loginUrl", sp.LoginUrl);
        Text(attrs, "logoutUrl", sp.LogoutUrl);
        Join(attrs, "replyUrls", sp.ReplyUrls);
        Text(attrs, "notes", sp.Notes);
        Join(attrs, "notificationEmailAddresses", sp.NotificationEmailAddresses);
        Text(attrs, "preferredSingleSignOnMode", sp.PreferredSingleSignOnMode);
        Text(attrs, "verifiedPublisherName", sp.VerifiedPublisher?.DisplayName);
        Text(attrs, "disabledByMicrosoftStatus", sp.DisabledByMicrosoftStatus);
        Text(attrs, "signInAudience", sp.SignInAudience);
        Text(attrs, "description", sp.Description);
        Join(attrs, "alternativeNames", sp.AlternativeNames);
        Text(attrs, "applicationTemplateId", sp.ApplicationTemplateId);
        Join(attrs, "appRoleNames", sp.AppRoles?.Where(r => r.IsEnabled != false).Select(r => r.Value ?? r.DisplayName));
        Join(attrs, "exposedScopeNames", sp.Oauth2PermissionScopes?.Where(s => s.IsEnabled != false).Select(s => s.Value));
    }

    internal static void Apply(Dictionary<string, object?> attrs, Device d)
    {
        Text(attrs, "deviceOwnership", d.DeviceOwnership);
        Text(attrs, "enrollmentType", d.EnrollmentType);
        Text(attrs, "enrollmentProfileName", d.EnrollmentProfileName);
        Text(attrs, "deviceCategory", d.DeviceCategory);
        Text(attrs, "profileType", d.ProfileType);
        Flag(attrs, "isRooted", d.IsRooted);
        Text(attrs, "mdmAppId", d.MdmAppId);
        When(attrs, "complianceExpirationDateTime", d.ComplianceExpirationDateTime);
        Flag(attrs, "onPremisesSyncEnabled", d.OnPremisesSyncEnabled);
        When(attrs, "onPremisesLastSyncDateTime", d.OnPremisesLastSyncDateTime);
        Join(attrs, "systemLabels", d.SystemLabels);
        if (d.DeviceVersion.HasValue) attrs["deviceVersion"] = d.DeviceVersion.Value;
    }

    internal static void Apply(Dictionary<string, object?> attrs, Domain d)
    {
        Text(attrs, "availabilityStatus", d.AvailabilityStatus);
        Flag(attrs, "isAdminManaged", d.IsAdminManaged);
        Flag(attrs, "isRoot", d.IsRoot);
        if (d.PasswordNotificationWindowInDays.HasValue) attrs["passwordNotificationWindowInDays"] = d.PasswordNotificationWindowInDays.Value;
        if (d.PasswordValidityPeriodInDays.HasValue) attrs["passwordValidityPeriodInDays"] = d.PasswordValidityPeriodInDays.Value;
        Text(attrs, "stateStatus", d.State?.Status);
        Text(attrs, "stateOperation", d.State?.Operation);
        When(attrs, "stateLastActionDateTime", d.State?.LastActionDateTime);
    }

    private static void Text(Dictionary<string, object?> attrs, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) attrs[name] = value.Trim();
    }

    private static void Flag(Dictionary<string, object?> attrs, string name, bool? value)
    {
        if (value.HasValue) attrs[name] = value.Value;
    }

    // UTC, as the other dates this connector sends: IdentityCenter's import drops an offset rather than applying it.
    private static void When(Dictionary<string, object?> attrs, string name, DateTimeOffset? value)
    {
        if (value.HasValue) attrs[name] = value.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Join(Dictionary<string, object?> attrs, string name, IEnumerable<string?>? values)
    {
        var list = values?.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list is { Count: > 0 }) attrs[name] = string.Join(";", list);
    }
}
