using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Conduit.Readers.ActiveDirectory.GroupPolicy;

/// <summary>A security settings file as read: its sections, whether it was cut, or why it could not be read.</summary>
public sealed record SecurityTemplateFile(IReadOnlyList<GroupPolicySecuritySection> Sections, bool Truncated, string? Error);

/// <summary>
/// UC041: the security settings file of a Group Policy object (GptTmpl.inf): an INI file, UTF-16LE with a byte order
/// mark as the directory's tools write it, or one byte per character. The sections this product knows (password and
/// lockout, Kerberos, audit, security options, user rights, restricted groups) become labelled rows through a small
/// built-in catalog; a setting the catalog does not hold is shown by its own name; a section this product does not
/// know keeps its lines as written. The two sections that describe the file itself ([Unicode], [Version]) hold no
/// setting and are left out.
/// </summary>
public static class SecurityTemplate
{
    public const int MaxLines = 20000;
    public const int MaxRows = 4000;
    /// <summary>The most lines kept of a section this product does not know: enough to see what it is, not a copy of the file.</summary>
    public const int MaxRawLinesPerSection = 40;
    /// <summary>The most characters kept of one such line; a longer line ends in the mark below.</summary>
    public const int MaxRawLineChars = 200;
    public const string CutMark = " …";

    public const string SystemAccess = "System Access";
    public const string KerberosPolicy = "Kerberos Policy";
    public const string EventAudit = "Event Audit";
    public const string RegistryValues = "Registry Values";
    public const string PrivilegeRights = "Privilege Rights";
    public const string GroupMembership = "Group Membership";

    private static readonly Dictionary<string, string> SectionTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        [SystemAccess] = "Password and account lockout",
        [KerberosPolicy] = "Kerberos",
        [EventAudit] = "Audit",
        [RegistryValues] = "Security options",
        [PrivilegeRights] = "User rights",
        [GroupMembership] = "Restricted groups",
    };

    private static readonly HashSet<string> FileSections = new(StringComparer.OrdinalIgnoreCase) { "Unicode", "Version" };

    private enum Kind { Text, Count, Days, Minutes, Hours, Characters, Switch, Audit }

    private sealed record Known(string Label, Kind Kind, string? MinusOne = null, string? Zero = null);

    /// <summary>The well-known settings: a plain label, and what the number means.</summary>
    private static readonly Dictionary<string, Known> Catalog = new(StringComparer.OrdinalIgnoreCase)
    {
        // [System Access]
        ["MinimumPasswordAge"] = new("Minimum password age", Kind.Days, Zero: "A password can be changed at once"),
        ["MaximumPasswordAge"] = new("Maximum password age", Kind.Days, MinusOne: "Never expires", Zero: "Never expires"),
        ["MinimumPasswordLength"] = new("Minimum password length", Kind.Characters, Zero: "No minimum"),
        ["PasswordComplexity"] = new("Password must meet complexity requirements", Kind.Switch),
        ["PasswordHistorySize"] = new("Passwords remembered", Kind.Count, Zero: "None remembered"),
        ["LockoutBadCount"] = new("Failed sign-in attempts before lockout", Kind.Count, Zero: "Accounts are never locked out"),
        ["ResetLockoutCount"] = new("Reset the failed sign-in count after", Kind.Minutes),
        ["LockoutDuration"] = new("Account locked out for", Kind.Minutes, MinusOne: "Until an administrator unlocks it"),
        ["RequireLogonToChangePassword"] = new("Sign in before changing a password", Kind.Switch),
        ["ForceLogoffWhenHourExpire"] = new("Sign users out when their logon hours end", Kind.Switch),
        ["ClearTextPassword"] = new("Store passwords using reversible encryption", Kind.Switch),
        ["LSAAnonymousNameLookup"] = new("Allow anonymous translation of names and security identifiers", Kind.Switch),
        ["EnableAdminAccount"] = new("Administrator account", Kind.Switch),
        ["EnableGuestAccount"] = new("Guest account", Kind.Switch),
        ["NewAdministratorName"] = new("Rename the administrator account to", Kind.Text),
        ["NewGuestName"] = new("Rename the guest account to", Kind.Text),
        // [Kerberos Policy]
        ["MaxTicketAge"] = new("Maximum lifetime of a user ticket", Kind.Hours),
        ["MaxRenewAge"] = new("Maximum lifetime for renewing a user ticket", Kind.Days),
        ["MaxServiceAge"] = new("Maximum lifetime of a service ticket", Kind.Minutes),
        ["MaxClockSkew"] = new("Maximum difference between computer clocks", Kind.Minutes),
        ["TicketValidateClient"] = new("Enforce user logon restrictions", Kind.Switch),
        // [Event Audit]
        ["AuditSystemEvents"] = new("Audit system events", Kind.Audit),
        ["AuditLogonEvents"] = new("Audit logon events", Kind.Audit),
        ["AuditObjectAccess"] = new("Audit object access", Kind.Audit),
        ["AuditPrivilegeUse"] = new("Audit privilege use", Kind.Audit),
        ["AuditPolicyChange"] = new("Audit policy change", Kind.Audit),
        ["AuditAccountManage"] = new("Audit account management", Kind.Audit),
        ["AuditProcessTracking"] = new("Audit process tracking", Kind.Audit),
        ["AuditDSAccess"] = new("Audit directory service access", Kind.Audit),
        ["AuditAccountLogon"] = new("Audit account logon events", Kind.Audit),
    };

    /// <summary>The user rights the directory's own console names, in its words.</summary>
    private static readonly Dictionary<string, string> Rights = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SeNetworkLogonRight"] = "Access this computer from the network",
        ["SeDenyNetworkLogonRight"] = "Deny access to this computer from the network",
        ["SeInteractiveLogonRight"] = "Allow log on locally",
        ["SeDenyInteractiveLogonRight"] = "Deny log on locally",
        ["SeRemoteInteractiveLogonRight"] = "Allow log on through Remote Desktop Services",
        ["SeDenyRemoteInteractiveLogonRight"] = "Deny log on through Remote Desktop Services",
        ["SeBatchLogonRight"] = "Log on as a batch job",
        ["SeDenyBatchLogonRight"] = "Deny log on as a batch job",
        ["SeServiceLogonRight"] = "Log on as a service",
        ["SeDenyServiceLogonRight"] = "Deny log on as a service",
        ["SeBackupPrivilege"] = "Back up files and directories",
        ["SeRestorePrivilege"] = "Restore files and directories",
        ["SeDebugPrivilege"] = "Debug programs",
        ["SeShutdownPrivilege"] = "Shut down the system",
        ["SeRemoteShutdownPrivilege"] = "Force shutdown from a remote system",
        ["SeSystemtimePrivilege"] = "Change the system time",
        ["SeTimeZonePrivilege"] = "Change the time zone",
        ["SeTakeOwnershipPrivilege"] = "Take ownership of files or other objects",
        ["SeSecurityPrivilege"] = "Manage auditing and security log",
        ["SeAuditPrivilege"] = "Generate security audits",
        ["SeLoadDriverPrivilege"] = "Load and unload device drivers",
        ["SeMachineAccountPrivilege"] = "Add workstations to domain",
        ["SeEnableDelegationPrivilege"] = "Enable computer and user accounts to be trusted for delegation",
        ["SeChangeNotifyPrivilege"] = "Bypass traverse checking",
        ["SeCreatePagefilePrivilege"] = "Create a pagefile",
        ["SeIncreaseBasePriorityPrivilege"] = "Increase scheduling priority",
        ["SeIncreaseQuotaPrivilege"] = "Adjust memory quotas for a process",
        ["SeAssignPrimaryTokenPrivilege"] = "Replace a process level token",
        ["SeProfileSingleProcessPrivilege"] = "Profile single process",
        ["SeSystemProfilePrivilege"] = "Profile system performance",
        ["SeSystemEnvironmentPrivilege"] = "Modify firmware environment values",
        ["SeUndockPrivilege"] = "Remove computer from docking station",
        ["SeImpersonatePrivilege"] = "Impersonate a client after authentication",
        ["SeCreateGlobalPrivilege"] = "Create global objects",
        ["SeCreateSymbolicLinkPrivilege"] = "Create symbolic links",
        ["SeManageVolumePrivilege"] = "Perform volume maintenance tasks",
        ["SeTcbPrivilege"] = "Act as part of the operating system",
        ["SeCreateTokenPrivilege"] = "Create a token object",
        ["SeLockMemoryPrivilege"] = "Lock pages in memory",
        ["SeSyncAgentPrivilege"] = "Synchronize directory service data",
        ["SeTrustedCredManAccessPrivilege"] = "Access Credential Manager as a trusted caller",
        ["SeIncreaseWorkingSetPrivilege"] = "Increase a process working set",
        ["SeRelabelPrivilege"] = "Modify an object label",
        ["SeCreatePermanentPrivilege"] = "Create permanent shared objects",
    };

    /// <summary>The security identifiers every Windows domain shares, by the name people know them under.</summary>
    private static readonly Dictionary<string, string> WellKnown = new(StringComparer.OrdinalIgnoreCase)
    {
        ["S-1-1-0"] = "Everyone",
        ["S-1-5-7"] = "Anonymous Logon",
        ["S-1-5-9"] = "Enterprise Domain Controllers",
        ["S-1-5-11"] = "Authenticated Users",
        ["S-1-5-18"] = "Local System",
        ["S-1-5-19"] = "Local Service",
        ["S-1-5-20"] = "Network Service",
        ["S-1-5-32-544"] = "Administrators",
        ["S-1-5-32-545"] = "Users",
        ["S-1-5-32-546"] = "Guests",
        ["S-1-5-32-548"] = "Account Operators",
        ["S-1-5-32-549"] = "Server Operators",
        ["S-1-5-32-550"] = "Print Operators",
        ["S-1-5-32-551"] = "Backup Operators",
        ["S-1-5-32-554"] = "Pre-Windows 2000 Compatible Access",
        ["S-1-5-32-555"] = "Remote Desktop Users",
        ["S-1-5-32-559"] = "Performance Log Users",
        ["S-1-5-32-568"] = "IIS_IUSRS",
        ["S-1-5-90-0"] = "Window Manager Group",
    };

    public static SecurityTemplateFile Parse(byte[]? content, int maxRows = MaxRows)
    {
        if (content is null || content.Length == 0) return new SecurityTemplateFile(Array.Empty<GroupPolicySecuritySection>(), false, "The file is empty.");
        string text;
        try { text = PolicyText.Decode(content); }
        catch (ArgumentException) { return new SecurityTemplateFile(Array.Empty<GroupPolicySecuritySection>(), false, "The file's text could not be read."); }
        return Parse(text, maxRows);
    }

    public static SecurityTemplateFile Parse(string text, int maxRows = MaxRows)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sections = new List<GroupPolicySecuritySection>();
        GroupPolicySecuritySection? current = null;
        var skipping = false;
        var sawSection = false;
        var truncated = false;
        var rows = 0;
        var lines = 0;
        foreach (var raw in text.Split('\n'))
        {
            if (++lines > MaxLines) { truncated = true; break; }
            var line = raw.Trim().Trim('﻿');
            if (line.Length == 0 || line[0] == ';') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                var name = line[1..^1].Trim();
                sawSection = true;
                skipping = FileSections.Contains(name);
                current = null;
                if (skipping) continue;
                // A section written twice is one section.
                current = sections.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (current is null)
                {
                    var known = SectionTitles.TryGetValue(name, out var title);
                    current = new GroupPolicySecuritySection { Name = name, Title = known ? title! : name, Known = known };
                    sections.Add(current);
                }
                continue;
            }
            if (skipping) continue;
            if (current is null)
            {
                // A line before any section: not a security settings file this product can vouch for.
                if (!sawSection) return new SecurityTemplateFile(Array.Empty<GroupPolicySecuritySection>(), false, "The file is not a security settings file (it has a line before its first section).");
                continue;
            }
            if (rows >= maxRows) { truncated = true; break; }
            rows++;
            if (!current.Known)
            {
                // Bounded: a text file put in this file's place is not echoed back wholesale.
                if (current.RawLines.Count >= MaxRawLinesPerSection) { current.RawLinesTruncated = true; truncated = true; continue; }
                if (line.Length > MaxRawLineChars) { line = string.Concat(line.AsSpan(0, MaxRawLineChars), CutMark); current.RawLinesTruncated = true; truncated = true; }
                current.RawLines.Add(line);
                continue;
            }
            var equals = line.IndexOf('=');
            if (equals <= 0) { current.Rows.Add(new GroupPolicySecurityRow { Key = line }); continue; }
            current.Rows.Add(Row(current.Name, line[..equals].Trim(), line[(equals + 1)..].Trim()));
        }
        if (!sawSection) return new SecurityTemplateFile(Array.Empty<GroupPolicySecuritySection>(), false, "The file is not a security settings file (it has no section).");
        sections.RemoveAll(s => s.Rows.Count == 0 && s.RawLines.Count == 0);
        return new SecurityTemplateFile(sections, truncated, null);
    }

    /// <summary>One setting of a known section: its label and what its value means.</summary>
    public static GroupPolicySecurityRow Row(string section, string key, string value)
    {
        if (section.Equals(PrivilegeRights, StringComparison.OrdinalIgnoreCase))
        {
            var holders = Principals(value);
            return new GroupPolicySecurityRow
            {
                Key = key, Label = Rights.TryGetValue(key, out var right) ? right : null, Value = value,
                Meaning = holders.Count == 0 ? "No one" : null, Items = holders,
            };
        }
        if (section.Equals(GroupMembership, StringComparison.OrdinalIgnoreCase))
        {
            // "<group>__Members = a,b" (who the group must hold) or "<group>__Memberof = x" (what the group must be in).
            var split = key.LastIndexOf("__", StringComparison.Ordinal);
            var group = Principal(split > 0 ? key[..split] : key);
            var members = split > 0 && key[(split + 2)..].Equals("Members", StringComparison.OrdinalIgnoreCase);
            var listed = Principals(value);
            return new GroupPolicySecurityRow
            {
                Key = key, Label = string.Concat(members ? "Members of " : "Groups that hold ", group), Value = value,
                Meaning = listed.Count == 0 ? "None" : null, Items = listed,
            };
        }
        if (section.Equals(RegistryValues, StringComparison.OrdinalIgnoreCase))
        {
            // "<path>=<type>,<value>": the type is the registry type's number.
            var comma = value.IndexOf(',');
            if (comma > 0 && uint.TryParse(value[..comma].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var type))
                return new GroupPolicySecurityRow { Key = key, Value = value[(comma + 1)..].Trim().Trim('"'), Meaning = RegistryPol.TypeName(type) };
            return new GroupPolicySecurityRow { Key = key, Value = value };
        }
        var text = value.Trim('"');
        if (!Catalog.TryGetValue(key, out var known)) return new GroupPolicySecurityRow { Key = key, Value = text };
        return new GroupPolicySecurityRow { Key = key, Label = known.Label, Value = text, Meaning = Meaning(known, text) };
    }

    private static string? Meaning(Known known, string value)
    {
        if (known.Kind == Kind.Text) return null;
        if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) return null;
        if (number == -1 && known.MinusOne is not null) return known.MinusOne;
        if (number == 0 && known.Zero is not null) return known.Zero;
        return known.Kind switch
        {
            Kind.Switch => number switch { 0 => "Disabled", 1 => "Enabled", _ => null },
            Kind.Audit => number switch { 0 => "No auditing", 1 => "Success", 2 => "Failure", 3 => "Success and failure", _ => null },
            Kind.Days => Counted(number, "day"),
            Kind.Hours => Counted(number, "hour"),
            Kind.Minutes => Counted(number, "minute"),
            Kind.Characters => Counted(number, "character"),
            _ => null,
        };
    }

    private static string? Counted(long number, string unit) =>
        number < 0 ? null : string.Concat(number.ToString("N0", CultureInfo.InvariantCulture), " ", unit, number == 1 ? string.Empty : "s");

    /// <summary>The accounts and groups a value lists, each by its well-known name where it has one.</summary>
    public static List<string> Principals(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Principal).Where(p => p.Length > 0).ToList();

    /// <summary>One account or group as the file names it: a security identifier (written with a leading *) or a name.</summary>
    public static string Principal(string written)
    {
        var name = written.Trim().TrimStart('*');
        return WellKnown.TryGetValue(name, out var known) ? string.Concat(known, " (", name, ")") : name;
    }
}
