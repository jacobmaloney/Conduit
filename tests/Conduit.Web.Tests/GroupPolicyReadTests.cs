using System.Runtime.CompilerServices;
using System.Text;
using Conduit.Connectors.ActiveDirectory;
using Conduit.DataAccess;
using Conduit.DataAccess.Repositories;
using Conduit.Readers.ActiveDirectory.GroupPolicy;
using Conduit.Sync.Connectors;
using Conduit.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// UC041 slice 1 (read only): a Group Policy object's settings, read by the job server. The parsers and the path rule
/// are pure and tested as such; the folder walk is tested over a fake file access; the LDAP read and the Windows
/// sign-in cannot run in a unit test, so the executor's order of checks and the wiring are pinned by source (the
/// convention of GroupOwnerWriteTests).
/// </summary>
public class GroupPolicyReadTests
{
    private const string Guid1 = "{31B2F340-016D-11D2-945F-00C04FB984F9}";
    private const string PolicyDn = "CN=" + Guid1 + ",CN=Policies,CN=System,DC=example,DC=test";
    internal const string Root = @"\\example.test\SysVol\example.test\Policies\" + Guid1;

    // ── gPLink ───────────────────────────────────────────────────────────────

    [Fact]
    public void A_link_list_reads_in_the_attributes_order_with_the_console_order_and_both_switches()
    {
        var value = "[LDAP://cn={31B2F340-016D-11D2-945F-00C04FB984F9},cn=policies,cn=system,DC=example,DC=test;0]"
                  + "[LDAP://CN={6AC1786C-016F-11D2-945F-00C04FB984F9},CN=Policies,CN=System,DC=example,DC=test;2]"
                  + " [ldap://cn={27BB7A4C-8FAB-4A9C-B769-879C657128E8},cn=policies,cn=system,DC=example,DC=test; 3 ] ";
        var list = GpLink.Parse(value);

        Assert.Empty(list.Malformed);
        Assert.Equal(3, list.Entries.Count);
        Assert.Equal(new Guid("31B2F340-016D-11D2-945F-00C04FB984F9"), list.Entries[0].PolicyGuid);
        Assert.Equal(new[] { 3, 2, 1 }, list.Entries.Select(e => e.Order).ToArray());   // the last of the attribute is applied last and wins
        Assert.Equal(new[] { false, false, true }, list.Entries.Select(e => e.LinkDisabled).ToArray());
        Assert.Equal(new[] { false, true, true }, list.Entries.Select(e => e.Enforced).ToArray());
    }

    [Fact]
    public void A_link_list_round_trips_through_Format()
    {
        var value = "[LDAP://cn={31B2F340-016D-11D2-945F-00C04FB984F9},cn=policies,cn=system,DC=example,DC=test;0]"
                  + "[LDAP://cn={6AC1786C-016F-11D2-945F-00C04FB984F9},cn=policies,cn=system,DC=example,DC=test;2]";
        var list = GpLink.Parse(value);
        Assert.Equal(value, GpLink.Format(list.Entries));
        Assert.Equal(list.Entries.Select(e => (e.PolicyDn, e.Options)), GpLink.Parse(GpLink.Format(list.Entries)).Entries.Select(e => (e.PolicyDn, e.Options)));
        Assert.Equal(string.Empty, GpLink.Format(Array.Empty<GpLinkEntry>()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_link_list_is_no_entries_and_no_complaint(string? value)
    {
        var list = GpLink.Parse(value);
        Assert.Empty(list.Entries);
        Assert.Empty(list.Malformed);
    }

    [Fact]
    public void Malformed_pieces_are_reported_and_the_good_ones_stand()
    {
        var list = GpLink.Parse("junk[LDAP://cn={31B2F340-016D-11D2-945F-00C04FB984F9},cn=policies,cn=system,DC=example,DC=test;0]"
            + "[http://elsewhere;0][LDAP://no-options][LDAP://cn=x,dc=y;9][LDAP://cn=x,dc=y;-1][LDAP://cn=open,dc=y;1");

        Assert.Single(list.Entries);
        Assert.Equal(1, list.Entries[0].Order);
        Assert.Equal(6, list.Malformed.Count);
        Assert.Contains("junk", list.Malformed);
        Assert.Contains("http://elsewhere;0", list.Malformed);
    }

    [Fact]
    public void A_link_to_something_that_is_not_a_policy_identifier_still_reads_with_no_identifier()
    {
        var list = GpLink.Parse("[LDAP://CN=Not A Guid,CN=Policies,CN=System,DC=example,DC=test;0]");
        Assert.Single(list.Entries);
        Assert.Null(list.Entries[0].PolicyGuid);
    }

    // ── GPT.INI and the version ──────────────────────────────────────────────

    [Theory]
    [InlineData("[General]\r\nVersion=786447\r\n", 786447L)]
    [InlineData("[General]\r\nversion = 22\r\ndisplayName=New Group Policy Object\r\n", 22L)]
    [InlineData("[General]\r\ndisplayName=x\r\n", null)]
    [InlineData("[General]\r\nVersion=abc\r\n", null)]
    [InlineData("[General]\r\nVersion=-5\r\n", null)]
    [InlineData("", null)]
    public void The_version_file_gives_its_number_or_nothing(string text, long? expected)
        => Assert.Equal(expected, GptIni.ReadVersion(Encoding.ASCII.GetBytes(text)));

    [Fact]
    public void A_version_number_splits_into_the_user_and_the_computer_count()
    {
        Assert.Equal((12, 15), GptIni.SplitVersion(786447));      // 0x000C000F
        Assert.Equal((0, 22), GptIni.SplitVersion(22));
        Assert.Equal((65535, 65535), GptIni.SplitVersion(uint.MaxValue));
        Assert.Equal(786447, GptIni.JoinVersion(12, 15));
    }

    // ── Registry.pol ─────────────────────────────────────────────────────────

    private static byte[] Pol(params (string Key, string Value, uint Type, byte[] Data)[] entries)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.Unicode);
        writer.Write(RegistryPol.Signature);
        writer.Write(1u);
        foreach (var (key, value, type, data) in entries)
        {
            writer.Write(Encoding.Unicode.GetBytes("["));
            writer.Write(Encoding.Unicode.GetBytes(key + "\0;"));
            writer.Write(Encoding.Unicode.GetBytes(value + "\0;"));
            writer.Write(type);
            writer.Write(Encoding.Unicode.GetBytes(";"));
            writer.Write((uint)data.Length);
            writer.Write(Encoding.Unicode.GetBytes(";"));
            writer.Write(data);
            writer.Write(Encoding.Unicode.GetBytes("]"));
        }
        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] Sz(string text) => Encoding.Unicode.GetBytes(text + "\0");

    [Fact]
    public void A_registry_policy_file_reads_every_type_as_text()
    {
        var file = RegistryPol.Parse(Pol(
            (@"Software\Policies\Sample", "Name", 1, Sz("hello")),
            (@"Software\Policies\Sample", "Path", 2, Sz("%SystemRoot%\\x")),
            (@"Software\Policies\Sample", "List", 7, Encoding.Unicode.GetBytes("one\0two\0\0")),
            (@"Software\Policies\Sample", "Count", 4, BitConverter.GetBytes(300u)),
            (@"Software\Policies\Sample", "Big", 11, BitConverter.GetBytes(5000000000UL)),
            (@"Software\Policies\Sample", "Blob", 3, Enumerable.Range(0, 40).Select(i => (byte)i).ToArray())));

        Assert.Null(file.Error);
        Assert.False(file.Truncated);
        Assert.Equal(6, file.TotalEntries);
        Assert.All(file.Entries, e => Assert.Equal(RegistryPolAction.Set, e.Action));
        Assert.Equal(new[] { "REG_SZ", "REG_EXPAND_SZ", "REG_MULTI_SZ", "REG_DWORD", "REG_QWORD", "REG_BINARY" }, file.Entries.Select(e => e.Type).ToArray());
        Assert.Equal("hello", file.Entries[0].Data);
        Assert.Equal("%SystemRoot%\\x", file.Entries[1].Data);
        Assert.Equal("one\ntwo", file.Entries[2].Data);
        Assert.Equal("300 (0x0000012C)", file.Entries[3].Data);
        Assert.Equal("5000000000 (0x000000012A05F200)", file.Entries[4].Data);
        Assert.StartsWith("00 01 02 03", file.Entries[5].Data);
        Assert.True(file.Entries[5].DataTruncated);
        Assert.Equal(40, file.Entries[5].DataSize);
        Assert.Equal(RegistryPol.BinaryPreviewBytes * 3 - 1, file.Entries[5].Data.Length);
    }

    [Fact]
    public void The_deletion_directives_are_recognised_as_deletions()
    {
        var file = RegistryPol.Parse(Pol(
            (@"Software\Policies\Sample", "**del.OldValue", 1, Sz(" ")),
            (@"Software\Policies\Sample", "**delvals.", 1, Sz(" ")),
            (@"Software\Policies\Sample", "**DeleteValues", 1, Sz("a;b")),
            (@"Software\Policies\Sample", "**DeleteKeys", 1, Sz("Sub1;Sub2")),
            (@"Software\Policies\Sample", "**soft.Gentle", 4, BitConverter.GetBytes(1u)),
            (@"Software\Policies\Sample", "**SecureKey", 4, BitConverter.GetBytes(1u)),
            (@"Software\Policies\Sample", "**Unheard", 1, Sz("x"))));

        Assert.Null(file.Error);
        Assert.Equal(new[]
        {
            RegistryPolAction.DeleteValue, RegistryPolAction.DeleteAllValues, RegistryPolAction.DeleteValues, RegistryPolAction.DeleteKeys,
            RegistryPolAction.SetIfAbsent, RegistryPolAction.SecureKey, RegistryPolAction.Other
        }, file.Entries.Select(e => e.Action).ToArray());
        Assert.Equal("OldValue", file.Entries[0].ValueName);
        Assert.Equal(string.Empty, file.Entries[1].ValueName);
        Assert.Equal("Gentle", file.Entries[4].ValueName);
        Assert.Equal("**Unheard", file.Entries[6].ValueName);   // an instruction this product does not know keeps its own name
    }

    [Fact]
    public void A_file_with_only_its_header_has_no_entries_and_no_error()
    {
        var file = RegistryPol.Parse(Pol());
        Assert.Null(file.Error);
        Assert.Empty(file.Entries);
    }

    [Fact]
    public void A_bad_header_fails_closed_with_the_reason()
    {
        Assert.Contains("empty", RegistryPol.Parse(Array.Empty<byte>()).Error);
        Assert.Contains("empty", RegistryPol.Parse(null).Error);
        Assert.Contains("not a registry policy file", RegistryPol.Parse(Encoding.ASCII.GetBytes("[General]\r\nVersion=1\r\n")).Error);
        Assert.Contains("not a registry policy file", RegistryPol.Parse(new byte[] { 0x50, 0x52, 0x65 }).Error);
        var wrongVersion = Pol();
        wrongVersion[4] = 2;
        var refused = RegistryPol.Parse(wrongVersion);
        Assert.Contains("version this product does not read (2)", refused.Error);
        Assert.Empty(refused.Entries);
    }

    [Fact]
    public void A_file_cut_short_at_any_byte_fails_closed_and_keeps_nothing()
    {
        var whole = Pol(
            (@"Software\Policies\Sample", "First", 4, BitConverter.GetBytes(1u)),
            (@"Software\Policies\Sample", "Second", 1, Sz("value")));
        Assert.Equal(2, RegistryPol.Parse(whole).Entries.Count);

        var firstEnd = Pol((@"Software\Policies\Sample", "First", 4, BitConverter.GetBytes(1u))).Length;
        for (var length = 9; length < whole.Length; length++)
        {
            if (length == firstEnd) continue;   // exactly one whole entry is a whole file
            var cut = RegistryPol.Parse(whole[..length]);
            Assert.True(cut.Error is not null, $"a file cut at byte {length} was read as whole");
            Assert.Empty(cut.Entries);
            Assert.Equal(0, cut.TotalEntries);
        }
    }

    [Fact]
    public void An_entry_that_claims_more_data_than_the_file_holds_or_than_the_cap_is_refused()
    {
        var file = Pol((@"Software\Policies\Sample", "Value", 3, new byte[8]));
        // The size field sits 14 bytes before the end: ';' size ';' data(8) ']'  →  2 + 8 + 2 from the end, after the 4 size bytes and its ';'.
        var sizeAt = file.Length - 2 - 8 - 2 - 4;
        BitConverter.GetBytes(64u).CopyTo(file, sizeAt);
        Assert.Contains("runs past the end of the file", RegistryPol.Parse(file).Error);
        BitConverter.GetBytes((uint)RegistryPol.MaxDataBytes + 1).CopyTo(file, sizeAt);
        Assert.Contains("claims more data than this product reads", RegistryPol.Parse(file).Error);
    }

    [Fact]
    public void More_entries_than_the_cap_gives_the_first_ones_the_exact_count_and_says_so()
    {
        var entries = Enumerable.Range(0, 7).Select(i => (@"Software\Policies\Sample", "V" + i, 4u, BitConverter.GetBytes((uint)i))).ToArray();
        var file = RegistryPol.Parse(Pol(entries), maxEntries: 3);
        Assert.Null(file.Error);
        Assert.True(file.Truncated);
        Assert.Equal(7, file.TotalEntries);
        Assert.Equal(new[] { "V0", "V1", "V2" }, file.Entries.Select(e => e.ValueName).ToArray());
    }

    [Fact]
    public void A_long_string_is_shown_by_its_start_and_says_so()
    {
        var file = RegistryPol.Parse(Pol((@"Software\Policies\Sample", "Long", 1, Sz(new string('x', RegistryPol.MaxDataTextChars + 50)))));
        Assert.True(file.Entries[0].DataTruncated);
        Assert.Equal(RegistryPol.MaxDataTextChars, file.Entries[0].Data.Length);
    }

    // ── GptTmpl.inf ──────────────────────────────────────────────────────────

    private const string Template =
        "[Unicode]\r\nUnicode=yes\r\n[System Access]\r\nMinimumPasswordAge = 0\r\nMaximumPasswordAge = 365\r\nMinimumPasswordLength = 7\r\nPasswordComplexity = 1\r\n"
        + "PasswordHistorySize = 24\r\nLockoutBadCount = 0\r\nClearTextPassword = 0\r\nSomethingNew = 5\r\n"
        + "[Kerberos Policy]\r\nMaxTicketAge = 10\r\nMaxRenewAge = 7\r\nMaxServiceAge = 600\r\nMaxClockSkew = 5\r\nTicketValidateClient = 1\r\n"
        + "[Event Audit]\r\nAuditSystemEvents = 0\r\nAuditLogonEvents = 1\r\nAuditObjectAccess = 2\r\nAuditPolicyChange = 3\r\n"
        + "[Version]\r\nsignature=\"$CHICAGO$\"\r\nRevision=1\r\n"
        + "[Registry Values]\r\nMACHINE\\System\\CurrentControlSet\\Control\\Lsa\\NoLMHash=4,1\r\n"
        + "[Privilege Rights]\r\nSeBackupPrivilege = *S-1-5-32-549,*S-1-5-32-551,*S-1-5-32-544\r\nSeUnheardOfPrivilege = *S-1-5-21-1-2-3-500\r\nSeDenyServiceLogonRight =\r\n"
        + "[Group Membership]\r\n*S-1-5-32-544__Members = *S-1-5-21-1-2-3-512,helpdesk\r\n*S-1-5-32-544__Memberof =\r\n"
        + "[Service General Setting]\r\n\"Spooler\",4,\"\"\r\n";

    private static byte[] Utf16WithMark(string text) => new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes(text)).ToArray();

    private static GroupPolicySecurityRow RowOf(SecurityTemplateFile file, string section, string key) =>
        file.Sections.Single(s => s.Name == section).Rows.Single(r => r.Key == key);

    [Fact]
    public void A_security_settings_file_reads_its_sections_with_labels_and_meanings()
    {
        var file = SecurityTemplate.Parse(Utf16WithMark(Template));

        Assert.Null(file.Error);
        Assert.False(file.Truncated);
        // The two sections that describe the file itself hold no setting and are left out.
        Assert.Equal(new[] { "System Access", "Kerberos Policy", "Event Audit", "Registry Values", "Privilege Rights", "Group Membership", "Service General Setting" },
            file.Sections.Select(s => s.Name).ToArray());
        Assert.Equal("Password and account lockout", file.Sections[0].Title);

        var length = RowOf(file, "System Access", "MinimumPasswordLength");
        Assert.Equal(("Minimum password length", "7", "7 characters"), (length.Label, length.Value, length.Meaning));
        Assert.Equal("365 days", RowOf(file, "System Access", "MaximumPasswordAge").Meaning);
        Assert.Equal("Enabled", RowOf(file, "System Access", "PasswordComplexity").Meaning);
        Assert.Equal("Disabled", RowOf(file, "System Access", "ClearTextPassword").Meaning);
        Assert.Equal("Accounts are never locked out", RowOf(file, "System Access", "LockoutBadCount").Meaning);
        Assert.Equal("10 hours", RowOf(file, "Kerberos Policy", "MaxTicketAge").Meaning);
        Assert.Equal("600 minutes", RowOf(file, "Kerberos Policy", "MaxServiceAge").Meaning);
        Assert.Equal(new[] { "No auditing", "Success", "Failure", "Success and failure" }, file.Sections[2].Rows.Select(r => r.Meaning).ToArray());

        // A setting the catalog does not hold is shown by its own name, with its value as written.
        var unknown = RowOf(file, "System Access", "SomethingNew");
        Assert.Equal((null, "5", null), (unknown.Label, unknown.Value, unknown.Meaning));

        var option = RowOf(file, "Registry Values", @"MACHINE\System\CurrentControlSet\Control\Lsa\NoLMHash");
        Assert.Equal(("1", "REG_DWORD"), (option.Value, option.Meaning));

        var backup = RowOf(file, "Privilege Rights", "SeBackupPrivilege");
        Assert.Equal("Back up files and directories", backup.Label);
        Assert.Equal(new[] { "Server Operators (S-1-5-32-549)", "Backup Operators (S-1-5-32-551)", "Administrators (S-1-5-32-544)" }, backup.Items.ToArray());
        Assert.Null(RowOf(file, "Privilege Rights", "SeUnheardOfPrivilege").Label);
        Assert.Equal(new[] { "S-1-5-21-1-2-3-500" }, RowOf(file, "Privilege Rights", "SeUnheardOfPrivilege").Items.ToArray());
        Assert.Equal("No one", RowOf(file, "Privilege Rights", "SeDenyServiceLogonRight").Meaning);

        var members = RowOf(file, "Group Membership", "*S-1-5-32-544__Members");
        Assert.Equal("Members of Administrators (S-1-5-32-544)", members.Label);
        Assert.Equal(new[] { "S-1-5-21-1-2-3-512", "helpdesk" }, members.Items.ToArray());
        Assert.Equal("None", RowOf(file, "Group Membership", "*S-1-5-32-544__Memberof").Meaning);

        // A section this product does not know keeps its lines as written and claims no row.
        var services = file.Sections[^1];
        Assert.False(services.Known);
        Assert.Empty(services.Rows);
        Assert.Equal(new[] { "\"Spooler\",4,\"\"" }, services.RawLines.ToArray());
    }

    [Theory]
    [InlineData(-1, "Never expires")]
    [InlineData(0, "Never expires")]
    [InlineData(1, "1 day")]
    [InlineData(42, "42 days")]
    public void The_maximum_password_age_reads_in_days_or_never(int stored, string meaning)
        => Assert.Equal(meaning, SecurityTemplate.Row(SecurityTemplate.SystemAccess, "MaximumPasswordAge", stored.ToString()).Meaning);

    [Fact]
    public void A_lockout_that_lasts_until_unlocked_says_so_and_a_value_out_of_range_claims_no_meaning()
    {
        Assert.Equal("Until an administrator unlocks it", SecurityTemplate.Row(SecurityTemplate.SystemAccess, "LockoutDuration", "-1").Meaning);
        Assert.Equal("30 minutes", SecurityTemplate.Row(SecurityTemplate.SystemAccess, "ResetLockoutCount", "30").Meaning);
        Assert.Null(SecurityTemplate.Row(SecurityTemplate.SystemAccess, "PasswordComplexity", "7").Meaning);
        Assert.Null(SecurityTemplate.Row(SecurityTemplate.EventAudit, "AuditLogonEvents", "9").Meaning);
        Assert.Null(SecurityTemplate.Row(SecurityTemplate.SystemAccess, "MinimumPasswordLength", "many").Meaning);
    }

    [Fact]
    public void The_file_reads_the_same_as_one_byte_per_character()
        => Assert.Equal("7 characters", RowOf(SecurityTemplate.Parse(Encoding.Latin1.GetBytes(Template)), "System Access", "MinimumPasswordLength").Meaning);

    [Fact]
    public void A_file_that_is_not_a_security_settings_file_fails_closed()
    {
        Assert.Contains("empty", SecurityTemplate.Parse(Array.Empty<byte>()).Error);
        Assert.Contains("line before its first section", SecurityTemplate.Parse(Encoding.ASCII.GetBytes("MinimumPasswordLength = 0\r\n[System Access]\r\n")).Error);
        Assert.Contains("no section", SecurityTemplate.Parse(Encoding.ASCII.GetBytes("\r\n; only a comment\r\n")).Error);
        // A registry policy file handed in as one is not read as settings.
        var wrong = SecurityTemplate.Parse(Pol((@"Software\Policies\Sample", "Name", 1, Sz("hello"))));
        Assert.NotNull(wrong.Error);
        Assert.Empty(wrong.Sections);
    }

    [Fact]
    public void More_rows_than_the_cap_gives_the_first_ones_and_says_so()
    {
        var file = SecurityTemplate.Parse("[System Access]\r\nA = 1\r\nB = 2\r\nC = 3\r\n", maxRows: 2);
        Assert.True(file.Truncated);
        Assert.Equal(new[] { "A", "B" }, file.Sections[0].Rows.Select(r => r.Key).ToArray());
    }

    // ── The path rule ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(@"\\example.test\SysVol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}")]
    [InlineData(@"\\EXAMPLE.TEST\sysvol\EXAMPLE.test\policies\{31b2f340-016d-11d2-945f-00c04fb984f9}")]
    [InlineData(@"\\10.0.0.5\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}")]   // the host the connection itself talks to
    [InlineData(@"\\DC01.example.test\SYSVOL\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}")]   // the connection's host by name
    public void The_policys_own_folder_on_its_domains_share_is_accepted(string path)
    {
        Assert.True(GroupPolicyPath.TryAccept(path, PolicyDn, new[] { "10.0.0.5", " dc01.example.test " }, out var root, out var reason), reason);
        Assert.Equal(path, root);
        Assert.Equal(string.Empty, reason);
    }

    [Fact]
    public void The_domains_own_name_is_accepted_with_no_connection_host_at_all()
    {
        Assert.True(GroupPolicyPath.TryAccept(Root, PolicyDn, null, out var root, out _));
        Assert.Equal(Root, root);
        Assert.True(GroupPolicyPath.TryAccept(Root, PolicyDn, new string?[] { null, " " }, out _, out _));
    }

    [Theory]
    [InlineData("dc01.example.test")]         // a computer of the domain that is not the connection's host
    [InlineData("anything.example.test")]     // a DNS name someone registered under the domain
    [InlineData("deep.sub.example.test")]
    [InlineData("example.test.elsewhere.invalid")]
    [InlineData("10.0.0.6")]
    public void A_host_under_the_domain_that_is_not_the_connections_own_host_is_refused(string host)
    {
        var path = @"\\" + host + @"\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}";
        Assert.False(GroupPolicyPath.TryAccept(path, PolicyDn, new[] { "10.0.0.5", "dc02.example.test" }, out var root, out var reason));
        Assert.Contains("outside the policy's domain", reason);
        Assert.Equal(string.Empty, root);
        // With no connection host known, only the domain's own name passes.
        Assert.False(GroupPolicyPath.TryAccept(path, PolicyDn, null, out _, out var bare));
        Assert.Contains("outside the policy's domain", bare);
    }

    [Theory]
    [InlineData(null, "names no folder")]
    [InlineData("", "names no folder")]
    [InlineData("   ", "names no folder")]
    [InlineData(@"C:\Windows\SYSVOL\domain\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "not a network path")]
    [InlineData(@"\example.test\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "not a network path")]
    [InlineData(@"//example.test/sysvol/example.test/Policies/{31B2F340-016D-11D2-945F-00C04FB984F9}", "not a network path")]
    [InlineData(@"\\\example.test\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "not a network path")]
    [InlineData(@"\\?\UNC\example.test\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "characters a policy folder never has")]
    [InlineData(@"\\example.test\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}:stream", "characters a policy folder never has")]
    [InlineData(@"\\example.test\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}\..\{6AC1786C-016F-11D2-945F-00C04FB984F9}", "not a plain path")]
    [InlineData(@"\\example.test\sysvol\example.test\Policies\..\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "not a plain path")]
    [InlineData(@"\\example.test\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}\", "not a plain path")]
    [InlineData(@"\\example.test\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}\Machine", "not the policy's own folder")]
    [InlineData(@"\\example.test\sysvol\example.test\Policies", "not the policy's own folder")]
    [InlineData(@"\\example.test\netlogon\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "not in the domain's policies share")]
    [InlineData(@"\\example.test\c$\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "not in the domain's policies share")]
    [InlineData(@"\\example.test\sysvol\example.test\Scripts\{31B2F340-016D-11D2-945F-00C04FB984F9}", "not in the domain's policies share")]
    [InlineData(@"\\example.test\sysvol\other.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "another domain")]
    [InlineData(@"\\elsewhere.invalid\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "outside the policy's domain")]
    [InlineData(@"\\notexample.test\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "outside the policy's domain")]
    [InlineData(@"\\FILESERVER\sysvol\example.test\Policies\{31B2F340-016D-11D2-945F-00C04FB984F9}", "outside the policy's domain")]
    [InlineData(@"\\example.test\sysvol\example.test\Policies\{6AC1786C-016F-11D2-945F-00C04FB984F9}", "not named by the policy's own identifier")]
    [InlineData(@"\\example.test\sysvol\example.test\Policies\31B2F340-016D-11D2-945F-00C04FB984F9", "not named by the policy's own identifier")]
    [InlineData(@"\\example.test\sysvol\example.test\Policies\Default", "not named by the policy's own identifier")]
    public void Any_other_path_is_refused_with_its_reason_and_gives_no_root(string? path, string reasonFragment)
    {
        Assert.False(GroupPolicyPath.TryAccept(path, PolicyDn, new[] { "10.0.0.5" }, out var root, out var reason));
        Assert.Contains(reasonFragment, reason);
        Assert.Equal(string.Empty, root);
    }

    [Theory]
    [InlineData("CN=Some Group,OU=Groups,DC=example,DC=test")]
    [InlineData("CN={31B2F340-016D-11D2-945F-00C04FB984F9},OU=Elsewhere,DC=example,DC=test")]
    [InlineData("CN={31B2F340-016D-11D2-945F-00C04FB984F9},CN=Policies,CN=System")]
    [InlineData("CN=Default,CN=Policies,CN=System,DC=example,DC=test")]
    [InlineData("")]
    [InlineData(null)]
    public void An_object_that_is_not_a_policy_in_the_Policies_container_has_no_folder_to_read(string? dn)
    {
        Assert.False(GroupPolicyPath.TryAccept(Root, dn, null, out var root, out var reason));
        Assert.Contains("not a policy in the domain's Policies container", reason);
        Assert.Equal(string.Empty, root);
    }

    // ── The folder walk, over a fake ─────────────────────────────────────────

    internal sealed class FakeFiles : IGroupPolicyFileAccess
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _links = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Unreadable { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> LinkFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool RootIsLink { get; set; }
        public bool RootMissing { get; set; }
        /// <summary>How many entries the walk actually pulled from a listing: a lazy listing is not drained past the cap.</summary>
        public int EntriesProduced { get; private set; }
        /// <summary>Blocks every listing until released: a share that accepts the connection and then stalls.</summary>
        public ManualResetEventSlim? Stall { get; set; }

        /// <summary>The share refuses the service's own identity and accepts the stored sign-in: every touch as the first identity is access denied.</summary>
        public bool RefuseFirstIdentity { get; set; }
        /// <summary>The share refuses everyone.</summary>
        public bool RefuseEveryIdentity { get; set; }
        public bool SecondIdentity { get; private set; }
        public int SecondIdentityRuns { get; private set; }
        public List<string> Described { get; } = new();
        /// <summary>Cancels this source when the walk asks for its N-th listing: a deadline that passes mid-walk.</summary>
        public (CancellationTokenSource Source, int AtListing)? CancelAt { get; set; }

        /// <summary>How deep the caller is inside <see cref="Run"/> right now: above zero while work runs under the file access's sign-in.</summary>
        public int InsideRun { get; private set; }
        /// <summary>How often the share was touched with no <see cref="Run"/> around it.</summary>
        public int TouchesOutsideRun { get; private set; }

        private void Touch()
        {
            if (InsideRun == 0) TouchesOutsideRun++;
            if (RefuseEveryIdentity || (RefuseFirstIdentity && !SecondIdentity)) throw new UnauthorizedAccessException("Access to the path is denied.");
        }

        public GroupPolicyFolderEntry? Describe(string path)
        {
            Described.Add(path);
            Touch();
            return RootMissing ? null : new GroupPolicyFolderEntry(Path.GetFileName(path), true, RootIsLink && path == Root, 0);
        }
        public List<string> Listed { get; } = new();
        public List<string> Opened { get; } = new();
        public bool RefuseRoot { get; set; }

        public FakeFiles File(string relative, byte[] content) { _files[Root + @"\" + relative] = content; return this; }
        public FakeFiles Link(string relative) { _links.Add(Root + @"\" + relative); return this; }
        /// <summary>A file outside the policy's folder: the walk must never reach it.</summary>
        public FakeFiles Outside(string path, byte[] content) { _files[path] = content; return this; }

        // The real retry decision (WindowsGroupPolicyFileAccess.RunWithFallback); only the Windows sign-in itself is stood in for.
        public T Run<T>(Conduit.Connectors.ActiveDirectory.AdLogonCredential? credential, Func<T> work)
        {
            InsideRun++;
            try
            {
                return WindowsGroupPolicyFileAccess.RunWithFallback(credential, work, (_, again) =>
                {
                    SecondIdentityRuns++;
                    SecondIdentity = true;
                    try { return again(); }
                    finally { SecondIdentity = false; }
                });
            }
            finally { InsideRun--; }
        }

        public IEnumerable<GroupPolicyFolderEntry> List(string directory)
        {
            foreach (var entry in ListAll(directory))
            {
                EntriesProduced++;
                yield return entry;
            }
        }

        private List<GroupPolicyFolderEntry> ListAll(string directory)
        {
            Stall?.Wait();
            Touch();
            Listed.Add(directory);
            if (CancelAt is { } cancel && Listed.Count == cancel.AtListing) cancel.Source.Cancel();
            if (RefuseRoot && directory == Root) throw new UnauthorizedAccessException("refused");
            if (Unreadable.Contains(directory)) throw new IOException("no");
            var prefix = directory + @"\";
            var entries = new Dictionary<string, GroupPolicyFolderEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in _files.Keys.Concat(_links).Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                var rest = path[prefix.Length..];
                var slash = rest.IndexOf('\\');
                var name = slash < 0 ? rest : rest[..slash];
                var full = prefix + name;
                entries[name] = _links.Contains(full) ? new GroupPolicyFolderEntry(name, true, true, 0)
                    : slash < 0 ? new GroupPolicyFolderEntry(name, false, false, _files[path].Length)
                    : new GroupPolicyFolderEntry(name, true, false, 0);
            }
            return entries.Values.ToList();
        }

        public GroupPolicyFileContent Read(string path, int maxBytes)
        {
            Opened.Add(path);
            if (Unreadable.Contains(path)) throw new UnauthorizedAccessException("no");
            // What the open handle turns out to be, whatever the listing said a moment before.
            if (LinkFiles.Contains(path)) return new GroupPolicyFileContent(null, 0, WindowsGroupPolicyFileAccess.LinkRefusal);
            var content = _files[path];
            return content.Length > maxBytes ? new GroupPolicyFileContent(null, content.Length) : new GroupPolicyFileContent(content, content.Length);
        }

        /// <summary>Every path read through for a record, in order, with the most bytes that read was allowed to hold.</summary>
        public List<(string Path, int KeepBytes)> Digested { get; } = new();

        // The real read-through (GroupPolicyFileDigest.FromStream) over the fake's bytes; only the open is stood in for.
        public GroupPolicyFileDigest Digest(string path, int keepBytes, long hashBytes)
        {
            Digested.Add((path, keepBytes));
            Touch();
            if (Unreadable.Contains(path)) throw new UnauthorizedAccessException("no");
            if (LinkFiles.Contains(path)) return new GroupPolicyFileDigest(0, null, null, WindowsGroupPolicyFileAccess.LinkRefusal);
            using var stream = new MemoryStream(_files[path], writable: false);
            return GroupPolicyFileDigest.FromStream(stream, keepBytes, hashBytes);
        }
    }

    private static FakeFiles WholePolicy() => new FakeFiles()
        .File("GPT.INI", Encoding.ASCII.GetBytes("[General]\r\nVersion=786447\r\n"))
        .File(@"MACHINE\Registry.pol", Pol((@"Software\Policies\Sample", "Machine", 4, BitConverter.GetBytes(1u))))
        .File(@"USER\Registry.pol", Pol((@"Software\Policies\Sample", "User", 1, Sz("u")), (@"Software\Policies\Sample", "**del.Gone", 1, Sz(" "))))
        .File(@"MACHINE\Microsoft\Windows NT\SecEdit\GptTmpl.inf", Utf16WithMark(Template))
        .File(@"USER\Preferences\InternetSettings\InternetSettings.xml", new byte[1234])
        .File(@"MACHINE\Scripts\Startup\start.cmd", new byte[10]);

    [Fact]
    public void A_whole_policy_reads_into_its_parts_and_lists_what_it_does_not_interpret()
    {
        var files = WholePolicy();
        var settings = GroupPolicyFolderReader.Read(files, Root);

        Assert.Empty(settings.Errors);
        Assert.False(settings.Truncated);
        Assert.Equal(786447, settings.FileVersion);
        Assert.True(settings.Computer.HasRegistryFile);
        Assert.Equal("Machine", settings.Computer.Registry.Single().ValueName);
        Assert.Equal(2, settings.User.RegistryCount);
        Assert.Equal(RegistryPolAction.DeleteValue, settings.User.Registry[1].Action);
        Assert.Equal(7, settings.SecuritySections.Count);
        Assert.Equal(new[] { (@"MACHINE\Scripts\Startup\start.cmd", 10L), (@"USER\Preferences\InternetSettings\InternetSettings.xml", 1234L) },
            settings.OtherContent.Select(f => (f.RelativePath, f.Size)).OrderBy(f => f.RelativePath).ToArray());
        Assert.Equal(2, settings.OtherContentCount);
        Assert.Single(settings.OtherContentOf("User"));
        Assert.Single(settings.OtherContentOf("Machine"));

        // Only the four files this product interprets are opened; every path listed or opened is the root or below it.
        Assert.Equal(4, files.Opened.Count);
        Assert.All(files.Listed.Concat(files.Opened), p => Assert.True(p == Root || p.StartsWith(Root + @"\", StringComparison.Ordinal), p));
        Assert.DoesNotContain(files.Listed.Concat(files.Opened), p => p.Contains(".."));
    }

    [Fact]
    public void One_unreadable_or_damaged_file_costs_its_own_part_and_the_rest_stand()
    {
        var files = WholePolicy().File(@"USER\Registry.pol", Encoding.ASCII.GetBytes("not a policy file"));
        files.Unreadable.Add(Root + @"\MACHINE\Microsoft\Windows NT\SecEdit\GptTmpl.inf");
        var settings = GroupPolicyFolderReader.Read(files, Root);

        Assert.Equal(2, settings.Errors.Count);
        Assert.Contains(settings.Errors, e => e.Part == @"USER\Registry.pol" && e.Message.Contains("not a registry policy file"));
        Assert.Contains(settings.Errors, e => e.Part == @"MACHINE\Microsoft\Windows NT\SecEdit\GptTmpl.inf" && e.Message == "The file could not be opened.");
        Assert.True(settings.User.HasRegistryFile);
        Assert.Empty(settings.User.Registry);
        Assert.Empty(settings.SecuritySections);
        Assert.Single(settings.Computer.Registry);
        Assert.Equal(786447, settings.FileVersion);
    }

    [Fact]
    public void A_link_is_reported_and_never_followed()
    {
        var files = WholePolicy().Link(@"MACHINE\Elsewhere").Outside(Root + @"\MACHINE\Elsewhere\secret.txt", new byte[5]);
        var settings = GroupPolicyFolderReader.Read(files, Root);

        Assert.Contains(settings.Errors, e => e.Part == @"MACHINE\Elsewhere" && e.Message.Contains("links are not followed"));
        Assert.DoesNotContain(Root + @"\MACHINE\Elsewhere", files.Listed);
        Assert.DoesNotContain(settings.OtherContent, f => f.RelativePath.Contains("secret"));
    }

    [Fact]
    public void The_caps_hold_and_a_cap_that_was_hit_is_said()
    {
        // File count.
        var many = new FakeFiles().File("GPT.INI", Encoding.ASCII.GetBytes("[General]\r\nVersion=1\r\n"));
        for (var i = 0; i < 12; i++) many.File(@"Machine\Scripts\f" + i.ToString("00") + ".txt", new byte[1]);
        var counted = GroupPolicyFolderReader.Read(many, Root, new GroupPolicyReadLimits(MaxFiles: 5));
        Assert.True(counted.Truncated);
        Assert.True(counted.OtherContentTruncated);
        Assert.Equal(4, counted.OtherContent.Count);
        Assert.Contains(counted.Errors, e => e.Part == "Folder" && e.Message.Contains("more than 5 files"));

        // Depth.
        var deep = new FakeFiles().File("GPT.INI", Encoding.ASCII.GetBytes("[General]\r\nVersion=1\r\n")).File(@"a\b\c\d\deep.txt", new byte[1]).File(@"a\shallow.txt", new byte[1]);
        var bounded = GroupPolicyFolderReader.Read(deep, Root, new GroupPolicyReadLimits(MaxDepth: 2));
        Assert.True(bounded.Truncated);
        Assert.Equal(new[] { @"a\shallow.txt" }, bounded.OtherContent.Select(f => f.RelativePath).ToArray());
        Assert.Contains(bounded.Errors, e => e.Part == @"a\b\c" && e.Message.Contains("deeper than this product reads"));
        Assert.DoesNotContain(Root + @"\a\b\c", deep.Listed);

        // File size: a file over its cap is not read and says so with both sizes.
        var big = WholePolicy();
        var sized = GroupPolicyFolderReader.Read(big, Root, new GroupPolicyReadLimits(MaxRegistryPolBytes: 16));
        Assert.True(sized.Truncated);
        Assert.Empty(sized.Computer.Registry);
        Assert.Contains(sized.Errors, e => e.Part == @"MACHINE\Registry.pol" && e.Message.Contains("larger than the 16 bytes this product reads"));
        Assert.NotEmpty(sized.SecuritySections);
    }

    [Fact]
    public void A_folder_without_its_version_file_says_so_and_a_folder_that_will_not_list_is_the_callers_to_retry()
    {
        var settings = GroupPolicyFolderReader.Read(new FakeFiles().File(@"Machine\Registry.pol", Pol()), Root);
        Assert.Null(settings.FileVersion);
        Assert.Contains(settings.Errors, e => e.Part == "GPT.INI" && e.Message == "The folder has no version file.");

        Assert.Throws<UnauthorizedAccessException>(() => GroupPolicyFolderReader.Read(new FakeFiles { RefuseRoot = true }, Root));
    }

    [Fact]
    public void A_root_that_is_a_link_or_is_not_there_is_refused_before_anything_inside_is_listed()
    {
        var linked = WholePolicy();
        linked.RootIsLink = true;
        var refused = Assert.Throws<GroupPolicyReadRefusedException>(() => GroupPolicyFolderReader.Read(linked, Root));
        Assert.Equal("The policy's folder is a link to another place, so it is not read.", refused.Message);
        Assert.Empty(linked.Listed);
        Assert.Empty(linked.Opened);

        var missing = WholePolicy();
        missing.RootMissing = true;
        Assert.Equal("The policy's folder was not found on the domain's policies share.",
            Assert.Throws<GroupPolicyReadRefusedException>(() => GroupPolicyFolderReader.Read(missing, Root)).Message);
        Assert.Empty(missing.Listed);

        // The refusal is not one of the answers that earns a second try as another identity.
        Assert.False(WindowsGroupPolicyFileAccess.IsAccessRefused(refused));
    }

    [Fact]
    public void A_file_that_turns_out_to_be_a_link_when_opened_is_refused_on_that_handle_and_the_rest_stand()
    {
        var files = WholePolicy();
        files.LinkFiles.Add(Root + @"\MACHINE\Registry.pol");   // listed as an ordinary file, swapped before the open
        var settings = GroupPolicyFolderReader.Read(files, Root);

        Assert.Contains(settings.Errors, e => e.Part == @"MACHINE\Registry.pol" && e.Message == "This is a link to another place; links are not followed.");
        Assert.Empty(settings.Computer.Registry);
        Assert.Equal(2, settings.User.RegistryCount);
        Assert.NotEmpty(settings.SecuritySections);
    }

    [Fact]
    public void The_folder_count_and_the_entries_of_one_folder_are_capped_and_a_listing_is_not_drained_past_its_cap()
    {
        // Folders: the root and three more are visited, the rest are not listed at all.
        var wide = new FakeFiles().File("GPT.INI", Encoding.ASCII.GetBytes("[General]\r\nVersion=1\r\n"));
        for (var i = 0; i < 10; i++) wide.File(@"d" + i.ToString("00") + @"\f.txt", new byte[1]);
        var folders = GroupPolicyFolderReader.Read(wide, Root, new GroupPolicyReadLimits(MaxDirectories: 4));
        Assert.True(folders.Truncated);
        Assert.True(folders.OtherContentTruncated);
        Assert.Equal(4, wide.Listed.Count);
        Assert.Equal(new[] { @"d00\f.txt", @"d01\f.txt", @"d02\f.txt" }, folders.OtherContent.Select(f => f.RelativePath).ToArray());
        Assert.Contains(folders.Errors, e => e.Part == "Folder" && e.Message.Contains("more than 4 folders"));

        // Entries of one folder: the listing stops at the cap; it is not read to its end first.
        var crowded = new FakeFiles().File("GPT.INI", Encoding.ASCII.GetBytes("[General]\r\nVersion=1\r\n"));
        for (var i = 0; i < 500; i++) crowded.File(@"Machine\Scripts\f" + i.ToString("000") + ".txt", new byte[1]);
        var capped = GroupPolicyFolderReader.Read(crowded, Root, new GroupPolicyReadLimits(MaxEntriesPerDirectory: 20));
        Assert.True(capped.Truncated);
        Assert.True(capped.OtherContentTruncated);
        Assert.Equal(20, capped.OtherContent.Count);
        Assert.Contains(capped.Errors, e => e.Part == @"Machine\Scripts" && e.Message.Contains("more than 20 entries"));
        // Root (2 entries) + Machine (1) + Scripts (20 kept, the 21st seen and no more): never the 500.
        Assert.InRange(crowded.EntriesProduced, 1, 2 + 1 + 21);
    }

    [Fact]
    public void A_section_this_product_does_not_know_is_kept_by_its_first_lines_only_and_long_lines_are_cut()
    {
        var text = new StringBuilder("[System Access]\r\nMinimumPasswordLength = 7\r\n[Something Else]\r\n");
        text.Append(new string('s', 5000)).Append("\r\n");
        for (var i = 0; i < 300; i++) text.Append("line ").Append(i).Append("\r\n");
        var file = SecurityTemplate.Parse(text.ToString());

        Assert.Null(file.Error);
        Assert.True(file.Truncated);
        var unknown = file.Sections.Single(s => !s.Known);
        Assert.True(unknown.RawLinesTruncated);
        Assert.Equal(SecurityTemplate.MaxRawLinesPerSection, unknown.RawLines.Count);
        Assert.Equal(SecurityTemplate.MaxRawLineChars + SecurityTemplate.CutMark.Length, unknown.RawLines[0].Length);
        Assert.EndsWith(SecurityTemplate.CutMark, unknown.RawLines[0]);
        Assert.Equal("line 0", unknown.RawLines[1]);
        Assert.All(unknown.RawLines, l => Assert.True(l.Length <= SecurityTemplate.MaxRawLineChars + SecurityTemplate.CutMark.Length));
        // The whole echo is bounded, whatever the file held.
        Assert.True(unknown.RawLines.Sum(l => l.Length) <= SecurityTemplate.MaxRawLinesPerSection * (SecurityTemplate.MaxRawLineChars + SecurityTemplate.CutMark.Length));
        // The section this product knows is untouched by it.
        Assert.Equal("7 characters", RowOf(file, "System Access", "MinimumPasswordLength").Meaning);
        Assert.False(file.Sections.Single(s => s.Known).RawLinesTruncated);

        // A short unknown section is kept whole and says nothing was cut.
        var small = SecurityTemplate.Parse("[Something Else]\r\none\r\ntwo\r\n");
        Assert.False(small.Truncated);
        Assert.False(small.Sections.Single().RawLinesTruncated);
        Assert.Equal(new[] { "one", "two" }, small.Sections.Single().RawLines.ToArray());
    }

    private static readonly AdLogonCredential Stored = new("EXAMPLE\\reader", "the-secret-value");

    [Fact]
    public void A_root_the_service_is_refused_at_is_read_again_as_the_stored_sign_in_and_not_called_missing()
    {
        var files = WholePolicy();
        files.RefuseFirstIdentity = true;

        var settings = files.Run(Stored, () => GroupPolicyFolderReader.Read(files, Root));

        // The refusal left Describe as an access refusal, so the whole read ran once more as the second identity.
        Assert.Equal(1, files.SecondIdentityRuns);
        Assert.Equal(new[] { Root, Root }, files.Described.ToArray());
        Assert.Equal(786447, settings.FileVersion);
        Assert.Single(settings.Computer.Registry);
        Assert.Empty(settings.Errors);
    }

    [Fact]
    public void Without_a_stored_sign_in_or_when_both_identities_are_refused_the_refusal_stands_as_an_access_refusal()
    {
        var noCredential = WholePolicy();
        noCredential.RefuseFirstIdentity = true;
        Assert.Throws<UnauthorizedAccessException>(() => noCredential.Run<GroupPolicySettings>(null, () => GroupPolicyFolderReader.Read(noCredential, Root)));
        Assert.Equal(0, noCredential.SecondIdentityRuns);

        var both = WholePolicy();
        both.RefuseEveryIdentity = true;
        Assert.Throws<UnauthorizedAccessException>(() => both.Run(Stored, () => GroupPolicyFolderReader.Read(both, Root)));
        Assert.Equal(1, both.SecondIdentityRuns);   // tried once more, never a third time
        Assert.Empty(both.Listed);

        // A folder that is simply not there is not an access refusal: no second identity is tried for it.
        var missing = WholePolicy();
        missing.RootMissing = true;
        var refused = Assert.Throws<GroupPolicyReadRefusedException>(() => missing.Run(Stored, () => GroupPolicyFolderReader.Read(missing, Root)));
        Assert.Equal("The policy's folder was not found on the domain's policies share.", refused.Message);
        Assert.Equal(0, missing.SecondIdentityRuns);
    }

    [Fact]
    public void The_real_describe_says_nothing_is_there_only_when_nothing_is_there()
    {
        var real = new WindowsGroupPolicyFileAccess();
        var folder = Directory.CreateTempSubdirectory("policy-describe-");
        try
        {
            var file = Path.Combine(folder.FullName, "GPT.INI");
            File.WriteAllText(file, "[General]\r\nVersion=1\r\n");

            var asFolder = real.Describe(folder.FullName)!;
            Assert.True(asFolder.IsDirectory);
            Assert.False(asFolder.IsLink);
            Assert.False(real.Describe(file)!.IsDirectory);
            // Not found, by either shape of it, is null: the walk then answers with the plain "not found" refusal.
            Assert.Null(real.Describe(Path.Combine(folder.FullName, "absent")));
            Assert.Null(real.Describe(Path.Combine(folder.FullName, "absent", "deeper")));

            // And the real walk over a real folder reads it, on the one handle.
            var settings = GroupPolicyFolderReader.Read(real, folder.FullName);
            Assert.Equal(1, settings.FileVersion);
            Assert.Equal("The policy's folder was not found on the domain's policies share.",
                Assert.Throws<GroupPolicyReadRefusedException>(() => GroupPolicyFolderReader.Read(real, Path.Combine(folder.FullName, "absent"))).Message);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_cancelled_walk_stops_at_the_next_listing_entry_or_file()
    {
        // Already cancelled: nothing is touched.
        using var before = new CancellationTokenSource();
        before.Cancel();
        var untouched = WholePolicy();
        Assert.Throws<OperationCanceledException>(() => GroupPolicyFolderReader.Read(untouched, Root, null, before.Token));
        Assert.Empty(untouched.Described);
        Assert.Empty(untouched.Listed);

        // Cancelled while the second folder is being listed: no further folder is listed and no file is opened.
        using var during = new CancellationTokenSource();
        var files = WholePolicy();
        files.CancelAt = (during, 2);
        Assert.Throws<OperationCanceledException>(() => GroupPolicyFolderReader.Read(files, Root, null, during.Token));
        Assert.Equal(2, files.Listed.Count);
        Assert.Empty(files.Opened);

        // Cancelled on the last listing: the files that were found are still not opened.
        using var late = new CancellationTokenSource();
        var listedAll = new FakeFiles().File("GPT.INI", Encoding.ASCII.GetBytes("[General]\r\nVersion=1\r\n")).File("other.txt", new byte[1]);
        listedAll.CancelAt = (late, 1);
        Assert.Throws<OperationCanceledException>(() => GroupPolicyFolderReader.Read(listedAll, Root, null, late.Token));
        Assert.Empty(listedAll.Opened);
    }

    private static async Task UntilFreeAsync(GroupPolicyReadGate gate)
    {
        for (var i = 0; i < 500 && gate.IsHeld; i++) await Task.Delay(10);
        Assert.False(gate.IsHeld, "the gate did not open after the read returned");
    }

    [Fact]
    public async Task While_a_read_is_still_running_a_new_one_is_refused_and_one_is_admitted_after_it_returns()
    {
        var gate = new GroupPolicyReadGate();
        var held = WholePolicy();
        using var stall = new ManualResetEventSlim(false);
        held.Stall = stall;

        // A read given up at its deadline is still running: the gate stays held.
        await Assert.ThrowsAsync<TimeoutException>(() => AdAgentGroupPolicyExecutor.ReadWithinAsync(held, null, Root, TimeSpan.FromMilliseconds(150), CancellationToken.None, gate));
        Assert.True(gate.IsHeld);

        var second = WholePolicy();
        var refused = await Assert.ThrowsAsync<GroupPolicyReadRefusedException>(() => AdAgentGroupPolicyExecutor.ReadWithinAsync(second, null, Root, TimeSpan.FromSeconds(30), CancellationToken.None, gate));
        Assert.Equal("The job server is still finishing an earlier read of a policy. Try again in a moment.", refused.Message);
        Assert.Empty(second.Described);   // the refused read touched nothing
        Assert.Empty(second.Listed);

        // The share lets go: the abandoned read meets its cancelled deadline at once, returns, and the gate opens.
        stall.Set();
        await UntilFreeAsync(gate);
        Assert.Single(held.Listed);       // it stopped at the next listing; it did not finish the walk
        Assert.Empty(held.Opened);

        var third = await AdAgentGroupPolicyExecutor.ReadWithinAsync(WholePolicy(), null, Root, TimeSpan.FromSeconds(30), CancellationToken.None, gate);
        Assert.Equal(786447, third.FileVersion);
        await UntilFreeAsync(gate);

        // A read that fails outright frees the gate too.
        var broken = WholePolicy();
        broken.RootIsLink = true;
        await Assert.ThrowsAsync<GroupPolicyReadRefusedException>(() => AdAgentGroupPolicyExecutor.ReadWithinAsync(broken, null, Root, TimeSpan.FromSeconds(30), CancellationToken.None, gate));
        await UntilFreeAsync(gate);
    }

    [Fact]
    public async Task A_share_that_stalls_gives_the_read_up_at_the_deadline_and_a_quick_one_is_untouched()
    {
        var stalled = WholePolicy();
        using var gate = new ManualResetEventSlim(false);
        stalled.Stall = gate;
        var started = DateTime.UtcNow;
        await Assert.ThrowsAsync<TimeoutException>(() => AdAgentGroupPolicyExecutor.ReadWithinAsync(stalled, null, Root, TimeSpan.FromMilliseconds(200), CancellationToken.None, new GroupPolicyReadGate()));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        gate.Set();   // the abandoned read ends on its own

        var quick = await AdAgentGroupPolicyExecutor.ReadWithinAsync(WholePolicy(), null, Root, TimeSpan.FromSeconds(30), CancellationToken.None, new GroupPolicyReadGate());
        Assert.Equal(786447, quick.FileVersion);
        Assert.Equal("The job server is still finishing an earlier read of a policy. Try again in a moment.", AdAgentGroupPolicyExecutor.BusyText);

        Assert.Equal(TimeSpan.FromSeconds(30), AdAgentGroupPolicyExecutor.FileReadTimeout);
        Assert.Contains("were not read in time", AdAgentGroupPolicyExecutor.FileReadTimeoutText);
    }

    // ── The answer on the wire ───────────────────────────────────────────────

    [Fact]
    public void Oversized_file_names_and_error_texts_are_cut_so_the_answer_fits_and_still_lists_something()
    {
        var settings = new GroupPolicySettings { DisplayName = new string('n', 9000) };
        for (var i = 0; i < 300; i++) settings.OtherContent.Add(new GroupPolicyFile { RelativePath = @"Machine\" + i + "_" + new string('p', 6000), Size = i });
        settings.OtherContentCount = 300;
        for (var i = 0; i < 300; i++) settings.Errors.Add(new GroupPolicyPartError { Part = new string('q', 4000), Message = new string('m', 100000) });
        settings.Computer.Registry.Add(new GroupPolicyRegistryEntry { Key = new string('k', 16000), ValueName = new string('v', 16000), Type = "REG_SZ", Data = "x" });
        settings.Computer.RegistryCount = 1;
        settings.SecuritySections.Add(new GroupPolicySecuritySection { Name = new string('x', 3000), Title = "t", RawLines = { new string('r', 3000) } });

        var json = GroupPolicySettingsJson.Serialize(settings, AdAgentGroupPolicyExecutor.MaxResultBytes);
        Assert.True(Encoding.UTF8.GetByteCount(json) <= AdAgentGroupPolicyExecutor.MaxResultBytes);
        var back = GroupPolicySettingsJson.Deserialize(json)!;

        Assert.True(back.Truncated);
        Assert.Equal(300, back.OtherContentCount);
        // Bounded texts leave room to list entries: a long name is not what empties the lists.
        Assert.NotEmpty(back.OtherContent);
        Assert.NotEmpty(back.Errors);
        Assert.Single(back.Computer.Registry);
        Assert.All(back.OtherContent, f => Assert.True(f.RelativePath.Length <= GroupPolicySettingsJson.MaxTextChars));
        Assert.All(back.Errors, e => Assert.True(e.Part.Length <= GroupPolicySettingsJson.MaxTextChars && e.Message.Length <= GroupPolicySettingsJson.MaxTextChars));
        Assert.True(back.Computer.Registry[0].Key.Length <= GroupPolicySettingsJson.MaxTextChars);
        Assert.True(back.DisplayName!.Length <= GroupPolicySettingsJson.MaxTextChars);
        Assert.True(back.SecuritySections[0].Name.Length <= GroupPolicySettingsJson.MaxTextChars);
        Assert.True(back.SecuritySections[0].RawLines[0].Length <= GroupPolicySettingsJson.MaxTextChars);
    }


    [Fact]
    public void The_answer_round_trips_and_a_version_difference_is_kept()
    {
        var settings = GroupPolicyFolderReader.Read(WholePolicy(), Root);
        settings.DirectoryVersion = 786448;
        settings.DisplayName = "Sample Policy";
        var back = GroupPolicySettingsJson.Deserialize(GroupPolicySettingsJson.Serialize(settings, AdAgentGroupPolicyExecutor.MaxResultBytes));

        Assert.NotNull(back);
        Assert.False(back!.Truncated);
        Assert.True(back.VersionsDisagree);
        Assert.Equal("Sample Policy", back.DisplayName);
        Assert.Equal(settings.User.Registry.Select(e => (e.Key, e.ValueName, e.Action, e.Type, e.Data)), back.User.Registry.Select(e => (e.Key, e.ValueName, e.Action, e.Type, e.Data)));
        Assert.Equal(settings.SecuritySections.SelectMany(s => s.Rows).Select(r => (r.Key, r.Label, r.Meaning)), back.SecuritySections.SelectMany(s => s.Rows).Select(r => (r.Key, r.Label, r.Meaning)));
        Assert.Equal(2, back.OtherContent.Count);
    }

    [Fact]
    public void An_answer_too_large_for_the_wire_is_cut_to_fit_keeps_its_counts_and_says_so()
    {
        var settings = new GroupPolicySettings { DisplayName = "Large" };
        for (var i = 0; i < 4000; i++)
            settings.Computer.Registry.Add(new GroupPolicyRegistryEntry { Key = @"Software\Policies\Sample\Some\Long\Key\Path", ValueName = "Value" + i, Type = "REG_SZ", Data = new string('d', 40) });
        settings.Computer.RegistryCount = 4000;
        for (var i = 0; i < 900; i++) settings.OtherContent.Add(new GroupPolicyFile { RelativePath = @"Machine\Scripts\file" + i + ".txt", Size = i });
        settings.OtherContentCount = 900;

        var json = GroupPolicySettingsJson.Serialize(settings, AdAgentGroupPolicyExecutor.MaxResultBytes);
        Assert.True(Encoding.UTF8.GetByteCount(json) <= AdAgentGroupPolicyExecutor.MaxResultBytes);
        var back = GroupPolicySettingsJson.Deserialize(json)!;
        Assert.True(back.Truncated);
        Assert.True(back.Computer.RegistryTruncated);
        Assert.Equal(4000, back.Computer.RegistryCount);
        Assert.InRange(back.Computer.Registry.Count, 1, 3999);
        Assert.Equal(900, back.OtherContentCount);
        // The wire cap leaves room under IdentityCenter's 64 KB bound on a structured result.
        Assert.True(AdAgentGroupPolicyExecutor.MaxResultBytes < 64 * 1024);
    }

    // ── The executor: the gates that run before any repository or LDAP call ──

    private static AdAgentGroupPolicyExecutor Build(FakeFiles? files = null)
    {
        var dbConfig = new DatabaseConfig { ConnectionString = "Server=(local);Database=__none__;Trusted_Connection=False;Connect Timeout=1;" };
        return new AdAgentGroupPolicyExecutor(Array.Empty<IConnectorAdapter>(), new SinkConnectionCredentialMapRepository(dbConfig), new TenantRepository(dbConfig),
            files ?? new FakeFiles(), NullLogger<AdAgentGroupPolicyExecutor>.Instance);
    }

    private const string GoodGuid = "0f8fad5b-d9cb-469f-a165-70867728950e";

    [Theory]
    [InlineData(null, "empty payload")]
    [InlineData("", "empty payload")]
    [InlineData("{not json", "malformed payload JSON")]
    [InlineData("{\"schemaVersion\":2,\"operation\":\"ReadGroupPolicySettings\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\"}", "unsupported schemaVersion 2")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"ApplyObjectWrite\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\"}", "is not allowed")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"ReadGroupPolicySettings\",\"objectGuid\":\"" + GoodGuid + "\"}", "sourceConnectionName is missing")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"ReadGroupPolicySettings\",\"sourceConnectionName\":\"c\"}", "objectGuid is missing or not a GUID")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"ReadGroupPolicySettings\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"not-a-guid\"}", "objectGuid is missing or not a GUID")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"ReadGroupPolicySettings\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\",\"path\":\"\\\\\\\\elsewhere\\\\share\"}", "never from a request")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"ReadGroupPolicySettings\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\",\"gPCFileSysPath\":\"x\"}", "never from a request")]
    public async Task A_payload_that_is_not_exactly_the_read_is_refused_before_anything_is_touched(string? payload, string reason)
    {
        var files = new FakeFiles();
        var (ok, message, resultJson) = await Build(files).ExecuteAsync(Guid.NewGuid(), payload, CancellationToken.None);

        Assert.False(ok);
        Assert.Contains(reason, message);
        Assert.StartsWith("ReadGroupPolicySettings: ", message);
        Assert.Contains("\"ldapError\"", resultJson);
        // Nothing was listed and nothing was opened.
        Assert.Empty(files.Listed);
        Assert.Empty(files.Opened);
    }

    [Fact]
    public async Task A_payload_over_the_size_cap_is_refused()
    {
        var (ok, message, _) = await Build().ExecuteAsync(Guid.NewGuid(), "{\"schemaVersion\":1,\"pad\":\"" + new string('x', 70 * 1024) + "\"}", CancellationToken.None);
        Assert.False(ok);
        Assert.Contains("payload exceeds 64 KB cap", message);
    }

    [Fact]
    public async Task A_well_formed_read_reaches_the_connection_lookup_and_never_throws()
    {
        // The catalog is unreachable in a unit test: the read fails at the tenant lookup, as a clean failure.
        var files = new FakeFiles();
        var payload = "{\"schemaVersion\":1,\"operation\":\"ReadGroupPolicySettings\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\",\"connectionId\":\"" + GoodGuid + "\"}";
        var (ok, message, _) = await Build(files).ExecuteAsync(Guid.NewGuid(), payload, CancellationToken.None);
        Assert.False(ok);
        Assert.DoesNotContain("never from a request", message);   // IdentityCenter's own connectionId is tolerated
        Assert.Empty(files.Listed);
    }

    [Fact]
    public void The_access_refusals_that_earn_a_second_try_are_the_sign_in_ones_only()
    {
        Assert.True(WindowsGroupPolicyFileAccess.IsAccessRefused(new UnauthorizedAccessException()));
        Assert.True(WindowsGroupPolicyFileAccess.IsAccessRefused(new IOException("logon failure", unchecked((int)0x8007052E))));
        Assert.False(WindowsGroupPolicyFileAccess.IsAccessRefused(new IOException("network path not found", unchecked((int)0x80070035))));
        Assert.False(WindowsGroupPolicyFileAccess.IsAccessRefused(new FileNotFoundException()));
        Assert.False(WindowsGroupPolicyFileAccess.IsAccessRefused(new InvalidOperationException()));
    }

    [Fact]
    public void The_stored_sign_in_never_prints_its_password()
    {
        var credential = new AdLogonCredential("EXAMPLE\\reader", "the-secret-value");
        Assert.Equal("EXAMPLE\\reader", credential.ToString());
        Assert.DoesNotContain("the-secret-value", $"{credential}");
    }

    // ── The sync reads the links wherever a policy can be linked ───────────────────

    // Lab, 2026-12-11: the domain's own link (the Default Domain Policy) was not in the catalog, because the
    // domain's attribute list had no gPLink. The policy read as linked nowhere.
    [Theory]
    [InlineData("OrganizationalUnit")]
    [InlineData("domainDNS")]
    [InlineData("site")]
    public void The_sync_reads_policy_links_and_blocked_inheritance_on(string objectClass)
    {
        var entries = Conduit.Sync.Templates.AttributeTemplateCatalog.Get(Conduit.Sync.Templates.AttributeTemplateCatalog.Systems.ActiveDirectory, objectClass);
        Assert.NotNull(entries);
        Assert.Contains(entries!, e => e.SourceAttribute == "gPLink" && e.Canonical == "GPLink");
        Assert.Contains(entries!, e => e.SourceAttribute == "gPOptions" && e.Canonical == "GPOptions" && e.DataType == "Integer");
    }

    // Jacob 2026-12-11: "the sync project templates should have everything possible in the complete mapping template".
    [Theory]
    [InlineData("groupPolicyContainer", "gPCFileSysPath,versionNumber,flags,gPCFunctionalityVersion,gPCMachineExtensionNames,gPCUserExtensionNames,gPCWQLFilter,displayName,description")]
    [InlineData("domainDNS", "minPwdLength,pwdHistoryLength,pwdProperties,minPwdAge,maxPwdAge,lockoutThreshold,lockoutDuration,lockOutObservationWindow,msDS-Behavior-Version")]
    public void The_template_carries_everything_the_directory_keeps_for(string objectClass, string attributes)
    {
        var entries = Conduit.Sync.Templates.AttributeTemplateCatalog.Get(Conduit.Sync.Templates.AttributeTemplateCatalog.Systems.ActiveDirectory, objectClass);
        Assert.NotNull(entries);
        foreach (var name in attributes.Split(','))
            Assert.Contains(entries!, e => e.SourceAttribute == name);
        // Policy and domain settings are read, never written to a directory by a sync.
        foreach (var name in new[] { "gPCWQLFilter", "minPwdLength", "lockoutThreshold" })
            Assert.DoesNotContain(entries!, e => e.SourceAttribute == name && !e.SourceOnly);
    }

    // ── Source pins: what cannot run without a directory and a share ─────────

    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace("\r\n", "\n");

    private static readonly string Executor = Read("src/Conduit.Web/Services/AdAgentGroupPolicyExecutor.cs");
    private static readonly string FileAccessSource = Read("src/Conduit.Web/Services/GroupPolicyFileAccess.cs");

    [Fact]
    public void The_executor_checks_in_this_order_and_the_folder_comes_only_from_the_directory()
    {
        int At(string text)
        {
            var at = Executor.IndexOf(text, StringComparison.Ordinal);
            Assert.True(at >= 0, "missing: " + text);
            return at;
        }
        var order = new[]
        {
            At("_credentialMap.GetTenantIdByNameAsync(sourceConnectionName)"),
            At("if (tenant is null || !tenant.IsActive)"),
            At("adapter.CreateSink(resolvedTenantId.Value) is not ActiveDirectorySink sink"),
            At("await sink.ResolveByGuidAsync(policyObjectGuid.ToString(), ct)"),
            At("if (!target.IsClass(\"groupPolicyContainer\"))"),
            At("await sink.ReadAttributesByGuidAsync(policyObjectGuid.ToString(), PolicyAttributes, ct)"),
            At("GroupPolicyPath.TryAccept(Value(attributes, \"gPCFileSysPath\"), target.DistinguishedName, new[] { HostOf(tenant.Domain) }, out var root, out var refusal)"),
            At("return Fail(refusal);"),
            At("await sink.ReadLogonCredentialAsync()"),
            At("settings = await ReadWithinAsync(_files, credential, root, FileReadTimeout, ct);"),
            At("GroupPolicySettingsJson.Serialize(settings, MaxResultBytes)"),
        };
        Assert.Equal(order.OrderBy(x => x).ToArray(), order);

        // The payload has no path field, and the one root handed to the walk is the one the rule gave.
        var payload = Executor[Executor.IndexOf("public sealed class ReadGroupPolicyPayload", StringComparison.Ordinal)..];
        Assert.DoesNotContain("Path", payload.Replace("JsonPropertyName", string.Empty).Replace("gPCFileSysPath", string.Empty));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(Executor, @"GroupPolicyFolderReader\.Read\("));
        // Read only: the executor calls nothing of the sink that writes.
        foreach (var write in new[] { "SetAttributeByGuidAsync", "UpsertAsync", "DeleteAsync", "ModifyRequest", "File.Write", "File.Delete", "FileMode.Create" })
            Assert.DoesNotContain(write, Executor);
        // Neither content nor the sign-in is logged: every log line carries the command id and at most a type name.
        Assert.DoesNotContain("credential.Password", Executor);
        Assert.DoesNotContain("{Path}", Executor);
        Assert.DoesNotContain("{Root}", Executor);
    }

    [Fact]
    public void The_files_are_opened_for_reading_only_and_the_second_identity_is_a_guarded_network_sign_in()
    {
        // One handle, opened for reading without following a link, and judged before anything is read from it.
        Assert.Contains("CreateFile(path, GenericRead, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint | FileFlagSequentialScan, IntPtr.Zero)", FileAccessSource);
        Assert.Contains("private const uint GenericRead = 0x80000000;", FileAccessSource);
        Assert.Contains("private const uint FileFlagOpenReparsePoint = 0x00200000;", FileAccessSource);
        var read = FileAccessSource[FileAccessSource.IndexOf("public GroupPolicyFileContent Read(string path, int maxBytes)", StringComparison.Ordinal)..];
        read = read[..read.IndexOf("private static SafeFileHandle OpenForRead", StringComparison.Ordinal)];
        int In(string text) { var at = read.IndexOf(text, StringComparison.Ordinal); Assert.True(at >= 0, "missing: " + text); return at; }
        var steps = new[]
        {
            In("using var handle = OpenForRead(path);"),
            In("var attributes = File.GetAttributes(handle);"),
            In("if ((attributes & FileAttributes.ReparsePoint) != 0) return new GroupPolicyFileContent(null, 0, LinkRefusal);"),
            In("if ((attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0) return new GroupPolicyFileContent(null, 0, NotAFileRefusal);"),
            In("new FileStream(handle, FileAccess.Read"),
            In("if (size > maxBytes) return new GroupPolicyFileContent(null, size);"),
            In("stream.ReadExactly(content);"),
        };
        Assert.Equal(steps.OrderBy(x => x).ToArray(), steps);
        Assert.Contains("foreach (var info in new DirectoryInfo(directory).EnumerateFileSystemInfos())\n            yield return Entry(info);", FileAccessSource);
        foreach (var write in new[] { "FileAccess.Write", "FileAccess.ReadWrite", "FileMode.Create", "FileMode.Append", "File.Delete", "Directory.Delete", "File.Move", "WriteAllBytes", "WriteAllText" })
            Assert.DoesNotContain(write, FileAccessSource);

        Assert.Contains("catch (Exception ex) when (credential is not null && IsAccessRefused(ex))", FileAccessSource);
        Assert.Contains("if (!OperatingSystem.IsWindows())\n                throw new UnauthorizedAccessException(", FileAccessSource);
        Assert.Contains("return RunAs(stored, again);", FileAccessSource);
        // The root is described by its attributes, never by an exists-check that reads a refusal as "not there".
        Assert.Contains("attributes = File.GetAttributes(path);", FileAccessSource);
        Assert.DoesNotContain(".Exists", FileAccessSource);
        // The settings read and the record of a version run under the one gate and clock, as the service and then the stored sign-in.
        Assert.Contains("RunWithinAsync(files, credential, stop => GroupPolicyFolderReader.Read(files, root, null, stop), timeout, ct, gate);", Executor);
        Assert.Contains("HoldWithinAsync(stop => Task.FromResult(files.Run(credential, () => work(stop))), timeout, ct, gate);", Executor);
        Assert.Contains("read = Task.Run(() => work(stop), CancellationToken.None);", Executor);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(Executor, @"Task\.Run\("));
        Assert.Contains("if (!gate.TryEnter())\n            throw new GroupPolicyReadRefusedException(BusyText);", Executor);
        Assert.Contains("[SupportedOSPlatform(\"windows\")]", FileAccessSource);
        Assert.Contains("private const int Logon32LogonNewCredentials = 9;", FileAccessSource);
        Assert.Contains("LogonUser(user, domain, credential.Password, Logon32LogonNewCredentials, Logon32ProviderWinNt50, out var token)", FileAccessSource);
        Assert.Contains("WindowsIdentity.RunImpersonated(token, work)", FileAccessSource);
        // A link is recognised by the reparse attribute and reported, never entered.
        Assert.Contains("(info.Attributes & FileAttributes.ReparsePoint) != 0", FileAccessSource);
        Assert.Contains("if (rootEntry.IsLink || !rootEntry.IsDirectory) throw new GroupPolicyReadRefusedException(RootIsLinkRefusal);", FileAccessSource);
        Assert.DoesNotContain("ILogger", FileAccessSource);
    }

    [Fact]
    public void The_command_is_registered_and_dispatched_by_its_type()
    {
        var poller = Read("src/Conduit.Web/Services/IcAgentCommandPollerService.cs");
        Assert.Contains("private const string CommandReadGroupPolicySettings = \"ReadGroupPolicySettings\";", poller);
        Assert.Contains("else if (string.Equals(command.CommandType, CommandReadGroupPolicySettings, StringComparison.OrdinalIgnoreCase))", poller);
        Assert.Contains("(success, message, resultJson) = await ReadGroupPolicySettingsAsync(command.Id, command.PayloadJson, ct);", poller);
        Assert.Contains("scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.AdAgentGroupPolicyExecutor>()", poller);
        Assert.Equal("ReadGroupPolicySettings", AdAgentGroupPolicyExecutor.Operation);

        var program = Read("src/Conduit.Web/Program.cs");
        Assert.Contains("builder.Services.AddSingleton<Conduit.Web.Services.IGroupPolicyFileAccess, Conduit.Web.Services.WindowsGroupPolicyFileAccess>();", program);
        Assert.Contains("builder.Services.AddScoped<Conduit.Web.Services.AdAgentGroupPolicyExecutor>();", program);
    }
}
