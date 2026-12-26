using System.Text.Json.Serialization;

namespace Conduit.Readers.ActiveDirectory;

/// <summary>One attribute of a directory object as it was read: its name and its values as text.</summary>
public sealed class ObjectAttributeRow
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    /// <summary>The values as text, at most <see cref="ObjectAttributesReading.MaxValuesPerAttribute"/> of them.</summary>
    [JsonPropertyName("values")] public List<string> Values { get; set; } = new();
    /// <summary>How many values the directory holds; more than <see cref="Values"/> when the list was cut.</summary>
    [JsonPropertyName("count")] public int Count { get; set; }
    /// <summary>True when the attribute holds a secret and its values were not read out.</summary>
    [JsonPropertyName("withheld")] public bool Withheld { get; set; }
}

/// <summary>
/// ATTRIBUTE-EDITOR-01: every attribute a directory object carries, as the job server read it at one moment. The one
/// model for both products: the agent writes it as the command's result and IdentityCenter reads it. A read that
/// failed carries its reason in <see cref="LdapError"/>, as every agent read does.
/// </summary>
public sealed class ObjectAttributesReading
{
    public const string Operation = "ReadObjectAttributes";
    public const int MaxValuesPerAttribute = 60;
    public const int MaxValueLength = 600;

    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("distinguishedName")] public string? DistinguishedName { get; set; }
    [JsonPropertyName("attributes")] public List<ObjectAttributeRow> Attributes { get; set; } = new();
    /// <summary>True when attributes were left out to keep the answer within its size.</summary>
    [JsonPropertyName("incomplete")] public bool Incomplete { get; set; }
    [JsonPropertyName("ldapError")] public string? LdapError { get; set; }

    /// <summary>
    /// EXTENSION-PENCIL-01: the attributes of the object's class that the job server refuses to change at the time of
    /// this read, because they extend the directory's schema and are not on its list of extension attributes that may be
    /// changed (<see cref="DirectoryAttributeWriteRule.RefusedExtensions"/>). Null when the job server did not say (an
    /// older one, or its schema could not be read); the job server still refuses such a change when it is sent.
    /// </summary>
    [JsonPropertyName("extensionsRefused")] public List<string>? ExtensionsRefused { get; set; }

    /// <summary>True when this read says the job server refuses to change the attribute (<see cref="ExtensionsRefused"/>).</summary>
    public bool RefusesExtension(string? name) =>
        name is not null && ExtensionsRefused is { } refused && refused.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Names that hold no secret although they say "password" or "pwd": times, counts, lengths and settings.</summary>
    private static readonly HashSet<string> NotSecret = new(StringComparer.OrdinalIgnoreCase)
    {
        "pwdLastSet", "badPasswordTime", "badPwdCount", "pwdProperties", "pwdHistoryLength", "minPwdLength", "minPwdAge", "maxPwdAge",
        "msDS-UserPasswordExpiryTimeComputed", "msDS-PasswordHistoryLength", "msDS-MinimumPasswordLength", "msDS-MinimumPasswordAge",
        "msDS-MaximumPasswordAge", "msDS-PasswordComplexityEnabled", "msDS-PasswordReversibleEncryptionEnabled", "msDS-PasswordSettingsPrecedence",
        "msDS-ManagedPasswordInterval", "msLAPS-PasswordExpirationTime", "ms-Mcs-AdmPwdExpirationTime", "msDS-UserPasswordNotRequired",
        "msDS-ResultantPSO", "msDS-PSOApplied", "msDS-PSOAppliesTo",
    };

    /// <summary>Names that hold a secret and say neither "password" nor "pwd".</summary>
    private static readonly HashSet<string> Secret = new(StringComparer.OrdinalIgnoreCase)
    {
        "supplementalCredentials", "trustAuthIncoming", "trustAuthOutgoing", "initialAuthIncoming", "initialAuthOutgoing", "currentValue", "priorValue",
        "pekList", "msFVE-KeyPackage", "msTPM-OwnerInformation", "msTPM-OwnerInformationTemp", "msPKI-CredentialRoamingTokens", "msPKIDPAPIMasterKeys",
        "msPKIAccountCredentials", "msDS-KeyCredentialLink", "msDS-ExecuteScriptPassword", "ms-Mcs-AdmPwd", "msSFU30Password", "msDS-ManagedPasswordId",
        "msDS-ManagedPasswordPreviousId", "msDS-GroupMSAMembership",
    };

    /// <summary>
    /// True for an attribute whose values are never read out: one named as a secret, or any whose name says password
    /// or pwd and is not known to be a time, a count or a setting. A name this list does not know is withheld when it
    /// says password: a new secret attribute is not shown by default.
    /// </summary>
    public static bool IsWithheld(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (Secret.Contains(name)) return true;
        if (NotSecret.Contains(name)) return false;
        return name.Contains("password", StringComparison.OrdinalIgnoreCase) || name.Contains("pwd", StringComparison.OrdinalIgnoreCase)
            || name.Contains("secret", StringComparison.OrdinalIgnoreCase) || name.Contains("RecoveryKey", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One attribute as a row: text as read, a GUID or a security identifier as people write them, any other bytes
    /// as their size (never their content), each value cut at <see cref="MaxValueLength"/> and the list at
    /// <see cref="MaxValuesPerAttribute"/>. A withheld attribute keeps its count and no value.
    /// </summary>
    public static ObjectAttributeRow Row(string name, object? raw)
    {
        var values = raw switch
        {
            null => Array.Empty<object?>(),
            string or byte[] => new[] { raw },
            System.Collections.IEnumerable many => many.Cast<object?>().ToArray(),
            _ => new[] { raw },
        };
        var row = new ObjectAttributeRow { Name = name, Count = values.Length };
        if (IsWithheld(name)) { row.Withheld = true; return row; }
        foreach (var value in values.Take(MaxValuesPerAttribute))
        {
            string? text;
            if (value is byte[] bytes)
            {
                text = AdAttributeValues.ToText(name, bytes);
                var worded = text is not null && (Guid.TryParse(text, out _) || text.StartsWith("S-1-", StringComparison.Ordinal));
                if (!worded) text = string.Concat("(binary, ", bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), bytes.Length == 1 ? " byte)" : " bytes)");
            }
            else text = value?.ToString();
            if (string.IsNullOrEmpty(text)) continue;
            // A control character would break a line of the list; the directory's own tools show it as a space.
            var clean = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
            row.Values.Add(clean.Length > MaxValueLength ? string.Concat(clean.AsSpan(0, MaxValueLength), "...") : clean);
        }
        return row;
    }
}
