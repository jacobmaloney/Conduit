using System;
using System.Globalization;
using System.Text;

namespace Conduit.Readers.ActiveDirectory.GroupPolicy;

/// <summary>
/// UC041: a policy's GPT.INI, the file that repeats the policy's version number, and the split of a version number
/// into its two revision counts (the user half in the high 16 bits, the computer half in the low 16).
/// </summary>
public static class GptIni
{
    /// <summary>The <c>Version=</c> of a GPT.INI, or null when the file has none that is a number.</summary>
    public static long? ReadVersion(byte[]? content) => content is null ? null : ReadVersion(PolicyText.Decode(content));

    public static long? ReadVersion(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var equals = line.IndexOf('=');
            if (equals <= 0 || !line[..equals].Trim().Equals("Version", StringComparison.OrdinalIgnoreCase)) continue;
            return long.TryParse(line[(equals + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version <= uint.MaxValue
                ? version : null;
        }
        return null;
    }

    /// <summary>The two revision counts of a version number.</summary>
    public static (int User, int Computer) SplitVersion(long version) => ((int)((version >> 16) & 0xFFFF), (int)(version & 0xFFFF));

    /// <summary>The version number of two revision counts.</summary>
    public static long JoinVersion(int user, int computer) => ((long)(user & 0xFFFF) << 16) | (uint)(computer & 0xFFFF);
}

/// <summary>The text of a policy file: UTF-16 or UTF-8 by its byte order mark, otherwise one byte per character.</summary>
public static class PolicyText
{
    public static string Decode(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length >= 2 && content[0] == 0xFF && content[1] == 0xFE) return Encoding.Unicode.GetString(content, 2, content.Length - 2);
        if (content.Length >= 2 && content[0] == 0xFE && content[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(content, 2, content.Length - 2);
        if (content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF) return Encoding.UTF8.GetString(content, 3, content.Length - 3);
        // No mark: a file written as UTF-16 without one has a zero in every second byte of its first characters.
        if (content.Length >= 4 && content[1] == 0 && content[3] == 0 && content[0] != 0) return Encoding.Unicode.GetString(content);
        return Encoding.Latin1.GetString(content);
    }
}
