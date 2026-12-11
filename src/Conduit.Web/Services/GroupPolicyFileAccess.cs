using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Conduit.Connectors.ActiveDirectory;
using Conduit.Readers.ActiveDirectory.GroupPolicy;
using Microsoft.Win32.SafeHandles;

namespace Conduit.Web.Services;

/// <summary>One entry of a folder: a file with its size, a folder, or a link (a reparse point), which is never followed.</summary>
public sealed record GroupPolicyFolderEntry(string Name, bool IsDirectory, bool IsLink, long Size);

/// <summary>One file as read: its bytes; or its size when it is over the cap; or the plain reason it was not read at all.</summary>
public sealed record GroupPolicyFileContent(byte[]? Content, long Size, string? Refusal = null);

/// <summary>
/// One file as read through for a record of the policy: its size and SHA-256 (lower-case hex), and its bytes when it
/// is small enough to keep; or the plain reason it was not read at all. A file too large to read through has no hash.
/// </summary>
public sealed record GroupPolicyFileDigest(long Size, string? Sha256, byte[]? Content, string? Refusal = null)
{
    /// <summary>
    /// Reads <paramref name="stream"/> to its end a buffer at a time, hashing as it goes. The bytes are held only
    /// while the file is no larger than <paramref name="keepBytes"/>; past <paramref name="hashBytes"/> the read
    /// stops and the file has no hash. Never more than one buffer beyond the kept bytes is in memory.
    /// </summary>
    public static GroupPolicyFileDigest FromStream(Stream stream, int keepBytes, long hashBytes)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var kept = keepBytes > 0 ? new MemoryStream() : null;
        try
        {
            long total = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > hashBytes) return new GroupPolicyFileDigest(stream.CanSeek ? Math.Max(stream.Length, total) : total, null, null);
                hash.AppendData(buffer, 0, read);
                if (kept is null) continue;
                if (total > keepBytes) { kept.Dispose(); kept = null; }
                else kept.Write(buffer, 0, read);
            }
            return new GroupPolicyFileDigest(total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), kept?.ToArray());
        }
        finally
        {
            kept?.Dispose();
        }
    }
}

/// <summary>A policy's folder that is not read at all, with the plain reason an operator is shown.</summary>
public sealed class GroupPolicyReadRefusedException : Exception
{
    public GroupPolicyReadRefusedException(string reason) : base(reason) { }
}

/// <summary>
/// UC041: the files of a policy's folder, behind an interface so the walk and its caps are tested without a share.
/// Every path handed in is the accepted root (<see cref="GroupPolicyPath"/>) or below it; the walk builds the paths,
/// no caller does.
/// </summary>
public interface IGroupPolicyFileAccess
{
    /// <summary>
    /// Runs <paramref name="work"/> as the service's own identity; when the share refuses that identity and the
    /// connection stores a directory sign-in, once more as that account.
    /// </summary>
    T Run<T>(AdLogonCredential? credential, Func<T> work);

    /// <summary>What a path itself is (a folder, a link), without entering it; null when nothing is there.</summary>
    GroupPolicyFolderEntry? Describe(string path);

    /// <summary>The entries directly inside a folder, produced one at a time: the caller stops when it has enough.</summary>
    IEnumerable<GroupPolicyFolderEntry> List(string directory);

    /// <summary>
    /// A file's bytes. The file is opened once and judged on that one handle: a link or anything that is not a
    /// regular file is refused, a file over <paramref name="maxBytes"/> is not read and reports its size.
    /// </summary>
    GroupPolicyFileContent Read(string path, int maxBytes);

    /// <summary>
    /// A file's size and hash, and its bytes when it is at most <paramref name="keepBytes"/>. Opened once and judged
    /// on that one handle exactly as <see cref="Read"/> does; read through a buffer at a time, so a file too large
    /// to keep is never held. A file over <paramref name="hashBytes"/> reports its size and no hash.
    /// </summary>
    GroupPolicyFileDigest Digest(string path, int keepBytes, long hashBytes);
}

/// <summary>
/// The real files. Read as the service's own identity; if that is refused, as the connection's stored directory
/// account through a Windows network sign-in (the account is used for the share only; the service's local identity
/// is unchanged). Neither a file's content nor the account's password is ever logged here.
/// </summary>
public sealed class WindowsGroupPolicyFileAccess : IGroupPolicyFileAccess
{
    public const string LinkRefusal = "This is a link to another place; links are not followed.";
    public const string NotAFileRefusal = "This is not an ordinary file, so it was not read.";

    public T Run<T>(AdLogonCredential? credential, Func<T> work) =>
        RunWithFallback(credential, work, static (stored, again) =>
        {
            if (!OperatingSystem.IsWindows())
                throw new UnauthorizedAccessException("The policy's files could not be read as the service's own account, and this host cannot sign in another account for the share.");
            return RunAs(stored, again);
        });

    /// <summary>
    /// THE retry decision, apart from how the second identity is obtained: the work runs once as it is; when it ends
    /// in an access refusal (<see cref="IsAccessRefused"/>) and a stored sign-in exists, it runs once more through
    /// <paramref name="runAs"/>. Anything else, and a second refusal, leaves as it is.
    /// </summary>
    public static T RunWithFallback<T>(AdLogonCredential? credential, Func<T> work, Func<AdLogonCredential, Func<T>, T> runAs)
    {
        try
        {
            return work();
        }
        catch (Exception ex) when (credential is not null && IsAccessRefused(ex))
        {
            return runAs(credential, work);
        }
    }

    public GroupPolicyFolderEntry? Describe(string path)
    {
        // The attributes of the path itself (a link's own, not its target's). Only "nothing is there" is an answer
        // here: an access refusal must LEAVE this method, because it is what earns the second identity. An
        // exists-check would have swallowed it and reported a refused folder as a missing one.
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        return new GroupPolicyFolderEntry(Path.GetFileName(path), (attributes & FileAttributes.Directory) != 0, (attributes & FileAttributes.ReparsePoint) != 0, 0);
    }

    public IEnumerable<GroupPolicyFolderEntry> List(string directory)
    {
        // Lazy: one entry is fetched as the caller asks for it, so a folder of a million entries costs what the caller's cap allows.
        foreach (var info in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            yield return Entry(info);
    }

    private static GroupPolicyFolderEntry Entry(FileSystemInfo info)
    {
        var link = (info.Attributes & FileAttributes.ReparsePoint) != 0;
        var folder = (info.Attributes & FileAttributes.Directory) != 0;
        return new GroupPolicyFolderEntry(info.Name, folder, link, !folder && !link && info is FileInfo file ? file.Length : 0);
    }

    public GroupPolicyFileContent Read(string path, int maxBytes)
    {
        using var handle = OpenForRead(path);
        // Judged on the handle that was opened, so what was checked is what is read.
        var attributes = File.GetAttributes(handle);
        if ((attributes & FileAttributes.ReparsePoint) != 0) return new GroupPolicyFileContent(null, 0, LinkRefusal);
        if ((attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0) return new GroupPolicyFileContent(null, 0, NotAFileRefusal);
        using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: false);
        var size = stream.Length;
        if (size > maxBytes) return new GroupPolicyFileContent(null, size);
        var content = new byte[(int)size];
        stream.ReadExactly(content);
        return new GroupPolicyFileContent(content, size);
    }

    public GroupPolicyFileDigest Digest(string path, int keepBytes, long hashBytes)
    {
        using var handle = OpenForRead(path);
        // Judged on the handle that was opened, as Read does.
        var attributes = File.GetAttributes(handle);
        if ((attributes & FileAttributes.ReparsePoint) != 0) return new GroupPolicyFileDigest(0, null, null, LinkRefusal);
        if ((attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0) return new GroupPolicyFileDigest(0, null, null, NotAFileRefusal);
        using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: false);
        if (stream.Length > hashBytes) return new GroupPolicyFileDigest(stream.Length, null, null);
        return GroupPolicyFileDigest.FromStream(stream, keepBytes, hashBytes);
    }

    /// <summary>
    /// One handle, for reading only. On Windows the file is opened WITHOUT following a link (the handle is then the
    /// link itself and its attributes say so); elsewhere a link is refused before the open.
    /// </summary>
    private static SafeFileHandle OpenForRead(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (new FileInfo(path).LinkTarget is not null) throw new IOException(LinkRefusal);
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        var handle = CreateFile(path, GenericRead, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint | FileFlagSequentialScan, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (error is 5 or 86 or 1244 or 1265 or 1326 or 1396 or 2202) throw new UnauthorizedAccessException(new Win32Exception(error).Message);
        throw new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);
    }

    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 1, FileShareWrite = 2, FileShareDelete = 4;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagSequentialScan = 0x08000000;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    /// <summary>True for the answers a share gives an identity it does not accept: access denied, or a sign-in it would not take.</summary>
    public static bool IsAccessRefused(Exception ex)
    {
        if (ex is UnauthorizedAccessException or System.Security.SecurityException) return true;
        if (ex is not IOException) return false;
        // The Win32 code sits in the low 16 bits of an HRESULT made from it.
        return (ex.HResult & 0xFFFF) is 5 /* access denied */ or 86 /* wrong password */ or 1244 /* not authenticated */
            or 1265 /* downgrade detected */ or 1326 /* logon failure */ or 1396 /* wrong target name */ or 2202 /* bad user name */;
    }

    private const int Logon32LogonNewCredentials = 9;
    private const int Logon32ProviderWinNt50 = 3;

    [DllImport("advapi32.dll", EntryPoint = "LogonUserW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUser(string lpszUsername, string? lpszDomain, string lpszPassword, int dwLogonType, int dwLogonProvider, out SafeAccessTokenHandle phToken);

    [SupportedOSPlatform("windows")]
    private static T RunAs<T>(AdLogonCredential credential, Func<T> work)
    {
        var (user, domain) = AdLdapBinder.SplitDownLevelLogonName(credential.Username);
        if (!LogonUser(user, domain, credential.Password, Logon32LogonNewCredentials, Logon32ProviderWinNt50, out var token))
        {
            var error = Marshal.GetLastWin32Error();
            token?.Dispose();
            throw new UnauthorizedAccessException(string.Concat(
                "The policy's files could not be read as the service's own account, and Windows would not sign in the connection's directory account for the share (",
                new Win32Exception(error).Message, ")."));
        }
        using (token)
        {
            return WindowsIdentity.RunImpersonated(token, work);
        }
    }
}

/// <summary>The caps of one policy read.</summary>
public sealed record GroupPolicyReadLimits(
    int MaxDepth = 8,
    int MaxFiles = 2000,
    int MaxRegistryPolBytes = 8 * 1024 * 1024,
    int MaxSecurityTemplateBytes = 2 * 1024 * 1024,
    int MaxGptIniBytes = 64 * 1024,
    int MaxDirectories = 500,
    int MaxEntriesPerDirectory = 2000);

/// <summary>What the walk of one policy's folder found: the files with their listed sizes, what could not be listed, and whether a cap was hit.</summary>
public sealed class GroupPolicyFolderListing
{
    public List<(string Relative, long Size)> Files { get; } = new();
    public List<GroupPolicyPartError> Errors { get; } = new();
    /// <summary>True when any cap was hit (depth, folders, entries of one folder, files).</summary>
    public bool Truncated { get; set; }
    /// <summary>True when the list of files itself is short (every cap but depth).</summary>
    public bool OtherContentTruncated { get; set; }
}

/// <summary>
/// UC041: the walk of one policy's folder into <see cref="GroupPolicySettings"/>. Under the accepted root only; the
/// root itself must be an ordinary folder and no link is ever followed; depth, folder count, entries per folder, file
/// count and file sizes are capped and a cap that was hit is said. One unreadable file costs its own part, not the
/// rest. Two things leave this method: the root failing to list (the caller may then try another identity), and a
/// root that is refused outright (<see cref="GroupPolicyReadRefusedException"/>).
/// </summary>
public static class GroupPolicyFolderReader
{
    public const string GptIniPath = "GPT.INI";
    public const string MachineRegistryPath = @"Machine\Registry.pol";
    public const string UserRegistryPath = @"User\Registry.pol";
    public const string SecurityTemplatePath = @"Machine\Microsoft\Windows NT\SecEdit\GptTmpl.inf";
    public const string RootIsLinkRefusal = "The policy's folder is a link to another place, so it is not read.";
    public const string RootMissingRefusal = "The policy's folder was not found on the domain's policies share.";

    /// <summary>
    /// THE walk of a policy's folder, shared by the settings read and the record of a version: every file under the
    /// accepted root with its listed size, under the caps, and what could not be listed or followed. The root is
    /// judged first (<see cref="GroupPolicyReadRefusedException"/>); a root that will not list leaves as it is, so the
    /// caller may try another identity.
    /// </summary>
    /// <param name="ct">Checked before every folder listing and every entry.</param>
    public static GroupPolicyFolderListing List(IGroupPolicyFileAccess files, string root, GroupPolicyReadLimits? limits = null, CancellationToken ct = default)
    {
        limits ??= new GroupPolicyReadLimits();
        ct.ThrowIfCancellationRequested();

        // The root is judged before anything inside it is listed: a link here would take the whole walk elsewhere.
        var rootEntry = files.Describe(root);
        if (rootEntry is null) throw new GroupPolicyReadRefusedException(RootMissingRefusal);
        if (rootEntry.IsLink || !rootEntry.IsDirectory) throw new GroupPolicyReadRefusedException(RootIsLinkRefusal);

        var settings = new GroupPolicyFolderListing();
        var found = settings.Files;
        var pending = new Queue<(string Relative, int Depth)>();
        pending.Enqueue((string.Empty, 0));
        var counted = 0;
        var directories = 0;
        var stopped = false;

        while (pending.Count > 0 && !stopped)
        {
            var (relative, depth) = pending.Dequeue();
            if (++directories > limits.MaxDirectories)
            {
                settings.Truncated = true;
                settings.OtherContentTruncated = true;
                settings.Errors.Add(new GroupPolicyPartError { Part = "Folder", Message = string.Concat("The policy holds more than ", limits.MaxDirectories.ToString("N0"), " folders; the rest are not listed.") });
                break;
            }

            // Lazily, and no further than the cap: one entry more than the cap says the folder was cut.
            var entries = new List<GroupPolicyFolderEntry>();
            var cut = false;
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in files.List(relative.Length == 0 ? root : string.Concat(root, @"\", relative)))
                {
                    ct.ThrowIfCancellationRequested();
                    if (entries.Count >= limits.MaxEntriesPerDirectory) { cut = true; break; }
                    entries.Add(entry);
                }
            }
            catch (Exception ex) when (relative.Length > 0 && ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                settings.Errors.Add(new GroupPolicyPartError { Part = relative, Message = "This folder could not be listed." });
                continue;
            }
            if (cut)
            {
                settings.Truncated = true;
                settings.OtherContentTruncated = true;
                settings.Errors.Add(new GroupPolicyPartError
                {
                    Part = relative.Length == 0 ? "Folder" : relative,
                    Message = string.Concat("This folder holds more than ", limits.MaxEntriesPerDirectory.ToString("N0"), " entries; the rest are not listed."),
                });
            }

            foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                // A name is one path segment; anything else did not come from a folder listing.
                if (string.IsNullOrEmpty(entry.Name) || entry.Name is "." or ".." || entry.Name.IndexOfAny(new[] { '\\', '/', ':' }) >= 0) continue;
                var path = relative.Length == 0 ? entry.Name : string.Concat(relative, @"\", entry.Name);
                if (entry.IsLink)
                {
                    settings.Errors.Add(new GroupPolicyPartError { Part = path, Message = WindowsGroupPolicyFileAccess.LinkRefusal });
                    continue;
                }
                if (entry.IsDirectory)
                {
                    if (depth + 1 > limits.MaxDepth)
                    {
                        settings.Truncated = true;
                        settings.Errors.Add(new GroupPolicyPartError { Part = path, Message = "This folder is deeper than this product reads; what it holds is not listed." });
                    }
                    else pending.Enqueue((path, depth + 1));
                    continue;
                }
                if (++counted > limits.MaxFiles)
                {
                    settings.Truncated = true;
                    settings.OtherContentTruncated = true;
                    settings.Errors.Add(new GroupPolicyPartError { Part = "Folder", Message = string.Concat("The folder holds more than ", limits.MaxFiles.ToString("N0"), " files; the rest are not listed.") });
                    stopped = true;
                    break;
                }
                found.Add((path, entry.Size));
            }
        }
        return settings;
    }

    /// <param name="ct">Checked before every folder listing, every entry and every file read: a read given up at its deadline stops at the next one.</param>
    public static GroupPolicySettings Read(IGroupPolicyFileAccess files, string root, GroupPolicyReadLimits? limits = null, CancellationToken ct = default)
    {
        limits ??= new GroupPolicyReadLimits();
        var listing = List(files, root, limits, ct);
        var settings = new GroupPolicySettings { Truncated = listing.Truncated, OtherContentTruncated = listing.OtherContentTruncated };
        settings.Errors.AddRange(listing.Errors);
        var found = listing.Files;

        foreach (var (relative, size) in found)
        {
            ct.ThrowIfCancellationRequested();
            if (Is(relative, GptIniPath))
            {
                if (ReadPart(files, root, relative, limits.MaxGptIniBytes, settings) is { } ini)
                {
                    settings.FileVersion = GptIni.ReadVersion(ini);
                    if (settings.FileVersion is null)
                        settings.Errors.Add(new GroupPolicyPartError { Part = relative, Message = "The file gives no version number." });
                }
            }
            else if (Is(relative, MachineRegistryPath)) ReadRegistry(files, root, relative, limits, settings, settings.Computer);
            else if (Is(relative, UserRegistryPath)) ReadRegistry(files, root, relative, limits, settings, settings.User);
            else if (Is(relative, SecurityTemplatePath))
            {
                if (ReadPart(files, root, relative, limits.MaxSecurityTemplateBytes, settings) is { } inf)
                {
                    var template = SecurityTemplate.Parse(inf);
                    if (template.Error is not null) settings.Errors.Add(new GroupPolicyPartError { Part = relative, Message = template.Error });
                    settings.SecuritySections = template.Sections.ToList();
                    settings.SecurityTruncated = template.Truncated;
                    if (template.Truncated) settings.Truncated = true;
                }
            }
            else settings.OtherContent.Add(new GroupPolicyFile { RelativePath = relative, Size = size });
        }
        settings.OtherContentCount = settings.OtherContent.Count;
        if (!found.Any(f => Is(f.Relative, GptIniPath)))
            settings.Errors.Add(new GroupPolicyPartError { Part = GptIniPath, Message = "The folder has no version file." });
        return settings;
    }

    private static bool Is(string relative, string known) => relative.Equals(known, StringComparison.OrdinalIgnoreCase);

    private static void ReadRegistry(IGroupPolicyFileAccess files, string root, string relative, GroupPolicyReadLimits limits, GroupPolicySettings settings, GroupPolicyHalf half)
    {
        half.HasRegistryFile = true;
        if (ReadPart(files, root, relative, limits.MaxRegistryPolBytes, settings) is not { } content) return;
        var parsed = RegistryPol.Parse(content);
        if (parsed.Error is not null)
        {
            settings.Errors.Add(new GroupPolicyPartError { Part = relative, Message = parsed.Error });
            return;
        }
        half.Registry = parsed.Entries.ToList();
        half.RegistryCount = parsed.TotalEntries;
        half.RegistryTruncated = parsed.Truncated;
        if (parsed.Truncated) settings.Truncated = true;
    }

    /// <summary>One known file's bytes, or null with the reason recorded against the file. The reason never carries content.</summary>
    private static byte[]? ReadPart(IGroupPolicyFileAccess files, string root, string relative, int maxBytes, GroupPolicySettings settings)
    {
        try
        {
            var read = files.Read(string.Concat(root, @"\", relative), maxBytes);
            if (read.Refusal is not null)
            {
                settings.Errors.Add(new GroupPolicyPartError { Part = relative, Message = read.Refusal });
                return null;
            }
            if (read.Content is not null) return read.Content;
            settings.Truncated = true;
            settings.Errors.Add(new GroupPolicyPartError
            {
                Part = relative,
                Message = string.Concat("The file is ", read.Size.ToString("N0"), " bytes, larger than the ", maxBytes.ToString("N0"), " bytes this product reads; it was not read."),
            });
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            settings.Errors.Add(new GroupPolicyPartError { Part = relative, Message = "The file could not be opened." });
            return null;
        }
    }
}
