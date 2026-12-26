namespace Conduit.Readers.ActiveDirectory;

/// <summary>
/// ATTRIBUTE-WRITE-ANY-01 (Jacob 2026-12-22: "any attribute except a blocked list"): which attributes of a directory
/// object an administrator may set as one typed value, and which never. The one definition of the blocked list: the
/// agent applies it before it writes, and IdentityCenter applies it to decide where to offer the edit and again
/// before it queues one.
///
/// Blocked is everything that is more than a fact about the object: a secret; what names, places or classifies the
/// object; what lets it sign in, or decides how; what the directory trusts it for (delegation, certificates, service
/// names); a path the system runs or loads at sign-in; group membership and ownership; policy; mail routing; and the
/// directory's own bookkeeping. Whole families the directory or another product owns are blocked by their prefix,
/// so an attribute this list has never heard of in such a family is blocked too. What is left is descriptive:
/// organisation, contact and location facts, and an organisation's own schema extensions.
/// </summary>
public static class DirectoryAttributeWriteRule
{
    public const string Operation = "SetDirectoryAttribute";

    /// <summary>ATTRIBUTE-VALUES-01: one value added to an attribute that holds several.</summary>
    public const string OperationAddValue = "AddDirectoryAttributeValue";
    /// <summary>ATTRIBUTE-VALUES-01: one value removed from an attribute that holds several.</summary>
    public const string OperationRemoveValue = "RemoveDirectoryAttributeValue";

    /// <summary>The most values an attribute is grown to from here.</summary>
    public const int MaxValues = 200;

    /// <summary>The longest value taken.</summary>
    public const int MaxValueLength = 1024;

    /// <summary>The syntaxes whose value is typed as text: text, whole numbers and yes/no.</summary>
    public static readonly IReadOnlySet<string> TypedSyntaxes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "String", "Integer", "LargeInteger", "Boolean" };

    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
    {
        // What names, places or classifies the object.
        "objectClass", "objectCategory", "objectGUID", "objectSid", "sIDHistory", "distinguishedName", "cn", "name", "ou", "dc",
        "sAMAccountName", "userPrincipalName", "sAMAccountType", "instanceType", "primaryGroupID", "groupType", "systemFlags",
        "isCriticalSystemObject", "showInAdvancedViewOnly", "adminCount", "nTSecurityDescriptor", "displayNamePrintable",
        // Membership, ownership and reporting lines: each has its own guarded change.
        "member", "memberOf", "managedBy", "managedObjects", "manager", "directReports", "secretary", "assistant",
        // Security review 2026-12-25: what a Unix or storage host reads as a group's members, a netgroup or a host's
        // address, and the forest's sign-in name suffixes. None is a membership the directory itself guards.
        "memberUid", "memberNisNetgroup", "nisNetgroupTriple", "ipHostNumber", "macAddress", "bootFile", "bootParameter", "uPNSuffixes",
        // Signing in, and how.
        "userAccountControl", "accountExpires", "lockoutTime", "lockoutDuration", "pwdLastSet", "logonHours", "userWorkstations",
        "logonWorkstation", "badPwdCount", "badPasswordTime", "lastLogon", "lastLogonTimestamp", "lastLogoff", "logonCount", "userParameters",
        // What the directory trusts the object for.
        "servicePrincipalName", "altSecurityIdentities", "userCertificate", "userSMIMECertificate", "cACertificate", "dNSHostName",
        "operatingSystem", "operatingSystemVersion", "operatingSystemServicePack", "securityIdentifier",
        // Paths the system runs or loads at sign-in.
        "scriptPath", "profilePath", "homeDirectory", "homeDrive", "unixHomeDirectory", "loginShell", "uidNumber", "gidNumber", "uid",
        // Policy.
        "gPLink", "gPOptions", "versionNumber", "flags",
        // Mail routing: the address list and the mail attribute have their own guarded changes.
        "proxyAddresses", "mail", "targetAddress", "mailNickname", "legacyExchangeDN", "altRecipient", "deliverAndRedirect", "publicDelegates",
        "authOrig", "unauthOrig", "dLMemSubmitPerms", "dLMemRejectPerms", "otherMailbox", "textEncodedORAddress",
        // Settings of a domain, of the schema and of the directory service: never a typed value (security review 2026-12-22).
        "pwdProperties", "pwdHistoryLength", "minPwdLength", "minPwdAge", "maxPwdAge", "lockoutThreshold", "lockOutObservationWindow", "forceLogoff",
        "nTMixedDomain", "dSHeuristics", "defaultSecurityDescriptor", "searchFlags", "schemaFlagsEx", "attributeSecurityGUID",
        // Where clients are sent: a share, a print server, a published service, a trust.
        "uNCName", "serverName", "driverName", "portName", "serviceDNSName", "serviceBindingInformation", "flatName",
        // What another directory or a mailbox store reads as an instruction.
        "adminDescription", "mDBUseDefaults", "mDBStorageQuota", "mDBOverQuotaLimit", "mDBOverHardQuotaLimit", "delivContLength", "submissionContLength",
        "hideDLMembership", "homeMDB", "homeMTA",
        // Walk 2026-12-22 (every name that showed an edit on a lab user and group was read): a mail system's older
        // attributes that carry no family prefix. Forwarding and automatic replies route or answer a person's mail.
        "forwardingAddress", "autoReply", "autoReplyMessage", "deliveryMechanism", "deletedItemFlags", "enabledProtocols", "folderPathname",
        "garbageCollPeriod", "heuristics", "importedFrom", "internetEncoding", "maxStorage", "reportToOriginator", "reportToOwner", "groupAttributes",
        "language", "languageCode",
        // Sign-in locale, a desktop profile, a shared folder, a quality-of-service policy, a Unix account line.
        "codePage", "countryCode", "desktopProfile", "userSharedFolder", "userSharedFolderOther", "gecos", "dnQualifier",
        // Walk 2026-12-22 (every name that showed an add on a lab user was read): where an account may sign in from,
        // its former names, legacy group and routing settings, a management path.
        "otherLoginWorkstations", "accountNameHistory", "groupPriority", "groupsToIgnore", "networkAddress", "protocolSettings", "mhsORAddress", "wbemPath",
        // Counters and versions the directory or a tool keeps.
        "objectVersion", "revision", "operatorCount",
        // The directory's own bookkeeping.
        "uSNChanged", "uSNCreated", "whenCreated", "whenChanged", "dSCorePropagationData", "replPropertyMetaData", "wellKnownObjects",
        "otherWellKnownObjects", "lastKnownParent", "isDeleted", "isRecycled",
    };

    /// <summary>Families owned by the directory or by another product: every attribute of one is blocked, known to this list or not.</summary>
    private static readonly string[] BlockedPrefixes =
    {
        "msDS-", "ms-DS-", "mS-DS-", "msExch", "msRTCSIP", "msTS", "msPKI", "msFVE", "msTPM", "ms-Mcs", "msLAPS", "msDFSR", "msSFU30", "msDNS", "msNP",
        "msRADIUS", "msRASSaved", "msIIS", "msCOM", "msWMI", "msImaging", "msKds", "msAuthz", "msSPP", "gPC", "fRS", "nTFRS", "rID", "trust", "dNS", "dns", "fSMO",
        "repl", "repsFrom", "repsTo", "tokenGroups", "terminalServer", "netboot", "pKI", "shadow",
        "msDFS", "mSSMS", "ms-net-ieee-", "ipsec", "mS-SQL-", "mSMQ",
        // Walk 2026-12-22: update sequence numbers in any spelling, and a mail system's unprefixed families.
        "uSN", "msOrg-", "pOP", "dLMem", "mAPI", "oOF", "aCS",
        // On an account these have their own guarded change; on a computer or a group another directory reads them as a device or group mark.
        "extensionAttribute",
    };

    /// <summary>
    /// The classes an attribute is typed on: the ones the agent writes attributes on at all (an account, a group, a
    /// contact, a computer, an organizational unit, a container). Never a domain, the schema, a trust, a policy, a
    /// published service, a share or a printer: on those an attribute is a setting of the directory, not a fact about
    /// an object (security review 2026-12-22).
    /// </summary>
    public static readonly IReadOnlySet<string> Classes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "user", "group", "contact", "computer", "organizationalUnit", "container" };

    /// <summary>True when the catalog's class of an object is one an attribute is typed on.</summary>
    public static bool IsTypedClass(string? objectClass) => objectClass is not null && Classes.Contains(objectClass.Trim());

    /// <summary>A name as a directory writes one: a letter, then letters, digits and hyphens, at most 64.</summary>
    public static bool IsAttributeName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64 || !char.IsAsciiLetter(name[0])) return false;
        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        return true;
    }

    /// <summary>Why an attribute is never set as a typed value, or null when its name is not blocked.</summary>
    public static string? WhyBlocked(string? name)
    {
        if (!IsAttributeName(name)) return "that is not an attribute name.";
        if (ObjectAttributesReading.IsWithheld(name)) return "it holds a secret.";
        if (Blocked.Contains(name!)) return "it names, secures or routes the object, or the directory keeps it itself; it has its own change where one exists.";
        foreach (var prefix in BlockedPrefixes)
            if (name!.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "it belongs to a family the directory or another product keeps.";
        return null;
    }

    /// <summary>
    /// EXTENSION-NAMED-01: the issuers whose attributes a directory ships with. Microsoft's own arc, and the
    /// directory standards Active Directory carries (X.500, COSINE, the inetOrgPerson and RFC 2307 sets, PKCS, and
    /// the two single attributes entryTTL and labeledURI). Read against a real schema of 3,952 attributes on
    /// 2026-12-25: every one fell under these.
    /// </summary>
    private static readonly string[] ShippedArcs =
    {
        "1.2.840.113556.", "2.5.", "0.9.2342.", "2.16.840.1.113730.", "1.3.6.1.1.1.", "1.2.840.113549.",
        "1.3.6.1.4.1.1466.", "1.3.6.1.4.1.250.",
    };

    /// <summary>The arc inside Microsoft's own from which it issues identifiers to customers for their extensions.</summary>
    private const string IssuedToCustomersArc = "1.2.840.113556.1.8000.";

    /// <summary>
    /// True when the attribute's identifier was issued by Microsoft for its own products or by a directory standard.
    /// False for an identifier issued to a customer, any other vendor's, and one that is missing or unreadable.
    /// </summary>
    public static bool IsShippedIdentifier(string? attributeId)
    {
        var oid = string.Concat((attributeId ?? string.Empty).Trim(), ".");
        if (oid.Length < 2 || oid.StartsWith(IssuedToCustomersArc, StringComparison.Ordinal)) return false;
        return ShippedArcs.Any(arc => oid.StartsWith(arc, StringComparison.Ordinal));
    }

    /// <summary>
    /// EXTENSION-NAMED-01 (security review 2026-12-25): why an attribute the directory did not ship with is not
    /// changed, or null when it may be. The blocked list knows the shipped schema; it cannot know what another
    /// product keeps in an attribute it added (a key, a list of hosts). Such an attribute is changed only once an
    /// administrator of the job server has named it.
    /// </summary>
    public static string? WhyExtensionRefused(string? name, bool shipped, IReadOnlyCollection<string> named)
    {
        if (shipped || name is null) return null;
        return named.Contains(name, StringComparer.OrdinalIgnoreCase)
            ? null
            : "it is an extension of the directory's schema, added by your organisation or another product, and is not on this job server's list of extension attributes that may be changed. An administrator names it on the job server's Configuration page.";
    }

    /// <summary>
    /// EXTENSION-PENCIL-01: of a class's attributes, the ones <see cref="WhyExtensionRefused"/> refuses now, each once.
    /// Handed to IdentityCenter with a read of an object so its attribute page offers no change the job server would refuse.
    /// </summary>
    public static List<string> RefusedExtensions(IEnumerable<(string Name, bool Shipped)> attributes, IReadOnlyCollection<string> named) =>
        attributes.Where(a => !string.IsNullOrWhiteSpace(a.Name) && WhyExtensionRefused(a.Name, a.Shipped, named) is not null)
            .Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The stored list as names: one per line or comma, only well-formed attribute names, no duplicates.</summary>
    public static IReadOnlyList<string> ParseNamedExtensions(string? stored) =>
        (stored ?? string.Empty).Split(new[] { ',', ';', '\n', '\r', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(IsAttributeName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Why an attribute of a class is not typed, from what the directory's schema says of it, or null when it is:
    /// on the class, holding one value, kept by the directory as a stored value, and text, a whole number or yes/no.
    /// </summary>
    public static string? WhyNotTyped(bool onTheClass, string? syntax, bool singleValued, bool constructed)
    {
        if (!onTheClass) return "the directory's schema does not allow it on this class.";
        if (constructed) return "the directory works it out and does not store it.";
        if (!singleValued) return "it holds several values.";
        if (!TypedSyntaxes.Contains(syntax ?? string.Empty)) return "its value is not text, a whole number or yes/no.";
        return null;
    }

    /// <summary>
    /// ATTRIBUTE-VALUES-01: why an attribute of a class does not take one value added or removed, from what the
    /// directory's schema says of it, or null when it does: on the class, holding several values, stored, and text.
    /// (A list of other objects is a membership or a link and has its own change; numbers and yes/no are single.)
    /// </summary>
    public static string? WhyNotListed(bool onTheClass, string? syntax, bool singleValued, bool constructed)
    {
        if (!onTheClass) return "the directory's schema does not allow it on this class.";
        if (constructed) return "the directory works it out and does not store it.";
        if (singleValued) return "it holds one value.";
        if (!string.Equals(syntax, "String", StringComparison.OrdinalIgnoreCase)) return "its values are not text.";
        return null;
    }

    /// <summary>
    /// The value as the directory takes it, or why it is not taken. Empty clears (null out). Text is trimmed, within
    /// the length taken and free of control characters; a whole number is digits with an optional sign; yes/no is
    /// TRUE or FALSE as the directory writes them.
    /// </summary>
    public static bool TryShape(string? syntax, string? typed, out string? value, out string refusal)
    {
        value = null;
        refusal = string.Empty;
        var text = typed?.Trim();
        if (string.IsNullOrEmpty(text)) return true;
        if (text.Length > MaxValueLength) { refusal = $"the value is longer than {MaxValueLength} characters."; return false; }
        foreach (var c in text)
        {
            if (char.IsControl(c)) { refusal = "the value holds a line break or another control character."; return false; }
            // An invisible or direction-changing character makes a value read as another one (the rule a rename keeps).
            if (char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.Surrogate)
            { refusal = "the value holds an invisible or direction-changing character."; return false; }
        }
        if (string.Equals(syntax, "Integer", StringComparison.OrdinalIgnoreCase) || string.Equals(syntax, "LargeInteger", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var number)
                || (string.Equals(syntax, "Integer", StringComparison.OrdinalIgnoreCase) && (number < int.MinValue || number > int.MaxValue)))
            { refusal = "the value is not a whole number this attribute takes."; return false; }
            value = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }
        if (string.Equals(syntax, "Boolean", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase)) { value = "TRUE"; return true; }
            if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "no", StringComparison.OrdinalIgnoreCase)) { value = "FALSE"; return true; }
            refusal = "the value is not yes or no (TRUE or FALSE).";
            return false;
        }
        value = text;
        return true;
    }
}
