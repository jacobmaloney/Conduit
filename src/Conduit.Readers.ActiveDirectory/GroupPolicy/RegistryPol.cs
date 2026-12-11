using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Conduit.Readers.ActiveDirectory.GroupPolicy;

/// <summary>What one entry of a registry policy file does.</summary>
public static class RegistryPolAction
{
    /// <summary>Sets a value.</summary>
    public const string Set = "set";
    /// <summary>Sets a value only where none exists yet.</summary>
    public const string SetIfAbsent = "setIfAbsent";
    /// <summary>Deletes one value.</summary>
    public const string DeleteValue = "deleteValue";
    /// <summary>Deletes the values the data lists.</summary>
    public const string DeleteValues = "deleteValues";
    /// <summary>Deletes every value of the key.</summary>
    public const string DeleteAllValues = "deleteAllValues";
    /// <summary>Deletes the keys the data lists.</summary>
    public const string DeleteKeys = "deleteKeys";
    /// <summary>Restricts who may change the key.</summary>
    public const string SecureKey = "secureKey";
    /// <summary>An instruction this product does not know; shown by its own name.</summary>
    public const string Other = "other";
}

/// <summary>A registry policy file as read: its entries, or why it could not be read.</summary>
public sealed record RegistryPolFile(IReadOnlyList<GroupPolicyRegistryEntry> Entries, int TotalEntries, bool Truncated, string? Error);

/// <summary>
/// UC041: the registry policy file of a Group Policy object (Registry.pol). The format: the four bytes "PReg", a
/// version of 1, then entries <c>[key;value;type;size;data]</c> with the brackets, the semicolons and the two names
/// in UTF-16LE, the names ending in a zero character, the type and the size as four bytes each.
/// Bounded and fail closed: a wrong header or an entry cut short gives no entries and one clear error. A file with
/// more entries than <see cref="MaxEntries"/> gives the first ones and says it was cut.
/// </summary>
public static class RegistryPol
{
    public const uint Signature = 0x67655250;   // "PReg"
    public const int MaxEntries = 5000;
    /// <summary>The longest key or value name read, in characters.</summary>
    public const int MaxNameChars = 16 * 1024;
    /// <summary>The most data one entry may claim.</summary>
    public const int MaxDataBytes = 1024 * 1024;
    /// <summary>The longest text one entry's data is shown as.</summary>
    public const int MaxDataTextChars = 1024;
    /// <summary>How many bytes of binary data are shown.</summary>
    public const int BinaryPreviewBytes = 32;

    public static RegistryPolFile Parse(byte[]? content, int maxEntries = MaxEntries)
    {
        if (content is null || content.Length == 0) return Fail("The file is empty.");
        if (content.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(content) != Signature)
            return Fail("The file is not a registry policy file (it does not start with the expected mark).");
        var version = BinaryPrimitives.ReadUInt32LittleEndian(content.AsSpan(4));
        if (version != 1)
            return Fail(string.Concat("The registry policy file is of a version this product does not read (", version.ToString(CultureInfo.InvariantCulture), ")."));

        var entries = new List<GroupPolicyRegistryEntry>();
        var total = 0;
        var position = 8;
        while (position < content.Length)
        {
            var number = (total + 1).ToString(CultureInfo.InvariantCulture);
            if (!TryChar(content, ref position, '['))
                return Fail(string.Concat("Entry ", number, " does not start where an entry should; the file is damaged or cut short."));
            if (!TryName(content, ref position, out var key) || !TryChar(content, ref position, ';'))
                return Fail(string.Concat("Entry ", number, " has a key that could not be read; the file is damaged or cut short."));
            if (!TryName(content, ref position, out var valueName) || !TryChar(content, ref position, ';'))
                return Fail(string.Concat("Entry ", number, " has a value name that could not be read; the file is damaged or cut short."));
            if (!TryUInt32(content, ref position, out var type) || !TryChar(content, ref position, ';')
                || !TryUInt32(content, ref position, out var size) || !TryChar(content, ref position, ';'))
                return Fail(string.Concat("Entry ", number, " is cut short before its data."));
            if (size > MaxDataBytes)
                return Fail(string.Concat("Entry ", number, " claims more data than this product reads."));
            if (size > content.Length - position)
                return Fail(string.Concat("Entry ", number, " is cut short: its data runs past the end of the file."));
            var data = content.AsSpan(position, (int)size);
            position += (int)size;
            if (!TryChar(content, ref position, ']'))
                return Fail(string.Concat("Entry ", number, " does not end where an entry should; the file is damaged or cut short."));

            total++;
            if (entries.Count < maxEntries) entries.Add(Describe(key!, valueName!, type, data));
        }
        return new RegistryPolFile(entries, total, total > entries.Count, null);
    }

    /// <summary>One entry in words: what it does (set, delete), the name it acts on, its type's name and its data as text.</summary>
    public static GroupPolicyRegistryEntry Describe(string key, string valueName, uint type, ReadOnlySpan<byte> data)
    {
        var (action, target) = ActionOf(valueName);
        var text = DataText(type, data, out var cut);
        return new GroupPolicyRegistryEntry
        {
            Key = key,
            ValueName = target,
            Action = action,
            Type = TypeName(type),
            Data = text,
            DataSize = data.Length,
            DataTruncated = cut,
        };
    }

    /// <summary>What a value name instructs: the names starting with <c>**</c> are instructions, every other name is a value to set.</summary>
    public static (string Action, string ValueName) ActionOf(string valueName)
    {
        if (!valueName.StartsWith("**", StringComparison.Ordinal)) return (RegistryPolAction.Set, valueName);
        var instruction = valueName[2..];
        if (instruction.StartsWith("delvals.", StringComparison.OrdinalIgnoreCase)) return (RegistryPolAction.DeleteAllValues, string.Empty);
        if (instruction.StartsWith("del.", StringComparison.OrdinalIgnoreCase)) return (RegistryPolAction.DeleteValue, instruction[4..]);
        if (instruction.StartsWith("soft.", StringComparison.OrdinalIgnoreCase)) return (RegistryPolAction.SetIfAbsent, instruction[5..]);
        if (instruction.Equals("DeleteValues", StringComparison.OrdinalIgnoreCase)) return (RegistryPolAction.DeleteValues, string.Empty);
        if (instruction.Equals("DeleteKeys", StringComparison.OrdinalIgnoreCase)) return (RegistryPolAction.DeleteKeys, string.Empty);
        if (instruction.StartsWith("SecureKey", StringComparison.OrdinalIgnoreCase)) return (RegistryPolAction.SecureKey, string.Empty);
        return (RegistryPolAction.Other, valueName);
    }

    public static string TypeName(uint type) => type switch
    {
        0 => "REG_NONE",
        1 => "REG_SZ",
        2 => "REG_EXPAND_SZ",
        3 => "REG_BINARY",
        4 => "REG_DWORD",
        5 => "REG_DWORD_BIG_ENDIAN",
        6 => "REG_LINK",
        7 => "REG_MULTI_SZ",
        11 => "REG_QWORD",
        _ => string.Concat("Type ", type.ToString(CultureInfo.InvariantCulture)),
    };

    /// <summary>
    /// The data as text: a string for the string types (a multi-string as one line per string), a number in decimal
    /// and hexadecimal for the number types, the first bytes in hexadecimal for everything else.
    /// </summary>
    public static string DataText(uint type, ReadOnlySpan<byte> data, out bool truncated)
    {
        truncated = false;
        switch (type)
        {
            case 1 or 2:
                return Cut(Encoding.Unicode.GetString(data.Length % 2 == 0 ? data : data[..^1]).TrimEnd('\0'), ref truncated);
            case 7:
                var strings = Encoding.Unicode.GetString(data.Length % 2 == 0 ? data : data[..^1]).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                return Cut(string.Join("\n", strings), ref truncated);
            case 4 when data.Length == 4:
                var dword = BinaryPrimitives.ReadUInt32LittleEndian(data);
                return string.Concat(dword.ToString(CultureInfo.InvariantCulture), " (0x", dword.ToString("X8", CultureInfo.InvariantCulture), ")");
            case 5 when data.Length == 4:
                var big = BinaryPrimitives.ReadUInt32BigEndian(data);
                return string.Concat(big.ToString(CultureInfo.InvariantCulture), " (0x", big.ToString("X8", CultureInfo.InvariantCulture), ")");
            case 11 when data.Length == 8:
                var qword = BinaryPrimitives.ReadUInt64LittleEndian(data);
                return string.Concat(qword.ToString(CultureInfo.InvariantCulture), " (0x", qword.ToString("X16", CultureInfo.InvariantCulture), ")");
            default:
                if (data.Length == 0) return string.Empty;
                truncated = data.Length > BinaryPreviewBytes;
                var shown = data[..Math.Min(data.Length, BinaryPreviewBytes)];
                var hex = new StringBuilder(shown.Length * 3);
                foreach (var b in shown)
                {
                    if (hex.Length > 0) hex.Append(' ');
                    hex.Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
                return hex.ToString();
        }
    }

    private static string Cut(string text, ref bool truncated)
    {
        if (text.Length <= MaxDataTextChars) return text;
        truncated = true;
        return text[..MaxDataTextChars];
    }

    private static RegistryPolFile Fail(string error) => new(Array.Empty<GroupPolicyRegistryEntry>(), 0, false, error);

    private static bool TryChar(byte[] content, ref int position, char expected)
    {
        if (position + 2 > content.Length || content[position] != (byte)expected || content[position + 1] != 0) return false;
        position += 2;
        return true;
    }

    /// <summary>A name: UTF-16LE characters up to and including the zero character that ends it.</summary>
    private static bool TryName(byte[] content, ref int position, out string? name)
    {
        name = null;
        var start = position;
        var at = position;
        while (true)
        {
            if (at + 2 > content.Length) return false;
            if (content[at] == 0 && content[at + 1] == 0) break;
            at += 2;
            if ((at - start) / 2 > MaxNameChars) return false;
        }
        name = Encoding.Unicode.GetString(content, start, at - start);
        position = at + 2;
        return true;
    }

    private static bool TryUInt32(byte[] content, ref int position, out uint value)
    {
        value = 0;
        if (position + 4 > content.Length) return false;
        value = BinaryPrimitives.ReadUInt32LittleEndian(content.AsSpan(position));
        position += 4;
        return true;
    }
}
