using System;
using System.Collections.Generic;
using System.Linq;

namespace Conduit.Sync.Templates;

/// <summary>
/// Phase 2. Per-connector attribute template library, ported from
/// IdentityCenter's AutoAttributeMappingService. Each template maps a
/// connector's NATIVE source attribute (sAMAccountName, userPrincipalName,
/// displayName, mail, …) to a CANONICAL schema key. The canonical keys are the
/// IC Objects column names (Username, DisplayName, Email, UserPrincipalName,
/// ManagerSourceId, FirstName, LastName, IsActive, …) — they form a connector-
/// neutral bridge so the resolver can join any source connector to any sink
/// connector on the canonical key.
///
/// This is pure static data — no DB, no Objects table. Conduit's symmetric
/// router never lands objects in a lake; the catalog only describes how to
/// translate attribute names between two systems for a sync project.
/// </summary>
public static class AttributeTemplateCatalog
{
    /// <summary>One row in a connector template.</summary>
    public sealed class Entry
    {
        public string SourceAttribute { get; init; } = string.Empty;
        /// <summary>IC Objects column name used as the connector-neutral join key.</summary>
        public string Canonical { get; init; } = string.Empty;
        public bool IsRequired { get; init; }
        public string DataType { get; init; } = "String";
        /// <summary>
        /// Native name to WRITE when this template is the SINK side. Null for the
        /// overwhelming majority of entries, where a connector exposes an attribute
        /// under the same name it accepts it under. Set it only when read-name and
        /// write-name genuinely differ — otherwise the resolver would have to pick
        /// one and break the other direction.
        /// </summary>
        public string? SinkAttribute { get; init; }
        /// <summary>SinkAttribute when set, otherwise SourceAttribute.</summary>
        public string SinkName => string.IsNullOrWhiteSpace(SinkAttribute) ? SourceAttribute : SinkAttribute!;
        /// <summary>
        /// Entry participates ONLY when its template is the sink. A template is used
        /// in both directions, so declaring a canonical to ACCEPT a value silently
        /// also declares it as something to HAND OUT. For directory-control
        /// attributes that is a write primitive, not a convenience — see the
        /// IdentityCenter User template.
        /// </summary>
        public bool SinkOnly { get; init; }
        /// <summary>
        /// Entry participates ONLY when its template is the source: the system hands the value out and never takes it
        /// from a sync. The mirror of <see cref="SinkOnly"/>. The directory dialog's attributes on the Active Directory
        /// user template are read into IdentityCenter; without this a directory-to-directory step that inherits the
        /// default mapping would copy a home folder or an account expiry from one domain onto another.
        /// </summary>
        public bool SourceOnly { get; init; }
    }

    private static Entry E(string source, string canonical, bool required = false, string dataType = "String", string? sinkAttribute = null, bool sinkOnly = false, bool sourceOnly = false)
        => new() { SourceAttribute = source, Canonical = canonical, IsRequired = required, DataType = dataType, SinkAttribute = sinkAttribute, SinkOnly = sinkOnly, SourceOnly = sourceOnly };

    // (SystemType, ObjectClass) -> ordered attribute entries. Keys are matched
    // case-insensitively by the lookup helpers below.
    private static readonly Dictionary<(string SystemType, string ObjectClass), IReadOnlyList<Entry>> _catalog = Build();

    /// <summary>SystemType strings carried by Conduit connections.</summary>
    public static class Systems
    {
        public const string ActiveDirectory = "ActiveDirectory";
        public const string ActiveRoles = "ActiveRoles";
        public const string EntraID = "EntraID";
        public const string AzureResourceGraph = "AzureResourceGraph";
        public const string ExchangeOnline = "ExchangeOnline";
        public const string Okta = "Okta";
        public const string GoogleWorkspace = "GoogleWorkspace";
        public const string Scim = "Scim";
        public const string Csv = "CSV";
        public const string GenericLdap = "GenericLdap";
        public const string Database = "Database";
        public const string SharePoint = "SharePoint";
        public const string Aws = "Aws";
        public const string AwsIdentityCenter = "AWSIdentityCenter";
        public const string SqlDiscovery = "SqlDiscovery";
        // IdentityCenter as a SOURCE (Objects / Identities → any sink). The IC
        // adapter's SystemType is the bare "IdentityCenter" (no namespace), so the
        // string must match IdentityCenterAdapter.SystemType verbatim.
        public const string IdentityCenter = "IdentityCenter";
    }

    /// <summary>Look up a template by connector + object class. Null when none exists.</summary>
    public static IReadOnlyList<Entry>? Get(string systemType, string objectClass)
    {
        foreach (var kvp in _catalog)
        {
            if (string.Equals(kvp.Key.SystemType, systemType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(kvp.Key.ObjectClass, objectClass, StringComparison.OrdinalIgnoreCase))
            {
                return kvp.Value;
            }
        }
        return null;
    }

    /// <summary>All (SystemType, ObjectClass) keys present in the catalog.</summary>
    public static IReadOnlyCollection<(string SystemType, string ObjectClass)> Keys => _catalog.Keys;

    private static Dictionary<(string, string), IReadOnlyList<Entry>> Build()
    {
        var c = new Dictionary<(string, string), IReadOnlyList<Entry>>();

        // ─────────────────────────── Active Directory ───────────────────────────
        c[(Systems.ActiveDirectory, "User")] = new[]
        {
            E("objectGUID", "SourceUniqueId", true),
            E("distinguishedName", "DN", true),
            E("cn", "CN", true),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
            E("sAMAccountName", "Username", true),
            E("userPrincipalName", "UserPrincipalName"),
            E("displayName", "DisplayName"),
            // ATTRIBUTE-CLEAR-01 (the Granite walk, 2026-11-05): without it IdentityCenter never knows an account's
            // description, so an admin cannot see it, nor clear it (an emptied field matches the empty catalog).
            E("description", "Description"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("mail", "Email"),
            E("telephoneNumber", "PhoneNumber"),
            E("mobile", "MobilePhone"),
            E("department", "Department"),
            E("title", "JobTitle"),
            E("company", "Company"),
            E("division", "Division"),
            E("physicalDeliveryOfficeName", "Office"),
            E("costCenter", "CostCenter"),
            E("manager", "ManagerSourceId"),
            E("employeeID", "EmployeeId"),
            E("userAccountControl", "UserAccountControl", false, "Integer"),
            E("pwdLastSet", "PasswordLastSet", false, "DateTime"),
            E("lastLogonTimestamp", "LastLogonTimestamp"),
            // EntryToConnectorObject falls back to lastLogon when the replicated
            // lastLogonTimestamp is absent — but that fallback is dead code unless
            // lastLogon is REQUESTED, and the request set is derived from the mapped
            // source attributes. Mapping it is what makes the fallback reachable.
            // Per-DC and non-replicated, so it is a floor, never an authority.
            E("lastLogon", "LastLogon"),
            // AD-USER-PAGES-02 (UC040 slice 2): the rest of what the directory's own user dialog shows, so the property
            // pages in IdentityCenter read real values. The address and the two phone numbers land on IdentityCenter's
            // typed columns; the others keep the directory's own name and are stored as attributes of the object.
            // SOURCE-ONLY (security review 2026-12-07): read from the directory, never written to one by a sync.
            // co is the country's name (c is its two-letter code).
            E("streetAddress", "StreetAddress", sourceOnly: true),
            E("l", "City", sourceOnly: true),
            E("st", "State", sourceOnly: true),
            E("postalCode", "PostalCode", sourceOnly: true),
            E("co", "Country", sourceOnly: true),
            E("postOfficeBox", "postOfficeBox", sourceOnly: true),
            E("c", "c", sourceOnly: true),
            E("homePhone", "HomePhone", sourceOnly: true),
            E("facsimileTelephoneNumber", "Fax", sourceOnly: true),
            E("pager", "pager", sourceOnly: true),
            E("ipPhone", "ipPhone", sourceOnly: true),
            E("info", "info", sourceOnly: true),
            E("initials", "initials", sourceOnly: true),
            E("wWWHomePage", "wWWHomePage", sourceOnly: true),
            E("profilePath", "profilePath", sourceOnly: true),
            E("scriptPath", "scriptPath", sourceOnly: true),
            E("homeDrive", "homeDrive", sourceOnly: true),
            E("homeDirectory", "homeDirectory", sourceOnly: true),
            E("accountExpires", "accountExpires", sourceOnly: true),
            E("lockoutTime", "lockoutTime", sourceOnly: true),
            E("objectSid", "objectSid", sourceOnly: true),
            // PROTECTED-MARKS-01: what the directory itself says of an object it protects. IdentityCenter works its
            // "protected" and "built-in" marks out of these two; without them no account was ever marked.
            E("adminCount", "AdminCount", false, "Integer", sourceOnly: true),
            E("isCriticalSystemObject", "IsCriticalSystemObject", sourceOnly: true),
            // UC042 (address list hygiene): the Exchange alias says the object is a mail recipient, the flag whether it is
            // hidden from the address lists (and so from the Microsoft 365 organization chart), the details its recipient type.
            // SOURCE-ONLY: read from the directory, never written to one by a sync; a domain without the Exchange schema
            // returns none of them.
            E("mailNickname", "mailNickname", sourceOnly: true),
            E("msExchHideFromAddressLists", "msExchHideFromAddressLists", sourceOnly: true),
            E("msExchRecipientTypeDetails", "msExchRecipientTypeDetails", sourceOnly: true),
            // UC043 slice 2 (2026-12-13): a group is an admin group when a member's employeeType is on the configured
            // list; IdentityCenter's full user template already carried it, this one did not, so no AD user ever had one in
            // the catalog (the lab: 9 users with a value in the directory, 0 in the catalog). Lands on the typed
            // EmployeeType column. SOURCE-ONLY: read from the directory, never written to one by a sync.
            E("employeeType", "EmployeeType", sourceOnly: true),
        };
        c[(Systems.ActiveDirectory, "Group")] = new[]
        {
            E("objectGUID", "SourceUniqueId", true),
            E("distinguishedName", "DN", true),
            E("cn", "CN", true),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
            E("sAMAccountName", "Username", true),
            E("displayName", "DisplayName"),
            E("description", "Description"),
            E("mail", "Email"),
            E("groupType", "GroupType", false, "Integer"),
            E("managedBy", "ManagedBy"),
            // Mapped so the AD source REQUESTS it (the read honors RequestedAttributes,
            // which is derived from the mapped attributes); the orchestrator's
            // group-membership second pass reads Attributes["member"] to push edges.
            // Sink key stays the camelCase AD name "member" (NOT in StructuralAttributes,
            // so without this entry AD groups carry no members). AD member values are
            // DNs — IC leaves them unresolved pending DN->objectGUID reconciliation.
            E("member", "member"),
            // UC040: the group dialog's Notes, and the security identifier whose row tells the property pages the group
            // was read with them. SOURCE-ONLY, as on a user: read from the directory, never written to one by a sync.
            E("info", "info", sourceOnly: true),
            E("objectSid", "objectSid", sourceOnly: true),
            // PROTECTED-MARKS-01: what the directory itself says of an object it protects. IdentityCenter works its
            // "protected" and "built-in" marks out of these two; without them no account was ever marked.
            E("adminCount", "AdminCount", false, "Integer", sourceOnly: true),
            E("isCriticalSystemObject", "IsCriticalSystemObject", sourceOnly: true),
            // UC042 (address list hygiene): the Exchange alias says the object is a mail recipient, the flag whether it is
            // hidden from the address lists (and so from the Microsoft 365 organization chart), the details its recipient type.
            // SOURCE-ONLY: read from the directory, never written to one by a sync; a domain without the Exchange schema
            // returns none of them.
            E("mailNickname", "mailNickname", sourceOnly: true),
            E("msExchHideFromAddressLists", "msExchHideFromAddressLists", sourceOnly: true),
            E("msExchRecipientTypeDetails", "msExchRecipientTypeDetails", sourceOnly: true),
        };
        c[(Systems.ActiveDirectory, "Computer")] = new[]
        {
            E("objectGUID", "SourceUniqueId", true),
            E("distinguishedName", "DN", true),
            E("cn", "CN", true),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
            E("sAMAccountName", "Username", true),
            E("displayName", "DisplayName"),
            E("dNSHostName", "DNSHostName"),
            E("operatingSystem", "OperatingSystem"),
            E("operatingSystemVersion", "OSVersion"),
            E("description", "Description"),
            E("location", "Location"),
            E("managedBy", "ManagerSourceId"),
            // Sink key MUST be the camelCase AD name: IC stores non-column attributes
            // verbatim in ObjectAttributes, and every IC consumer (SQL inventory SPN
            // detection, NHI, License Center) queries AttributeName='servicePrincipalName'.
            E("servicePrincipalName", "servicePrincipalName"),
            E("lastLogonTimestamp", "LastLogonTimestamp"),
            E("lastLogon", "LastLogon"),
            E("userAccountControl", "UserAccountControl", false, "Integer"),
            E("pwdLastSet", "PasswordLastSet", false, "DateTime"),
            // PROTECTED-MARKS-01: a domain controller's account is a critical system object; IdentityCenter marks it built-in.
            E("objectSid", "objectSid", sourceOnly: true),
            E("adminCount", "AdminCount", false, "Integer", sourceOnly: true),
            E("isCriticalSystemObject", "IsCriticalSystemObject", sourceOnly: true),
        };
        c[(Systems.ActiveDirectory, "Contact")] = new[]
        {
            E("objectGUID", "SourceUniqueId", true),
            E("distinguishedName", "DN", true),
            E("cn", "CN", true),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
            E("displayName", "DisplayName"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("mail", "Email"),
            E("telephoneNumber", "PhoneNumber"),
            E("company", "Company"),
            E("department", "Department"),
            E("title", "JobTitle"),
            E("manager", "ManagerSourceId"),
            E("targetAddress", "TargetAddress"),
            E("proxyAddresses", "ProxyAddresses"),
            // UC040-F67: what the directory's own contact dialog shows beyond the rows above, under the same names the
            // user template gives them, so a contact's property pages read real values. The address and the two
            // phone numbers are SOURCE-ONLY for the reason they are on a user: read from the directory, never
            // written to one by a sync.
            E("description", "Description"),
            E("mobile", "MobilePhone"),
            E("streetAddress", "StreetAddress", sourceOnly: true),
            E("l", "City", sourceOnly: true),
            E("st", "State", sourceOnly: true),
            E("postalCode", "PostalCode", sourceOnly: true),
            E("co", "Country", sourceOnly: true),
            E("homePhone", "HomePhone", sourceOnly: true),
            E("facsimileTelephoneNumber", "Fax", sourceOnly: true),
            // UC040: the rest of the contact dialog, under the user template's names. objectCategory is the row that
            // says a contact was read with these, so an empty pager reads as empty and not as never read.
            E("physicalDeliveryOfficeName", "Office"),
            E("postOfficeBox", "postOfficeBox", sourceOnly: true),
            E("pager", "pager", sourceOnly: true),
            E("ipPhone", "ipPhone", sourceOnly: true),
            E("info", "info", sourceOnly: true),
            E("objectCategory", "objectCategory", sourceOnly: true),
            // UC042: a mail contact is in the address lists like a user (see the user template).
            E("mailNickname", "mailNickname", sourceOnly: true),
            E("msExchHideFromAddressLists", "msExchHideFromAddressLists", sourceOnly: true),
            E("msExchRecipientTypeDetails", "msExchRecipientTypeDetails", sourceOnly: true),
        };
        c[(Systems.ActiveDirectory, "OrganizationalUnit")] = new[]
        {
            E("objectGUID", "SourceUniqueId", true),
            E("distinguishedName", "DN", true),
            E("name", "CN", true),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
            E("name", "DisplayName", true),
            E("ou", "OU"),
            E("description", "Description"),
            E("managedBy", "ManagerSourceId"),
            E("gPLink", "GPLink"),
            E("gPOptions", "GPOptions", false, "Integer"),
            // UC040: the address on the OU dialog's General tab (an OU keeps its street in street, not streetAddress),
            // and objectCategory, which every object has: its row tells the property pages the OU was read with them.
            // SOURCE-ONLY: read from the directory, never written to one by a sync.
            E("street", "street", sourceOnly: true),
            E("l", "City", sourceOnly: true),
            E("st", "State", sourceOnly: true),
            E("postalCode", "PostalCode", sourceOnly: true),
            E("co", "Country", sourceOnly: true),
            E("objectCategory", "objectCategory", sourceOnly: true),
        };

        // ───────────────── AD infrastructure classes (baseline) ─────────────────
        // The Auto-Generate "Infrastructure" / "Full" tiers emit 19 more AD classes
        // beyond User/Group/Computer/Contact/OU. Previously NONE of them had a
        // template, so each generated a Mapping step with ZERO mappings → the AD read
        // returned only the structural baseline and the sink wrote nothing useful.
        // These give every infra class the universal AD identity set every adObject
        // carries (objectGUID, distinguishedName, cn/name, whenCreated/whenChanged,
        // description) plus a few SAFE class-specific attributes. The grid is fully
        // operator-editable; richer per-class attribute sets are deferred (need the
        // directory owner's judgment). AddAdInfra appends the per-class extras.
        void AddAdInfra(string objectClass, params Entry[] extras)
        {
            var rows = new List<Entry>
            {
                E("objectGUID", "SourceUniqueId", true),
                E("distinguishedName", "DN", true),
                E("name", "CN", true),
                E("displayName", "DisplayName"),
                E("whenCreated", "WhenCreated"),
                E("whenChanged", "WhenChanged"),
                E("description", "Description"),
            };
            rows.AddRange(extras);
            c[(Systems.ActiveDirectory, objectClass)] = rows.ToArray();
        }

        AddAdInfra("container");
        // UC041: the domain carries Group Policy links too (the Default Domain Policy is linked here, not on an
        // organizational unit), and may block inheritance. Without them a policy linked at the domain read as linked nowhere.
        AddAdInfra("domainDNS",
            E("dc", "DomainComponent"),
            E("ms-DS-MachineAccountQuota", "MachineAccountQuota", false, "Integer"),
            E("gPLink", "GPLink", sourceOnly: true),
            E("gPOptions", "GPOptions", false, "Integer", sourceOnly: true),
            // Jacob 2026-12-11: "the sync project templates should have everything possible in the complete mapping
            // template". The domain's own password and lockout policy (what the Default Domain Policy sets takes effect
            // here) and its level. The ages and durations are the directory's negative 100-nanosecond intervals, stored
            // as read. SOURCE-ONLY: read from the directory, never written to one by a sync.
            E("minPwdLength", "MinPwdLength", false, "Integer", sourceOnly: true),
            E("pwdHistoryLength", "PwdHistoryLength", false, "Integer", sourceOnly: true),
            E("pwdProperties", "PwdProperties", false, "Integer", sourceOnly: true),
            E("minPwdAge", "MinPwdAge", sourceOnly: true),
            E("maxPwdAge", "MaxPwdAge", sourceOnly: true),
            E("lockoutThreshold", "LockoutThreshold", false, "Integer", sourceOnly: true),
            E("lockoutDuration", "LockoutDuration", sourceOnly: true),
            E("lockOutObservationWindow", "LockOutObservationWindow", sourceOnly: true),
            E("msDS-Behavior-Version", "DomainFunctionalLevel", false, "Integer", sourceOnly: true));
        // UC041: everything the directory keeps on a policy object. The extension lists say which kinds of setting
        // each half holds; the filter names a WMI filter. SOURCE-ONLY, as above.
        AddAdInfra("groupPolicyContainer",
            E("gPCFileSysPath", "GPCFileSysPath"),
            E("versionNumber", "VersionNumber", false, "Integer"),
            E("flags", "Flags", false, "Integer"),
            E("gPCFunctionalityVersion", "GPCFunctionalityVersion", false, "Integer", sourceOnly: true),
            E("gPCMachineExtensionNames", "MachineExtensions", sourceOnly: true),
            E("gPCUserExtensionNames", "UserExtensions", sourceOnly: true),
            E("gPCWQLFilter", "GPCWQLFilter", sourceOnly: true));
        // PASSWORD-SETTINGS-01 (UC040): a fine-grained password policy. The four time values are the directory's
        // negative 100-nanosecond intervals and are stored as read; the pages word them.
        AddAdInfra("msDS-PasswordSettings",
            E("msDS-PasswordSettingsPrecedence", "PasswordSettingsPrecedence", false, "Integer"),
            E("msDS-MinimumPasswordLength", "MinimumPasswordLength", false, "Integer"),
            E("msDS-PasswordHistoryLength", "PasswordHistoryLength", false, "Integer"),
            E("msDS-PasswordComplexityEnabled", "PasswordComplexityEnabled", false, "Boolean"),
            E("msDS-PasswordReversibleEncryptionEnabled", "PasswordReversibleEncryptionEnabled", false, "Boolean"),
            E("msDS-MinimumPasswordAge", "MinimumPasswordAge"),
            E("msDS-MaximumPasswordAge", "MaximumPasswordAge"),
            E("msDS-LockoutThreshold", "LockoutThreshold", false, "Integer"),
            E("msDS-LockoutObservationWindow", "LockoutObservationWindow"),
            E("msDS-LockoutDuration", "LockoutDuration"),
            E("msDS-PSOAppliesTo", "PasswordSettingsAppliesTo"));
        AddAdInfra("msDS-GroupManagedServiceAccount",
            E("sAMAccountName", "Username"),
            E("dNSHostName", "DNSHostName"),
            E("userAccountControl", "UserAccountControl", false, "Integer"));
        AddAdInfra("msDS-ManagedServiceAccount",
            E("sAMAccountName", "Username"),
            E("dNSHostName", "DNSHostName"),
            E("userAccountControl", "UserAccountControl", false, "Integer"));
        AddAdInfra("foreignSecurityPrincipal",
            E("objectSid", "ObjectSid"));
        AddAdInfra("trustedDomain",
            E("trustPartner", "TrustPartner"),
            E("trustDirection", "TrustDirection", false, "Integer"),
            E("trustType", "TrustType", false, "Integer"),
            E("flatName", "FlatName"));
        AddAdInfra("serviceConnectionPoint",
            E("serviceClassName", "ServiceClassName"),
            E("serviceDNSName", "ServiceDNSName"),
            E("serviceBindingInformation", "ServiceBindingInformation"),
            E("keywords", "Keywords"));
        AddAdInfra("printQueue",
            E("printerName", "PrinterName"),
            E("serverName", "ServerName"),
            E("location", "Location"),
            E("driverName", "DriverName"));
        AddAdInfra("subnet",
            E("siteObject", "SiteObject"),
            E("location", "Location"));
        // UC041: a site can carry Group Policy links and block inheritance, as a unit and the domain can.
        AddAdInfra("site",
            E("gPLink", "GPLink", sourceOnly: true),
            E("gPOptions", "GPOptions", false, "Integer", sourceOnly: true),
            E("location", "Location", sourceOnly: true),
            E("managedBy", "ManagerSourceId", sourceOnly: true));
        AddAdInfra("siteLink",
            E("cost", "Cost", false, "Integer"),
            E("replInterval", "ReplInterval", false, "Integer"),
            E("siteList", "SiteList"));
        AddAdInfra("pKICertificateTemplate",
            E("pKIDefaultKeySpec", "PKIDefaultKeySpec", false, "Integer"),
            E("msPKI-Cert-Template-OID", "CertTemplateOID"));
        AddAdInfra("msFVE-RecoveryInformation",
            E("msFVE-RecoveryGuid", "RecoveryGuid"));
        AddAdInfra("certificationAuthority",
            E("cACertificateDN", "CACertificateDN"),
            E("dNSHostName", "DNSHostName"));
        AddAdInfra("attributeSchema",
            E("lDAPDisplayName", "LdapDisplayName"),
            E("attributeID", "AttributeID"),
            E("isSingleValued", "IsSingleValued", false, "Boolean"));
        AddAdInfra("classSchema",
            E("lDAPDisplayName", "LdapDisplayName"),
            E("governsID", "GovernsID"),
            E("objectClassCategory", "ObjectClassCategory", false, "Integer"));
        AddAdInfra("dnsNode",
            E("dnsTombstoned", "DnsTombstoned", false, "Boolean"));
        AddAdInfra("dnsZone");

        // ─────────────────────────── Active Roles (ARS) ─────────────────────────
        // Mirrors the Active Directory real-attribute set verbatim (ARS objects ARE
        // AD objects; the fast read is raw AD LDAP) so Auto-Generate fills the same
        // ~23 user / ~12 group mappings as AD. The differentiator is the trailing
        // block of Active Roles VIRTUAL ATTRIBUTES — they exist only in ARS and are
        // joined from CVSAValues by the fast read. They map to a canonical key of
        // their OWN name so they pass straight through to any sink (and IC stores
        // them verbatim in ObjectAttributes, keyed by the camelCase VA name). The
        // names below are the live UNITE-2026 RBAC/SoD role VAs; other deployments'
        // VAs still flow because the source emits whatever CVSAValues returns — these
        // entries simply pre-seed the mapping grid with the known role VAs.
        c[(Systems.ActiveRoles, "User")] = new[]
        {
            E("objectGUID", "SourceUniqueId", true),
            E("distinguishedName", "DN", true),
            E("cn", "CN", true),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
            E("sAMAccountName", "Username", true),
            E("userPrincipalName", "UserPrincipalName"),
            E("displayName", "DisplayName"),
            // ATTRIBUTE-CLEAR-01 (the Granite walk, 2026-11-05): without it IdentityCenter never knows an account's
            // description, so an admin cannot see it, nor clear it (an emptied field matches the empty catalog).
            E("description", "Description"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("mail", "Email"),
            E("telephoneNumber", "PhoneNumber"),
            E("mobile", "MobilePhone"),
            E("department", "Department"),
            E("title", "JobTitle"),
            E("company", "Company"),
            E("division", "Division"),
            E("physicalDeliveryOfficeName", "Office"),
            E("costCenter", "CostCenter"),
            E("manager", "ManagerSourceId"),
            E("employeeID", "EmployeeId"),
            E("userAccountControl", "UserAccountControl", false, "Integer"),
            E("pwdLastSet", "PasswordLastSet", false, "DateTime"),
            // ─── Active Roles VIRTUAL ATTRIBUTES (joined from CVSAValues) ─────────
            // Boolean role VAs. Canonical = the VA's own name so the value passes
            // through unchanged to the sink. Not "required" — they're optional per user.
            E("UNITE-HelpDeskAdministrator", "UNITE-HelpDeskAdministrator", false, "Boolean"),
            E("UNITE-HelpDeskAuditor", "UNITE-HelpDeskAuditor", false, "Boolean"),
            E("UNITE-HelpDeskOperator", "UNITE-HelpDeskOperator", false, "Boolean"),
            E("UNITE-HRConnectAdmin", "UNITE-HRConnectAdmin", false, "Boolean"),
            E("UNITE-HRConnectPayroll", "UNITE-HRConnectPayroll", false, "Boolean"),
            E("UNITE-HRConnectRecruiter", "UNITE-HRConnectRecruiter", false, "Boolean"),
            E("UNITE-VPNAdmin", "UNITE-VPNAdmin", false, "Boolean"),
            E("UNITE-VPNPrivileged", "UNITE-VPNPrivileged", false, "Boolean"),
            E("UNITE-VPNStandard", "UNITE-VPNStandard", false, "Boolean"),
        };
        c[(Systems.ActiveRoles, "Group")] = new[]
        {
            E("objectGUID", "SourceUniqueId", true),
            E("distinguishedName", "DN", true),
            E("cn", "CN", true),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
            E("sAMAccountName", "Username", true),
            E("displayName", "DisplayName"),
            E("description", "Description"),
            E("mail", "Email"),
            E("groupType", "GroupType", false, "Integer"),
            E("managedBy", "ManagedBy"),
            E("adminCount", "AdminCount", false, "Integer"),
            E("isCriticalSystemObject", "IsCriticalSystemObject"),
            // See the ActiveDirectory Group note: mapped so the raw AD read requests
            // it; the orchestrator's second pass reads Attributes["member"]. DNs land
            // unresolved on IC until DN->objectGUID reconciliation.
            E("member", "member"),
        };

        // The remaining 22 AD classes the generator advertises for ARS (Computer,
        // Contact, OrganizationalUnit + the 19 infrastructure classes) are read by
        // the same raw AD LDAP path (FastAdReader / EDMS:// DirectorySearcher with a
        // plain (objectClass=X) filter), so the AD templates are the real attribute
        // set for them. No class-specific Active Roles VAs are pre-seeded here; the
        // fast read still merges whatever CVSAValues holds for each object.
        // The alias also resolves real LDAP write names on the SINK side; that is
        // safe only because ActiveRolesSink.EnsureSupportedSinkObjectClass refuses
        // every class except user/group/contact/computer/organizationalUnit.
        foreach (var objectClass in new[]
                 {
                     "Computer", "Contact", "OrganizationalUnit",
                     "container", "domainDNS", "groupPolicyContainer", "msDS-PasswordSettings",
                     "msDS-GroupManagedServiceAccount", "msDS-ManagedServiceAccount",
                     "foreignSecurityPrincipal", "trustedDomain", "serviceConnectionPoint",
                     "printQueue", "subnet", "site", "siteLink", "pKICertificateTemplate",
                     "msFVE-RecoveryInformation", "certificationAuthority", "attributeSchema",
                     "classSchema", "dnsNode", "dnsZone"
                 })
        {
            c[(Systems.ActiveRoles, objectClass)] = c[(Systems.ActiveDirectory, objectClass)];
        }

        // ──────────────────────────── IdentityCenter ───────────────────────────
        // IC as a SOURCE. The source native names below are EXACTLY the keys the
        // IdentityCenterSource emits into the attribute bag (Convert / ConvertIdentity)
        // — sourceUniqueId, userName/sAMAccountName, displayName, cn, dn,
        // userPrincipalName, mail/email, isActive, plus the flattened ObjectAttributes
        // (department, jobTitle, manager, …) and the Identities typed columns
        // (firstName, lastName, primaryEmail, employeeId, …). Each maps to the SAME
        // canonical key (= IC Objects column) the other connectors use, so:
        //   • IC → IC  (Objects → Identities/Persons)  bridges native→canonical→native
        //   • IC → any external sink                    bridges on the shared canonical
        // Without these entries the resolver found no SOURCE template for an IC-sourced
        // project and returned ZERO mappings (the "new project on the IC connection had
        // no mappings" bug). The User set covers BOTH the Objects and Identities tables
        // (both surface as ObjectClass "User"); Identities-only keys are additive and
        // harmless when absent on an Objects row.
        //
        // This template is ALSO the SINK side of every AD/ARS/Entra → IC project, and
        // that direction is the one that bites: the resolver INNER-JOINs source to sink
        // on the canonical key, so any canonical MISSING here is dropped from the
        // project before the source is even read. Adding a source connector attribute
        // is not enough — its canonical must exist below or the data never lands.
        c[(Systems.IdentityCenter, "User")] = new[]
        {
            E("sourceUniqueId", "SourceUniqueId", true),
            E("dn", "DN"),
            E("cn", "CN"),
            E("userName", "Username", true),
            E("userPrincipalName", "UserPrincipalName"),
            E("displayName", "DisplayName"),
            E("description", "Description"),   // ATTRIBUTE-CLEAR-01: Objects.Description is an allow-listed column
            E("firstName", "FirstName"),
            E("lastName", "LastName"),
            E("email", "Email"),
            E("phoneNumber", "PhoneNumber"),
            E("mobilePhone", "MobilePhone"),
            E("department", "Department"),
            E("jobTitle", "JobTitle"),
            E("company", "Company"),
            E("division", "Division"),
            E("office", "Office"),
            E("costCenter", "CostCenter"),
            // READ name and WRITE name differ. IC SOURCES this as "manager" (the value
            // lives in ObjectAttributes under that name), but IC's /api/objects/bulk
            // allow-list accepts the manager reference only as "ManagerSourceId" — sent
            // as "manager" it lands back in ObjectAttributes and Objects.ManagerSourceId
            // stays 0, leaving the Lookup step's ManagerSourceId -> ManagerObjectId
            // resolution nothing to read. One name cannot serve both directions.
            E("manager", "ManagerSourceId", sinkAttribute: "ManagerSourceId"),
            E("employeeId", "EmployeeId"),
            E("employeeType", "EmployeeType"),
            E("isActive", "IsActive", false, "Boolean"),
            // Account-state trio. Absent here, the resolver's canonical INNER JOIN
            // dropped them from every AD/ARS -> IC User project before the LDAP read,
            // so IC saw no disabled accounts, no password age and no logon data. IC has
            // no typed Objects column for these — they land in ObjectAttributes under
            // the canonical name, which is exactly what IC's Computer passthrough and
            // the Entra device sync already write.
            //
            // SINK-ONLY, deliberately. IC's ObjectAttributes is app-writable, and the
            // AD/ARS templates declare these same canonicals, so letting IC SOURCE them
            // would resolve IC -> AD/ARS mappings that write an attacker-settable
            // integer straight into AD's account-control bitmask (clear 0x2 to re-enable
            // a terminated account, set 0x80000 TRUSTED_FOR_DELEGATION, ...). The ARS
            // and Generic LDAP sinks write whatever key they are handed. IC is a
            // destination for account state, never an authority on it.
            E("UserAccountControl", "UserAccountControl", false, "Integer", sinkOnly: true),
            E("PasswordLastSet", "PasswordLastSet", false, "DateTime", sinkOnly: true),
            E("LastLogonTimestamp", "LastLogonTimestamp", sinkOnly: true),
            E("LastLogon", "LastLogon", sinkOnly: true),
            E("whenChanged", "WhenChanged"),
            E("whenCreated", "WhenCreated"),
            // AD-USER-PAGES-02 (UC040 slice 2): the sink side of the Active Directory user template's dialog
            // attributes; without a canonical here the resolver drops them before the directory is read. The
            // address and the two phone numbers are typed Objects columns; the rest land in ObjectAttributes under
            // the directory's own name. SINK-ONLY for the same reason as the account-state trio above: IC is a
            // destination for these, and a console edit of one goes to the directory through the agent's own
            // allow-listed write, never back out through a sync mapping.
            E("streetAddress", "StreetAddress", sinkOnly: true),
            E("city", "City", sinkOnly: true),
            E("state", "State", sinkOnly: true),
            E("postalCode", "PostalCode", sinkOnly: true),
            E("country", "Country", sinkOnly: true),
            E("postOfficeBox", "postOfficeBox", sinkOnly: true),
            E("c", "c", sinkOnly: true),
            E("homePhone", "HomePhone", sinkOnly: true),
            E("fax", "Fax", sinkOnly: true),
            E("pager", "pager", sinkOnly: true),
            E("ipPhone", "ipPhone", sinkOnly: true),
            E("info", "info", sinkOnly: true),
            E("initials", "initials", sinkOnly: true),
            E("wWWHomePage", "wWWHomePage", sinkOnly: true),
            E("profilePath", "profilePath", sinkOnly: true),
            E("scriptPath", "scriptPath", sinkOnly: true),
            E("homeDrive", "homeDrive", sinkOnly: true),
            E("homeDirectory", "homeDirectory", sinkOnly: true),
            E("accountExpires", "accountExpires", sinkOnly: true),
            E("lockoutTime", "lockoutTime", sinkOnly: true),
            E("objectSid", "objectSid", sinkOnly: true),
            // PROTECTED-MARKS-01: IdentityCenter reads these at ingest (adminCount of 1 or more is a protected
            // object; a critical system object or a well-known identifier is a built-in one). SINK-ONLY, under the
            // directory's own names: they are the directory's verdict, never something a sync hands to a directory.
            E("AdminCount", "AdminCount", false, "Integer", sinkAttribute: "adminCount", sinkOnly: true),
            E("IsCriticalSystemObject", "IsCriticalSystemObject", sinkAttribute: "isCriticalSystemObject", sinkOnly: true),
            // UC042: address list hygiene, under the directory's own names (IdentityCenter's AddressListQueries reads them).
            // SINK-ONLY: IdentityCenter hides a recipient through the agent's own write, never by handing these to a sync.
            E("mailNickname", "mailNickname", sinkOnly: true),
            E("msExchHideFromAddressLists", "msExchHideFromAddressLists", sinkOnly: true),
            E("msExchRecipientTypeDetails", "msExchRecipientTypeDetails", sinkOnly: true),
            // Hybrid-twin keys (AD <-> Entra correlation). These land in IC's ObjectAttributes
            // under the Graph spelling; the typed Objects columns (Username, Email, IsActive)
            // do not tell IC whether the value came from on-prem or the cloud. The Entra User
            // template sources them; AD's ProxyAddresses canonical finally has a sink here too.
            // SINK-ONLY for the same reason as UserAccountControl: ObjectAttributes is
            // app-writable, and proxyAddresses / immutableId written back INTO a directory
            // would be a mailbox-routing / join-key change nothing in IC is authorised to make.
            E("ProxyAddresses", "ProxyAddresses", sinkAttribute: "proxyAddresses", sinkOnly: true),
            E("OnPremisesImmutableId", "OnPremisesImmutableId", sinkAttribute: "onPremisesImmutableId", sinkOnly: true),
            E("OnPremisesSyncEnabled", "OnPremisesSyncEnabled", false, "Boolean", sinkAttribute: "onPremisesSyncEnabled", sinkOnly: true),
            E("OnPremisesSamAccountName", "OnPremisesSamAccountName", sinkAttribute: "onPremisesSamAccountName", sinkOnly: true),
            E("Mail", "Mail", sinkAttribute: "mail", sinkOnly: true),
            E("AccountEnabled", "AccountEnabled", false, "Boolean", sinkAttribute: "accountEnabled", sinkOnly: true),
            // ENTRA-USER-FIELDS-01: the Entra user fields with no typed Objects column land in ObjectAttributes under
            // these names. SINK-ONLY like the rest of this block: IdentityCenter is a destination for them.
            E("UserType", "UserType", sinkOnly: true),
            E("ExternalUserState", "ExternalUserState", sinkOnly: true),
            E("CreationType", "CreationType", sinkOnly: true),
            E("UsageLocation", "UsageLocation", sinkOnly: true),
            E("PreferredLanguage", "PreferredLanguage", sinkOnly: true),
            E("EmployeeHireDate", "EmployeeHireDate", false, "DateTime", sinkOnly: true),
            E("extensionAttribute1", "extensionAttribute1", sinkOnly: true),
            E("extensionAttribute2", "extensionAttribute2", sinkOnly: true),
            E("extensionAttribute3", "extensionAttribute3", sinkOnly: true),
            E("extensionAttribute4", "extensionAttribute4", sinkOnly: true),
            E("extensionAttribute5", "extensionAttribute5", sinkOnly: true),
            E("extensionAttribute6", "extensionAttribute6", sinkOnly: true),
            E("extensionAttribute7", "extensionAttribute7", sinkOnly: true),
            E("extensionAttribute8", "extensionAttribute8", sinkOnly: true),
            E("extensionAttribute9", "extensionAttribute9", sinkOnly: true),
            E("extensionAttribute10", "extensionAttribute10", sinkOnly: true),
            E("extensionAttribute11", "extensionAttribute11", sinkOnly: true),
            E("extensionAttribute12", "extensionAttribute12", sinkOnly: true),
            E("extensionAttribute13", "extensionAttribute13", sinkOnly: true),
            E("extensionAttribute14", "extensionAttribute14", sinkOnly: true),
            E("extensionAttribute15", "extensionAttribute15", sinkOnly: true),
        };
        c[(Systems.IdentityCenter, "Group")] = new[]
        {
            E("sourceUniqueId", "SourceUniqueId", true),
            E("dn", "DN"),
            E("cn", "CN"),
            E("userName", "Username"),
            E("displayName", "DisplayName"),
            E("description", "Description"),
            E("email", "Email"),
            // Same canonical INNER JOIN gap as the User template, and the one that cost
            // the live project its group membership: AD/ARS Group declares groupType,
            // managedBy and member, none of which existed here, so all three were
            // dropped before the LDAP read. Only canonicals IC actually CONSUMES are
            // added. (adminCount and isCriticalSystemObject were once left out here as having no
            // reader; IdentityCenter does read them, see PROTECTED-MARKS-01 below.)
            //
            // groupType drives IC's security-vs-distribution and scope display
            // (PersonRepository / GroupService / ObjectGroupSettingsTab all read
            // ObjectAttributes 'groupType'). SINK-ONLY: it encodes group scope and type,
            // which IC never authors, and the ARS / Generic LDAP sinks write whatever
            // key they are handed.
            E("groupType", "GroupType", false, "Integer", sinkOnly: true),
            // managedBy is the group OWNER reference. IC's bulk ingest resolves it
            // DN -> ObjectId itself, which is the entire job of the "Resolve Group Owner
            // Relationships" Lookup step — a step that resolves nothing while this
            // mapping is absent. Bidirectional on purpose: owner assignment is a real
            // IC -> directory write.
            E("managedBy", "ManagedBy"),
            // Member edges. The value never needs to LAND on IC (nothing there reads an
            // ObjectAttributes row named 'member'; memberships arrive via
            // /api/objects/group-memberships/bulk). The mapping exists so the attribute
            // is REQUESTED from LDAP at all — the orchestrator's group-membership second
            // pass reads the raw Attributes["member"], and an unrequested attribute
            // comes back empty. SINK-ONLY: writing a member list INTO a directory group
            // is a full replace, so an IC-sourced project must never resolve it.
            E("member", "member", sinkOnly: true),
            E("whenChanged", "WhenChanged"),
            E("whenCreated", "WhenCreated"),
            // Entra group owners (owners JSON / ownerCount / ownerIds). SINK-ONLY: a
            // read-side projection IC never authors back into a directory.
            E("owners", "owners", sinkOnly: true),
            E("ownerCount", "ownerCount", false, "Integer", sinkOnly: true),
            E("ownerIds", "ownerIds", sinkOnly: true),
            E("ownerNames", "ownerNames", sinkOnly: true),
            // UC040: a directory group's notes and security identifier, stored as attributes of the object under the
            // directory's own names. SINK-ONLY: IdentityCenter takes them and never hands them to a directory by a sync.
            E("info", "info", sinkOnly: true),
            E("objectSid", "objectSid", sinkOnly: true),
            // PROTECTED-MARKS-01: IdentityCenter reads these at ingest (adminCount of 1 or more is a protected
            // object; a critical system object or a well-known identifier is a built-in one). SINK-ONLY, under the
            // directory's own names: they are the directory's verdict, never something a sync hands to a directory.
            E("AdminCount", "AdminCount", false, "Integer", sinkAttribute: "adminCount", sinkOnly: true),
            E("IsCriticalSystemObject", "IsCriticalSystemObject", sinkAttribute: "isCriticalSystemObject", sinkOnly: true),
            // UC042: a mail-enabled group is in the address lists like a user (see the User template).
            E("mailNickname", "mailNickname", sinkOnly: true),
            E("msExchHideFromAddressLists", "msExchHideFromAddressLists", sinkOnly: true),
            E("msExchRecipientTypeDetails", "msExchRecipientTypeDetails", sinkOnly: true),
            // ENTRA-SYNC-FIDELITY-01: what kind of Entra group it is (security, Microsoft 365, mail-enabled security,
            // dynamic). The Entra template has carried these three since the start, but with no row here the resolver
            // dropped them on every run (the first live run logged it). SINK-ONLY: IdentityCenter reads them and never
            // writes a group's kind back to a directory.
            E("SecurityEnabled", "SecurityEnabled", false, "Boolean", sinkOnly: true),
            E("GroupTypes", "GroupTypes", sinkOnly: true),
            E("MailEnabled", "MailEnabled", false, "Boolean", sinkOnly: true),
            // ENTRA-GROUP-FACTS-01: read-only facts of an Entra group, the same way as the three above.
            E("IsAssignableToRole", "IsAssignableToRole", false, "Boolean", sinkOnly: true),
            E("OnPremisesSyncEnabled", "OnPremisesSyncEnabled", false, "Boolean", sinkOnly: true),
        };

        // ─────────────────────────────── EntraID ────────────────────────────────
        c[(Systems.EntraID, "User")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("userPrincipalName", "UserPrincipalName", true),
            E("displayName", "DisplayName", true),
            E("mailNickname", "CN"),
            E("onPremisesSamAccountName", "Username"),
            E("givenName", "FirstName"),
            E("surname", "LastName"),
            E("mail", "Email"),
            E("businessPhones", "PhoneNumber"),
            E("mobilePhone", "MobilePhone"),
            E("department", "Department"),
            E("jobTitle", "JobTitle"),
            E("companyName", "Company"),
            E("manager", "ManagerSourceId"),
            E("employeeId", "EmployeeId"),
            E("employeeType", "EmployeeType"),
            E("accountEnabled", "IsActive", false, "Boolean"),
            E("createdDateTime", "WhenCreated"),
            // Tier 1: per-user last-sign-in summary. IC has no typed Objects column;
            // its canonical last-logon attribute key is "LastLogonTimestamp" (the same
            // key IC's own AD + Entra-device syncs use), landing in ObjectAttributes.
            E("lastSignInDateTime", "LastLogonTimestamp"),
            // Hybrid-twin keys. Graph only returns what is $select-ed (EntraIDSource.UserSelectFields)
            // and the resolver INNER-JOINs on canonical, so an attribute that is selected but has
            // no canonical here (proxyAddresses was) is dropped before it reaches the sink. The four
            // that already map to typed IC columns above (UPN, Username, Email, IsActive) are
            // re-declared under their Graph names so the raw Entra value is preserved alongside.
            // userPrincipalName has no second entry: IC's bulk allow-list matches column names
            // case-insensitively, so a "userPrincipalName" attribute is the typed column again.
            E("proxyAddresses", "ProxyAddresses"),
            E("onPremisesImmutableId", "OnPremisesImmutableId"),
            E("onPremisesSyncEnabled", "OnPremisesSyncEnabled", false, "Boolean"),
            E("onPremisesSamAccountName", "OnPremisesSamAccountName"),
            E("mail", "Mail"),
            E("accountEnabled", "AccountEnabled", false, "Boolean"),
            // ENTRA-USER-FIELDS-01. SOURCE-ONLY: read into IdentityCenter for governance, never handed to an Entra
            // write. For a synced user Entra refuses most of these anyway; the directory they came from owns them.
            // Office and the address were selected and read all along but had no row here, so the canonical join
            // dropped them before IdentityCenter saw them.
            E("officeLocation", "Office", sourceOnly: true),
            E("streetAddress", "StreetAddress", sourceOnly: true),
            E("city", "City", sourceOnly: true),
            E("state", "State", sourceOnly: true),
            E("postalCode", "PostalCode", sourceOnly: true),
            E("country", "Country", sourceOnly: true),
            E("division", "Division", sourceOnly: true),
            E("costCenter", "CostCenter", sourceOnly: true),
            // Guest or member; for a guest, whether the invitation was accepted.
            E("userType", "UserType", sourceOnly: true),
            E("externalUserState", "ExternalUserState", sourceOnly: true),
            E("creationType", "CreationType", sourceOnly: true),
            E("usageLocation", "UsageLocation", sourceOnly: true),
            E("preferredLanguage", "PreferredLanguage", sourceOnly: true),
            E("employeeHireDate", "EmployeeHireDate", false, "DateTime", sourceOnly: true),
            // The typed PasswordLastSet column AD fills, so password-age policies cover cloud accounts too.
            E("lastPasswordChangeDateTime", "PasswordLastSet", false, "DateTime", sourceOnly: true),
            E("extensionAttribute1", "extensionAttribute1", sourceOnly: true),
            E("extensionAttribute2", "extensionAttribute2", sourceOnly: true),
            E("extensionAttribute3", "extensionAttribute3", sourceOnly: true),
            E("extensionAttribute4", "extensionAttribute4", sourceOnly: true),
            E("extensionAttribute5", "extensionAttribute5", sourceOnly: true),
            E("extensionAttribute6", "extensionAttribute6", sourceOnly: true),
            E("extensionAttribute7", "extensionAttribute7", sourceOnly: true),
            E("extensionAttribute8", "extensionAttribute8", sourceOnly: true),
            E("extensionAttribute9", "extensionAttribute9", sourceOnly: true),
            E("extensionAttribute10", "extensionAttribute10", sourceOnly: true),
            E("extensionAttribute11", "extensionAttribute11", sourceOnly: true),
            E("extensionAttribute12", "extensionAttribute12", sourceOnly: true),
            E("extensionAttribute13", "extensionAttribute13", sourceOnly: true),
            E("extensionAttribute14", "extensionAttribute14", sourceOnly: true),
            E("extensionAttribute15", "extensionAttribute15", sourceOnly: true),
            // ENTRA-READ-GAPS-01: documented by Microsoft and not read until 2026-12-25 (EntraReadGaps). Read only.
            E("otherMails", "otherMails", sourceOnly: true),
            E("signInIdentities", "signInIdentities", sourceOnly: true),
            E("identityIssuers", "identityIssuers", sourceOnly: true),
            E("passwordPolicies", "passwordPolicies", sourceOnly: true),
            E("passwordNeverExpires", "passwordNeverExpires", false, "Boolean", sourceOnly: true),
            E("strongPasswordDisabled", "strongPasswordDisabled", false, "Boolean", sourceOnly: true),
            E("onPremisesLastSyncDateTime", "onPremisesLastSyncDateTime", false, "DateTime", sourceOnly: true),
            E("onPremisesDomainName", "onPremisesDomainName", sourceOnly: true),
            E("onPremisesUserPrincipalName", "onPremisesUserPrincipalName", sourceOnly: true),
            E("onPremisesSecurityIdentifier", "onPremisesSecurityIdentifier", sourceOnly: true),
            E("securityIdentifier", "securityIdentifier", sourceOnly: true),
            E("imAddresses", "imAddresses", sourceOnly: true),
            E("ageGroup", "ageGroup", sourceOnly: true),
            E("preferredDataLocation", "preferredDataLocation", sourceOnly: true),
            E("externalUserStateChangeDateTime", "externalUserStateChangeDateTime", false, "DateTime", sourceOnly: true),
            E("signInSessionsValidFromDateTime", "signInSessionsValidFromDateTime", false, "DateTime", sourceOnly: true),
            E("assignedLicenseCount", "assignedLicenseCount", false, "Integer", sourceOnly: true),
            E("assignedLicenseSkuIds", "assignedLicenseSkuIds", sourceOnly: true),
            E("licenseAssignedByGroupCount", "licenseAssignedByGroupCount", false, "Integer", sourceOnly: true),
            E("licenseErrorCount", "licenseErrorCount", false, "Integer", sourceOnly: true),
            E("licenseErrors", "licenseErrors", sourceOnly: true),
            E("onPremisesProvisioningErrorCount", "onPremisesProvisioningErrorCount", false, "Integer", sourceOnly: true),
            E("serviceProvisioningErrorCount", "serviceProvisioningErrorCount", false, "Integer", sourceOnly: true),
            // ENTRA-LEAVE-DATE-01: read since 2026-12-26, once their permissions were granted. Read only.
            E("employeeLeaveDateTime", "employeeLeaveDateTime", false, "DateTime", sourceOnly: true),
            E("customSecurityAttributes", "customSecurityAttributes", sourceOnly: true),
            E("customSecurityAttributeCount", "customSecurityAttributeCount", false, "Integer", sourceOnly: true),
        };
        c[(Systems.EntraID, "Group")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("mailNickname", "CN"),
            E("onPremisesSamAccountName", "Username"),
            E("description", "Description"),
            E("mail", "Email"),
            E("securityEnabled", "SecurityEnabled", false, "Boolean"),
            E("groupTypes", "GroupTypes"),
            E("mailEnabled", "MailEnabled", false, "Boolean"),
            E("isAssignableToRole", "IsAssignableToRole", false, "Boolean"),
            E("onPremisesSyncEnabled", "OnPremisesSyncEnabled", false, "Boolean"),
            E("createdDateTime", "WhenCreated"),
            // Owners (EntraOwnerMetadata): owners = JSON [{id, displayName, upn}]; ownerIds =
            // semicolon list of the owners' Entra object ids (= their IC SourceUniqueId).
            // Attribute-only — IC has no multi-owner edge table.
            E("owners", "owners"),
            E("ownerCount", "ownerCount", false, "Integer"),
            E("ownerIds", "ownerIds"),
            E("ownerNames", "ownerNames"),
            // ENTRA-READ-GAPS-01: documented by Microsoft and not read until 2026-12-25 (EntraReadGaps). Read only.
            E("visibility", "visibility", sourceOnly: true),
            E("membershipRule", "membershipRule", sourceOnly: true),
            E("membershipRuleProcessingState", "membershipRuleProcessingState", sourceOnly: true),
            E("expirationDateTime", "expirationDateTime", false, "DateTime", sourceOnly: true),
            E("renewedDateTime", "renewedDateTime", false, "DateTime", sourceOnly: true),
            E("classification", "classification", sourceOnly: true),
            E("onPremisesLastSyncDateTime", "onPremisesLastSyncDateTime", false, "DateTime", sourceOnly: true),
            E("onPremisesDomainName", "onPremisesDomainName", sourceOnly: true),
            E("onPremisesNetBiosName", "onPremisesNetBiosName", sourceOnly: true),
            E("onPremisesSecurityIdentifier", "onPremisesSecurityIdentifier", sourceOnly: true),
            E("securityIdentifier", "securityIdentifier", sourceOnly: true),
            E("preferredDataLocation", "preferredDataLocation", sourceOnly: true),
            E("preferredLanguage", "preferredLanguage", sourceOnly: true),
            E("resourceProvisioningOptions", "resourceProvisioningOptions", sourceOnly: true),
            E("resourceBehaviorOptions", "resourceBehaviorOptions", sourceOnly: true),
            E("assignedLicenseCount", "assignedLicenseCount", false, "Integer", sourceOnly: true),
            E("assignedLicenseSkuIds", "assignedLicenseSkuIds", sourceOnly: true),
            E("sensitivityLabels", "sensitivityLabels", sourceOnly: true),
            E("onPremisesProvisioningErrorCount", "onPremisesProvisioningErrorCount", false, "Integer", sourceOnly: true),
            E("serviceProvisioningErrorCount", "serviceProvisioningErrorCount", false, "Integer", sourceOnly: true),
            E("theme", "theme", sourceOnly: true),
        };
        c[(Systems.EntraID, "ServicePrincipal")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("appId", "AppId"),
            E("servicePrincipalType", "ServicePrincipalType"),
            E("appDisplayName", "AppDisplayName"),
            E("appOwnerOrganizationId", "AppOwnerOrganizationId"),
            E("servicePrincipalNames", "ServicePrincipalNames"),
            E("accountEnabled", "IsActive", false, "Boolean"),
            E("createdDateTime", "WhenCreated"),
            // Credential EXPIRY metadata (EntraCredentialMetadata). credentials is a compact
            // JSON array of {keyId, displayName, kind, type, usage, startDateTime,
            // endDateTime, customKeyIdentifier} — never the key blob, secretText or hint.
            E("credentialCount", "credentialCount", false, "Integer"),
            E("expiredCredentialCount", "expiredCredentialCount", false, "Integer"),
            E("earliestCredentialExpiry", "earliestCredentialExpiry", false, "DateTime"),
            E("oldestCredentialCreatedAt", "oldestCredentialCreatedAt", false, "DateTime"),
            E("credentials", "credentials"),
            E("hasExpiredCredential", "hasExpiredCredential", false, "Boolean"),
            E("hasCredentialExpiringWithin30d", "hasCredentialExpiringWithin30d", false, "Boolean"),
            // Owners (EntraOwnerMetadata): owners = JSON [{id, displayName, upn}]; ownerIds =
            // semicolon list of the owners' Entra object ids (= their IC SourceUniqueId).
            // Attribute-only — IC has no multi-owner edge table.
            E("owners", "owners"),
            E("ownerCount", "ownerCount", false, "Integer"),
            E("ownerIds", "ownerIds"),
            E("ownerNames", "ownerNames"),
            // ENTRA-READ-GAPS-01: documented by Microsoft and not read until 2026-12-25 (EntraReadGaps).
            E("appRoleAssignmentRequired", "appRoleAssignmentRequired", false, "Boolean"),
            E("tags", "Tags"),
            E("homepage", "homepage"),
            E("loginUrl", "loginUrl"),
            E("logoutUrl", "logoutUrl"),
            E("replyUrls", "replyUrls"),
            E("notes", "notes"),
            E("notificationEmailAddresses", "notificationEmailAddresses"),
            E("preferredSingleSignOnMode", "preferredSingleSignOnMode"),
            E("verifiedPublisherName", "verifiedPublisherName"),
            E("disabledByMicrosoftStatus", "disabledByMicrosoftStatus"),
            E("signInAudience", "SignInAudience"),
            E("description", "Description"),
            E("alternativeNames", "alternativeNames"),
            E("applicationTemplateId", "applicationTemplateId"),
            E("appRoleNames", "appRoleNames"),
            E("exposedScopeNames", "exposedScopeNames"),
        };
        c[(Systems.EntraID, "DirectoryRole")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("description", "Description"),
            E("roleTemplateId", "RoleTemplateId"),
            // Role holders: memberCount is the honesty marker (written even at zero so IC can tell
            // "no holders" from "not collected"); roleMemberIds carries the raw holder ids so one
            // whose object isn't synced is still surfaced. The `members` list itself is capture-only
            // (dropped by the resolver, like a group's) and drives the membership second pass.
            E("memberCount", "memberCount", false, "Integer"),
            E("roleMemberIds", "roleMemberIds"),
        };
        c[(Systems.EntraID, "Application")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("appId", "AppId"),
            E("signInAudience", "SignInAudience"),
            E("publisherDomain", "PublisherDomain"),
            E("description", "Description"),
            E("identifierUris", "IdentifierUris"),
            E("tags", "Tags"),
            E("createdDateTime", "WhenCreated"),
            // Credential EXPIRY metadata (EntraCredentialMetadata). credentials is a compact
            // JSON array of {keyId, displayName, kind, type, usage, startDateTime,
            // endDateTime, customKeyIdentifier} — never the key blob, secretText or hint.
            E("credentialCount", "credentialCount", false, "Integer"),
            E("expiredCredentialCount", "expiredCredentialCount", false, "Integer"),
            E("earliestCredentialExpiry", "earliestCredentialExpiry", false, "DateTime"),
            E("oldestCredentialCreatedAt", "oldestCredentialCreatedAt", false, "DateTime"),
            E("credentials", "credentials"),
            E("hasExpiredCredential", "hasExpiredCredential", false, "Boolean"),
            E("hasCredentialExpiringWithin30d", "hasCredentialExpiringWithin30d", false, "Boolean"),
            // Owners (EntraOwnerMetadata): owners = JSON [{id, displayName, upn}]; ownerIds =
            // semicolon list of the owners' Entra object ids (= their IC SourceUniqueId).
            // Attribute-only — IC has no multi-owner edge table.
            E("owners", "owners"),
            E("ownerCount", "ownerCount", false, "Integer"),
            E("ownerIds", "ownerIds"),
            E("ownerNames", "ownerNames"),
            // ENTRA-READ-GAPS-01: documented by Microsoft and not read until 2026-12-25 (EntraReadGaps).
            E("requestedPermissions", "requestedPermissions"),
            E("requestedDelegatedPermissionCount", "requestedDelegatedPermissionCount", false, "Integer"),
            E("requestedApplicationPermissionCount", "requestedApplicationPermissionCount", false, "Integer"),
            E("requestedResourceAppIds", "requestedResourceAppIds"),
            E("appRoleNames", "appRoleNames"),
            E("exposedScopeNames", "exposedScopeNames"),
            E("redirectUris", "redirectUris"),
            E("homePageUrl", "homePageUrl"),
            E("logoutUrl", "logoutUrl"),
            E("implicitAccessTokens", "implicitAccessTokens", false, "Boolean"),
            E("implicitIdTokens", "implicitIdTokens", false, "Boolean"),
            E("isFallbackPublicClient", "isFallbackPublicClient", false, "Boolean"),
            E("verifiedPublisherName", "verifiedPublisherName"),
            E("notes", "notes"),
            E("serviceManagementReference", "serviceManagementReference"),
            E("disabledByMicrosoftStatus", "disabledByMicrosoftStatus"),
            E("groupMembershipClaims", "groupMembershipClaims"),
            E("applicationTemplateId", "applicationTemplateId"),
            E("isDeviceOnlyAuthSupported", "isDeviceOnlyAuthSupported", false, "Boolean"),
            E("samlMetadataUrl", "samlMetadataUrl"),
        };
        c[(Systems.EntraID, "Device")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("deviceId", "DeviceId"),
            E("operatingSystem", "OperatingSystem"),
            E("operatingSystemVersion", "OSVersion"),
            E("trustType", "TrustType"),
            E("managementType", "ManagementType"),
            E("manufacturer", "Manufacturer"),
            E("model", "Model"),
            E("isManaged", "IsManaged", false, "Boolean"),
            E("isCompliant", "IsCompliant", false, "Boolean"),
            E("accountEnabled", "IsActive", false, "Boolean"),
            // Graph's approximateLastSignInDateTime / registrationDateTime, emitted by
            // EntraIDSource under these names so the two mappings land (V180 LastLogonAt).
            E("lastSignInDateTime", "LastLogonTimestamp"),
            E("createdDateTime", "WhenCreated"),
            E("registrationDateTime", "RegistrationDateTime"),
            // DEVICE-OWNERS-01: registered owners (EntraOwnerMetadata), so a person's devices can be found. Existing device
            // steps get these from Conduit migration 43.
            E("owners", "owners"),
            E("ownerCount", "ownerCount", false, "Integer"),
            E("ownerIds", "ownerIds"),
            E("ownerNames", "ownerNames"),
            // ENTRA-READ-GAPS-01: documented by Microsoft and not read until 2026-12-25 (EntraReadGaps).
            E("deviceOwnership", "deviceOwnership"),
            E("enrollmentType", "enrollmentType"),
            E("enrollmentProfileName", "enrollmentProfileName"),
            E("deviceCategory", "deviceCategory"),
            E("profileType", "profileType"),
            E("isRooted", "isRooted", false, "Boolean"),
            E("mdmAppId", "mdmAppId"),
            E("complianceExpirationDateTime", "complianceExpirationDateTime", false, "DateTime"),
            E("onPremisesSyncEnabled", "OnPremisesSyncEnabled", false, "Boolean"),
            E("onPremisesLastSyncDateTime", "onPremisesLastSyncDateTime", false, "DateTime"),
            E("systemLabels", "systemLabels"),
            E("deviceVersion", "deviceVersion", false, "Integer"),
        };
        c[(Systems.EntraID, "AdministrativeUnit")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("description", "Description"),
            E("visibility", "Visibility"),
        };
        c[(Systems.EntraID, "ConditionalAccessPolicy")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("state", "State"),
            E("createdDateTime", "WhenCreated"),
            E("modifiedDateTime", "WhenChanged"),
        };
        c[(Systems.EntraID, "OAuth2PermissionGrant")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("clientId", "ClientId"),
            E("consentType", "ConsentType"),
            E("principalId", "PrincipalId"),
            E("resourceId", "ResourceId"),
            E("scope", "Scope"),
            // Join keys: clientId / resourceId are service-principal object ids and
            // principalId a user object id — re-emitted under names that say which IC
            // Objects.SourceUniqueId they join to. scopes = scope split on whitespace.
            E("clientServicePrincipalSourceUniqueId", "clientServicePrincipalSourceUniqueId"),
            E("resourceServicePrincipalSourceUniqueId", "resourceServicePrincipalSourceUniqueId"),
            E("principalUserSourceUniqueId", "principalUserSourceUniqueId"),
            E("scopes", "scopes"),
        };
        c[(Systems.EntraID, "Domain")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("authenticationType", "AuthenticationType"),
            E("isDefault", "IsDefault", false, "Boolean"),
            E("isVerified", "IsVerified", false, "Boolean"),
            E("isInitial", "IsInitial", false, "Boolean"),
            E("supportedServices", "SupportedServices"),
            // ENTRA-READ-GAPS-01: documented by Microsoft and not read until 2026-12-25 (EntraReadGaps).
            E("availabilityStatus", "availabilityStatus"),
            E("isAdminManaged", "isAdminManaged", false, "Boolean"),
            E("isRoot", "isRoot", false, "Boolean"),
            E("passwordNotificationWindowInDays", "passwordNotificationWindowInDays", false, "Integer"),
            E("passwordValidityPeriodInDays", "passwordValidityPeriodInDays", false, "Integer"),
            E("stateStatus", "stateStatus"),
            E("stateOperation", "stateOperation"),
            E("stateLastActionDateTime", "stateLastActionDateTime", false, "DateTime"),
        };
        // Per-user Microsoft 365 usage — five Graph usage reports merged by UPN
        // (Office365ActiveUserDetail spine + OneDrive/Mailbox storage + M365 apps +
        // Teams activity). SourceUniqueId = UPN (joins to the IC user object).
        c[(Systems.EntraID, "m365usage")] = new[]
        {
            E("UserPrincipalName", "SourceUniqueId", true),
            E("DisplayName", "DisplayName"),
            E("HasExchangeLicense", "HasExchangeLicense", false, "Boolean"),
            E("HasOneDriveLicense", "HasOneDriveLicense", false, "Boolean"),
            E("HasSharePointLicense", "HasSharePointLicense", false, "Boolean"),
            E("HasTeamsLicense", "HasTeamsLicense", false, "Boolean"),
            E("HasYammerLicense", "HasYammerLicense", false, "Boolean"),
            E("ExchangeLastActivityDate", "ExchangeLastActivityDate", false, "DateTime"),
            E("OneDriveLastActivityDate", "OneDriveLastActivityDate", false, "DateTime"),
            E("SharePointLastActivityDate", "SharePointLastActivityDate", false, "DateTime"),
            E("TeamsLastActivityDate", "TeamsLastActivityDate", false, "DateTime"),
            E("YammerLastActivityDate", "YammerLastActivityDate", false, "DateTime"),
            E("M365AppLastActivityDate", "M365AppLastActivityDate", false, "DateTime"),
            E("OneDriveStorageUsedBytes", "OneDriveStorageUsedBytes", false, "Integer"),
            E("OneDriveStorageAllocatedBytes", "OneDriveStorageAllocatedBytes", false, "Integer"),
            E("MailboxStorageUsedBytes", "MailboxStorageUsedBytes", false, "Integer"),
            E("MailboxQuotaBytes", "MailboxQuotaBytes", false, "Integer"),
            E("TeamsChatMessages", "TeamsChatMessages", false, "Integer"),
            E("TeamsPrivateChatMessages", "TeamsPrivateChatMessages", false, "Integer"),
            E("TeamsCallCount", "TeamsCallCount", false, "Integer"),
            E("TeamsMeetingCount", "TeamsMeetingCount", false, "Integer"),
            E("AssignedProducts", "AssignedProducts"),
            E("ReportRefreshDate", "ReportRefreshDate", false, "DateTime"),
        };

        // Entra sign-in EVENT stream (objectClass "signinlog"). Pumped as a Mapping
        // step; the IC sink routes it to its sign-in ingest endpoint. SourceUniqueId =
        // the Graph sign-in id; userSourceUniqueId/userPrincipalName join the event to
        // the user. Event-shaped fields pass through to same-named canonical keys (no
        // person column), like m365usage / azureresource. Source-native names match
        // EntraSignInLogSource.Convert verbatim.
        c[(Systems.EntraID, "signinlog")] = new[]
        {
            E("signInId", "SourceUniqueId", true),
            E("userSourceUniqueId", "userSourceUniqueId"),
            E("userPrincipalName", "UserPrincipalName"),
            E("signInDateTime", "signInDateTime", false, "DateTime"),
            E("appDisplayName", "appDisplayName"),
            E("appId", "appId"),
            E("clientAppUsed", "clientAppUsed"),
            E("ipAddress", "ipAddress"),
            E("location", "location"),
            E("status", "status"),
            E("errorCode", "errorCode", false, "Integer"),
            E("isInteractive", "isInteractive", false, "Boolean"),
            E("riskLevel", "riskLevel"),
            E("riskState", "riskState"),
            E("conditionalAccessStatus", "conditionalAccessStatus"),
            E("resourceDisplayName", "resourceDisplayName"),
            E("resourceId", "resourceId"),
        };

        // Entra license-assignment stream (objectClass "license"). Pumped as a Mapping
        // step; the IC sink routes it to /api/objects/licenses/bulk. SourceUniqueId =
        // "{userId}:{skuId}" (the per-assignment key). Pool fields (SkuId/SkuName/part
        // number + capacity counts) AND assignee fields (UPN + objectGUID) pass through
        // to same-named keys so the sink's BuildLicenseRow can populate both the
        // LicensePools upsert and the LicenseAssignments upsert. Names match
        // EntraLicenseSource.Build verbatim.
        c[(Systems.EntraID, "license")] = new[]
        {
            E("SkuId", "SkuId", true),
            E("SkuName", "SkuName"),
            E("SkuPartNumber", "SkuPartNumber"),
            E("TotalUnits", "TotalUnits", false, "Integer"),
            E("ConsumedUnits", "ConsumedUnits", false, "Integer"),
            E("WarningUnits", "WarningUnits", false, "Integer"),
            E("SuspendedUnits", "SuspendedUnits", false, "Integer"),
            E("UserPrincipalName", "UserPrincipalName"),
            E("UserSourceUniqueId", "UserSourceUniqueId"),
            E("AssignmentSource", "AssignmentSource"),
            // LICENSE-RENEWALS-01: the product's trial flag, status and next renewal or end date. Existing licence steps
            // get these three rows from Conduit migration 41 (a step's mappings are fixed when it is created).
            E("SubscriptionIsTrial", "SubscriptionIsTrial"),
            E("SubscriptionStatus", "SubscriptionStatus"),
            E("SubscriptionNextLifecycleAt", "SubscriptionNextLifecycleAt", false, "DateTime"),
            // LICENSE-GROUPS-01: the granting group and the assignment's state and error. Existing licence steps get
            // these from Conduit migration 42.
            E("SourceGroupId", "SourceGroupId"),
            E("AssignmentState", "AssignmentState"),
            E("AssignmentError", "AssignmentError"),
            // SERVICE-PLAN-NAMES-01: the product's service plans, on one row of each product. Existing licence steps
            // get this row from Conduit migration 46.
            E("ServicePlans", "ServicePlans"),
        };

        // Entra enterprise-app role-assignment stream (objectClass "approleassignment").
        // Pumped as a Mapping step; the IC sink routes it to
        // /api/objects/app-role-assignments/bulk. SourceUniqueId = the appRoleAssignment
        // id. Principal + resource GUIDs and display names pass through to same-named
        // keys so the sink's BuildAppRoleRow can populate the AppRoleAssignments row.
        // Names match EntraAppRoleSource.Build verbatim.
        // ── INTUNE-READ-01: Intune, read on the Entra connection. No IdentityCenter template, so each row passes
        // through under its own name into ObjectAttributes, like azureresource. Read-only for now: the Intune device
        // actions (sync, retire, wipe) are commands with their own approval, never sync mappings.
        // userId is the primary user's Entra object id; azureADDeviceId is the Entra device's deviceId.
        c[(Systems.EntraID, "manageddevice")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("deviceName", "deviceName"),
            E("userId", "userId"),
            E("userPrincipalName", "userPrincipalName"),
            E("userDisplayName", "userDisplayName"),
            E("emailAddress", "emailAddress"),
            E("operatingSystem", "operatingSystem"),
            E("osVersion", "osVersion"),
            E("complianceState", "complianceState"),
            E("managementAgent", "managementAgent"),
            E("ownerType", "ownerType"),
            E("enrolledDateTime", "enrolledDateTime", false, "DateTime"),
            E("lastSyncDateTime", "lastSyncDateTime", false, "DateTime"),
            E("serialNumber", "serialNumber"),
            E("manufacturer", "manufacturer"),
            E("model", "model"),
            E("isEncrypted", "isEncrypted", false, "Boolean"),
            E("jailBroken", "jailBroken"),
            E("azureADDeviceId", "azureADDeviceId"),
            E("azureADRegistered", "azureADRegistered", false, "Boolean"),
            E("enrollmentType", "enrollmentType"),
            E("registrationState", "registrationState"),
            E("isSupervised", "isSupervised", false, "Boolean"),
            E("totalStorageBytes", "totalStorageBytes"),
            E("freeStorageBytes", "freeStorageBytes"),
            E("complianceGracePeriodEnds", "complianceGracePeriodEnds", false, "DateTime"),
        };
        // Software found on managed devices; managedDeviceIds lists the devices that have it.
        c[(Systems.EntraID, "detectedapp")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("appName", "appName"),
            E("version", "version"),
            E("publisher", "publisher"),
            E("platform", "platform"),
            E("sizeInBytes", "sizeInBytes"),
            E("deviceCount", "deviceCount"),
            E("managedDeviceIds", "managedDeviceIds"),
        };
        // Compliance policies with their per-device outcome counts.
        c[(Systems.EntraID, "compliancepolicy")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("description", "description"),
            E("platform", "platform"),
            E("policyType", "policyType"),
            E("version", "version"),
            E("createdDateTime", "createdDateTime", false, "DateTime"),
            E("lastModifiedDateTime", "lastModifiedDateTime", false, "DateTime"),
            E("devicesSucceeded", "devicesSucceeded"),
            E("devicesFailed", "devicesFailed"),
            E("devicesWithError", "devicesWithError"),
            E("devicesPending", "devicesPending"),
            E("devicesNotApplicable", "devicesNotApplicable"),
        };
        // Configuration profiles with their per-device outcome counts.
        c[(Systems.EntraID, "configurationprofile")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("description", "description"),
            E("platform", "platform"),
            E("policyType", "policyType"),
            E("version", "version"),
            E("createdDateTime", "createdDateTime", false, "DateTime"),
            E("lastModifiedDateTime", "lastModifiedDateTime", false, "DateTime"),
            E("devicesSucceeded", "devicesSucceeded"),
            E("devicesFailed", "devicesFailed"),
            E("devicesWithError", "devicesWithError"),
            E("devicesPending", "devicesPending"),
            E("devicesNotApplicable", "devicesNotApplicable"),
        };
        // Apps Intune deploys; assignments read intent:target (required:group:{id}, available:allLicensedUsers, ...).
        c[(Systems.EntraID, "intuneapp")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("publisher", "publisher"),
            E("description", "description"),
            E("appType", "appType"),
            E("publishingState", "publishingState"),
            E("isFeatured", "isFeatured", false, "Boolean"),
            E("createdDateTime", "createdDateTime", false, "DateTime"),
            E("lastModifiedDateTime", "lastModifiedDateTime", false, "DateTime"),
            E("assignmentCount", "assignmentCount"),
            E("assignments", "assignments"),
            E("assignedGroupIds", "assignedGroupIds"),
        };
        // Hardware registered for Autopilot. The product key is never read.
        c[(Systems.EntraID, "autopilotdevice")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("serialNumber", "serialNumber"),
            E("manufacturer", "manufacturer"),
            E("model", "model"),
            E("groupTag", "groupTag"),
            E("purchaseOrder", "purchaseOrder"),
            E("enrollmentState", "enrollmentState"),
            E("lastContactedDateTime", "lastContactedDateTime", false, "DateTime"),
        };
        // Intune admin roles: memberGroupIds hold the role over scopeGroupIds ("all" when unscoped).
        c[(Systems.EntraID, "intuneroleassignment")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("assignmentName", "assignmentName"),
            E("description", "description"),
            E("roleName", "roleName"),
            E("roleIsBuiltIn", "roleIsBuiltIn", false, "Boolean"),
            E("memberGroupIds", "memberGroupIds"),
            E("scopeGroupIds", "scopeGroupIds"),
        };
        // MFA-REGISTRATION-01: one row per user; userSourceUniqueId is the person's Entra object id.
        c[(Systems.EntraID, "mfaregistration")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("userPrincipalName", "userPrincipalName"),
            E("userSourceUniqueId", "userSourceUniqueId"),
            E("userType", "userType"),
            E("isAdmin", "isAdmin", false, "Boolean"),
            E("isMfaCapable", "isMfaCapable", false, "Boolean"),
            E("isMfaRegistered", "isMfaRegistered", false, "Boolean"),
            E("isPasswordlessCapable", "isPasswordlessCapable", false, "Boolean"),
            E("isSsprCapable", "isSsprCapable", false, "Boolean"),
            E("isSsprRegistered", "isSsprRegistered", false, "Boolean"),
            E("methodsRegistered", "methodsRegistered"),
            E("lastUpdatedDateTime", "lastUpdatedDateTime", false, "DateTime"),
        };
        // ENTRA-PROTECTION-01: risky users (userSourceUniqueId = the person) and the directory audit log
        // (initiatedByUserSourceUniqueId = who did it; targetIds/Types/Names are parallel lists).
        c[(Systems.EntraID, "riskyuser")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("userPrincipalName", "userPrincipalName"),
            E("userSourceUniqueId", "userSourceUniqueId"),
            E("riskLevel", "riskLevel"),
            E("riskState", "riskState"),
            E("riskDetail", "riskDetail"),
            E("riskLastUpdatedDateTime", "riskLastUpdatedDateTime", false, "DateTime"),
            E("isDeleted", "isDeleted", false, "Boolean"),
            E("isProcessing", "isProcessing", false, "Boolean"),
        };
        c[(Systems.EntraID, "directoryaudit")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("activity", "activity"),
            E("activityDateTime", "activityDateTime", false, "DateTime"),
            E("category", "category"),
            E("operationType", "operationType"),
            E("result", "result"),
            E("resultReason", "resultReason"),
            E("loggedByService", "loggedByService"),
            E("correlationId", "correlationId"),
            E("initiatedByType", "initiatedByType"),
            E("initiatedByUserSourceUniqueId", "initiatedByUserSourceUniqueId"),
            E("initiatedByUserPrincipalName", "initiatedByUserPrincipalName"),
            E("initiatedByAppName", "initiatedByAppName"),
            E("initiatedByServicePrincipalId", "initiatedByServicePrincipalId"),
            E("targetIds", "targetIds"),
            E("targetTypes", "targetTypes"),
            E("targetNames", "targetNames"),
        };
        c[(Systems.EntraID, "approleassignment")] = new[]
        {
            E("AppRoleAssignmentId", "SourceUniqueId", true),
            E("PrincipalId", "PrincipalId"),
            E("PrincipalType", "PrincipalType"),
            E("PrincipalDisplayName", "PrincipalDisplayName"),
            E("ResourceId", "ResourceId"),
            E("ResourceDisplayName", "ResourceDisplayName"),
            E("AppRoleId", "AppRoleId"),
            E("CreatedDateTime", "CreatedDateTime", false, "DateTime"),
        };

        // ────────────────────────── Azure Resource Graph ───────────────────────
        // Source-only cloud inventory. Non-person classes: id is the ARM resource id
        // (stable join key → SourceUniqueId). Attributes pass through to same-named
        // canonical keys where there is no person-shaped column.
        c[(Systems.AzureResourceGraph, "azuresubscription")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("subscriptionId", "subscriptionId"),
            E("tenantId", "tenantId"),
            E("state", "state"),
        };
        c[(Systems.AzureResourceGraph, "azureresource")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("name", "DisplayName", true),
            E("resourceType", "resourceType"),
            E("location", "location"),
            E("subscriptionId", "subscriptionId"),
            E("resourceGroup", "resourceGroup"),
            E("sku", "sku"),
            E("tags", "tags"),
            E("licenseType", "licenseType"),
            E("azureHybridBenefit", "azureHybridBenefit", false, "Boolean"),
            E("size", "size"),
            E("vCores", "vCores"),
            E("sqlEdition", "sqlEdition"),   // AZURE-ACCESS-01: SQL VM image edition or Arc SQL edition
            // AZURE-IDENTITY-CERT-01: the resource's managed identity (identityPrincipalId is its Entra service
            // principal's object id), a certificate's dates and issuer, and the host names a site or certificate serves.
            E("kind", "kind"),
            E("identityType", "identityType"),
            E("identityPrincipalId", "identityPrincipalId"),
            E("identityClientId", "identityClientId"),
            E("userAssignedIdentities", "userAssignedIdentities"),
            E("userAssignedIdentityCount", "userAssignedIdentityCount", false, "Integer"),
            E("hostNames", "hostNames"),
            E("certificateSubject", "certificateSubject"),
            E("certificateIssuer", "certificateIssuer"),
            E("certificateIssued", "certificateIssued", false, "DateTime"),
            E("certificateExpires", "certificateExpires", false, "DateTime"),
            E("certificateThumbprint", "certificateThumbprint"),
            // AZURE-SECURITY-SETTINGS-01: how the resource can be reached, and who administers a SQL server
            // (entraAdminId is the Entra object id of its Microsoft Entra administrator).
            E("publicNetworkAccess", "publicNetworkAccess"),
            E("networkDefaultAction", "networkDefaultAction"),
            E("privateEndpointCount", "privateEndpointCount", false, "Integer"),
            E("minimumTlsVersion", "minimumTlsVersion"),
            E("httpsOnly", "httpsOnly", false, "Boolean"),
            E("allowBlobPublicAccess", "allowBlobPublicAccess", false, "Boolean"),
            E("allowSharedKeyAccess", "allowSharedKeyAccess", false, "Boolean"),
            E("allowCrossTenantReplication", "allowCrossTenantReplication", false, "Boolean"),
            E("accessKeyOldestCreated", "accessKeyOldestCreated", false, "DateTime"),
            E("sqlAdminLogin", "sqlAdminLogin"),
            E("entraAdminId", "entraAdminId"),
            E("entraAdminLogin", "entraAdminLogin"),
            E("entraAdminType", "entraAdminType"),
            E("entraOnlyAuthentication", "entraOnlyAuthentication", false, "Boolean"),
        };
        // AZURE-ACCESS-01: one row per Azure role assignment. Like azureresource it has no IdentityCenter template,
        // so every row passes through under its own name into ObjectAttributes. principalId is the Entra object id of
        // whoever holds the role, the same value as that object's SourceUniqueId in IdentityCenter.
        // AZURE-COST-01: one row per (resource, month): last month and this month so far. resourceId is the
        // azureresource row's id, so cost joins to the inventory; month is yyyy-MM; cost is in the billing currency.
        c[(Systems.AzureResourceGraph, "azurecost")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("resourceId", "resourceId"),
            E("subscriptionId", "subscriptionId"),
            E("month", "month"),
            E("period", "period"),
            E("cost", "cost"),   // invariant-culture number, two decimals
            E("currency", "currency"),
        };
        // ────────────────────────── Exchange Online ────────────────────────────
        // EXCHANGE-ONLINE-READ-01. Source-only, read-only. No class here is a person: each row passes through under
        // its own names. A row that belongs to a Microsoft Entra user or group carries that object's id as
        // entraObjectId (a permission row: mailboxEntraObjectId and trusteeEntraObjectId), the same value as that
        // object's SourceUniqueId under the Entra connection, so IdentityCenter shows them on the same person.
        c[(Systems.ExchangeOnline, "mailbox")] = new[]
        {
            E("id", "SourceUniqueId", true, sourceOnly: true),
            E("displayName", "DisplayName", true, sourceOnly: true),
            E("entraObjectId", "entraObjectId", sourceOnly: true),
            E("userPrincipalName", "UserPrincipalName", sourceOnly: true),
            E("primarySmtpAddress", "Mail", sourceOnly: true),
            E("emailAddresses", "ProxyAddresses", sourceOnly: true),
            E("alias", "alias", sourceOnly: true),
            E("mailboxType", "mailboxType", sourceOnly: true),               // User, Shared, Room, Equipment, Other
            E("recipientTypeDetails", "recipientTypeDetails", sourceOnly: true),
            E("recipientType", "recipientType", sourceOnly: true),
            E("maxSendSize", "maxSendSize", sourceOnly: true),
            E("sendOnBehalfCount", "sendOnBehalfCount", false, "Integer", sourceOnly: true),
            E("inboxRulesRead", "inboxRulesRead", false, "Boolean", sourceOnly: true),
            E("forwardingRuleCount", "forwardingRuleCount", false, "Integer", sourceOnly: true),
            E("forwardingRuleNames", "forwardingRuleNames", sourceOnly: true),
            E("forwardingRuleTargets", "forwardingRuleTargets", sourceOnly: true),
            E("forwardsOutside", "forwardsOutside", false, "Boolean", sourceOnly: true),
            E("forwardsOutsideTo", "forwardsOutsideTo", sourceOnly: true),
            // Present only while the service answers with the whole record; absent otherwise, never guessed.
            E("forwardingSmtpAddress", "forwardingSmtpAddress", sourceOnly: true),
            E("forwardingAddress", "forwardingAddress", sourceOnly: true),
            E("deliverToMailboxAndForward", "deliverToMailboxAndForward", false, "Boolean", sourceOnly: true),
            E("litigationHoldEnabled", "litigationHoldEnabled", false, "Boolean", sourceOnly: true),
            E("archiveStatus", "archiveStatus", sourceOnly: true),
            E("hiddenFromAddressListsEnabled", "hiddenFromAddressListsEnabled", false, "Boolean", sourceOnly: true),
            // From Exchange PowerShell, when the connection asks. mailboxFactsRead says whether that read happened.
            E("mailboxFactsRead", "mailboxFactsRead", false, "Boolean", sourceOnly: true),
            E("litigationHoldDate", "litigationHoldDate", sourceOnly: true),
            E("litigationHoldOwner", "litigationHoldOwner", sourceOnly: true),
            E("litigationHoldDuration", "litigationHoldDuration", sourceOnly: true),
            E("hasArchive", "hasArchive", false, "Boolean", sourceOnly: true),
            E("archiveName", "archiveName", sourceOnly: true),
            E("autoExpandingArchiveEnabled", "autoExpandingArchiveEnabled", false, "Boolean", sourceOnly: true),
            // MAILBOX-HYGIENE-01: Exchange's mailbox statistics and quotas, from the same read. Absent when not answered.
            E("mailboxStatisticsRead", "mailboxStatisticsRead", false, "Boolean", sourceOnly: true),
            E("mailboxSizeBytes", "mailboxSizeBytes", false, "Integer", sourceOnly: true),
            E("mailboxSize", "mailboxSize", sourceOnly: true),
            E("mailboxItemCount", "mailboxItemCount", false, "Integer", sourceOnly: true),
            E("lastUserActionTime", "lastUserActionTime", false, "DateTime", sourceOnly: true),
            E("sendQuotaBytes", "sendQuotaBytes", false, "Integer", sourceOnly: true),
            E("warningQuotaBytes", "warningQuotaBytes", false, "Integer", sourceOnly: true),
            E("percentOfSendQuota", "percentOfSendQuota", false, "Integer", sourceOnly: true),
            E("pastWarningQuota", "pastWarningQuota", false, "Boolean", sourceOnly: true),
        };
        // One row per (mailbox, kind, holder). permissionKind is SendOnBehalf today; FullAccess and SendAs use the
        // same row when a reader for them exists.
        c[(Systems.ExchangeOnline, "mailboxpermission")] = new[]
        {
            E("id", "SourceUniqueId", true, sourceOnly: true),
            E("displayName", "DisplayName", true, sourceOnly: true),
            E("permissionKind", "permissionKind", sourceOnly: true),
            E("mailboxEntraObjectId", "mailboxEntraObjectId", sourceOnly: true),
            E("mailboxDisplayName", "mailboxDisplayName", sourceOnly: true),
            E("mailboxPrimarySmtpAddress", "mailboxPrimarySmtpAddress", sourceOnly: true),
            E("trustee", "trustee", sourceOnly: true),
            E("trusteeEntraObjectId", "trusteeEntraObjectId", sourceOnly: true),
            E("trusteeDisplayName", "trusteeDisplayName", sourceOnly: true),
            E("trusteePrimarySmtpAddress", "trusteePrimarySmtpAddress", sourceOnly: true),
            E("trusteeResolved", "trusteeResolved", false, "Boolean", sourceOnly: true),
        };
        c[(Systems.ExchangeOnline, "distributionlist")] = new[]
        {
            E("id", "SourceUniqueId", true, sourceOnly: true),
            E("displayName", "DisplayName", true, sourceOnly: true),
            E("entraObjectId", "entraObjectId", sourceOnly: true),
            E("mail", "Mail", sourceOnly: true),
            E("mailNickname", "mailNickname", sourceOnly: true),
            E("proxyAddresses", "ProxyAddresses", sourceOnly: true),
            E("description", "Description", sourceOnly: true),
            E("listKind", "listKind", sourceOnly: true),                     // DistributionList or MailEnabledSecurityGroup
            E("onPremisesSyncEnabled", "onPremisesSyncEnabled", false, "Boolean", sourceOnly: true),
            E("membersRead", "membersRead", false, "Boolean", sourceOnly: true),
            E("memberCount", "memberCount", false, "Integer", sourceOnly: true),
            E("memberEntraObjectIds", "memberEntraObjectIds", sourceOnly: true),
            // Owners from Exchange PowerShell, when the connection asks; the names the Entra group template uses.
            E("ownersRead", "ownersRead", false, "Boolean", sourceOnly: true),
            E("ownerCount", "ownerCount", false, "Integer", sourceOnly: true),
            E("ownerIds", "ownerIds", sourceOnly: true),
            E("ownerNames", "ownerNames", sourceOnly: true),
        };
        c[(Systems.ExchangeOnline, "mailcontact")] = new[]
        {
            E("id", "SourceUniqueId", true, sourceOnly: true),
            E("displayName", "DisplayName", true, sourceOnly: true),
            E("mail", "Mail", sourceOnly: true),
            E("mailNickname", "mailNickname", sourceOnly: true),
            E("proxyAddresses", "ProxyAddresses", sourceOnly: true),
            E("givenName", "givenName", sourceOnly: true),
            E("surname", "surname", sourceOnly: true),
            E("companyName", "companyName", sourceOnly: true),
            E("department", "department", sourceOnly: true),
            E("jobTitle", "jobTitle", sourceOnly: true),
            E("onPremisesSyncEnabled", "onPremisesSyncEnabled", false, "Boolean", sourceOnly: true),
        };
        c[(Systems.ExchangeOnline, "accepteddomain")] = new[]
        {
            E("id", "SourceUniqueId", true, sourceOnly: true),
            E("displayName", "DisplayName", true, sourceOnly: true),
            E("domainName", "domainName", sourceOnly: true),
            E("domainType", "domainType", sourceOnly: true),
            E("isDefault", "isDefault", false, "Boolean", sourceOnly: true),
        };
        c[(Systems.AzureResourceGraph, "azureroleassignment")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("roleName", "roleName"),
            E("roleType", "roleType"),
            E("roleDefinitionId", "roleDefinitionId"),
            E("principalId", "principalId"),
            E("principalType", "principalType"),
            E("scope", "scope"),
            E("scopeLevel", "scopeLevel"),
            E("subscriptionId", "subscriptionId"),
            E("createdOn", "createdOn"),
        };

        // ───────────────────────────── SharePoint ──────────────────────────────
        c[(Systems.SharePoint, "Site")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("name", "CN"),
            E("webUrl", "WebUrl"),
            E("description", "Description"),
            E("createdDateTime", "WhenCreated"),
            E("lastModifiedDateTime", "WhenChanged"),
            // Site-tree hierarchy ref: parent site's SourceId (empty for roots).
            // Derived by webUrl path containment in the connector (no Graph call).
            E("parentSiteId", "ParentSiteId"),
            // Group-connected sites: the backing M365 group id (IC's site member
            // write path resolves the target group from this ObjectAttributes row)
            // + its member ids, same shape as the Team template. Classic sites
            // carry neither — the attributes are simply absent.
            E("groupId", "groupId"),
            E("members", "members"),
            // Backing-group owners — same trio as Team/Entra owners, attribute-only
            // (IC has no multi-owner edge table).
            E("owners", "owners"),
            E("ownerCount", "ownerCount", false, "Integer"),
            E("ownerIds", "ownerIds"),
            // Joined from getSharePointSiteUsageDetail (Reports.Read.All): storage
            // + the report's lastActivityDate (ISO 8601) for orphan/dormancy policy.
            E("StorageUsedBytes", "StorageUsedBytes", false, "Integer"),
            E("StorageAllocatedBytes", "StorageAllocatedBytes", false, "Integer"),
            E("FileCount", "FileCount", false, "Integer"),
            E("lastActivityDate", "lastActivityDate", false, "DateTime"),
        };
        // Per-site SharePoint groups. NOTE: enumeration is deferred in the Graph-
        // only connector (requires the SharePoint REST API); the template is
        // pre-seeded so the mapping grid is ready when REST enumeration lands.
        c[(Systems.SharePoint, "sharepointgroup")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("loginName", "CN"),
            E("description", "Description"),
            E("siteId", "SiteId"),
            E("siteName", "SiteName"),
            E("ownerTitle", "OwnerTitle"),
        };
        c[(Systems.SharePoint, "Team")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("mailNickname", "CN"),
            E("description", "Description"),
            E("mail", "Email"),
            E("visibility", "Visibility"),
            E("createdDateTime", "WhenCreated"),
            // Team membership edges. Mapped so the orchestrator's group-membership
            // second pass reads Attributes["members"] and pushes the edges to IC
            // /api/objects/group-memberships/bulk (identical to AD group "member").
            E("members", "members"),
            // Team owners = /teams/{id}/members whose roles contain "owner". Same shape
            // as the Entra group owners (owners JSON / ownerCount / ownerIds), attribute-only.
            E("owners", "owners"),
            E("ownerCount", "ownerCount", false, "Integer"),
            E("ownerIds", "ownerIds"),
            // From getTeamsTeamActivityDetail (Reports.Read.All), ISO 8601 — feeds
            // the orphaned-Team dormancy check.
            E("lastActivityDate", "lastActivityDate", false, "DateTime"),
        };
        c[(Systems.SharePoint, "Drive")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("name", "CN"),
            E("driveType", "DriveType"),
            E("webUrl", "WebUrl"),
            E("siteName", "SiteName"),
            E("quotaTotal", "QuotaTotal"),
            E("quotaUsed", "QuotaUsed"),
            E("quotaState", "QuotaState"),
            E("createdDateTime", "WhenCreated"),
            E("lastModifiedDateTime", "WhenChanged"),
        };
        c[(Systems.SharePoint, "Channel")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("description", "Description"),
            E("membershipType", "MembershipType"),
            E("webUrl", "WebUrl"),
            E("teamId", "TeamId"),
            E("teamName", "TeamName"),
            E("createdDateTime", "WhenCreated"),
        };
        // Bounded set of top-level channel files (driveItems under the channel's
        // filesFolder). channelId/teamId are hierarchy refs so IC can browse
        // team -> channel -> files. Capped per channel by the connector.
        c[(Systems.SharePoint, "channelfile")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("driveItemId", "DriveItemId"),
            E("displayName", "DisplayName", true),
            E("webUrl", "WebUrl"),
            E("size", "Size", false, "Integer"),
            E("isFolder", "IsFolder", false, "Boolean"),
            E("channelId", "ChannelId"),
            E("teamId", "TeamId"),
            E("lastModifiedDateTime", "WhenChanged"),
        };
        c[(Systems.SharePoint, "List")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("name", "CN"),
            E("webUrl", "WebUrl"),
            E("description", "Description"),
            E("siteName", "SiteName"),
            E("listTemplate", "ListTemplate"),
            E("createdDateTime", "WhenCreated"),
            E("lastModifiedDateTime", "WhenChanged"),
        };
        c[(Systems.SharePoint, "SubscribedSku")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("skuPartNumber", "DisplayName", true),
            E("skuId", "SkuId"),
            E("appliesTo", "AppliesTo"),
            E("consumedUnits", "ConsumedUnits"),
            E("prepaidEnabled", "PrepaidEnabled"),
            E("prepaidSuspended", "PrepaidSuspended"),
            E("servicePlanCount", "ServicePlanCount"),
        };

        // ──────────────────────────────── SCIM ─────────────────────────────────
        // ─────────────────────────── CSV (flat HR feed) ───────────────────────────
        // A CSV has no fixed native schema — columns are whatever the file's header row
        // says. This template assumes the CONVENTIONAL HR-export header names (which are
        // the canonical keys themselves) so Auto-map yields a sensible Identities feed out
        // of the box. Columns absent from a given file simply produce no value; rename the
        // rows for a non-standard header, or leave the step on passthrough to carry every
        // column verbatim. EmployeeId is the correlation/business key.
        c[(Systems.Csv, "User")] = new[]
        {
            E("EmployeeId", "EmployeeId", true),
            E("FirstName", "FirstName"),
            E("LastName", "LastName"),
            E("DisplayName", "DisplayName"),
            E("Email", "Email"),
            E("UserPrincipalName", "UserPrincipalName"),
            E("Username", "Username"),
            E("Department", "Department"),
            E("JobTitle", "JobTitle"),
            E("EmployeeType", "EmployeeType"),
            E("ManagerId", "ManagerSourceId"),
            E("Company", "Company"),
            E("Office", "Office"),
            E("PhoneNumber", "PhoneNumber"),
            E("MobilePhone", "MobilePhone"),
            E("CostCenter", "CostCenter"),
        };

        c[(Systems.Scim, "User")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("userName", "Username", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("mail", "Email"),
            E("userName", "UserPrincipalName"),
            E("telephoneNumber", "PhoneNumber"),
            E("mobile", "MobilePhone"),
            E("department", "Department"),
            E("title", "JobTitle"),
            E("company", "Company"),
            E("division", "Division"),
            E("costCenter", "CostCenter"),
            E("employeeId", "EmployeeId"),
            E("manager", "ManagerSourceId"),
            E("accountEnabled", "IsActive", false, "Boolean"),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
        };
        c[(Systems.Scim, "Group")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
        };

        // ──────────────────────────────── Okta ─────────────────────────────────
        c[(Systems.Okta, "User")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("userPrincipalName", "UserPrincipalName", true),
            E("cn", "Username"),
            E("displayName", "DisplayName"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("mail", "Email"),
            E("department", "Department"),
            E("title", "JobTitle"),
            E("company", "Company"),
            E("telephoneNumber", "PhoneNumber"),
            E("mobile", "MobilePhone"),
            E("division", "Division"),
            E("costCenter", "CostCenter"),
            E("employeeId", "EmployeeId"),
            E("manager", "ManagerSourceId"),
            E("accountEnabled", "IsActive", false, "Boolean"),
            E("lastLogin", "LastLogin"),
            E("whenCreated", "WhenCreated"),
        };
        c[(Systems.Okta, "Group")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("description", "Description"),
            E("groupType", "GroupType"),
        };
        c[(Systems.Okta, "Application")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("appSignOnMode", "SignOnMode"),
            E("appStatus", "AppStatus"),
        };

        // ─────────────────────────── Google Workspace ──────────────────────────
        c[(Systems.GoogleWorkspace, "User")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("mail", "Email", true),
            E("userPrincipalName", "UserPrincipalName"),
            E("cn", "Username"),
            E("displayName", "DisplayName"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("dn", "DN"),
            E("department", "Department"),
            E("title", "JobTitle"),
            E("company", "Company"),
            E("telephoneNumber", "PhoneNumber"),
            E("mobile", "MobilePhone"),
            E("division", "Division"),
            E("costCenter", "CostCenter"),
            E("accountEnabled", "IsActive", false, "Boolean"),
            E("isAdmin", "IsAdmin"),
            E("lastLoginTime", "LastLogin"),
            E("whenCreated", "WhenCreated"),
        };
        c[(Systems.GoogleWorkspace, "Group")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("mail", "Email"),
            E("description", "Description"),
        };
        c[(Systems.GoogleWorkspace, "OrganizationalUnit")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("dn", "DN"),
            E("description", "Description"),
            E("orgUnitPath", "OrgUnitPath"),
            E("parentOrgUnitPath", "ParentOrgUnitPath"),
        };
        c[(Systems.GoogleWorkspace, "Role")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("roleName", "RoleName"),
            E("description", "Description"),
            E("isSystemRole", "IsSystemRole", false, "Boolean"),
            E("isSuperAdminRole", "IsSuperAdminRole", false, "Boolean"),
        };
        c[(Systems.GoogleWorkspace, "Domain")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("domainName", "DomainName"),
            E("isPrimary", "IsPrimary", false, "Boolean"),
            E("verified", "Verified", false, "Boolean"),
        };

        c[(Systems.GoogleWorkspace, "mobiledevice")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("model", "Model"),
            E("os", "OperatingSystem"),
            E("deviceType", "DeviceType"),
            E("status", "Status"),
            E("serialNumber", "SerialNumber"),
            E("ownerEmail", "OwnerEmail"),
            E("lastSync", "LastSync"),
        };

        c[(Systems.GoogleWorkspace, "chromeosdevice")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("serialNumber", "SerialNumber"),
            E("status", "Status"),
            E("model", "Model"),
            E("osVersion", "OsVersion"),
            E("platformVersion", "PlatformVersion"),
            E("macAddress", "MacAddress"),
            E("annotatedUser", "AnnotatedUser"),
            E("annotatedLocation", "AnnotatedLocation"),
            E("orgUnitPath", "OrgUnitPath"),
            E("lastSync", "LastSync"),
        };

        c[(Systems.GoogleWorkspace, "roleAssignment")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("roleId", "RoleId"),
            E("assignedTo", "AssignedTo"),
            E("scopeType", "ScopeType"),
            E("orgUnitId", "OrgUnitId"),
        };

        c[(Systems.GoogleWorkspace, "calendarresource")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("resourceType", "ResourceType"),
            E("resourceEmail", "ResourceEmail"),
            E("description", "Description"),
            E("buildingId", "BuildingId"),
            E("floorName", "FloorName"),
            E("capacity", "Capacity", false, "Integer"),
        };

        // ──────────────────────────────── AWS ──────────────────────────────────
        c[(Systems.Aws, "User")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("sAMAccountName", "Username", true),
            E("displayName", "DisplayName"),
            E("cn", "CN"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("mail", "Email"),
            E("title", "JobTitle"),
            E("accountEnabled", "IsActive", false, "Boolean"),
            E("lastLogin", "LastLogin"),
        };
        c[(Systems.Aws, "Group")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("description", "Description"),
        };
        c[(Systems.Aws, "Role")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("description", "Description"),
            E("arn", "ARN"),
            E("maxSessionDuration", "MaxSessionDuration", false, "Integer"),
            E("whenCreated", "WhenCreated"),
        };
        c[(Systems.Aws, "Policy")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("description", "Description"),
            E("arn", "ARN"),
            E("attachmentCount", "AttachmentCount", false, "Integer"),
            E("whenCreated", "WhenCreated"),
            E("whenChanged", "WhenChanged"),
        };
        c[(Systems.Aws, "Account")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("accountAlias", "AccountAlias"),
        };

        // EC2 instances in the connection's Region — same "computer" class AD hosts
        // use, so cloud VMs land in the one estate inventory.
        c[(Systems.Aws, "Computer")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("instanceType", "InstanceType"),
            E("state", "State"),
            E("region", "Region"),
            E("privateIp", "PrivateIp"),
            E("publicIp", "PublicIp"),
            E("dNSHostName", "DnsHostName"),
            E("imageId", "ImageId"),
            E("vpcId", "VpcId"),
            E("subnetId", "SubnetId"),
            E("architecture", "Architecture"),
            E("platform", "Platform"),
            E("whenCreated", "WhenCreated"),
        };

        // ───────────────────────── AWS Identity Center ─────────────────────────
        // The SSO-flavored IdentityStore + SSO Admin source. SourceUniqueId is the
        // IdentityStore UserId / GroupId for user/group, and the permission-set ARN
        // for permissionSet.
        c[(Systems.AwsIdentityCenter, "User")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("userName", "Username", true),
            E("displayName", "DisplayName"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("mail", "Email"),
            E("title", "JobTitle"),
            E("telephoneNumber", "PhoneNumber"),
            E("mobilePhone", "MobilePhone"),
            E("externalId", "ExternalId"),
        };
        c[(Systems.AwsIdentityCenter, "Group")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("description", "Description"),
            E("externalId", "ExternalId"),
        };
        c[(Systems.AwsIdentityCenter, "PermissionSet")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("name", "Name"),
            E("description", "Description"),
            E("arn", "ARN"),
            E("sessionDuration", "SessionDuration"),
            E("whenCreated", "WhenCreated"),
        };

        c[(Systems.AwsIdentityCenter, "Application")] = new[]
        {
            E("id", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("name", "Name"),
            E("description", "Description"),
            E("arn", "ARN"),
            E("providerArn", "ProviderArn"),
            E("status", "Status"),
            E("whenCreated", "WhenCreated"),
        };

        // ───────────────────────────── Generic LDAP ────────────────────────────
        c[(Systems.GenericLdap, "User")] = new[]
        {
            E("entryUUID", "SourceUniqueId", true),
            E("uid", "Username", true),
            E("cn", "CN"),
            E("displayName", "DisplayName"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("mail", "Email"),
            E("telephoneNumber", "PhoneNumber"),
            E("title", "JobTitle"),
            E("ou", "Department"),
            E("o", "Company"),
            E("division", "Division"),
            E("costCenter", "CostCenter"),
            E("manager", "ManagerSourceId"),
            E("dn", "DN"),
        };
        c[(Systems.GenericLdap, "Group")] = new[]
        {
            E("entryUUID", "SourceUniqueId", true),
            E("cn", "CN", true),
            E("displayName", "DisplayName"),
            E("description", "Description"),
            E("dn", "DN"),
        };
        // Full tier emits organizationalUnit; without this the OU step had ZERO mappings.
        c[(Systems.GenericLdap, "OrganizationalUnit")] = new[]
        {
            E("entryUUID", "SourceUniqueId", true),
            E("ou", "CN", true),
            E("dn", "DN"),
            E("description", "Description"),
        };

        // ──────────────────────────────── Database ─────────────────────────────
        c[(Systems.Database, "User")] = new[]
        {
            E("objectGuid", "SourceUniqueId", true),
            E("sAMAccountName", "Username"),
            E("displayName", "DisplayName"),
            E("cn", "CN"),
            E("givenName", "FirstName"),
            E("sn", "LastName"),
            E("mail", "Email"),
            E("department", "Department"),
            E("title", "JobTitle"),
            E("company", "Company"),
            E("division", "Division"),
            E("costCenter", "CostCenter"),
            E("office", "Office"),
            E("employeeId", "EmployeeId"),
            E("manager", "ManagerSourceId"),
            E("accountEnabled", "IsActive", false, "Boolean"),
        };
        c[(Systems.Database, "Group")] = new[]
        {
            E("objectGuid", "SourceUniqueId", true),
            E("displayName", "DisplayName", true),
            E("cn", "CN"),
            E("description", "Description"),
        };

        // ───────────────────────────── SQL Discovery ───────────────────────────
        // Source-only scan: each scanned SQL host is emitted as a "computer". The
        // SourceUniqueId is carried structurally on ConnectorObject.SourceId (not an
        // attribute). The names below match SqlDiscoverySource.cs verbatim. CN /
        // DisplayName / servicePrincipalName / operatingSystem / dNSHostName / IsActive
        // bridge to IC Objects columns (servicePrincipalName lands in ObjectAttributes
        // — the MSSQLSvc SPN drives IC's SQL Servers page + License Center). The sql*
        // facts pass through to same-named canonical keys (like azureresource), so the
        // sink stores them verbatim. Without this template the SqlDiscovery computer
        // step generated ZERO mappings and the sink wrote only the structural baseline.
        c[(Systems.SqlDiscovery, "computer")] = new[]
        {
            E("CN", "CN", true),
            E("DisplayName", "DisplayName", true),
            E("dNSHostName", "DNSHostName"),
            E("operatingSystem", "OperatingSystem"),
            E("IsActive", "IsActive", false, "Boolean"),
            E("servicePrincipalName", "servicePrincipalName"),
            E("sqlServerEdition", "sqlServerEdition"),
            E("sqlServerVersion", "sqlServerVersion"),
            E("sqlInstanceName", "sqlInstanceName"),
            E("sqlServerPort", "sqlServerPort"),
            E("sqlDatabasesJson", "sqlDatabasesJson"),
            E("sqlLoginsJson", "sqlLoginsJson"),
            E("sqlPrincipalsJson", "sqlPrincipalsJson"),
            E("cpuCores", "cpuCores", false, "Integer"),
            E("memoryGB", "memoryGB", false, "Integer"),
            // SQL-LICENSE-FACTS-01 (Jacob 2026-12-21): the scanner emitted these, IC's SQL inventory projection reads
            // them (physical cores and VM type for core licensing, CPU for right-sizing, activity for idle servers),
            // and the template dropped them, so License Center never saw them.
            E("sqlVirtualMachineType", "sqlVirtualMachineType"),
            E("sqlSocketCount", "sqlSocketCount", false, "Integer"),
            E("sqlCoresPerSocket", "sqlCoresPerSocket", false, "Integer"),
            E("sqlPhysicalCores", "sqlPhysicalCores", false, "Integer"),
            E("sqlCpuAvgPercent", "sqlCpuAvgPercent", false, "Integer"),
            E("sqlCpuPeakPercent", "sqlCpuPeakPercent", false, "Integer"),
            E("sqlCpuSampleMinutes", "sqlCpuSampleMinutes", false, "Integer"),
            E("sqlLastUserActivity", "sqlLastUserActivity", false, "DateTime"),
            E("sqlActiveUserSessions", "sqlActiveUserSessions", false, "Integer"),
            E("ipHostNumber", "ipHostNumber"),
            E("sqlLastScannedAt", "sqlLastScannedAt", false, "DateTime"),
            E("sqlScanStatus", "sqlScanStatus"),
            E("sqlLastScanAttemptAt", "sqlLastScanAttemptAt", false, "DateTime"),
            E("sqlScanError", "sqlScanError"),
        };

        return c;
    }
}
