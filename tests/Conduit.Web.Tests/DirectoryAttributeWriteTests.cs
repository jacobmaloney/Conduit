using System.Runtime.CompilerServices;
using Conduit.Readers.ActiveDirectory;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// ATTRIBUTE-WRITE-ANY-01 (Jacob 2026-12-22: "any attribute except a blocked list"): one attribute of an object set
/// to one typed value. No LDAP in a unit test, so the blocked list, the schema rule and the value's shape are tested
/// directly and the agent's refusals and their order are pinned by source.
/// </summary>
public class DirectoryAttributeWriteTests
{
    private static readonly string Executor = Read("src/Conduit.Web/Services/AdAgentWriteExecutor.cs");

    [Theory]
    // Secrets.
    [InlineData("unicodePwd")] [InlineData("ms-Mcs-AdmPwd")] [InlineData("msLAPS-Password")] [InlineData("userPassword")] [InlineData("supplementalCredentials")]
    // Names, places, classifies.
    [InlineData("sAMAccountName")] [InlineData("userPrincipalName")] [InlineData("cn")] [InlineData("objectClass")] [InlineData("objectSid")] [InlineData("sIDHistory")]
    [InlineData("primaryGroupID")] [InlineData("groupType")] [InlineData("adminCount")] [InlineData("nTSecurityDescriptor")]
    // Membership and ownership.
    [InlineData("member")] [InlineData("memberOf")] [InlineData("managedBy")] [InlineData("manager")]
    // Signing in.
    [InlineData("userAccountControl")] [InlineData("accountExpires")] [InlineData("lockoutTime")] [InlineData("pwdLastSet")] [InlineData("logonHours")] [InlineData("userWorkstations")]
    // Trust.
    [InlineData("servicePrincipalName")] [InlineData("altSecurityIdentities")] [InlineData("userCertificate")] [InlineData("dNSHostName")]
    [InlineData("msDS-AllowedToDelegateTo")] [InlineData("msDS-AllowedToActOnBehalfOfOtherIdentity")] [InlineData("msDS-KeyCredentialLink")] [InlineData("msDS-SupportedEncryptionTypes")]
    // Paths.
    [InlineData("scriptPath")] [InlineData("profilePath")] [InlineData("homeDirectory")] [InlineData("msTSProfilePath")] [InlineData("msTSInitialProgram")] [InlineData("unixHomeDirectory")] [InlineData("loginShell")]
    // Policy, mail routing, bookkeeping.
    [InlineData("gPLink")] [InlineData("gPCFileSysPath")] [InlineData("proxyAddresses")] [InlineData("mail")] [InlineData("targetAddress")] [InlineData("msExchHideFromAddressLists")]
    [InlineData("altRecipient")] [InlineData("uSNChanged")] [InlineData("whenCreated")] [InlineData("replPropertyMetaData")]
    // Settings of a domain, the schema and the directory service; where clients are sent; what another directory reads (security review 2026-12-22).
    [InlineData("pwdProperties")] [InlineData("minPwdLength")] [InlineData("maxPwdAge")] [InlineData("lockoutThreshold")] [InlineData("lockOutObservationWindow")] [InlineData("forceLogoff")]
    [InlineData("dSHeuristics")] [InlineData("defaultSecurityDescriptor")] [InlineData("searchFlags")] [InlineData("uNCName")] [InlineData("serverName")] [InlineData("serviceDNSName")]
    [InlineData("flatName")] [InlineData("adminDescription")] [InlineData("mDBUseDefaults")] [InlineData("extensionAttribute7")] [InlineData("msDFS-LinkPathv2")] [InlineData("mSSMSSiteCode")]
    // Walk 2026-12-22: every name that showed an edit on a lab user and a lab group was read, and these were not facts about a person.
    [InlineData("forwardingAddress")] [InlineData("autoReply")] [InlineData("autoReplyMessage")] [InlineData("oOFReplyToOriginator")] [InlineData("deliveryMechanism")]
    [InlineData("dLMemDefault")] [InlineData("mAPIRecipient")] [InlineData("pOPContentFormat")] [InlineData("enabledProtocols")] [InlineData("maxStorage")]
    [InlineData("USNIntersite")] [InlineData("uSNSource")] [InlineData("objectVersion")] [InlineData("revision")] [InlineData("codePage")] [InlineData("countryCode")]
    [InlineData("desktopProfile")] [InlineData("userSharedFolder")] [InlineData("aCSPolicyName")] [InlineData("gecos")] [InlineData("msOrg-IsOrganizational")]
    // Security review 2026-12-25: a Unix host reads these as who is in a group, a netgroup, or where a host is.
    [InlineData("memberUid")] [InlineData("memberNisNetgroup")] [InlineData("nisNetgroupTriple")] [InlineData("ipHostNumber")]
    [InlineData("macAddress")] [InlineData("bootFile")] [InlineData("bootParameter")] [InlineData("uPNSuffixes")]
    // A family, by an attribute this list has never heard of, in any casing.
    [InlineData("msDS-SomethingNewNextYear")] [InlineData("MSDS-somethingElse")] [InlineData("msExchAnythingAtAll")] [InlineData("msPKI-Whatever")]
    public void An_attribute_that_is_more_than_a_fact_about_the_object_is_blocked(string name) =>
        Assert.NotNull(DirectoryAttributeWriteRule.WhyBlocked(name));

    [Theory]
    [InlineData("personalPager")] [InlineData("middleName")] [InlineData("generationQualifier")] [InlineData("homePostalAddress")] [InlineData("preferredLanguage")]
    [InlineData("telephoneAssistant")] [InlineData("primaryTelexNumber")] [InlineData("adminDisplayName")]
    [InlineData("employeeNumber")] [InlineData("division")] [InlineData("roomNumber")] [InlineData("carLicense")] [InlineData("comment")] [InlineData("personalTitle")]
    [InlineData("costCenter")] [InlineData("badgeNumber")] [InlineData("departmentNumber")]
    public void A_descriptive_attribute_or_an_organisations_own_extension_is_not(string name) =>
        Assert.Null(DirectoryAttributeWriteRule.WhyBlocked(name));

    [Theory]
    [InlineData("")] [InlineData(null)] [InlineData("1abc")] [InlineData("a b")] [InlineData("a;b")] [InlineData("a)(objectClass=*")] [InlineData("dеpartment")]   // a Cyrillic letter
    public void A_name_that_is_not_an_attribute_name_is_blocked(string? name)
    {
        Assert.False(DirectoryAttributeWriteRule.IsAttributeName(name));
        Assert.NotNull(DirectoryAttributeWriteRule.WhyBlocked(name));
    }

    [Theory]
    [InlineData("user", true)] [InlineData("Group", true)] [InlineData("contact", true)] [InlineData("computer", true)] [InlineData("organizationalUnit", true)] [InlineData("container", true)]
    [InlineData("domainDNS", false)] [InlineData("groupPolicyContainer", false)] [InlineData("serviceConnectionPoint", false)] [InlineData("trustedDomain", false)]
    [InlineData("classSchema", false)] [InlineData("printQueue", false)] [InlineData("volume", false)] [InlineData("msDS-PasswordSettings", false)] [InlineData(null, false)]
    public void An_attribute_is_typed_on_an_object_never_on_a_setting_of_the_directory(string? objectClass, bool typed) =>
        Assert.Equal(typed, DirectoryAttributeWriteRule.IsTypedClass(objectClass));

    [Fact]
    public void The_schema_must_have_it_on_the_class_as_one_stored_value_of_text_a_number_or_yes_no()
    {
        Assert.Null(DirectoryAttributeWriteRule.WhyNotTyped(true, "String", true, false));
        Assert.Null(DirectoryAttributeWriteRule.WhyNotTyped(true, "Integer", true, false));
        Assert.Null(DirectoryAttributeWriteRule.WhyNotTyped(true, "Boolean", true, false));
        Assert.Contains("does not allow it on this class", DirectoryAttributeWriteRule.WhyNotTyped(false, null, false, false));
        Assert.Contains("works it out", DirectoryAttributeWriteRule.WhyNotTyped(true, "String", true, true));
        Assert.Contains("several values", DirectoryAttributeWriteRule.WhyNotTyped(true, "String", false, false));
        foreach (var syntax in new[] { "DN", "Binary", "Sid", "DateTime", "Other", null })
            Assert.Contains("not text", DirectoryAttributeWriteRule.WhyNotTyped(true, syntax, true, false));
    }

    [Fact]
    public void One_value_is_added_or_removed_only_on_a_stored_list_of_text()
    {
        Assert.Null(DirectoryAttributeWriteRule.WhyNotListed(true, "String", false, false));
        Assert.Contains("holds one value", DirectoryAttributeWriteRule.WhyNotListed(true, "String", true, false));
        Assert.Contains("works it out", DirectoryAttributeWriteRule.WhyNotListed(true, "String", false, true));
        Assert.Contains("does not allow it on this class", DirectoryAttributeWriteRule.WhyNotListed(false, null, true, false));
        foreach (var syntax in new[] { "DN", "Binary", "Sid", "Integer", "DateTime", "Other", null })   // a list of other objects is a membership or a link
            Assert.Contains("not text", DirectoryAttributeWriteRule.WhyNotListed(true, syntax, false, false));
        // The blocked list is the same one: a membership, an address list and a service name are never changed this way.
        foreach (var name in new[] { "member", "memberOf", "proxyAddresses", "servicePrincipalName", "altSecurityIdentities", "userCertificate", "userWorkstations",
                     "otherLoginWorkstations", "accountNameHistory", "groupPriority", "groupsToIgnore", "networkAddress", "protocolSettings", "mhsORAddress", "wbemPath" })
            Assert.NotNull(DirectoryAttributeWriteRule.WhyBlocked(name));
        foreach (var name in new[] { "otherTelephone", "otherMobile", "otherHomePhone", "url", "roomNumber", "departmentNumber", "businessCategory", "postalAddress" })
            Assert.Null(DirectoryAttributeWriteRule.WhyBlocked(name));
    }

    [Fact]
    public void A_value_takes_the_shape_the_directory_stores_and_an_empty_one_clears()
    {
        Assert.True(DirectoryAttributeWriteRule.TryShape("String", "  Building 4  ", out var text, out _));
        Assert.Equal("Building 4", text);
        Assert.True(DirectoryAttributeWriteRule.TryShape("String", "   ", out var cleared, out _));
        Assert.Null(cleared);
        Assert.True(DirectoryAttributeWriteRule.TryShape("Integer", "0042", out var number, out _));
        Assert.Equal("42", number);
        Assert.False(DirectoryAttributeWriteRule.TryShape("Integer", "4.2", out _, out _));
        Assert.False(DirectoryAttributeWriteRule.TryShape("Integer", "99999999999", out _, out _));
        Assert.True(DirectoryAttributeWriteRule.TryShape("LargeInteger", "99999999999", out _, out _));
        Assert.True(DirectoryAttributeWriteRule.TryShape("Boolean", "yes", out var yes, out _));
        Assert.Equal("TRUE", yes);
        Assert.False(DirectoryAttributeWriteRule.TryShape("Boolean", "maybe", out _, out _));
        Assert.False(DirectoryAttributeWriteRule.TryShape("String", "line one\nline two", out _, out _));
        Assert.False(DirectoryAttributeWriteRule.TryShape("String", string.Concat("Build", (char)0x200B, "ing 4"), out _, out _));   // zero-width space
        Assert.False(DirectoryAttributeWriteRule.TryShape("String", string.Concat("4 gnidliuB", (char)0x202E), out _, out _));       // right-to-left override
        Assert.False(DirectoryAttributeWriteRule.TryShape("String", new string('a', DirectoryAttributeWriteRule.MaxValueLength + 1), out _, out _));
    }

    [Fact]
    public void The_agent_refuses_in_this_order_before_it_writes_and_writes_the_schemas_own_name()
    {
        var allowed = Executor[Executor.IndexOf("private static readonly HashSet<string> AllowedOperations", StringComparison.Ordinal)..];
        allowed = allowed[..allowed.IndexOf("};", StringComparison.Ordinal)];
        Assert.Contains("DirectoryAttributeWriteRule.Operation,", allowed);

        // The shared checks first (one method for a typed value and for one value of several), then the typed value's own.
        var method = Executor[Executor.IndexOf("GuardDirectoryAttributeAsync(\n", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("private async Task<(bool, string)> DoDirectoryAttributeValueAsync(", StringComparison.Ordinal)];
        int At(string text)
        {
            var i = method.IndexOf(text, StringComparison.Ordinal);
            Assert.True(i >= 0, "missing: " + text);
            return i;
        }
        var order = new[]
        {
            At("p.Attributes is not { Count: 1 }"),
            At("DirectoryAttributeWriteRule.WhyBlocked(name)"),
            At("var listed = WritableAttributesFor(target.IsClass, out _);"),
            At("if (listed.ContainsKey(name))"),
            At("IsPrivilegedGroup(target, out var whyGroup)"),
            At("BaseDnContainment.IsContained(target.DistinguishedName, permitted)"),
            At("sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct)"),
            At("IsMemberComputerAccount(uac, primaryGroup)"),
            At("sink.IsServicePrincipalNameGuardedAsync(p.ObjectGuid!, ServicePrincipalNamePrivilegedRids, ct)"),
            At("reader.ReadAsync(new[] { objectClass }, ct)"),
            At("DirectoryAttributeWriteRule.WhyNotTyped("),
            At("DirectoryAttributeWriteRule.TryShape(definition!.Syntax"),
            At("sink.SetAttributeByGuidAsync(p.ObjectGuid!, canonical, value, ct)")
        };
        Assert.Equal(order.OrderBy(i => i), order);

        // ATTRIBUTE-VALUES-01: one value of several goes through the same checks, then asks the schema for a list of text.
        var listed = Executor[Executor.IndexOf("private async Task<(bool, string)> DoDirectoryAttributeValueAsync(", StringComparison.Ordinal)..];
        listed = listed[..listed.IndexOf("private async Task<(bool, string)> DoAddressListAsync(", StringComparison.Ordinal)];
        var guard = listed.IndexOf("await GuardDirectoryAttributeAsync(op, sink, target, p, tenantId, sourceConnectionName, ct)", StringComparison.Ordinal);
        var asList = listed.IndexOf("DirectoryAttributeWriteRule.WhyNotListed(", StringComparison.Ordinal);
        var write = listed.IndexOf("sink.ModifyAttributeValueByGuidAsync(p.ObjectGuid!, canonical, value, add, DirectoryAttributeWriteRule.MaxValues, ct)", StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < asList && asList < write);
        Assert.Contains("DirectoryAttributeWriteRule.OperationAddValue, DirectoryAttributeWriteRule.OperationRemoveValue,", allowed);
        Assert.Contains("var canonical = definition.Name;", method);
        // A schema that cannot be read refuses; it is never taken as "anything goes".
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(method, "the directory's schema could not be read, so the attribute was not checked against it").Count);
    }

    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace(string.Concat((char)13, (char)10), ((char)10).ToString());
}
