using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Conduit.Sync.Templates;

/// <summary>One Microsoft Graph collection Conduit can read without a reader written for it.</summary>
/// <param name="Name">The class suffix: the step's object class is <c>graph.&lt;Name&gt;</c>.</param>
/// <param name="Title">What an admin calls it.</param>
/// <param name="Path">The collection path under the Graph version, starting with "/".</param>
/// <param name="Scope">The application permission that reads it.</param>
/// <param name="Licence">A licence the tenant needs beyond Microsoft 365, or null.</param>
/// <param name="Category">The group it is listed under.</param>
public sealed record GraphCollection(
    string Name, string Title, string Path, string Scope, string? Licence, string Category);

/// <summary>What a Graph collection step reads: resolved from the step's settings or from the catalog.</summary>
public sealed record GraphCollectionSpec(string Path, string Version, string? Filter, string? Select);

/// <summary>
/// GRAPH-COLLECTION-01: read any Microsoft Graph collection as its own object class, <c>graph.&lt;name&gt;</c>.
/// A catalog entry supplies the path by name; anything else is read from the step's settings:
/// <c>{"graphCollection":{"path":"/security/alerts_v2","version":"v1.0","filter":"...","select":"id,title"}}</c>.
/// Reads only, and only from graph.microsoft.com: the path is checked here, so a step's settings can never point
/// the connection's token at another host or smuggle a query into the path.
/// </summary>
public static class GraphCollections
{
    public const string ClassPrefix = "graph.";

    private static readonly Regex NamePattern = new("^[a-z0-9][a-z0-9_-]{0,39}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PathPattern = new(@"^/[A-Za-z0-9_\-\.()'=,@/]{1,300}$", RegexOptions.CultureInvariant);
    private static readonly Regex SelectPattern = new("^[A-Za-z0-9_]+(,[A-Za-z0-9_]+){0,99}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The built-in list: what Entra, Defender, Intune and Microsoft 365 hold beyond the hand-written readers.
    /// Every path is a v1.0 collection or single object readable with an application permission.
    /// </summary>
    public static readonly IReadOnlyList<GraphCollection> Catalog = new[]
    {
        // Security
        new GraphCollection("securityalerts", "Security alerts", "/security/alerts_v2", "SecurityAlert.Read.All", "Microsoft Defender", "Security"),
        new GraphCollection("securityincidents", "Security incidents", "/security/incidents", "SecurityIncident.Read.All", "Microsoft Defender", "Security"),
        new GraphCollection("securescores", "Secure Score history", "/security/secureScores", "SecurityEvents.Read.All", null, "Security"),
        new GraphCollection("securescorecontrols", "Secure Score recommendations", "/security/secureScoreControlProfiles", "SecurityEvents.Read.All", null, "Security"),
        // Roles and privileged access
        new GraphCollection("roleassignments", "Directory role assignments (all scopes)", "/roleManagement/directory/roleAssignments", "RoleManagement.Read.Directory", null, "Roles"),
        new GraphCollection("roledefinitions", "Directory role definitions", "/roleManagement/directory/roleDefinitions", "RoleManagement.Read.Directory", null, "Roles"),
        new GraphCollection("roleeligibility", "Eligible role assignments (PIM)", "/roleManagement/directory/roleEligibilitySchedules", "RoleEligibilitySchedule.Read.Directory", "Microsoft Entra ID P2", "Roles"),
        new GraphCollection("roleassignmentschedules", "Active role assignment schedules (PIM)", "/roleManagement/directory/roleAssignmentSchedules", "RoleManagement.Read.Directory", "Microsoft Entra ID P2", "Roles"),
        // Identity governance
        new GraphCollection("accessreviews", "Access reviews", "/identityGovernance/accessReviews/definitions", "AccessReview.Read.All", "Microsoft Entra ID P2", "Governance"),
        new GraphCollection("accesspackages", "Access packages", "/identityGovernance/entitlementManagement/accessPackages", "EntitlementManagement.Read.All", "Microsoft Entra ID P2", "Governance"),
        new GraphCollection("accesspackageassignments", "Access package assignments", "/identityGovernance/entitlementManagement/assignments", "EntitlementManagement.Read.All", "Microsoft Entra ID P2", "Governance"),
        new GraphCollection("termsofuse", "Terms of use", "/identityGovernance/termsOfUse/agreements", "Agreement.Read.All", "Microsoft Entra ID P1", "Governance"),
        new GraphCollection("lifecycleworkflows", "Lifecycle workflows", "/identityGovernance/lifecycleWorkflows/workflows", "LifecycleWorkflows.Read.All", "Microsoft Entra ID Governance", "Governance"),
        new GraphCollection("appconsentrequests", "App consent requests", "/identityGovernance/appConsent/appConsentRequests", "ConsentRequest.Read.All", null, "Governance"),
        // Sign-in policy
        new GraphCollection("namedlocations", "Named locations", "/identity/conditionalAccess/namedLocations", "Policy.Read.All", "Microsoft Entra ID P1", "Policy"),
        new GraphCollection("authstrengths", "Authentication strengths", "/policies/authenticationStrengthPolicies", "Policy.Read.All", null, "Policy"),
        new GraphCollection("authmethods", "Authentication methods policy", "/policies/authenticationMethodsPolicy/authenticationMethodConfigurations", "Policy.Read.All", null, "Policy"),
        new GraphCollection("authorizationpolicy", "Tenant authorization settings", "/policies/authorizationPolicy", "Policy.Read.All", null, "Policy"),
        new GraphCollection("securitydefaults", "Security defaults", "/policies/identitySecurityDefaultsEnforcementPolicy", "Policy.Read.All", null, "Policy"),
        new GraphCollection("adminconsentpolicy", "Admin consent request settings", "/policies/adminConsentRequestPolicy", "Policy.Read.All", null, "Policy"),
        new GraphCollection("permissiongrantpolicies", "App consent policies", "/policies/permissionGrantPolicies", "Policy.Read.PermissionGrant", null, "Policy"),
        new GraphCollection("appmanagementpolicies", "App credential policies", "/policies/appManagementPolicies", "Policy.Read.All", null, "Policy"),
        new GraphCollection("crosstenantpartners", "Cross-tenant access partners", "/policies/crossTenantAccessPolicy/partners", "Policy.Read.All", null, "Policy"),
        new GraphCollection("identityproviders", "External identity providers", "/identity/identityProviders", "IdentityProvider.Read.All", null, "Policy"),
        // Directory
        new GraphCollection("deletedusers", "Deleted users (recycle bin)", "/directory/deletedItems/microsoft.graph.user", "User.Read.All", null, "Directory"),
        new GraphCollection("deletedgroups", "Deleted groups (recycle bin)", "/directory/deletedItems/microsoft.graph.group", "Group.Read.All", null, "Directory"),
        new GraphCollection("orgcontacts", "Organisation contacts", "/contacts", "OrgContact.Read.All", null, "Directory"),
        new GraphCollection("customsecurityattributes", "Custom security attribute definitions", "/directory/customSecurityAttributeDefinitions", "CustomSecAttributeDefinition.Read.All", null, "Directory"),
        new GraphCollection("organization", "Organisation", "/organization", "Organization.Read.All", null, "Directory"),
        // Microsoft 365
        new GraphCollection("teams", "Teams", "/teams", "Team.ReadBasic.All", null, "Microsoft 365"),
        new GraphCollection("sites", "SharePoint sites", "/sites/getAllSites", "Sites.Read.All", null, "Microsoft 365"),
        new GraphCollection("sharepointsettings", "SharePoint tenant settings", "/admin/sharepoint/settings", "SharePointTenantSettings.Read.All", null, "Microsoft 365"),
        new GraphCollection("servicehealth", "Service health", "/admin/serviceAnnouncement/healthOverviews", "ServiceHealth.Read.All", null, "Microsoft 365"),
        new GraphCollection("serviceissues", "Service incidents and advisories", "/admin/serviceAnnouncement/issues", "ServiceHealth.Read.All", null, "Microsoft 365"),
        new GraphCollection("messagecenter", "Message center posts", "/admin/serviceAnnouncement/messages", "ServiceMessage.Read.All", null, "Microsoft 365"),
        // Intune
        new GraphCollection("enrollmentconfigs", "Device enrollment restrictions", "/deviceManagement/deviceEnrollmentConfigurations", "DeviceManagementServiceConfig.Read.All", "Microsoft Intune", "Intune"),
        new GraphCollection("devicecategories", "Device categories", "/deviceManagement/deviceCategories", "DeviceManagementManagedDevices.Read.All", "Microsoft Intune", "Intune"),
    };

    /// <summary>Every catalog entry as its object class, in catalog order.</summary>
    public static IEnumerable<string> CatalogClasses => Catalog.Select(c => ClassPrefix + c.Name);

    public static string ClassFor(string name) => ClassPrefix + name;

    /// <summary>True for <c>graph.&lt;name&gt;</c> with a well-formed name.</summary>
    public static bool IsGraphClass(string? objectClass) =>
        objectClass is not null
        && objectClass.StartsWith(ClassPrefix, StringComparison.OrdinalIgnoreCase)
        && NamePattern.IsMatch(objectClass[ClassPrefix.Length..]);

    public static GraphCollection? Find(string objectClass) =>
        IsGraphClass(objectClass)
            ? Catalog.FirstOrDefault(c => string.Equals(c.Name, objectClass[ClassPrefix.Length..], StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>
    /// A path Graph is asked for: starts with one "/", no "..", no "//", no query or fragment, no scheme or host,
    /// only the characters Graph paths use.
    /// </summary>
    public static bool IsSafePath(string? path) =>
        path is not null && PathPattern.IsMatch(path) && !path.Contains("//", StringComparison.Ordinal)
        && !path.Contains("..", StringComparison.Ordinal);

    /// <summary>
    /// Where a path of a step's own may start: directory objects, policy, governance, roles, security, devices and
    /// tenant administration. Not /users/{id}/..., /me, /drives, /chats, /groups/{id}/...: those hold people's mail,
    /// files and messages, which the connection's permissions may reach but a sync step must not copy.
    /// Security review of GRAPH-COLLECTION-01 (2026-12-20): every Conduit user may edit a step, so the path is limited here,
    /// at read time, not in the editor.
    /// </summary>
    public static readonly IReadOnlyList<string> CustomPathRoots = new[]
    {
        "security", "policies", "identity", "identityGovernance", "identityProtection", "roleManagement",
        "directory", "directoryRoles", "directoryRoleTemplates", "administrativeUnits", "applications",
        "servicePrincipals", "devices", "domains", "organization", "subscribedSkus", "oauth2PermissionGrants",
        "groupSettings", "deviceManagement", "deviceAppManagement", "admin", "auditLogs", "reports",
        "informationProtection", "external", "tenantRelationships", "contacts", "schemaExtensions",
    };

    /// <summary>
    /// Path segments that hold content rather than settings: mail, calendars, chats, files, notes, conversations,
    /// photos. A path of a step's own that names one anywhere is refused, whatever its root.
    /// </summary>
    public static readonly IReadOnlyList<string> ContentSegments = new[]
    {
        "messages", "mailFolders", "events", "calendar", "calendars", "calendarView", "contactFolders", "chats",
        "drive", "drives", "items", "root", "content", "onenote", "notebooks", "pages", "threads", "posts",
        "conversations", "attachments", "photo", "photos", "inferenceClassification", "outlook", "todo",
        "planner", "insights", "activities", "presence", "recordings", "transcripts", "onlineMeetings",
        // Re-review: mail metadata and user submissions under /security, eDiscovery, sync secrets, people.
        "analyzedEmails", "threatSubmission", "emailThreats", "fileThreats", "urlThreats", "cases",
        "ediscoveryCases", "secrets", "people", "mailboxSettings",
    };

    /// <summary>
    /// Why a path of a step's own (not from the built-in list) is refused, or null when it may be read: it must start
    /// at one of <see cref="CustomPathRoots"/>, name none of <see cref="ContentSegments"/>, and call no function
    /// ("(" is for the built-in list only: some Graph functions return decrypted secrets).
    /// </summary>
    public static string? CustomPathProblem(string path)
    {
        if (path.Contains('(', StringComparison.Ordinal))
            return "a path of the step's own may not call a Graph function";
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || !CustomPathRoots.Contains(segments[0], StringComparer.OrdinalIgnoreCase))
            return $"a path of the step's own must start at one of: {string.Join(", ", CustomPathRoots)}";
        // A type cast (microsoft.graph.user) can walk from a member list into a person's own data.
        if (segments.Any(seg => seg.StartsWith("microsoft.graph.", StringComparison.OrdinalIgnoreCase)))
            return "a path of the step's own may not cast to a type (microsoft.graph.*)";
        var content = segments.FirstOrDefault(seg => ContentSegments.Contains(seg, StringComparer.OrdinalIgnoreCase));
        return content is null ? null : $"'{content}' holds content (mail, files, chats, calendars), not settings";
    }

    /// <summary>
    /// True when a read of <paramref name="spec"/> for <paramref name="objectClass"/> is the whole collection: the
    /// built-in path with no filter. Only then may the run treat objects it did not see as deleted; a filtered read
    /// or a path of the step's own never removes anything.
    /// </summary>
    public static bool IsWholeCatalogRead(string objectClass, GraphCollectionSpec spec) =>
        spec.Filter is null && Find(objectClass) is { } entry
        && string.Equals(entry.Path, spec.Path, StringComparison.Ordinal) && spec.Version == "v1.0";

    /// <summary>
    /// What a step of <paramref name="objectClass"/> reads. The step's <c>graphCollection</c> settings win; without
    /// them the catalog entry of that name is used. Null with <paramref name="error"/> set when neither gives a safe
    /// path, so the step fails with the reason instead of reading something else.
    /// </summary>
    public static GraphCollectionSpec? Resolve(string objectClass, string? stepConfiguration, out string? error)
    {
        error = null;
        if (!IsGraphClass(objectClass))
        {
            error = $"'{objectClass}' is not a Graph collection class (graph.<name>, letters, digits, '-' or '_').";
            return null;
        }

        string? path = null, version = null, filter = null, select = null;
        if (!string.IsNullOrWhiteSpace(stepConfiguration))
        {
            try
            {
                using var doc = JsonDocument.Parse(stepConfiguration);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("graphCollection", out var gc) && gc.ValueKind == JsonValueKind.Object)
                {
                    path = Str(gc, "path");
                    version = Str(gc, "version");
                    filter = Str(gc, "filter");
                    select = Str(gc, "select");
                }
            }
            catch (JsonException)
            {
                error = $"The settings of the {objectClass} step are not valid JSON.";
                return null;
            }
        }

        path ??= Find(objectClass)?.Path;
        if (path is null)
        {
            error = $"{objectClass} is not in the built-in list and its step names no Graph path " +
                    "(settings: {\"graphCollection\":{\"path\":\"/...\"}}).";
            return null;
        }
        if (!IsSafePath(path))
        {
            error = $"The Graph path of {objectClass} is refused: it must start with '/', name a path under " +
                    "graph.microsoft.com, and carry no query, '..' or '//'.";
            return null;
        }
        var catalogPath = Find(objectClass)?.Path;
        if (!string.Equals(path, catalogPath, StringComparison.Ordinal) && CustomPathProblem(path) is { } problem)
        {
            error = $"The Graph path of {objectClass} is refused: {problem}.";
            return null;
        }

        version = string.IsNullOrWhiteSpace(version) ? "v1.0" : version.Trim();
        if (version is not ("v1.0" or "beta"))
        {
            error = $"The Graph version of {objectClass} must be v1.0 or beta.";
            return null;
        }
        if (filter is { Length: > 500 })
        {
            error = $"The filter of {objectClass} is longer than 500 characters.";
            return null;
        }
        if (select is not null && !SelectPattern.IsMatch(select))
        {
            error = $"The select list of {objectClass} must be property names separated by commas.";
            return null;
        }
        return new GraphCollectionSpec(path, version, string.IsNullOrWhiteSpace(filter) ? null : filter, select);
    }

    /// <summary>The request URL: always https://graph.microsoft.com, the filter and select encoded.</summary>
    public static string UrlFor(GraphCollectionSpec spec)
    {
        var query = new List<string>();
        if (spec.Filter is not null) query.Add("$filter=" + Uri.EscapeDataString(spec.Filter));
        if (spec.Select is not null) query.Add("$select=" + spec.Select);
        var url = $"{GraphHost}{spec.Version}{spec.Path}";
        return query.Count == 0 ? url : url + "?" + string.Join("&", query);
    }

    /// <summary>The only host a Graph collection read talks to, including every next-page link it follows.</summary>
    public const string GraphHost = "https://graph.microsoft.com/";

    /// <summary>One setting of the step's <c>graphCollection</c> (path, version, filter, select), or null.</summary>
    public static string? GetSetting(string? stepConfiguration, string key)
    {
        if (string.IsNullOrWhiteSpace(stepConfiguration)) return null;
        try
        {
            using var doc = JsonDocument.Parse(stepConfiguration);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("graphCollection", out var gc) && gc.ValueKind == JsonValueKind.Object
                ? Str(gc, key)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The step's settings with one <c>graphCollection</c> setting changed (blank removes it). Every other key of
    /// the settings, the step's tags among them, is kept as it was. Null when nothing is left.
    /// </summary>
    public static string? WithSetting(string? stepConfiguration, string key, string? value)
    {
        var bag = new Dictionary<string, object?>();
        var gc = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(stepConfiguration))
        {
            try
            {
                using var doc = JsonDocument.Parse(stepConfiguration);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (p.NameEquals("graphCollection") && p.Value.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var s in p.Value.EnumerateObject())
                                if (s.Value.ValueKind == JsonValueKind.String) gc[s.Name] = s.Value.GetString()!;
                        }
                        else
                        {
                            bag[p.Name] = p.Value.Clone();
                        }
                    }
            }
            catch (JsonException)
            {
                // Unreadable settings are replaced, not merged into.
            }
        }

        if (string.IsNullOrWhiteSpace(value)) gc.Remove(key);
        else gc[key] = value.Trim();
        if (gc.Count > 0) bag["graphCollection"] = gc;
        return bag.Count > 0 ? JsonSerializer.Serialize(bag) : null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
