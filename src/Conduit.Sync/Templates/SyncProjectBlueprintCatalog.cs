using System;
using System.Collections.Generic;
using System.Linq;
using Conduit.Core.Models;
using Conduit.Core.SyncModels;

namespace Conduit.Sync.Templates;

/// <summary>
/// A curated, declarative sync-project blueprint: a named "make it easy" starting
/// point that expands — via <see cref="ISyncProjectGenerator"/> — into a fully
/// configured multi-class project (one Mapping step per class, default scope/page
/// size, auto-filled attribute mappings). A blueprint selects its classes EITHER by
/// a <see cref="GenerationMode"/> OR by an explicit lowercase native class list.
/// </summary>
public sealed class SyncProjectBlueprint
{
    /// <summary>Stable identifier, safe to reference from UI / persistence.</summary>
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    /// <summary>The SystemType the SOURCE connection must be (e.g. "EntraID").</summary>
    public string SourceSystemType { get; init; } = string.Empty;

    /// <summary>
    /// When set, classes come from <see cref="ISyncProjectGenerator.GetObjectClasses"/>
    /// for (SourceSystemType, this mode). Mutually exclusive with
    /// <see cref="ExplicitClasses"/>.
    /// </summary>
    public GenerationMode? Mode { get; init; }

    /// <summary>
    /// When set, an explicit lowercase native class list. Mutually exclusive with
    /// <see cref="Mode"/>.
    /// </summary>
    public IReadOnlyList<string>? ExplicitClasses { get; init; }

    /// <summary>Cron string defaulted into the create flow (operator can change it).</summary>
    public string? DefaultCronSchedule { get; init; }

    /// <summary>Free-form advisory notes shown to the operator before creating.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Per-class advisories. Keyed by lowercase native class. Used by the UI to flag
    /// classes that are discovered-but-not-yet-populated, or that need a prerequisite.
    /// </summary>
    public IReadOnlyDictionary<string, string> ClassAdvisories { get; init; }
        = new Dictionary<string, string>();

    /// <summary>True when this blueprint selects classes by mode.</summary>
    public bool UsesMode => Mode.HasValue;

    /// <summary>
    /// The classes this blueprint will create against the given generator. For a
    /// mode blueprint this is <see cref="ISyncProjectGenerator.GetObjectClasses"/>;
    /// for an explicit blueprint it is the configured list.
    /// </summary>
    public IReadOnlyList<string> ResolveClasses(ISyncProjectGenerator generator)
    {
        if (Mode.HasValue)
            return generator.GetObjectClasses(SourceSystemType, Mode.Value);
        return ExplicitClasses ?? Array.Empty<string>();
    }

    /// <summary>
    /// Expands this blueprint into the SAME GeneratedSyncProject shape the
    /// auto-generate path produces, by delegating to the matching Generate overload.
    /// Persists nothing.
    /// </summary>
    public IReadOnlyList<GeneratedSyncProject> Expand(
        ISyncProjectGenerator generator,
        Tenant sourceTenant,
        Tenant sinkTenant,
        string? cronSchedule,
        IReadOnlyCollection<string> existingNames,
        Conduit.Sync.Connectors.ConnectorCapabilities? sinkCapabilities = null)
    {
        var cron = cronSchedule ?? DefaultCronSchedule;
        var generated = Mode.HasValue
            ? generator.Generate(sourceTenant, sinkTenant, Mode.Value, cron, existingNames, sinkCapabilities)
            : generator.Generate(
                sourceTenant, sinkTenant, ExplicitClasses ?? Array.Empty<string>(), cron, existingNames, sinkCapabilities);

        // ENTRA-SYNC-FIDELITY-01: a project made from a blueprint carries the blueprint's name and description.
        // It used to get the generic "<source> to <target> (Full) #3", so on the list it could not be told apart
        // from an auto-generated project, while the confirmation named the blueprint.
        if (generated.Count == 1)
        {
            var project = generated[0].Project;
            project.Name = BlueprintProjectName(Name, sourceTenant.Name, existingNames);
            project.Description = Description;
        }
        return generated;
    }

    /// <summary>
    /// "<blueprint> (<source connection>)", with " #2", " #3" ... when a project of that name already exists, the
    /// same rule the generator uses for its own names.
    /// </summary>
    public static string BlueprintProjectName(string blueprintName, string sourceName, IReadOnlyCollection<string> existingNames)
    {
        var baseName = $"{blueprintName} ({sourceName})";
        var taken = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(baseName)) return baseName;
        var n = 2;
        while (taken.Contains($"{baseName} #{n}")) n++;
        return $"{baseName} #{n}";
    }
}

/// <summary>
/// The in-code catalog of curated sync-project blueprints. Static + one-file like
/// the sibling Templates catalogs (no DB table). Adding a blueprint is a one-file
/// edit and a rebuild.
/// </summary>
public static class SyncProjectBlueprintCatalog
{
    // Daily at 02:00, in the 5-field form the runner (NCrontab) and the shared schedule picker read.
    // SCHEDULE-SHARED-02: it was the 6-field "0 0 2 * * ?", which NCrontab refuses, so a project created with the
    // blueprint default was silently never scheduled and the picker showed it as unreadable.
    public const string DailyCron = "0 2 * * *";

    private const string DisplayConcealedNamesPrereq =
        "Microsoft 365 usage data requires an admin to PATCH "
        + "https://graph.microsoft.com/v1.0/admin/reportSettings with "
        + "{\"displayConcealedNames\": false} — otherwise usage rows come back empty.";

    private const string SignInLogPrereq =
        "Sign-in event logs require the AuditLog.Read.All Graph scope and Entra ID P1+ "
        + "(~30-day retention). High volume — pulls roughly the last 30 days of sign-ins.";

    // The Entra ladder's class lists. Each tier is the one before it plus its own classes.
    private static readonly string[] EntraTier1 = { "user", "group" };
    private static readonly string[] EntraTier2 = EntraTier1.Concat(new[] { "license", "m365usage" }).ToArray();
    private static readonly string[] EntraTier3 =
        EntraTier2.Concat(new[] { "device", "directoryRole", "administrativeUnit", "domain" }).ToArray();
    private static readonly string[] EntraTier4 =
        EntraTier3.Concat(new[] { "servicePrincipal", "application", "approleassignment", "oAuth2PermissionGrant" }).ToArray();
    // Tier 5 is the Full mode; tier 6 is tier 4, tier 5's own classes, then Intune.
    private static readonly string[] EntraTier6 = EntraTier4
        .Concat(new[] { "conditionalAccessPolicy", "signinlog", "mfaregistration", "riskyuser", "directoryaudit" })
        .Concat(new[]
        {
            "manageddevice", "detectedapp", "compliancepolicy", "configurationprofile",
            "intuneapp", "autopilotdevice", "intuneroleassignment"
        }).ToArray();

    // GRAPH-COLLECTION-01: tier 7 is tier 6 plus every collection of the built-in Graph list (security, roles and
    // PIM, governance, sign-in policy, the recycle bin, Teams and sites, service health, more Intune). Each is read
    // by the generic Graph collection reader and passes through under its own field names.
    private static readonly string[] EntraTier7 = EntraTier6.Concat(GraphCollections.CatalogClasses).ToArray();

    private const string Tier1Scopes =
        "Users and groups: User.Read.All, Group.Read.All, and AuditLog.Read.All with Entra ID P1 or P2 "
        + "for last sign-in. Without AuditLog.Read.All Microsoft Graph refuses the whole user read.";
    private const string Tier2Scopes =
        "Licenses and usage: Organization.Read.All for the tenant's licenses, Reports.Read.All for usage.";
    private const string Tier3Scopes =
        "Devices and roles: Device.Read.All, RoleManagement.Read.Directory, AdministrativeUnit.Read.All, "
        + "Domain.Read.All.";
    private const string Tier5Scopes =
        "Conditional access: Policy.Read.All. MFA registration, the sign-in log and the directory audit log: "
        + "AuditLog.Read.All with Entra ID P1 or P2. Risky users: IdentityRiskyUser.Read.All with Entra ID P2.";
    private const string Tier6Scopes =
        "Intune (needs an Intune license in the tenant): DeviceManagementManagedDevices.Read.All for devices and the "
        + "software found on them, DeviceManagementConfiguration.Read.All for compliance and configuration, "
        + "DeviceManagementApps.Read.All for apps, DeviceManagementServiceConfig.Read.All for Autopilot, "
        + "DeviceManagementRBAC.Read.All for Intune admin roles. A class whose scope is missing is skipped with a "
        + "warning naming it; the others still run.";
    private const string Tier7Scopes =
        "The Graph collections: each needs its own read permission (security alerts SecurityAlert.Read.All, "
        + "incidents SecurityIncident.Read.All, PIM RoleEligibilitySchedule.Read.Directory, access reviews "
        + "AccessReview.Read.All, service health ServiceHealth.Read.All, and so on) and some need a licence "
        + "(Defender, Entra ID P1 or P2). A collection the tenant cannot read is skipped with the reason in the run "
        + "log; it never removes what IdentityCenter already holds.";
    private const string IntuneActionsNote =
        "Device actions (check in now, restart, retire, wipe, Autopilot group tag) are not part of this project: "
        + "IdentityCenter sends each one as an approved command. Retire, wipe and the group tag also need a step-up; "
        + "retire and wipe need the device's serial number, and only a company-owned device is wiped. They need DeviceManagementManagedDevices.PrivilegedOperations.All and, for the "
        + "group tag, DeviceManagementServiceConfig.ReadWrite.All.";
    private const string Tier4Scopes =
        "Applications: Application.Read.All, and Directory.Read.All for application assignments and "
        + "consented permissions.";

    private static readonly IReadOnlyList<SyncProjectBlueprint> _all = new List<SyncProjectBlueprint>
    {
        // ── Entra ID ladder (ENTRA-LADDER-01) ──────────────────────────────────
        // Five blueprints, each one everything in the tier before it plus one area, so an
        // operator starts small and steps up as the app registration is granted more scopes.
        // Every class here is one EntraIDSource already reads; the order inside each list is
        // the EntraFull order, so tier 5 and the Full mode agree.
        new SyncProjectBlueprint
        {
            Id = "entra-standard",
            Name = "Entra ID 1 - Standard",
            Description =
                "Users and groups: profile, manager, sign-in status, last sign-in, group members "
                + "and group owners.",
            SourceSystemType = "EntraID",
            ExplicitClasses = EntraTier1,
            DefaultCronSchedule = DailyCron,
            Notes = new[] { Tier1Scopes }
        },
        new SyncProjectBlueprint
        {
            Id = "m365-license-usage",
            Name = "Entra ID 2 - Licenses and Mailboxes",
            Description =
                "Standard, plus the licenses the tenant owns and who holds each one, and Microsoft 365 "
                + "usage per person: last activity in each workload, mailbox size and quota.",
            SourceSystemType = "EntraID",
            // BLUEPRINT-CLASSES-READABLE-01: this list once named "site", which only a SharePoint connection reads.
            ExplicitClasses = EntraTier2,
            DefaultCronSchedule = DailyCron,
            Notes = new[] { Tier1Scopes, Tier2Scopes, DisplayConcealedNamesPrereq },
            ClassAdvisories = new Dictionary<string, string>
            {
                ["m365usage"] = DisplayConcealedNamesPrereq
            }
        },
        new SyncProjectBlueprint
        {
            Id = "entra-devices-roles",
            Name = "Entra ID 3 - Devices and Admin Roles",
            Description =
                "Licenses and Mailboxes, plus devices, the directory's admin roles and who holds them, "
                + "administrative units and the tenant's domains.",
            SourceSystemType = "EntraID",
            ExplicitClasses = EntraTier3,
            DefaultCronSchedule = DailyCron,
            Notes = new[] { Tier1Scopes, Tier2Scopes, Tier3Scopes, DisplayConcealedNamesPrereq },
            ClassAdvisories = new Dictionary<string, string>
            {
                ["m365usage"] = DisplayConcealedNamesPrereq
            }
        },
        new SyncProjectBlueprint
        {
            Id = "entra-enterprise-apps",
            Name = "Entra ID 4 - Enterprise Applications",
            Description =
                "Devices and Admin Roles, plus app registrations and enterprise applications with "
                + "their owners and secret and certificate expiry dates, who is assigned to each "
                + "application, and the permissions consented to them.",
            SourceSystemType = "EntraID",
            ExplicitClasses = EntraTier4,
            DefaultCronSchedule = DailyCron,
            Notes = new[] { Tier1Scopes, Tier2Scopes, Tier3Scopes, Tier4Scopes, DisplayConcealedNamesPrereq },
            ClassAdvisories = new Dictionary<string, string>
            {
                ["m365usage"] = DisplayConcealedNamesPrereq,
                ["oAuth2PermissionGrant"] = "Requires the broad Directory.Read.All scope."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "entra-directory-governance",
            Name = "Entra ID 5 - Everything",
            Description =
                "Enterprise Applications, plus conditional access policies, who has registered for "
                + "multi-factor sign-in and how, the people Entra ID Protection flags as risky, the sign-in "
                + "log and the directory audit log.",
            SourceSystemType = "EntraID",
            Mode = GenerationMode.Full,
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                Tier1Scopes, Tier2Scopes, Tier3Scopes, Tier4Scopes, Tier5Scopes,
                DisplayConcealedNamesPrereq,
                SignInLogPrereq
            },
            ClassAdvisories = new Dictionary<string, string>
            {
                ["m365usage"] = DisplayConcealedNamesPrereq,
                ["oAuth2PermissionGrant"] = "Requires the broad Directory.Read.All scope.",
                ["signinlog"] = SignInLogPrereq,
                ["mfaregistration"] = "Requires AuditLog.Read.All and Entra ID P1 or P2."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "entra-intune-devices",
            Name = "Entra ID 6 - Intune Devices",
            Description =
                "Everything, plus Intune: every managed device with its user, ownership, compliance, encryption "
                + "and last check-in, the software found on each device, compliance policies and configuration "
                + "profiles with their results, the apps Intune deploys and to whom, Autopilot hardware, and who "
                + "holds which Intune admin role.",
            SourceSystemType = "EntraID",
            ExplicitClasses = EntraTier6,
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                Tier1Scopes, Tier2Scopes, Tier3Scopes, Tier4Scopes, Tier5Scopes, Tier6Scopes,
                IntuneActionsNote,
                DisplayConcealedNamesPrereq,
                SignInLogPrereq
            },
            ClassAdvisories = new Dictionary<string, string>
            {
                ["m365usage"] = DisplayConcealedNamesPrereq,
                ["oAuth2PermissionGrant"] = "Requires the broad Directory.Read.All scope.",
                ["signinlog"] = SignInLogPrereq,
                ["mfaregistration"] = "Requires AuditLog.Read.All and Entra ID P1 or P2.",
                ["detectedapp"] = "Reads the device list of each app found: one extra call per app."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "entra-everything-graph",
            Name = "Entra ID 7 - Everything Graph Offers",
            Description =
                "Intune devices and everything before it, plus what Microsoft Graph holds beyond them: security "
                + "alerts, incidents and Secure Score; every role assignment and PIM eligibility; access reviews, "
                + "access packages, terms of use and lifecycle workflows; sign-in policy and tenant settings; deleted "
                + "users and groups; Teams, SharePoint sites and service health; more of Intune. Each arrives under "
                + "its own field names.",
            SourceSystemType = "EntraID",
            ExplicitClasses = EntraTier7,
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                Tier1Scopes, Tier2Scopes, Tier3Scopes, Tier4Scopes, Tier5Scopes, Tier6Scopes, Tier7Scopes,
                IntuneActionsNote,
                DisplayConcealedNamesPrereq,
                SignInLogPrereq
            },
            ClassAdvisories = GraphCollections.Catalog
                .Where(c => c.Licence is not null)
                .ToDictionary(c => GraphCollections.ClassFor(c.Name), c => $"Needs {c.Licence} and {c.Scope}.")
        },
        new SyncProjectBlueprint
        {
            Id = "sharepoint-collaboration-governance",
            Name = "SharePoint & Teams Collaboration",
            Description =
                "Inventories the M365 collaboration surface — the SharePoint site tree, Teams "
                + "(with member edges), team channels, a bounded set of top-level channel files, "
                + "document drives, and lists — into Identity Center for governance.",
            SourceSystemType = "SharePoint",
            Mode = GenerationMode.SharePointCollaboration,
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires Graph application scopes: Sites.Read.All (sites + hierarchy), "
                    + "Team.ReadBasic.All (teams), TeamMember.Read.All (team membership edges), "
                    + "Channel.ReadBasic.All (channels), Files.Read.All (channel files + drives).",
                "Channel files are bounded — only the top-level items of each channel's "
                    + "filesFolder are emitted (no recursion, capped per channel); this is a "
                    + "browse aid, not a full document-library export.",
                "OneDrive-on-user is delivered via the EntraID m365usage class (UPN join), "
                    + "not by enumerating per-user drives here."
            },
            ClassAdvisories = new Dictionary<string, string>
            {
                ["team"] = "Member edges require TeamMember.Read.All; without it teams still emit, minus membership.",
                ["channel"] = "Requires Channel.ReadBasic.All.",
                ["channelfile"] = "Requires Files.Read.All; bounded to top-level items per channel.",
                ["sharepointgroup"] = "Deferred — per-site SharePoint groups need the SharePoint REST API, not Graph; emits nothing."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "azure-resource-inventory",
            Name = "Azure Resources and Access",
            Description =
                "Azure subscriptions and every resource in them, with SQL license type, edition and "
                + "cores, who holds which Azure role on each subscription, resource group and resource, and what "
                + "each resource cost last month and this month so far.",
            SourceSystemType = "AzureResourceGraph",
            ExplicitClasses = new[] { "azuresubscription", "azureresource", "azureroleassignment", "azurecost" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "The service principal needs the Azure RBAC Reader role at the subscription or "
                    + "management-group scope you want to inventory.",
                "Source-only: Azure Resource Graph never emits deletions.",
                "Role assignments name the holder by Entra object id; run an Entra ID project too to see "
                    + "who that is.",
                "Costs: last month and this month so far, per resource, from Cost Management. The service "
                    + "principal also needs the Cost Management Reader role on each subscription; a subscription "
                    + "without it is skipped with a warning."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "exchange-online-mailboxes",
            Name = "Exchange Online Mailboxes and Access",
            Description =
                "Every mailbox with its type (user, shared, room, equipment), who may send on its behalf, "
                + "inbox rules that forward and whether they forward outside the organisation, distribution "
                + "lists with their members, mail contacts and accepted domains. Read-only.",
            SourceSystemType = "ExchangeOnline",
            ExplicitClasses = new[] { "accepteddomain", "mailbox", "mailboxpermission", "distributionlist", "mailcontact" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Use an app registration made for this connection alone, signing in with a certificate. "
                    + "It needs the Microsoft Graph application permissions MailboxSettings.Read, "
                    + "GroupMember.Read.All and OrgContact.Read.All, the Exchange application permission "
                    + "Exchange.AdminAPI.ManageAsApp, and an Exchange role group that may view recipients "
                    + "and configuration.",
                "Each record names its Microsoft Entra user or group by object id; run an Entra ID project "
                    + "too so the mailbox and the person appear together.",
                "Full access, send-as, litigation hold, archive, mailbox-level forwarding and distribution list "
                    + "owners are read when the connection has that box ticked: Microsoft offers them only through "
                    + "Exchange PowerShell, so the job server needs the ExchangeOnlineManagement module and the app "
                    + "registration the Exchange.ManageAsApp permission.",
                "Not read: dynamic distribution lists.",
                "Mailbox size and quota come from the Microsoft 365 usage project, not from this one."
            },
            ClassAdvisories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mailbox"] = "Forwarding rules need MailboxSettings.Read; without it mailboxes still arrive, marked as rules not read. Litigation hold and archive arrive when the connection asks for them.",
                ["mailboxpermission"] = "Send on behalf always; full access and send-as when the connection asks for them.",
                ["distributionlist"] = "Members need GroupMember.Read.All; without it lists still arrive, marked as members not read. Owners arrive when the connection asks for them."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "aws-iam-governance",
            Name = "AWS Cloud Estate",
            Description =
                "Inventories the AWS estate — IAM users, groups, roles, customer-managed "
                + "policies, the account alias, and EC2 instances (as computer assets) — "
                + "into Identity Center.",
            SourceSystemType = "AWS",
            ExplicitClasses = new[] { "user", "group", "role", "policy", "account", "computer" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires an IAM access key with these read-only actions: iam:ListUsers, "
                    + "iam:ListGroups, iam:GetGroup, iam:ListRoles, iam:ListPolicies, "
                    + "iam:ListAccountAliases, ec2:DescribeInstances.",
                "EC2 instances enumerate in the connection's configured Region only — a second "
                    + "region means a second connection.",
                "Source-only inventory: classes the credential cannot read are skipped with a "
                    + "warning rather than failing the whole run."
            },
            ClassAdvisories = new Dictionary<string, string>
            {
                ["computer"] = "EC2 instances in the connection's Region; needs ec2:DescribeInstances."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "aws-identity-center-governance",
            Name = "AWS Identity Center Governance",
            Description =
                "Inventories AWS IAM Identity Center (formerly AWS SSO) — users, groups, "
                + "permission sets, and assigned applications — into Identity Center.",
            SourceSystemType = "AWSIdentityCenter",
            ExplicitClasses = new[] { "user", "group", "permissionSet", "application" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires an access key with read-only Identity Center actions: "
                    + "identitystore:ListUsers, identitystore:ListGroups, "
                    + "identitystore:ListGroupMemberships (group member edges), sso:ListInstances, "
                    + "sso:ListPermissionSets, sso:DescribePermissionSet, sso:ListApplications.",
                "The Identity Store ID and SSO Instance ARN auto-discover via "
                    + "sso:ListInstances when left blank on the connection."
            },
            ClassAdvisories = new Dictionary<string, string>
            {
                ["application"] = "Needs sso:ListApplications; legacy account instances without the applications API skip this class with a warning."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "gws-directory-governance",
            Name = "Google Workspace Estate",
            Description =
                "Inventories the full Google Workspace estate — users, groups, organizational "
                + "units, admin roles, domains, mobile devices, ChromeOS devices, admin role "
                + "assignments, and calendar resources — into Identity Center for governance.",
            SourceSystemType = "GoogleWorkspace",
            ExplicitClasses = new[]
            {
                "user", "group", "organizationalUnit", "role", "domain",
                "mobiledevice", "chromeosdevice", "roleAssignment", "calendarresource"
            },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires a GCP service account with domain-wide delegation, an impersonated "
                    + "admin email, and these read-only Admin SDK Directory scopes: "
                    + "admin.directory.user.readonly, admin.directory.group.readonly, "
                    + "admin.directory.group.member.readonly, admin.directory.orgunit.readonly, "
                    + "admin.directory.rolemanagement.readonly, admin.directory.domain.readonly, "
                    + "admin.directory.device.mobile.readonly, admin.directory.device.chromeos.readonly, "
                    + "admin.directory.resource.calendar.readonly.",
                "Source-only inventory: classes whose scope was not granted are skipped with a "
                    + "warning rather than failing the whole run."
            },
            ClassAdvisories = new Dictionary<string, string>
            {
                ["mobiledevice"] = "Needs admin.directory.device.mobile.readonly in the domain-wide delegation grant.",
                ["chromeosdevice"] = "Needs admin.directory.device.chromeos.readonly in the domain-wide delegation grant.",
                ["calendarresource"] = "Needs admin.directory.resource.calendar.readonly in the domain-wide delegation grant."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "active-directory-governance",
            Name = "Active Directory Governance",
            Description =
                "Inventories the on-prem Active Directory core — users, groups (with "
                + "membership), computers, contacts, and organizational units — into "
                + "Identity Center for governance.",
            SourceSystemType = "ActiveDirectory",
            ExplicitClasses = new[] { "user", "group", "computer", "contact", "organizationalUnit" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires a read-capable directory account; the default LDAP scope reads the "
                    + "whole domain naming context (refine the per-step filter to scope it down).",
                "Group membership is pushed on a second pass from the AD 'member' attribute; "
                    + "member DNs land unresolved until DN->objectGUID reconciliation."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "active-directory-full-estate",
            Name = "Active Directory Full Estate",
            Description =
                "Everything Active Directory holds — the identity core (users, groups, "
                + "computers, contacts) plus the infrastructure surface: OUs, containers, "
                + "GPOs, managed service accounts (gMSA/MSA), trusts, sites, subnets, "
                + "site links, PKI certificate templates, CAs, BitLocker recovery info, "
                + "DNS zones and nodes, print queues, SCPs, and the schema — one Enterprise-"
                + "Reporter-style inventory in Identity Center.",
            SourceSystemType = "ActiveDirectory",
            Mode = GenerationMode.Full,
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "24 object classes — the same read-capable directory account as the core "
                    + "blueprint covers almost all of them; BitLocker recovery info "
                    + "(msFVE-RecoveryInformation) additionally needs delegated read on the "
                    + "recovery objects.",
                "Sites, subnets, site links, PKI templates, CAs, and the schema live in the "
                    + "Configuration/Schema naming contexts — the default scope reads the DOMAIN "
                    + "naming context, so add CN=Configuration,DC=… (and CN=Schema,CN=Configuration,DC=…) "
                    + "as Included containers on those steps or they read empty.",
                "Prefer the core Active Directory Governance blueprint if you only need "
                    + "people and access — this one is the infrastructure audit."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "active-roles-governance",
            Name = "Active Roles RBAC & SoD",
            Description =
                "Inventories One Identity Active Roles — users and groups read over raw AD "
                + "LDAP, plus the Active Roles virtual attributes (RBAC role flags) joined "
                + "from CVSAValues — into Identity Center for role and SoD governance.",
            SourceSystemType = "ActiveRoles",
            ExplicitClasses = new[] { "user", "group" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Active Roles objects ARE AD objects: the fast read is raw AD LDAP, so the "
                    + "same directory-account and scope guidance as Active Directory applies.",
                "The user mapping is pre-seeded with the UNITE-2026 role virtual attributes; "
                    + "every deployment's own virtual attributes flow through whatever CVSAValues "
                    + "returns — edit the grid to match your VA names."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "okta-directory-governance",
            Name = "Okta Directory Governance",
            Description =
                "Inventories the Okta universal directory — users, groups, and application "
                + "assignments — into Identity Center for governance.",
            SourceSystemType = "Okta",
            ExplicitClasses = new[] { "user", "group", "application" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires an Okta API token (or OAuth service app) with read scopes for "
                    + "users, groups, and apps (okta.users.read, okta.groups.read, okta.apps.read).",
                "Source-only inventory: classes the token cannot read are skipped with a "
                    + "warning rather than failing the whole run."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "generic-ldap-directory",
            Name = "Generic LDAP Directory",
            Description =
                "Inventories a standards-based LDAP directory (OpenLDAP, 389-DS, etc.) — "
                + "users, groups, and organizational units — into Identity Center for governance.",
            SourceSystemType = "GenericLdap",
            ExplicitClasses = new[] { "user", "group", "organizationalUnit" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires a bind DN with read access. The templates assume RFC-standard "
                    + "attributes (entryUUID, uid, cn, mail); edit the grid if your schema differs.",
                "The default scope reads the whole base DN — refine the per-step LDAP filter "
                    + "to scope it to the right subtree."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "scim-directory-governance",
            Name = "SCIM Directory Governance",
            Description =
                "Inventories any SCIM 2.0 source — users and groups — into IdentityCenter "
                + "for governance.",
            SourceSystemType = "Scim",
            ExplicitClasses = new[] { "user", "group" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires the SCIM base URL and a bearer token with read access to "
                    + "/Users and /Groups.",
                "Source-only inventory: maps the core SCIM user/group schema; extend the grid "
                    + "for enterprise or custom SCIM extension attributes."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "database-directory-governance",
            Name = "Database Directory Governance",
            Description =
                "Inventories an identity store backed by a SQL database — users and groups "
                + "read from configured queries — into Identity Center for governance.",
            SourceSystemType = "Database",
            ExplicitClasses = new[] { "user", "group" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires a connection string and the user/group read queries configured on "
                    + "the connection. The templates assume the default column aliases "
                    + "(objectGuid, sAMAccountName, displayName, …); edit the grid to match yours.",
                "Source-only inventory."
            }
        },
        new SyncProjectBlueprint
        {
            Id = "sql-server-discovery",
            Name = "SQL Server Discovery",
            Description =
                "Scans the network for SQL Server hosts and inventories each as a computer "
                + "asset — edition, version, instance, databases, logins, and principals — "
                + "into Identity Center for SQL estate and license governance.",
            SourceSystemType = "SqlDiscovery",
            ExplicitClasses = new[] { "computer" },
            DefaultCronSchedule = DailyCron,
            Notes = new[]
            {
                "Requires network reach to the SQL hosts and a SQL/Windows credential that "
                    + "can read server metadata (edition, version, databases, logins).",
                "The discovered MSSQLSvc SPN drives IdentityCenter's SQL Servers page and "
                    + "License Center. Source-only scan: hosts that fail to scan are recorded "
                    + "with a scan error rather than failing the whole run."
            }
        }
    };

    // Classes advertised by the generator but not yet populated by a live connector.
    private static readonly HashSet<string> DeferredClasses =
        new(StringComparer.Ordinal) { "sharepointgroup" };

    /// <summary>All blueprints, in display order.</summary>
    public static IReadOnlyList<SyncProjectBlueprint> All => _all;

    /// <summary>Look up a blueprint by its stable Id, or null.</summary>
    public static SyncProjectBlueprint? GetById(string id) =>
        _all.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Blueprints whose SourceSystemType matches the given connection type.</summary>
    public static IReadOnlyList<SyncProjectBlueprint> ForSourceSystemType(string systemType) =>
        _all.Where(b => string.Equals(b.SourceSystemType, systemType, StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <summary>True if a class is known-discovered-but-not-yet-populated.</summary>
    public static bool IsDeferredClass(string objectClass) =>
        DeferredClasses.Contains(objectClass);
}
