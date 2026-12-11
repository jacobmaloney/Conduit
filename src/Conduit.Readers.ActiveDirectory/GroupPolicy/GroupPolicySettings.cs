using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Conduit.Readers.ActiveDirectory.GroupPolicy;

/// <summary>
/// UC041: what one Group Policy object sets, as the job server read it from the policy's directory object and its
/// folder of files, and as the portal shows it. One shape for both products (the job server writes it as its
/// answer, the portal reads it back). Every part that could not be read says so in <see cref="Errors"/> and the
/// other parts stand; every list that was cut says so in its own flag and in <see cref="Truncated"/>.
/// </summary>
public sealed class GroupPolicySettings
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
    /// <summary>The policy's own identifier (the name of its directory object and of its folder).</summary>
    [JsonPropertyName("policyGuid")] public string? PolicyGuid { get; set; }
    /// <summary>The directory object's flags: 1 = the user half is switched off, 2 = the computer half is.</summary>
    [JsonPropertyName("flags")] public int? Flags { get; set; }
    /// <summary>The version number on the directory object.</summary>
    [JsonPropertyName("directoryVersion")] public long? DirectoryVersion { get; set; }
    /// <summary>The version number in the folder's GPT.INI.</summary>
    [JsonPropertyName("fileVersion")] public long? FileVersion { get; set; }
    [JsonPropertyName("computerExtensionNames")] public string? ComputerExtensionNames { get; set; }
    [JsonPropertyName("userExtensionNames")] public string? UserExtensionNames { get; set; }

    [JsonPropertyName("computer")] public GroupPolicyHalf Computer { get; set; } = new();
    [JsonPropertyName("user")] public GroupPolicyHalf User { get; set; } = new();

    /// <summary>The security settings file of the computer half, by section.</summary>
    [JsonPropertyName("securitySections")] public List<GroupPolicySecuritySection> SecuritySections { get; set; } = new();
    [JsonPropertyName("securityTruncated")] public bool SecurityTruncated { get; set; }

    /// <summary>The files of the folder this product does not interpret, by path and size.</summary>
    [JsonPropertyName("otherContent")] public List<GroupPolicyFile> OtherContent { get; set; } = new();
    [JsonPropertyName("otherContentCount")] public int OtherContentCount { get; set; }
    [JsonPropertyName("otherContentTruncated")] public bool OtherContentTruncated { get; set; }

    /// <summary>True when anything above was cut: a list, a value, the folder walk.</summary>
    [JsonPropertyName("truncated")] public bool Truncated { get; set; }
    [JsonPropertyName("errors")] public List<GroupPolicyPartError> Errors { get; set; } = new();

    /// <summary>The reason a read failed outright, in the shape every agent read reports one; null on an answer.</summary>
    [JsonPropertyName("ldapError")] public string? LdapError { get; set; }

    /// <summary>True when the directory and the file both give a version and they differ.</summary>
    [JsonIgnore] public bool VersionsDisagree => DirectoryVersion is long directory && FileVersion is long file && directory != file;

    /// <summary>The files this product does not interpret that sit in one half's folder ("Machine" or "User").</summary>
    public IEnumerable<GroupPolicyFile> OtherContentOf(string half) =>
        OtherContent.Where(f => f.RelativePath.StartsWith(string.Concat(half, "\\"), StringComparison.OrdinalIgnoreCase));
}

/// <summary>The registry policy of one half (computer or user).</summary>
public sealed class GroupPolicyHalf
{
    [JsonPropertyName("registry")] public List<GroupPolicyRegistryEntry> Registry { get; set; } = new();
    /// <summary>How many entries the file holds; <see cref="Registry"/> may list fewer.</summary>
    [JsonPropertyName("registryCount")] public int RegistryCount { get; set; }
    [JsonPropertyName("registryTruncated")] public bool RegistryTruncated { get; set; }
    /// <summary>True when the half has a registry policy file at all.</summary>
    [JsonPropertyName("hasRegistryFile")] public bool HasRegistryFile { get; set; }
}

/// <summary>One entry of a registry policy file, in words.</summary>
public sealed class GroupPolicyRegistryEntry
{
    [JsonPropertyName("key")] public string Key { get; set; } = string.Empty;
    /// <summary>The value the entry acts on; empty for an entry that acts on the whole key.</summary>
    [JsonPropertyName("valueName")] public string ValueName { get; set; } = string.Empty;
    /// <summary>One of <see cref="RegistryPolAction"/>.</summary>
    [JsonPropertyName("action")] public string Action { get; set; } = RegistryPolAction.Set;
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("data")] public string Data { get; set; } = string.Empty;
    [JsonPropertyName("dataSize")] public int DataSize { get; set; }
    /// <summary>True when <see cref="Data"/> shows only the start of the data.</summary>
    [JsonPropertyName("dataTruncated")] public bool DataTruncated { get; set; }
}

/// <summary>One section of the security settings file: labelled rows for a section this product knows, the lines as written otherwise.</summary>
public sealed class GroupPolicySecuritySection
{
    /// <summary>The section's name in the file, such as "System Access".</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    /// <summary>What the section is called in people's words; the file's own name for a section this product does not know.</summary>
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    /// <summary>True for a section whose lines this product reads as settings.</summary>
    [JsonPropertyName("known")] public bool Known { get; set; }
    [JsonPropertyName("rows")] public List<GroupPolicySecurityRow> Rows { get; set; } = new();
    /// <summary>The lines of a section this product does not know, as written.</summary>
    [JsonPropertyName("rawLines")] public List<string> RawLines { get; set; } = new();
    /// <summary>True when lines were left out, or a line was cut short.</summary>
    [JsonPropertyName("rawLinesTruncated")] public bool RawLinesTruncated { get; set; }
}

/// <summary>One setting of the security settings file.</summary>
public sealed class GroupPolicySecurityRow
{
    /// <summary>The setting's own name in the file.</summary>
    [JsonPropertyName("key")] public string Key { get; set; } = string.Empty;
    /// <summary>The setting in people's words; null for a setting this product has no words for (it is shown by its own name).</summary>
    [JsonPropertyName("label")] public string? Label { get; set; }
    /// <summary>The value as written in the file.</summary>
    [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;
    /// <summary>What the value means ("7 characters", "Never", "Success and failure"); null when the value says it itself.</summary>
    [JsonPropertyName("meaning")] public string? Meaning { get; set; }
    /// <summary>For a setting that names accounts or groups: each one, by a well-known name where it has one.</summary>
    [JsonPropertyName("items")] public List<string> Items { get; set; } = new();
}

/// <summary>A file of the policy's folder that this product lists and does not interpret.</summary>
public sealed class GroupPolicyFile
{
    /// <summary>The path below the policy's folder, with backslashes.</summary>
    [JsonPropertyName("relativePath")] public string RelativePath { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
}

/// <summary>A part of the policy that could not be read, and why. The other parts stand.</summary>
public sealed class GroupPolicyPartError
{
    /// <summary>The part, as people would name it: a file's path below the folder, or "Folder".</summary>
    [JsonPropertyName("part")] public string Part { get; set; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
}

/// <summary>The answer on the wire: the settings as JSON, cut to a size and saying where it was cut.</summary>
public static class GroupPolicySettingsJson
{
    /// <summary>The longest single text (an extension list, a raw line, a value) the answer carries.</summary>
    public const int MaxTextChars = 512;

    /// <summary>
    /// The settings as JSON of at most <paramref name="maxBytes"/> UTF-8 bytes. Every list is listed whole when that
    /// fits; otherwise each is halved until the answer fits, the counts stay exact and the flags say what was cut.
    /// With every list empty the answer always fits a sensible cap, so this always returns.
    /// </summary>
    public static string Serialize(GroupPolicySettings settings, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var listed = new[]
        {
            settings.Computer.Registry.Count, settings.User.Registry.Count, settings.OtherContent.Count, settings.Errors.Count,
            settings.SecuritySections.Sum(s => Math.Max(s.Rows.Count, s.RawLines.Count)),
            settings.SecuritySections.SelectMany(s => s.Rows).Select(r => r.Items.Count).DefaultIfEmpty(0).Max(),
        }.Max();
        while (true)
        {
            var json = JsonSerializer.Serialize(Cut(settings, listed));
            if (listed == 0 || Encoding.UTF8.GetByteCount(json) <= maxBytes) return json;
            listed /= 2;
        }
    }

    public static GroupPolicySettings? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<GroupPolicySettings>(json); }
        catch (JsonException) { return null; }
    }

    private static string? Clip(string? value) => value is null || value.Length <= MaxTextChars ? value : value[..MaxTextChars];

    /// <summary>A copy with every list holding at most <paramref name="listed"/> entries and every text at most <see cref="MaxTextChars"/>.</summary>
    internal static GroupPolicySettings Cut(GroupPolicySettings s, int listed)
    {
        var cut = false;
        string? Text(string? value)
        {
            if (value is null || value.Length <= MaxTextChars) return value;
            cut = true;
            return value[..MaxTextChars];
        }
        List<T> Take<T>(List<T> list, ref bool flag)
        {
            if (list.Count <= listed) return list;
            flag = true;
            cut = true;
            return list.Take(listed).ToList();
        }
        GroupPolicyHalf Half(GroupPolicyHalf half)
        {
            var truncated = half.RegistryTruncated;
            var entries = Take(half.Registry, ref truncated).Select(e => new GroupPolicyRegistryEntry
            {
                Key = Text(e.Key)!, ValueName = Text(e.ValueName)!, Action = e.Action, Type = e.Type, Data = Text(e.Data)!, DataSize = e.DataSize, DataTruncated = e.DataTruncated,
            }).ToList();
            return new GroupPolicyHalf { Registry = entries, RegistryCount = half.RegistryCount, RegistryTruncated = truncated, HasRegistryFile = half.HasRegistryFile };
        }

        var securityTruncated = s.SecurityTruncated;
        var sections = new List<GroupPolicySecuritySection>();
        var budget = listed;
        foreach (var section in s.SecuritySections)
        {
            var rows = section.Rows.Take(budget).Select(r =>
            {
                var itemsCut = false;
                var items = Take(r.Items, ref itemsCut).Select(i => Text(i)!).ToList();
                if (itemsCut) securityTruncated = true;
                // A setting that lists accounts carries them in Items; its stored text would only say them twice.
                return new GroupPolicySecurityRow { Key = Text(r.Key)!, Label = r.Label, Value = r.Items.Count > 0 ? string.Empty : Text(r.Value)!, Meaning = r.Meaning, Items = items };
            }).ToList();
            var lines = section.RawLines.Take(budget).Select(l => Text(l)!).ToList();
            if (rows.Count < section.Rows.Count || lines.Count < section.RawLines.Count) { securityTruncated = true; cut = true; }
            budget = Math.Max(0, budget - Math.Max(rows.Count, lines.Count));
            sections.Add(new GroupPolicySecuritySection
            {
                Name = Text(section.Name)!, Title = Text(section.Title)!, Known = section.Known, Rows = rows, RawLines = lines,
                RawLinesTruncated = section.RawLinesTruncated || lines.Count < section.RawLines.Count,
            });
        }

        var otherTruncated = s.OtherContentTruncated;
        // A file's path and an error's words are bounded too: a long name must not be what empties every list.
        var other = Take(s.OtherContent, ref otherTruncated).Select(f => new GroupPolicyFile { RelativePath = Text(f.RelativePath)!, Size = f.Size }).ToList();
        var errorsCut = false;
        var errors = Take(s.Errors, ref errorsCut).Select(e => new GroupPolicyPartError { Part = Text(e.Part)!, Message = Text(e.Message)! }).ToList();
        var result = new GroupPolicySettings
        {
            SchemaVersion = s.SchemaVersion,
            DisplayName = Text(s.DisplayName),
            PolicyGuid = s.PolicyGuid,
            Flags = s.Flags,
            DirectoryVersion = s.DirectoryVersion,
            FileVersion = s.FileVersion,
            // The two extension lists are carried for the record and shown nowhere; clipping one is not a cut an operator is told about.
            ComputerExtensionNames = Clip(s.ComputerExtensionNames),
            UserExtensionNames = Clip(s.UserExtensionNames),
            Computer = Half(s.Computer),
            User = Half(s.User),
            SecuritySections = sections,
            OtherContent = other,
            OtherContentCount = s.OtherContentCount,
            OtherContentTruncated = otherTruncated,
            Errors = errors,
            LdapError = s.LdapError,
        };
        result.SecurityTruncated = securityTruncated;
        result.Truncated = s.Truncated || cut || securityTruncated || otherTruncated || result.Computer.RegistryTruncated || result.User.RegistryTruncated;
        return result;
    }
}
