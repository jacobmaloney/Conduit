using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Conduit.Sync.Connectors;

namespace Conduit.Connectors.ExchangeOnline;

/// <summary>The mailbox a permission is on, or the mailbox that holds one: just enough to link and to name it.</summary>
internal sealed record MailboxRef(string Key, string? EntraObjectId, string? DisplayName, string? PrimarySmtpAddress);

/// <summary>What a mailbox's inbox rules say about forwarding: only enabled rules that forward or redirect.</summary>
internal sealed record ForwardingRules(IReadOnlyList<string> RuleNames, IReadOnlyList<string> Targets);

/// <summary>
/// The mapping from what the services answer to the records Conduit passes on. Pure functions over parsed JSON,
/// so every class is proven by a test with no organisation behind it.
///
/// LINKS: every record that belongs to a Microsoft Entra user or group carries that object's id as
/// <c>entraObjectId</c> (a permission row: <c>mailboxEntraObjectId</c> and <c>trusteeEntraObjectId</c>).
/// The Entra connection stores the same id as the object's own source id, so IdentityCenter joins on it.
///
/// SOURCE IDS carry their class ("mailbox/...") so two classes can never land on one record.
/// </summary>
internal static class ExchangeOnlineMapping
{
    public const string MailboxClass = "mailbox";
    public const string MailboxPermissionClass = "mailboxpermission";
    public const string DistributionListClass = "distributionlist";
    public const string MailContactClass = "mailcontact";
    public const string AcceptedDomainClass = "accepteddomain";

    public static readonly string[] SupportedClasses =
        { MailboxClass, MailboxPermissionClass, DistributionListClass, MailContactClass, AcceptedDomainClass };

    public const string FullAccess = "FullAccess";
    public const string SendAs = "SendAs";
    public const string SendOnBehalf = "SendOnBehalf";

    public static string SourceIdFor(string objectClass, string key) => $"{objectClass}/{key}";

    // ─── mailbox ──────────────────────────────────────────────────────────

    public static MailboxRef? MailboxRefOf(JsonElement mailbox)
    {
        var entraId = GuidOrNull(Str(mailbox, "ExternalDirectoryObjectId"));
        var key = entraId ?? Str(mailbox, "Guid") ?? Str(mailbox, "Id") ?? Str(mailbox, "Identity");
        return string.IsNullOrWhiteSpace(key)
            ? null
            : new MailboxRef(key, entraId, Str(mailbox, "DisplayName") ?? Str(mailbox, "Name"), Str(mailbox, "PrimarySmtpAddress"));
    }

    /// <summary>
    /// One mailbox. <paramref name="rules"/> is null when the inbox rules were not read (no permission, or no
    /// mailbox behind the account); <paramref name="acceptedDomains"/> is null when the organisation's own
    /// domains were not read, and then nothing is said about "outside".
    /// </summary>
    /// <param name="factsAsked">The connection asked for what only Exchange PowerShell answers; the record then says whether it was read.</param>
    /// <param name="facts">This mailbox's litigation hold, archive and mailbox-level forwarding from Exchange PowerShell; null when not read.</param>
    public static ConnectorObject? Mailbox(
        JsonElement mailbox, ForwardingRules? rules, IReadOnlySet<string>? acceptedDomains, bool factsAsked = false, MailboxFacts? facts = null)
    {
        var self = MailboxRefOf(mailbox);
        if (self is null || IsSystemMailbox(mailbox)) return null;

        var attrs = Start(MailboxClass, self.Key);
        var details = Str(mailbox, "RecipientTypeDetails");
        Put(attrs, "entraObjectId", self.EntraObjectId);
        Put(attrs, "displayName", self.DisplayName);
        Put(attrs, "alias", Str(mailbox, "Alias"));
        Put(attrs, "userPrincipalName", Str(mailbox, "UserPrincipalName"));
        Put(attrs, "primarySmtpAddress", self.PrimarySmtpAddress);
        var addresses = Strings(mailbox, "EmailAddresses");
        if (addresses.Count > 0) attrs["emailAddresses"] = string.Join(";", addresses);
        Put(attrs, "recipientType", Str(mailbox, "RecipientType"));
        Put(attrs, "recipientTypeDetails", details);
        Put(attrs, "mailboxType", MailboxTypeOf(details));
        Put(attrs, "maxSendSize", Str(mailbox, "MaxSendSize"));
        attrs["sendOnBehalfCount"] = Strings(mailbox, "GrantSendOnBehalfTo").Count;

        // The service lists these only while it returns the whole record (its documentation says the answer will
        // narrow). Each is passed on when it is there and simply absent when it is not: never a guessed "false".
        // What Exchange PowerShell said wins: it is the one place these are reliably answered.
        var forwardingSmtp = facts?.ForwardingSmtpAddress ?? SmtpOf(Str(mailbox, "ForwardingSmtpAddress"));
        Put(attrs, "forwardingSmtpAddress", forwardingSmtp);
        Put(attrs, "forwardingAddress", facts?.ForwardingAddress ?? Str(mailbox, "ForwardingAddress"));
        PutFlag(attrs, "deliverToMailboxAndForward", facts?.DeliverToMailboxAndForward, mailbox, "DeliverToMailboxAndForward");
        PutFlag(attrs, "litigationHoldEnabled", facts?.LitigationHoldEnabled, mailbox, "LitigationHoldEnabled");
        var archiveStatus = facts?.ArchiveStatus ?? Str(mailbox, "ArchiveStatus");
        Put(attrs, "archiveStatus", archiveStatus);
        PutBool(attrs, "hiddenFromAddressListsEnabled", mailbox, "HiddenFromAddressListsEnabled");

        if (factsAsked) attrs["mailboxFactsRead"] = facts is not null;
        if (facts is not null)
        {
            if (archiveStatus is not null) attrs["hasArchive"] = !string.Equals(archiveStatus, "None", StringComparison.OrdinalIgnoreCase);
            Put(attrs, "archiveName", facts.ArchiveName);
            if (facts.AutoExpandingArchiveEnabled is { } expanding) attrs["autoExpandingArchiveEnabled"] = expanding;
            // Who placed the hold, when and for how long mean something only while a hold is on.
            if (facts.LitigationHoldEnabled == true)
            {
                Put(attrs, "litigationHoldDate", facts.LitigationHoldDate);
                Put(attrs, "litigationHoldOwner", facts.LitigationHoldOwner);
                Put(attrs, "litigationHoldDuration", facts.LitigationHoldDuration);
            }
            PutStatistics(attrs, facts);
        }

        attrs["inboxRulesRead"] = rules is not null;
        var targets = new List<string>();
        if (rules is not null)
        {
            attrs["forwardingRuleCount"] = rules.RuleNames.Count;
            if (rules.RuleNames.Count > 0) attrs["forwardingRuleNames"] = rules.RuleNames.ToList();
            if (rules.Targets.Count > 0) attrs["forwardingRuleTargets"] = rules.Targets.ToList();
            targets.AddRange(rules.Targets);
        }
        if (forwardingSmtp is not null) targets.Add(forwardingSmtp);

        // "Outside" is only said when the organisation's domains are known AND every way of forwarding was looked at.
        if (acceptedDomains is not null && (rules is not null || targets.Count > 0))
        {
            var outside = targets.Where(t => IsOutside(t, acceptedDomains)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (outside.Count > 0 || rules is not null) attrs["forwardsOutside"] = outside.Count > 0;
            if (outside.Count > 0) attrs["forwardsOutsideTo"] = outside;
        }

        return new ConnectorObject { SourceId = SourceIdFor(MailboxClass, self.Key), ObjectClass = MailboxClass, Attributes = attrs };
    }

    /// <summary>
    /// MAILBOX-HYGIENE-01: the mailbox's size and use, and how near it is to the size at which Exchange stops it
    /// sending. A figure Exchange did not give is left out, and so is anything worked out from it: a mailbox whose
    /// statistics were not read is never "unused", and one whose quota is unlimited is never "near its limit".
    /// </summary>
    private static void PutStatistics(Dictionary<string, object?> attrs, MailboxFacts facts)
    {
        if (facts.StatisticsRead is { } read) attrs["mailboxStatisticsRead"] = read;
        if (facts.SizeBytes is { } size)
        {
            attrs["mailboxSizeBytes"] = size;
            attrs["mailboxSize"] = SizeWords(size);
        }
        if (facts.ItemCount is { } items) attrs["mailboxItemCount"] = items;
        Put(attrs, "lastUserActionTime", facts.LastUserActionTime);
        if (facts.SendQuotaBytes is { } send and > 0)
        {
            attrs["sendQuotaBytes"] = send;
            if (facts.SizeBytes is { } used) attrs["percentOfSendQuota"] = (int)Math.Min(100, used * 100 / send);
        }
        if (facts.WarningQuotaBytes is { } warn and > 0)
        {
            attrs["warningQuotaBytes"] = warn;
            // Exchange's own line: past it, Exchange starts warning the user that the mailbox is nearly full.
            if (facts.SizeBytes is { } used) attrs["pastWarningQuota"] = used >= warn;
        }
    }

    /// <summary>A size as people read it: 512 KB, 3.4 MB, 12.1 GB.</summary>
    internal static string SizeWords(long bytes)
    {
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} bytes" : value.ToString(value >= 100 ? "0" : "0.0", System.Globalization.CultureInfo.InvariantCulture) + " " + units[unit];
    }

    /// <summary>
    /// A mailbox the service keeps for its own work (discovery search, arbitration, audit log, monitoring,
    /// supervisory review). Nobody's mailbox and nothing an administrator manages, so it is not reported and
    /// no rules are read for it. Seen in the first real read: the Discovery Search Mailbox.
    /// </summary>
    public static bool IsSystemMailbox(JsonElement mailbox) =>
        Str(mailbox, "RecipientTypeDetails")?.Trim().ToLowerInvariant() is
            "discoverymailbox" or "arbitrationmailbox" or "auditlogmailbox" or "auxauditlogmailbox"
            or "monitoringmailbox" or "supervisoryreviewpolicymailbox";

    public static string? MailboxTypeOf(string? recipientTypeDetails) => recipientTypeDetails?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "usermailbox" => "User",
        "sharedmailbox" => "Shared",
        "roommailbox" => "Room",
        "equipmentmailbox" => "Equipment",
        _ => "Other"
    };

    /// <summary>True when the address's domain is not one of the organisation's own. An address with no domain is not judged.</summary>
    public static bool IsOutside(string address, IReadOnlySet<string> acceptedDomains)
    {
        var at = address.LastIndexOf('@');
        return at > 0 && at < address.Length - 1 && !acceptedDomains.Contains(address[(at + 1)..].Trim());
    }

    // ─── inbox rules (Graph messageRule) ──────────────────────────────────

    /// <summary>
    /// From a mailbox's inbox rules, only the ENABLED ones that forward, forward as an attachment or redirect,
    /// and only their name and where they send. Conditions, folders and every other rule are not kept.
    /// </summary>
    public static ForwardingRules ForwardingRulesOf(IEnumerable<JsonElement> rules)
    {
        var names = new List<string>();
        var targets = new List<string>();
        foreach (var rule in rules)
        {
            if (rule.ValueKind != JsonValueKind.Object) continue;
            if (TryProp(rule, "isEnabled", out var enabled) && enabled.ValueKind == JsonValueKind.False) continue;
            if (!TryProp(rule, "actions", out var actions) || actions.ValueKind != JsonValueKind.Object) continue;

            var sendsTo = new List<string>();
            foreach (var action in new[] { "forwardTo", "forwardAsAttachmentTo", "redirectTo" })
            {
                if (!TryProp(actions, action, out var recipients) || recipients.ValueKind != JsonValueKind.Array) continue;
                foreach (var recipient in recipients.EnumerateArray())
                {
                    if (recipient.ValueKind == JsonValueKind.Object && TryProp(recipient, "emailAddress", out var email)
                        && email.ValueKind == JsonValueKind.Object && Str(email, "address") is { } address)
                        sendsTo.Add(address);
                }
            }
            if (sendsTo.Count == 0) continue;
            names.Add(Str(rule, "displayName") ?? "(no name)");
            targets.AddRange(sendsTo);
        }
        return new ForwardingRules(names, targets.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    // ─── mailbox permission ───────────────────────────────────────────────

    /// <summary>
    /// Every way a holder can be named, pointing at its mailbox, so a delegate written as an address, a sign-in
    /// name, an alias or a name is linked to the account it is.
    /// </summary>
    public static Dictionary<string, MailboxRef> TrusteeIndex(IEnumerable<JsonElement> mailboxes)
    {
        var index = new Dictionary<string, MailboxRef>(StringComparer.OrdinalIgnoreCase);
        foreach (var mailbox in mailboxes)
        {
            var self = MailboxRefOf(mailbox);
            if (self is null) continue;
            var names = new List<string?>
            {
                self.Key, self.EntraObjectId, self.PrimarySmtpAddress, Str(mailbox, "UserPrincipalName"),
                Str(mailbox, "Alias"), Str(mailbox, "Name"), Str(mailbox, "Identity"), Str(mailbox, "Id")
            };
            names.AddRange(Strings(mailbox, "EmailAddresses").Select(SmtpOf));
            foreach (var name in names)
                if (!string.IsNullOrWhiteSpace(name)) index.TryAdd(name.Trim(), self);
        }
        return index;
    }

    /// <summary>The send-on-behalf rows of one mailbox, each delegate linked through <paramref name="index"/> when it is a mailbox the read saw.</summary>
    public static IEnumerable<ConnectorObject> SendOnBehalfPermissions(JsonElement mailbox, IReadOnlyDictionary<string, MailboxRef> index)
    {
        var self = MailboxRefOf(mailbox);
        if (self is null || IsSystemMailbox(mailbox)) yield break;
        foreach (var delegateName in Strings(mailbox, "GrantSendOnBehalfTo").Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var typed = SmtpOf(delegateName) ?? delegateName;
            index.TryGetValue(typed, out var trustee);
            yield return Permission(SendOnBehalf, self, typed, trustee);
        }
    }

    /// <summary>
    /// One permission row: who (<paramref name="trustee"/>) holds which kind on which mailbox. The same row shape
    /// serves full access and send-as, which the service does not answer over this interface yet.
    /// </summary>
    public static ConnectorObject Permission(string kind, MailboxRef mailbox, string trustee, MailboxRef? resolvedTrustee)
    {
        var trusteeKey = resolvedTrustee?.Key ?? trustee.Trim().ToLowerInvariant();
        var key = $"{mailbox.Key}/{kind.ToLowerInvariant()}/{trusteeKey}";
        var attrs = Start(MailboxPermissionClass, key);
        var trusteeName = resolvedTrustee?.DisplayName ?? trustee;
        attrs["permissionKind"] = kind;
        Put(attrs, "displayName", $"{trusteeName}: {KindWords(kind)} {mailbox.DisplayName ?? mailbox.PrimarySmtpAddress ?? mailbox.Key}");
        Put(attrs, "mailboxEntraObjectId", mailbox.EntraObjectId);
        Put(attrs, "mailboxDisplayName", mailbox.DisplayName);
        Put(attrs, "mailboxPrimarySmtpAddress", mailbox.PrimarySmtpAddress);
        Put(attrs, "trustee", trustee);
        Put(attrs, "trusteeEntraObjectId", resolvedTrustee?.EntraObjectId);
        Put(attrs, "trusteeDisplayName", resolvedTrustee?.DisplayName);
        Put(attrs, "trusteePrimarySmtpAddress", resolvedTrustee?.PrimarySmtpAddress);
        attrs["trusteeResolved"] = resolvedTrustee is not null;
        return new ConnectorObject { SourceId = SourceIdFor(MailboxPermissionClass, key), ObjectClass = MailboxPermissionClass, Attributes = attrs };
    }

    /// <summary>
    /// True when a permission row's source id is a send-on-behalf row's: the kind is the third part of
    /// <c>mailboxpermission/{mailbox}/{kind}/{other account}</c>, as <see cref="Permission"/> writes it.
    /// Anything else, an id of another shape included, is not.
    /// </summary>
    public static bool IsSendOnBehalfId(string? sourceId)
    {
        var parts = sourceId?.Split('/');
        return parts is { Length: >= 4 }
               && string.Equals(parts[0], MailboxPermissionClass, StringComparison.Ordinal)
               && string.Equals(parts[2], SendOnBehalf.ToLowerInvariant(), StringComparison.Ordinal);
    }

    private static string KindWords(string kind) => kind switch
    {
        FullAccess => "full access to",
        SendAs => "may send as",
        SendOnBehalf => "may send on behalf of",
        _ => kind + " on"
    };

    // ─── distribution list (Graph group) ──────────────────────────────────

    /// <summary>
    /// "DistributionList" or "MailEnabledSecurityGroup" for a mail-enabled group that is not a Microsoft 365
    /// group; null for anything else (those are not this connector's to report).
    /// </summary>
    public static string? ListKindOf(JsonElement group)
    {
        if (!TryProp(group, "mailEnabled", out var mail) || mail.ValueKind != JsonValueKind.True) return null;
        if (Strings(group, "groupTypes").Any(t => string.Equals(t, "Unified", StringComparison.OrdinalIgnoreCase))) return null;
        return TryProp(group, "securityEnabled", out var security) && security.ValueKind == JsonValueKind.True
            ? "MailEnabledSecurityGroup"
            : "DistributionList";
    }

    /// <summary><paramref name="memberIds"/> is null when the members could not be read; then no count is claimed.</summary>
    /// <param name="ownersAsked">The connection asked for what only Exchange PowerShell answers; the record then says whether owners were read.</param>
    /// <param name="owners">The list's owners from Exchange PowerShell; null when not read.</param>
    public static ConnectorObject? DistributionList(
        JsonElement group, IReadOnlyList<string>? memberIds, bool ownersAsked = false, IReadOnlyList<ListOwner>? owners = null)
    {
        var id = GuidOrNull(Str(group, "id"));
        var kind = ListKindOf(group);
        if (id is null || kind is null) return null;

        var attrs = Start(DistributionListClass, id);
        Put(attrs, "entraObjectId", id);
        Put(attrs, "displayName", Str(group, "displayName"));
        Put(attrs, "mail", Str(group, "mail"));
        Put(attrs, "mailNickname", Str(group, "mailNickname"));
        var proxies = Strings(group, "proxyAddresses");
        if (proxies.Count > 0) attrs["proxyAddresses"] = string.Join(";", proxies);
        Put(attrs, "description", Str(group, "description"));
        attrs["listKind"] = kind;
        PutBool(attrs, "onPremisesSyncEnabled", group, "onPremisesSyncEnabled");
        attrs["membersRead"] = memberIds is not null;
        if (memberIds is not null)
        {
            attrs["memberCount"] = memberIds.Count;
            if (memberIds.Count > 0) attrs["memberEntraObjectIds"] = memberIds.ToList();
        }
        // Owners under the names the Entra connection already uses for a group's owners (ownerIds, ownerNames,
        // ownerCount), so one form reads both. ownerIds holds only the owners Exchange could place.
        if (ownersAsked) attrs["ownersRead"] = owners is not null;
        if (owners is not null)
        {
            attrs["ownerCount"] = owners.Count;
            var ids = owners.Select(o => o.EntraObjectId).Where(i => i is not null).Select(i => i!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (ids.Count > 0) attrs["ownerIds"] = ids;
            if (owners.Count > 0) attrs["ownerNames"] = owners.Select(o => o.Name).ToList();
        }
        return new ConnectorObject { SourceId = SourceIdFor(DistributionListClass, id), ObjectClass = DistributionListClass, Attributes = attrs };
    }

    // ─── mail contact (Graph orgContact) ──────────────────────────────────

    public static ConnectorObject? MailContact(JsonElement contact)
    {
        var id = GuidOrNull(Str(contact, "id"));
        if (id is null) return null;
        var attrs = Start(MailContactClass, id);
        Put(attrs, "displayName", Str(contact, "displayName"));
        Put(attrs, "mail", Str(contact, "mail"));
        Put(attrs, "mailNickname", Str(contact, "mailNickname"));
        var proxies = Strings(contact, "proxyAddresses");
        if (proxies.Count > 0) attrs["proxyAddresses"] = string.Join(";", proxies);
        Put(attrs, "givenName", Str(contact, "givenName"));
        Put(attrs, "surname", Str(contact, "surname"));
        Put(attrs, "companyName", Str(contact, "companyName"));
        Put(attrs, "department", Str(contact, "department"));
        Put(attrs, "jobTitle", Str(contact, "jobTitle"));
        PutBool(attrs, "onPremisesSyncEnabled", contact, "onPremisesSyncEnabled");
        return new ConnectorObject { SourceId = SourceIdFor(MailContactClass, id), ObjectClass = MailContactClass, Attributes = attrs };
    }

    // ─── accepted domain ──────────────────────────────────────────────────

    public static string? DomainNameOf(JsonElement domain) => Str(domain, "DomainName") ?? Str(domain, "Name");

    public static ConnectorObject? AcceptedDomain(JsonElement domain)
    {
        var name = DomainNameOf(domain)?.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(name)) return null;
        var attrs = Start(AcceptedDomainClass, name);
        attrs["displayName"] = name;
        attrs["domainName"] = name;
        Put(attrs, "domainType", Str(domain, "DomainType"));
        PutBool(attrs, "isDefault", domain, "Default");
        return new ConnectorObject { SourceId = SourceIdFor(AcceptedDomainClass, name), ObjectClass = AcceptedDomainClass, Attributes = attrs };
    }

    // ─── reading JSON ─────────────────────────────────────────────────────

    /// <summary>
    /// The rows of an answer whatever its envelope: {"value":[...]}, a bare list, or one record. The service's
    /// documentation describes the answer in words only ("a JSON object or a list array"), so all three are read.
    /// </summary>
    public static IEnumerable<JsonElement> RowsOf(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray();
        if (root.ValueKind != JsonValueKind.Object) return Enumerable.Empty<JsonElement>();
        if (TryProp(root, "value", out var value))
            return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : Enumerable.Empty<JsonElement>();
        return new[] { root };
    }

    public static string? NextLinkOf(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && TryProp(root, "@odata.nextLink", out var next) && next.ValueKind == JsonValueKind.String
            ? NullIfEmpty(next.GetString())
            : null;

    /// <summary>A property by name whatever its capitals (one service writes DisplayName, the other displayName).</summary>
    internal static bool TryProp(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value)) return true;
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    internal static string? Str(JsonElement element, string name)
    {
        if (!TryProp(element, name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => NullIfEmpty(value.GetString()),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    /// <summary>A list of words, whether the service wrote a list of strings, a list of records, or one string.</summary>
    internal static List<string> Strings(JsonElement element, string name)
    {
        var result = new List<string>();
        if (!TryProp(element, name, out var value)) return result;
        if (value.ValueKind == JsonValueKind.String)
        {
            if (NullIfEmpty(value.GetString()) is { } one) result.Add(one);
            return result;
        }
        if (value.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in value.EnumerateArray())
        {
            var word = item.ValueKind switch
            {
                JsonValueKind.String => NullIfEmpty(item.GetString()),
                JsonValueKind.Object => Str(item, "ProxyAddressString") ?? Str(item, "SmtpAddress") ?? Str(item, "PrimarySmtpAddress")
                                        ?? Str(item, "Address") ?? Str(item, "Name"),
                _ => null
            };
            if (word is not null) result.Add(word);
        }
        return result;
    }

    /// <summary>"smtp:someone@x" and "SMTP:someone@x" as the bare address; anything else unchanged.</summary>
    internal static string? SmtpOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.StartsWith("smtp:", StringComparison.OrdinalIgnoreCase) ? NullIfEmpty(trimmed[5..]) : trimmed;
    }

    private static string? GuidOrNull(string? value) => Guid.TryParse(value, out var guid) ? guid.ToString("D") : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Dictionary<string, object?> Start(string objectClass, string key) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["id"] = SourceIdFor(objectClass, key),
        ["objectGuid"] = key,
        ["objectClass"] = objectClass
    };

    /// <summary>Adds a value that is there, under a name that does not suggest a secret. Nothing else is ever added.</summary>
    internal static void Put(Dictionary<string, object?> attrs, string name, string? value)
    {
        if (value is null || SecretFieldNames.LooksSecret(name)) return;
        attrs[name] = value;
    }

    /// <summary>A yes/no that Exchange PowerShell answered, or else the one in the record; absent when neither said.</summary>
    private static void PutFlag(Dictionary<string, object?> attrs, string name, bool? answered, JsonElement element, string property)
    {
        if (answered is { } value) attrs[name] = value;
        else PutBool(attrs, name, element, property);
    }

    private static void PutBool(Dictionary<string, object?> attrs, string name, JsonElement element, string property)
    {
        if (!TryProp(element, property, out var value)) return;
        if (value.ValueKind == JsonValueKind.True) attrs[name] = true;
        else if (value.ValueKind == JsonValueKind.False) attrs[name] = false;
    }
}
