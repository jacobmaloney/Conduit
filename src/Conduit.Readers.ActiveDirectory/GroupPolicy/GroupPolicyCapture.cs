using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Conduit.Readers.ActiveDirectory.GroupPolicy;

/// <summary>
/// UC041 (record and list versions): how much of a policy one record keeps. One definition for both products: the
/// job server stops keeping at these sizes and the portal refuses anything larger.
/// </summary>
public static class GroupPolicyCaptureBounds
{
    /// <summary>The largest single file whose bytes are kept. A larger file is listed with its size and hash and marked as not kept.</summary>
    public const int MaxFileBytes = 4 * 1024 * 1024;
    /// <summary>The most bytes one record keeps in all. Once reached, the remaining files are listed and marked as not kept.</summary>
    public const int MaxCommandBytes = 8 * 1024 * 1024;
    /// <summary>The largest file that is read through to give it a hash. A larger one is listed by size only.</summary>
    public const long MaxHashedBytes = 64L * 1024 * 1024;
}

/// <summary>
/// UC041: one Group Policy object as it was found: the attributes of its directory object and the list of every file
/// in its folder (path, size, SHA-256, whether its bytes were kept and why not). One shape for both products: the
/// job server writes it as its answer, the portal reads it back and stores it as a version. It never carries a
/// file's bytes; those travel one file at a time, by hash.
/// </summary>
public sealed class GroupPolicyCapture
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    /// <summary>The policy's own identifier (the name of its directory object and of its folder).</summary>
    [JsonPropertyName("policyGuid")] public string? PolicyGuid { get; set; }
    /// <summary>The directory object's attributes, first value as text; an attribute the object does not carry is null.</summary>
    [JsonPropertyName("attributes")] public Dictionary<string, string?> Attributes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The files of the folder, by path. May list fewer than <see cref="FileCount"/> when the answer was cut to fit.</summary>
    [JsonPropertyName("files")] public List<GroupPolicyCapturedFile> Files { get; set; } = new();
    /// <summary>How many files the folder walk found.</summary>
    [JsonPropertyName("fileCount")] public int FileCount { get; set; }
    /// <summary>The size of every file found, added up.</summary>
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; set; }
    /// <summary>SHA-256 (lower-case hex) over the attributes and every file's path, size and hash: two records with the same value hold the same policy.</summary>
    [JsonPropertyName("contentHash")] public string? ContentHash { get; set; }
    /// <summary>False when anything is missing: a file whose bytes were not kept, a folder that was cut or could not be listed, a list cut to fit the answer.</summary>
    [JsonPropertyName("complete")] public bool Complete { get; set; }
    /// <summary>What the folder walk could not list or follow, in words.</summary>
    [JsonPropertyName("notes")] public List<GroupPolicyPartError> Notes { get; set; } = new();
    /// <summary>The reason the whole read failed, in the shape every agent read reports one; null on an answer.</summary>
    [JsonPropertyName("ldapError")] public string? LdapError { get; set; }

    /// <summary>
    /// THE content hash of a policy as found. Attribute names are compared without case and values are length-prefixed;
    /// files are ordered by path without case. A file that could not be hashed counts by its path and size only.
    /// Whether a file's bytes were kept is not part of it: the same policy hashes the same however much was kept.
    /// </summary>
    public static string ComputeContentHash(IEnumerable<KeyValuePair<string, string?>> attributes, IEnumerable<GroupPolicyCapturedFile> files)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        ArgumentNullException.ThrowIfNull(files);
        var text = new StringBuilder("attributes\n");
        foreach (var (name, value) in attributes.Select(a => (Name: a.Key.ToLowerInvariant(), Value: a.Value ?? string.Empty)).OrderBy(a => a.Name, StringComparer.Ordinal))
            text.Append(name).Append(':').Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('\n');
        text.Append("files\n");
        foreach (var file in files.OrderBy(f => f.RelativePath.ToUpperInvariant(), StringComparer.Ordinal))
            text.Append(file.RelativePath.ToUpperInvariant()).Append('|').Append(file.Size.ToString(CultureInfo.InvariantCulture)).Append('|').Append(file.Sha256?.ToLowerInvariant() ?? "?").Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    /// <summary>True for exactly 64 hexadecimal characters: a SHA-256 as this product writes one.</summary>
    public static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F'));
}

/// <summary>One file of a policy's folder as found.</summary>
public sealed class GroupPolicyCapturedFile
{
    /// <summary>The path below the policy's folder, with backslashes.</summary>
    [JsonPropertyName("p")] public string RelativePath { get; set; } = string.Empty;
    [JsonPropertyName("s")] public long Size { get; set; }
    /// <summary>SHA-256 of the file's bytes, lower-case hex; null when the file could not be read through.</summary>
    [JsonPropertyName("h")] public string? Sha256 { get; set; }
    /// <summary>True when the file's bytes were handed over for keeping.</summary>
    [JsonPropertyName("k")] public bool Kept { get; set; }
    /// <summary>Why the bytes were not kept, in words; null for a kept file.</summary>
    [JsonPropertyName("r")] public string? NotKeptReason { get; set; }
    /// <summary>True for the files this product reads settings from (the version file, the two registry policy files, the security settings file).</summary>
    [JsonPropertyName("i")] public bool Interpreted { get; set; }
}

/// <summary>The record on the wire: cut to a size, saying that it was cut.</summary>
public static class GroupPolicyCaptureJson
{
    /// <summary>The longest path or reason the answer carries.</summary>
    public const int MaxTextChars = 512;

    /// <summary>
    /// The record as JSON of at most <paramref name="maxBytes"/> UTF-8 bytes. Every file is listed when that fits;
    /// otherwise the list is shortened from its end until the answer fits, the counts stay exact and the record says
    /// it is not complete. With no file listed the answer always fits a sensible cap, so this always returns.
    /// </summary>
    public static string Serialize(GroupPolicyCapture capture, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var listed = capture.Files.Count;
        var notes = capture.Notes.Count;
        while (true)
        {
            var json = JsonSerializer.Serialize(Cut(capture, listed, notes));
            if ((listed == 0 && notes == 0) || Encoding.UTF8.GetByteCount(json) <= maxBytes) return json;
            listed = listed > 8 ? listed - Math.Max(1, listed / 8) : 0;
            notes = Math.Min(notes, 20) / 2;
        }
    }

    public static GroupPolicyCapture? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<GroupPolicyCapture>(json); }
        catch (JsonException) { return null; }
    }

    private static GroupPolicyCapture Cut(GroupPolicyCapture c, int listed, int notes)
    {
        var cut = listed < c.Files.Count || notes < c.Notes.Count;
        string? Text(string? value)
        {
            if (value is null || value.Length <= MaxTextChars) return value;
            cut = true;
            return value[..MaxTextChars];
        }
        var result = new GroupPolicyCapture
        {
            SchemaVersion = c.SchemaVersion,
            PolicyGuid = c.PolicyGuid,
            // An attribute's value is kept whole or the record says it is not complete: a clipped value would be stored as if it were the value.
            Attributes = c.Attributes.ToDictionary(a => a.Key, a => a.Value, StringComparer.OrdinalIgnoreCase),
            Files = c.Files.Take(listed).Select(f => new GroupPolicyCapturedFile
            {
                RelativePath = Text(f.RelativePath)!, Size = f.Size, Sha256 = f.Sha256, Kept = f.Kept, NotKeptReason = Text(f.NotKeptReason), Interpreted = f.Interpreted,
            }).ToList(),
            FileCount = c.FileCount,
            TotalBytes = c.TotalBytes,
            ContentHash = c.ContentHash,
            Notes = c.Notes.Take(notes).Select(n => new GroupPolicyPartError { Part = Text(n.Part)!, Message = Text(n.Message)! }).ToList(),
            LdapError = c.LdapError,
        };
        result.Complete = c.Complete && !cut;
        return result;
    }
}
