using System;
using System.Collections.Generic;
using System.Linq;

namespace Conduit.Readers.ActiveDirectory.GroupPolicy;

/// <summary>
/// UC041, the rule of every slice: the job server never takes a file path from a caller. It reads the policy's own
/// path from the directory (gPCFileSysPath) and accepts it only when it is the SYSVOL policies folder of the policy's
/// own domain, named by the policy's own identifier:
/// <c>\\&lt;host&gt;\sysvol\&lt;domain&gt;\Policies\{&lt;the policy's identifier&gt;}</c>, without regard to case.
/// The domain and the identifier come from the policy's distinguished name as the directory gave it
/// (<c>CN={GUID},CN=Policies,CN=System,DC=...</c>). The host must be that domain's own name or the host the
/// connection itself talks to, and nothing else. Being a name under the domain is NOT enough: whoever may edit a
/// policy may write this attribute, and a machine or a DNS name they control inside the domain would then receive
/// the service's sign-in, and after a refusal the connection's stored directory sign-in. Anything else is refused
/// with a plain reason. Pure text; touches no file.
/// </summary>
public static class GroupPolicyPath
{
    public static bool TryAccept(string? fileSysPath, string? policyDn, IEnumerable<string?>? connectionHosts, out string root, out string reason)
    {
        root = string.Empty;
        if (!TryReadPolicyDn(policyDn, out var policyGuid, out var domain))
        {
            reason = "The object is not a policy in the domain's Policies container, so its folder is not read.";
            return false;
        }
        var path = fileSysPath?.Trim();
        if (string.IsNullOrEmpty(path))
        {
            reason = "The policy names no folder for its files in the directory.";
            return false;
        }
        if (!path.StartsWith(@"\\", StringComparison.Ordinal) || path.Length < 3 || path[2] == '\\')
        {
            reason = "The policy's folder is not a network path, so it is not read.";
            return false;
        }
        if (path.Any(c => c is '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c)))
        {
            reason = "The policy's folder path holds characters a policy folder never has, so it is not read.";
            return false;
        }
        var segments = path[2..].Split('\\');
        if (segments.Any(s => s.Length == 0 || s == "." || s == ".." || s != s.Trim() || s.EndsWith('.')))
        {
            reason = "The policy's folder path is not a plain path, so it is not read.";
            return false;
        }
        if (segments.Length != 5)
        {
            reason = "The policy's folder is not the policy's own folder in the domain's policies share, so it is not read.";
            return false;
        }
        var (host, share, shareDomain, policies, folder) = (segments[0], segments[1], segments[2], segments[3], segments[4]);
        if (!share.Equals("sysvol", StringComparison.OrdinalIgnoreCase) || !policies.Equals("Policies", StringComparison.OrdinalIgnoreCase))
        {
            reason = "The policy's folder is not in the domain's policies share, so it is not read.";
            return false;
        }
        if (!shareDomain.Equals(domain, StringComparison.OrdinalIgnoreCase))
        {
            reason = "The policy's folder belongs to another domain than the policy, so it is not read.";
            return false;
        }
        if (!IsHostOf(host, domain, connectionHosts))
        {
            reason = "The policy's folder is on a machine outside the policy's domain, so it is not read.";
            return false;
        }
        if (folder.Length != 38 || folder[0] != '{' || folder[^1] != '}' || !Guid.TryParse(folder, out var folderGuid) || folderGuid != policyGuid)
        {
            reason = "The policy's folder is not named by the policy's own identifier, so it is not read.";
            return false;
        }
        root = string.Concat(@"\\", host, @"\", share, @"\", shareDomain, @"\", policies, @"\", folder);
        reason = string.Empty;
        return true;
    }

    /// <summary>The identifier and the domain name of a policy's distinguished name; false for any other shape.</summary>
    public static bool TryReadPolicyDn(string? policyDn, out Guid policyGuid, out string domain)
    {
        policyGuid = Guid.Empty;
        domain = string.Empty;
        if (string.IsNullOrWhiteSpace(policyDn) || policyDn.Contains('\\')) return false;
        var parts = policyDn.Split(',').Select(p => p.Trim()).ToArray();
        if (parts.Length < 4) return false;
        if (!TryRdn(parts[0], "CN", out var cn) || cn.Length != 38 || cn[0] != '{' || !Guid.TryParse(cn, out policyGuid) || policyGuid == Guid.Empty) return false;
        if (!TryRdn(parts[1], "CN", out var policies) || !policies.Equals("Policies", StringComparison.OrdinalIgnoreCase)) return false;
        if (!TryRdn(parts[2], "CN", out var system) || !system.Equals("System", StringComparison.OrdinalIgnoreCase)) return false;
        var labels = new List<string>();
        foreach (var part in parts.Skip(3))
        {
            if (!TryRdn(part, "DC", out var label) || !IsHostName(label) || label.Contains('.')) return false;
            labels.Add(label);
        }
        domain = string.Join(".", labels);
        return true;
    }

    private static bool TryRdn(string part, string type, out string value)
    {
        value = string.Empty;
        var equals = part.IndexOf('=');
        if (equals <= 0 || !part[..equals].Trim().Equals(type, StringComparison.OrdinalIgnoreCase)) return false;
        value = part[(equals + 1)..].Trim();
        return value.Length > 0;
    }

    private static bool IsHostOf(string host, string domain, IEnumerable<string?>? connectionHosts)
    {
        if (!IsHostName(host)) return false;
        if (host.Equals(domain, StringComparison.OrdinalIgnoreCase)) return true;
        return connectionHosts is not null && connectionHosts.Any(h => !string.IsNullOrWhiteSpace(h) && host.Equals(h.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsHostName(string host) =>
        host.Length is > 0 and <= 253 && host.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '.') && host[0] != '.' && host[0] != '-';
}
