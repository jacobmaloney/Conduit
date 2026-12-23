using System.Text.Json;

namespace Conduit.Readers.ActiveDirectory;

/// <summary>
/// ENTRA-ATTRIBUTES-01: every property Microsoft Entra holds for one object, as the job server read it from
/// Microsoft Graph at one moment. The answer is the model the Active Directory read already uses
/// (<see cref="ObjectAttributesReading"/>), so IdentityCenter's attribute page shows it with no second format.
/// Nothing is written. Kept beside that model, in the one assembly both products read, although the source is not a
/// directory server: the contract is what is shared.
/// </summary>
public static class CloudObjectAttributesReading
{
    /// <summary>The command IdentityCenter sends and the operation its payload names.</summary>
    public const string Operation = "ReadEntraObjectAttributes";

    /// <summary>The classes this read takes, and the Graph collection each is read from.</summary>
    private static readonly Dictionary<string, string> Collections = new(StringComparer.OrdinalIgnoreCase)
    {
        ["user"] = "users",
        ["group"] = "groups",
        ["device"] = "devices",
        ["application"] = "applications",
        ["serviceprincipal"] = "servicePrincipals",
    };

    /// <summary>True when an object of this class can be read this way.</summary>
    public static bool Supports(string? objectClass) => objectClass is not null && Collections.ContainsKey(objectClass.Trim());

    /// <summary>The Graph collection of a class; null for a class this read does not take.</summary>
    public static string? CollectionOf(string? objectClass) =>
        objectClass is not null && Collections.TryGetValue(objectClass.Trim(), out var collection) ? collection : null;

    /// <summary>
    /// The properties asked for by name. Graph returns only a short default set of a user and of a group unless each
    /// property is named; a device, an application and an enterprise application come whole. Left out on purpose:
    /// properties stored outside the directory that cannot be asked for together with the rest (the profile facts kept
    /// by SharePoint, mailbox settings), ones that need a licence or a permission a sync does not need and would refuse
    /// the whole read (sign-in activity, the leave date, custom security attributes), and the password profile.
    /// </summary>
    public static IReadOnlyList<string> SelectedProperties(string? objectClass) => (objectClass ?? "").Trim().ToLowerInvariant() switch
    {
        "user" => UserProperties,
        "group" => GroupProperties,
        _ => Array.Empty<string>(),
    };

    private static readonly string[] UserProperties =
    {
        "accountEnabled", "ageGroup", "assignedLicenses", "assignedPlans", "authorizationInfo", "businessPhones", "city", "companyName",
        "consentProvidedForMinor", "country", "createdDateTime", "creationType", "deletedDateTime", "department", "displayName",
        "employeeHireDate", "employeeId", "employeeOrgData", "employeeType", "externalUserState", "externalUserStateChangeDateTime",
        "faxNumber", "givenName", "id", "identities", "imAddresses", "isResourceAccount", "jobTitle", "lastPasswordChangeDateTime",
        "legalAgeGroupClassification", "licenseAssignmentStates", "mail", "mailNickname", "mobilePhone", "officeLocation",
        "onPremisesDistinguishedName", "onPremisesDomainName", "onPremisesExtensionAttributes", "onPremisesImmutableId",
        "onPremisesLastSyncDateTime", "onPremisesProvisioningErrors", "onPremisesSamAccountName", "onPremisesSecurityIdentifier",
        "onPremisesSyncEnabled", "onPremisesUserPrincipalName", "otherMails", "passwordPolicies", "postalCode", "preferredDataLocation",
        "preferredLanguage", "provisionedPlans", "proxyAddresses", "securityIdentifier", "serviceProvisioningErrors", "showInAddressList",
        "signInSessionsValidFromDateTime", "state", "streetAddress", "surname", "usageLocation", "userPrincipalName", "userType",
    };

    private static readonly string[] GroupProperties =
    {
        "assignedLabels", "assignedLicenses", "classification", "createdDateTime", "deletedDateTime", "description", "displayName",
        "expirationDateTime", "groupTypes", "id", "isAssignableToRole", "licenseProcessingState", "mail", "mailEnabled", "mailNickname",
        "membershipRule", "membershipRuleProcessingState", "onPremisesDomainName", "onPremisesLastSyncDateTime", "onPremisesNetBiosName",
        "onPremisesProvisioningErrors", "onPremisesSamAccountName", "onPremisesSecurityIdentifier", "onPremisesSyncEnabled",
        "preferredDataLocation", "preferredLanguage", "proxyAddresses", "renewedDateTime", "resourceBehaviorOptions",
        "resourceProvisioningOptions", "securityEnabled", "securityIdentifier", "serviceProvisioningErrors", "theme", "uniqueName", "visibility",
    };

    /// <summary>
    /// The Graph address of one object: its collection, its id, and the named properties when the class needs them.
    /// <paramref name="named"/> false asks for the default set, the fallback when Graph refuses a name.
    /// </summary>
    public static string? UrlOf(string? objectClass, Guid objectId, bool named = true)
    {
        var collection = CollectionOf(objectClass);
        if (collection is null || objectId == Guid.Empty) return null;
        var url = string.Concat("https://graph.microsoft.com/v1.0/", collection, "/", objectId.ToString("D"));
        var select = SelectedProperties(objectClass);
        return named && select.Count > 0 ? string.Concat(url, "?$select=", string.Join(",", select)) : url;
    }

    /// <summary>Names that say "password" or "key" and hold no secret: a policy, a time, and a certificate's public facts.</summary>
    private static readonly HashSet<string> NotSecret = new(StringComparer.OrdinalIgnoreCase)
    {
        "passwordPolicies", "lastPasswordChangeDateTime", "keyCredentials", "passwordCredentials", "tokenEncryptionKeyId",
    };

    /// <summary>
    /// True for a property whose value is never read out. Graph does not return a secret's text for the credentials
    /// of an application (it gives their names, ids and dates), so those are shown; anything else that says password,
    /// secret or key is withheld by the same rule as a directory attribute.
    /// </summary>
    public static bool IsWithheld(string? name) => !NotSecret.Contains(name ?? "") && ObjectAttributesReading.IsWithheld(name);

    /// <summary>
    /// One Graph object as attribute rows, by name. A property with no value is listed with a count of 0, so the page
    /// shows what could be set as well as what is. Text, numbers and yes/no are given as written; a list gives one
    /// value per item; an item that is itself an object is given as compact JSON. Graph's own annotations (names
    /// starting with "@") are left out. Each value is cut at <see cref="ObjectAttributesReading.MaxValueLength"/> and
    /// each list at <see cref="ObjectAttributesReading.MaxValuesPerAttribute"/>.
    /// </summary>
    public static List<ObjectAttributeRow> Rows(JsonElement graphObject)
    {
        var rows = new List<ObjectAttributeRow>();
        if (graphObject.ValueKind != JsonValueKind.Object) return rows;
        foreach (var property in graphObject.EnumerateObject().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (property.Name.Length == 0 || property.Name[0] == '@' || property.Name.Contains("@odata", StringComparison.OrdinalIgnoreCase)) continue;
            var items = property.Value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => new List<JsonElement>(),
                JsonValueKind.Array => property.Value.EnumerateArray().ToList(),
                _ => new List<JsonElement> { property.Value },
            };
            var row = new ObjectAttributeRow { Name = property.Name, Count = items.Count };
            if (IsWithheld(property.Name)) { row.Withheld = items.Count > 0; if (row.Withheld) { rows.Add(row); continue; } }
            foreach (var item in items.Take(ObjectAttributesReading.MaxValuesPerAttribute))
            {
                var text = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null => null,
                    _ => item.GetRawText(),
                };
                if (string.IsNullOrEmpty(text)) continue;
                var clean = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
                row.Values.Add(clean.Length > ObjectAttributesReading.MaxValueLength
                    ? string.Concat(clean.AsSpan(0, ObjectAttributesReading.MaxValueLength), "...") : clean);
            }
            rows.Add(row);
        }
        return rows;
    }
}
