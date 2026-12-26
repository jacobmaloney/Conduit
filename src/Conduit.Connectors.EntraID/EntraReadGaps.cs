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
        ["user"] = new[]
        {
            "otherMails", "signInIdentities", "identityIssuers", "passwordPolicies", "passwordNeverExpires", "strongPasswordDisabled",
            "onPremisesLastSyncDateTime", "onPremisesDomainName", "onPremisesUserPrincipalName", "onPremisesSecurityIdentifier",
            "securityIdentifier", "imAddresses", "ageGroup", "preferredDataLocation", "externalUserStateChangeDateTime",
            "signInSessionsValidFromDateTime", "assignedLicenseCount", "assignedLicenseSkuIds", "licenseAssignedByGroupCount",
            "licenseErrorCount", "licenseErrors", "onPremisesProvisioningErrorCount", "serviceProvisioningErrorCount"
        },
        ["group"] = new[]
        {
            "visibility", "membershipRule", "membershipRuleProcessingState", "expirationDateTime", "renewedDateTime",
            "classification", "onPremisesLastSyncDateTime", "onPremisesDomainName", "onPremisesNetBiosName",
            "onPremisesSecurityIdentifier", "securityIdentifier", "preferredDataLocation", "preferredLanguage",
            "resourceProvisioningOptions", "resourceBehaviorOptions", "assignedLicenseCount", "assignedLicenseSkuIds",
            "sensitivityLabels", "onPremisesProvisioningErrorCount", "serviceProvisioningErrorCount", "theme"
        },
        ["domain"] = new[]
        {
            "availabilityStatus", "isAdminManaged", "isRoot", "passwordNotificationWindowInDays", "passwordValidityPeriodInDays",
            "stateStatus", "stateOperation", "stateLastActionDateTime"
        },
    };

    /// <summary>
    /// ENTRA-LEAVE-DATE-01 (Jacob granted User-LifeCycleInfo.Read.All on 2026-12-26; CustomSecAttributeAssignment was
    /// already granted): a person's leave date and their custom security attributes. Kept apart from <see cref="Names"/>
    /// because migration 49, not 48, adds them to existing steps.
    /// </summary>
    internal static readonly string[] UserLifecycleNames = { "employeeLeaveDateTime", "customSecurityAttributes", "customSecurityAttributeCount" };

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

    internal static void Apply(Dictionary<string, object?> attrs, User u)
    {
        Join(attrs, "otherMails", u.OtherMails);
        if (u.Identities is { Count: > 0 } identities)
        {
            // How the person signs in: their own organisation's name, or an email, phone or federated identity.
            Join(attrs, "signInIdentities", identities.Select(i => string.Concat(i.SignInType, " at ", i.Issuer, ": ", i.IssuerAssignedId)));
            Join(attrs, "identityIssuers", identities.Select(i => i.Issuer));
        }
        if (!string.IsNullOrWhiteSpace(u.PasswordPolicies))
        {
            attrs["passwordPolicies"] = u.PasswordPolicies.Trim();
            attrs["passwordNeverExpires"] = u.PasswordPolicies.Contains("DisablePasswordExpiration", StringComparison.OrdinalIgnoreCase);
            attrs["strongPasswordDisabled"] = u.PasswordPolicies.Contains("DisableStrongPassword", StringComparison.OrdinalIgnoreCase);
        }
        When(attrs, "onPremisesLastSyncDateTime", u.OnPremisesLastSyncDateTime);
        Text(attrs, "onPremisesDomainName", u.OnPremisesDomainName);
        Text(attrs, "onPremisesUserPrincipalName", u.OnPremisesUserPrincipalName);
        Text(attrs, "onPremisesSecurityIdentifier", u.OnPremisesSecurityIdentifier);
        Text(attrs, "securityIdentifier", u.SecurityIdentifier);
        Join(attrs, "imAddresses", u.ImAddresses);
        Text(attrs, "ageGroup", u.AgeGroup);
        Text(attrs, "preferredDataLocation", u.PreferredDataLocation);
        When(attrs, "externalUserStateChangeDateTime", u.ExternalUserStateChangeDateTime);
        When(attrs, "signInSessionsValidFromDateTime", u.SignInSessionsValidFromDateTime);
        Licences(attrs, u.AssignedLicenses);
        if (u.LicenseAssignmentStates is { } states)
        {
            attrs["licenseAssignedByGroupCount"] = states.Count(s => !string.IsNullOrWhiteSpace(s.AssignedByGroup));
            var errors = states.Where(s => !string.IsNullOrWhiteSpace(s.Error) && !string.Equals(s.Error, "None", StringComparison.OrdinalIgnoreCase)).ToList();
            attrs["licenseErrorCount"] = errors.Count;
            Join(attrs, "licenseErrors", errors.Select(s => s.Error));
        }
        if (u.OnPremisesProvisioningErrors is { } onPremisesErrors) attrs["onPremisesProvisioningErrorCount"] = onPremisesErrors.Count;
        if (u.ServiceProvisioningErrors is { } serviceErrors) attrs["serviceProvisioningErrorCount"] = serviceErrors.Count;
        When(attrs, "employeeLeaveDateTime", u.EmployeeLeaveDateTime);
        SecurityAttributes(attrs, u.CustomSecurityAttributes?.AdditionalData);
    }

    // Custom security attributes come as attribute sets, each a bag of named values beside its "@odata.type" markers:
    // { "Engineering": { "Project@odata.type": "#Collection(String)", "Project": ["Baker", "Cascade"], "Level": 3 } }.
    // Each value is said as Set.Attribute=value (a list joined with commas), and the count says how many were read.
    // A person Graph sent no attributes for is left out, so an absent value never reads as "none".
    internal static void SecurityAttributes(Dictionary<string, object?> attrs, IDictionary<string, object>? sets)
    {
        if (sets is null) return;
        var pairs = new List<string>();
        foreach (var (setName, setValue) in sets)
        {
            if (setName.Contains('@')) continue;
            foreach (var (attribute, value) in Members(setValue))
            {
                if (attribute.Contains('@')) continue;
                var said = string.Join(",", Values(value).Where(v => !string.IsNullOrWhiteSpace(v)));
                if (said.Length > 0) pairs.Add(string.Concat(setName, ".", attribute, "=", said));
            }
        }
        attrs["customSecurityAttributeCount"] = pairs.Count;
        if (pairs.Count > 0) attrs["customSecurityAttributes"] = string.Join(";", pairs.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
    }

    private static IEnumerable<(string Name, object? Value)> Members(object? value) => value switch
    {
        Microsoft.Kiota.Abstractions.Serialization.UntypedObject o => o.GetValue().Select(kv => (kv.Key, (object?)kv.Value)),
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Object } json => json.EnumerateObject().Select(p => (p.Name, (object?)p.Value)),
        IDictionary<string, object> plain => plain.Select(kv => (kv.Key, (object?)kv.Value)),
        _ => Enumerable.Empty<(string, object?)>()
    };

    private static IEnumerable<string?> Values(object? value) => value switch
    {
        null => Enumerable.Empty<string?>(),
        Microsoft.Kiota.Abstractions.Serialization.UntypedArray array => array.GetValue().SelectMany(Values),
        Microsoft.Kiota.Abstractions.Serialization.UntypedString s => new[] { s.GetValue() },
        Microsoft.Kiota.Abstractions.Serialization.UntypedBoolean b => new[] { b.GetValue() ? "true" : "false" },
        Microsoft.Kiota.Abstractions.Serialization.UntypedInteger i => new[] { i.GetValue().ToString(System.Globalization.CultureInfo.InvariantCulture) },
        Microsoft.Kiota.Abstractions.Serialization.UntypedLong l => new[] { l.GetValue().ToString(System.Globalization.CultureInfo.InvariantCulture) },
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Array } json => json.EnumerateArray().SelectMany(e => Values(e)),
        System.Text.Json.JsonElement json => new[] { json.ValueKind == System.Text.Json.JsonValueKind.String ? json.GetString() : json.GetRawText() },
        string text => new[] { text },
        IEnumerable<string> list => list,
        bool flag => new[] { flag ? "true" : "false" },
        _ => new[] { System.Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) }
    };

    internal static void Apply(Dictionary<string, object?> attrs, Group g)
    {
        Text(attrs, "visibility", g.Visibility);
        Text(attrs, "membershipRule", g.MembershipRule);
        Text(attrs, "membershipRuleProcessingState", g.MembershipRuleProcessingState);
        When(attrs, "expirationDateTime", g.ExpirationDateTime);
        When(attrs, "renewedDateTime", g.RenewedDateTime);
        Text(attrs, "classification", g.Classification);
        When(attrs, "onPremisesLastSyncDateTime", g.OnPremisesLastSyncDateTime);
        Text(attrs, "onPremisesDomainName", g.OnPremisesDomainName);
        Text(attrs, "onPremisesNetBiosName", g.OnPremisesNetBiosName);
        Text(attrs, "onPremisesSecurityIdentifier", g.OnPremisesSecurityIdentifier);
        Text(attrs, "securityIdentifier", g.SecurityIdentifier);
        Text(attrs, "preferredDataLocation", g.PreferredDataLocation);
        Text(attrs, "preferredLanguage", g.PreferredLanguage);
        Join(attrs, "resourceProvisioningOptions", Strings(g.AdditionalData, "resourceProvisioningOptions"));   // beside the SDK model
        Join(attrs, "resourceBehaviorOptions", Strings(g.AdditionalData, "resourceBehaviorOptions"));
        Licences(attrs, g.AssignedLicenses);
        Join(attrs, "sensitivityLabels", g.AssignedLabels?.Select(l => l.DisplayName ?? l.LabelId));
        if (g.OnPremisesProvisioningErrors is { } onPremisesErrors) attrs["onPremisesProvisioningErrorCount"] = onPremisesErrors.Count;
        if (g.ServiceProvisioningErrors is { } serviceErrors) attrs["serviceProvisioningErrorCount"] = serviceErrors.Count;
        Text(attrs, "theme", g.Theme);
    }

    // A list that was read is said even when it is empty (0 licences); one that was not read is left out.
    private static void Licences(Dictionary<string, object?> attrs, List<AssignedLicense>? licences)
    {
        if (licences is null) return;
        attrs["assignedLicenseCount"] = licences.Count;
        Join(attrs, "assignedLicenseSkuIds", licences.Where(l => l.SkuId.HasValue).Select(l => l.SkuId!.Value.ToString()));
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

    /// <summary>A list of strings Microsoft returned beside the SDK's model (an untyped array, or plain values in tests).</summary>
    internal static IEnumerable<string?>? Strings(IDictionary<string, object>? additional, string name)
    {
        if (additional is null || !additional.TryGetValue(name, out var value) || value is null) return null;
        return value switch
        {
            Microsoft.Kiota.Abstractions.Serialization.UntypedArray array => array.GetValue()
                .Select(item => item is Microsoft.Kiota.Abstractions.Serialization.UntypedString text ? text.GetValue() : null),
            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Array } json => json.EnumerateArray()
                .Select(item => item.ValueKind == System.Text.Json.JsonValueKind.String ? item.GetString() : null),
            IEnumerable<string> strings => strings,
            _ => null
        };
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
