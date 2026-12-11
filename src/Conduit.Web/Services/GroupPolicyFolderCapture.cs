using Conduit.Readers.ActiveDirectory.GroupPolicy;

namespace Conduit.Web.Services;

/// <summary>How much one record of a policy keeps. The defaults are the product's bounds; a test hands in small ones.</summary>
public sealed record GroupPolicyCaptureLimits(
    int MaxFileBytes = GroupPolicyCaptureBounds.MaxFileBytes,
    long MaxCommandBytes = GroupPolicyCaptureBounds.MaxCommandBytes,
    long MaxHashedBytes = GroupPolicyCaptureBounds.MaxHashedBytes);

/// <summary>One file read and waiting to be handed over: its SHA-256 (lower-case hex) and its bytes.</summary>
public sealed record GroupPolicyPendingFile(string Sha256, byte[] Content, GroupPolicyCapturedFile File);

/// <summary>
/// UC041 (record and list versions): one policy's folder as found, for a stored version, taken in steps so that
/// READING and HANDING OVER are apart: <see cref="List"/> and <see cref="ReadNext"/> touch the share (and run inside
/// the file access's sign-in); <see cref="Handed"/> records what became of the bytes, which the caller hands over
/// in between, outside that sign-in. The same walk as the settings read (<see cref="GroupPolicyFolderReader.List"/>:
/// the accepted root only, no link followed, the same caps). READ ONLY: nothing is written to the folder.
///
/// Every file is read through once and hashed as it is read. A file larger than the per-file bound is listed with
/// its size and hash and marked as not kept. Each distinct content is handed over once. When the bound for the whole
/// record is reached, the remaining files are still read through and listed, and marked as not kept. Never more than
/// one file's bytes are held at a time, and never a file over the per-file bound.
/// </summary>
public sealed class GroupPolicyCaptureSession
{
    private readonly IGroupPolicyFileAccess _files;
    private readonly string _root;
    private readonly GroupPolicyCaptureLimits _limits;
    private readonly GroupPolicyCapture _capture = new();
    private readonly HashSet<string> _keptHashes = new(StringComparer.Ordinal);
    private List<(string Relative, long Size)> _order = new();
    private int _next;
    private long _keptBytes;
    private bool _totalReached;
    private bool _walkWhole;
    private bool _awaitingHandOver;
    private int _refusedAt = -1;

    public GroupPolicyCaptureSession(IGroupPolicyFileAccess files, string root, GroupPolicyCaptureLimits? limits = null)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _limits = limits ?? new GroupPolicyCaptureLimits();
    }

    /// <summary>Walks the folder. Touches the share: call it inside the file access's sign-in.</summary>
    public void List(GroupPolicyReadLimits? walkLimits = null, CancellationToken ct = default)
    {
        var listing = GroupPolicyFolderReader.List(_files, _root, walkLimits, ct);
        _capture.FileCount = listing.Files.Count;
        _capture.Notes.AddRange(listing.Errors);
        _walkWhole = !listing.Truncated && listing.Errors.Count == 0;
        // The files this product reads settings from go first, so the bound for the whole record cuts the others first.
        _order = listing.Files.OrderBy(f => GroupPolicyFolderCapture.IsInterpreted(f.Relative) ? 0 : 1).ThenBy(f => f.Relative, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Reads files through until one has bytes to hand over, and returns it; null when every file has been read.
    /// Touches the share: call it inside the file access's sign-in. The file returned must be answered with
    /// <see cref="Handed"/> before the next call.
    ///
    /// The first time a file answers with an access refusal, the refusal LEAVES this method with that file not yet
    /// listed: it is what earns the second identity (as a refused root does for the settings read). Called again, the
    /// same file is read again; a second refusal lists it as not kept. Use <see cref="GroupPolicyFolderCapture.Next"/>.
    /// </summary>
    public GroupPolicyPendingFile? ReadNext(CancellationToken ct = default)
    {
        if (_awaitingHandOver) throw new InvalidOperationException("The file read before has not been answered yet.");
        while (_next < _order.Count)
        {
            ct.ThrowIfCancellationRequested();
            var (relative, listedSize) = _order[_next++];
            var file = new GroupPolicyCapturedFile { RelativePath = relative, Size = listedSize, Interpreted = GroupPolicyFolderCapture.IsInterpreted(relative) };
            _capture.Files.Add(file);

            GroupPolicyFileDigest digest;
            try
            {
                // Once the whole record's bound is reached nothing more is held: the file is only read through for its hash.
                digest = _files.Digest(string.Concat(_root, @"\", relative), _totalReached ? 0 : _limits.MaxFileBytes, _limits.MaxHashedBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                if (WindowsGroupPolicyFileAccess.IsAccessRefused(ex) && _refusedAt != _next - 1)
                {
                    _refusedAt = --_next;
                    _capture.Files.RemoveAt(_capture.Files.Count - 1);
                    throw;
                }
                file.NotKeptReason = GroupPolicyFolderCapture.UnreadableText;
                continue;
            }
            if (digest.Refusal is not null)
            {
                file.NotKeptReason = digest.Refusal;
                continue;
            }
            file.Size = digest.Size;
            file.Sha256 = digest.Sha256;
            if (digest.Sha256 is null) { file.NotKeptReason = GroupPolicyFolderCapture.TooLargeToHashText(_limits.MaxHashedBytes); continue; }
            if (digest.Size > _limits.MaxFileBytes) { file.NotKeptReason = GroupPolicyFolderCapture.TooLargeText(_limits.MaxFileBytes); continue; }
            // Each distinct content once: a second file with the same bytes is kept by the first one's hand-over.
            if (_keptHashes.Contains(digest.Sha256)) { file.Kept = true; continue; }
            if (_totalReached || digest.Content is null || _keptBytes + digest.Size > _limits.MaxCommandBytes)
            {
                _totalReached = true;
                file.NotKeptReason = GroupPolicyFolderCapture.TotalReachedText(_limits.MaxCommandBytes);
                continue;
            }
            _awaitingHandOver = true;
            return new GroupPolicyPendingFile(digest.Sha256, digest.Content, file);
        }
        return null;
    }

    /// <summary>What became of the bytes of the file <see cref="ReadNext"/> returned: null when they were taken, or the reason in words. Touches no file.</summary>
    public void Handed(GroupPolicyPendingFile pending, string? refusal)
    {
        ArgumentNullException.ThrowIfNull(pending);
        _awaitingHandOver = false;
        if (refusal is not null)
        {
            pending.File.NotKeptReason = refusal;
            return;
        }
        pending.File.Kept = true;
        _keptHashes.Add(pending.Sha256);
        _keptBytes += pending.File.Size;
    }

    /// <summary>The record, once <see cref="ReadNext"/> has answered null. Touches no file.</summary>
    public GroupPolicyCapture Finish()
    {
        _capture.TotalBytes = _capture.Files.Sum(f => f.Size);
        _capture.Complete = _walkWhole && _capture.Files.All(f => f.Kept);
        _capture.Files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
        return _capture;
    }
}

/// <summary>UC041 (record and list versions): the words and the one-call form of <see cref="GroupPolicyCaptureSession"/>.</summary>
public static class GroupPolicyFolderCapture
{
    public const string UnreadableText = "The file could not be opened, so its bytes were not kept.";
    public const string HandOverFailedText = "The file's bytes could not be handed over for keeping.";

    public static string TooLargeText(int maxFileBytes) =>
        string.Concat("The file is larger than the ", maxFileBytes.ToString("N0"), " bytes kept for one file, so its bytes were not kept.");

    public static string TooLargeToHashText(long maxHashedBytes) =>
        string.Concat("The file is larger than the ", maxHashedBytes.ToString("N0"), " bytes this product reads through, so it is listed by its size only.");

    public static string TotalReachedText(long maxCommandBytes) =>
        string.Concat("The ", maxCommandBytes.ToString("N0"), " bytes kept for one record were already reached, so this file's bytes were not kept.");

    /// <summary>
    /// The whole record in one call, with no sign-in of its own: the walk, then each file read and handed to
    /// <paramref name="keep"/> in turn. For a caller that needs no second identity (and for tests); the job server's
    /// command reads inside the sign-in and hands over outside it (AdAgentGroupPolicyExecutor.CaptureWithinAsync).
    /// </summary>
    /// <param name="keep">
    /// Takes one file's bytes for keeping, by their SHA-256 (lower-case hex). Answers null when they were taken, or
    /// the reason in words when they were not; that file is then listed as not kept and the walk goes on.
    /// </param>
    /// <param name="ct">Checked before every folder listing, every entry and every file.</param>
    public static GroupPolicyCapture Capture(IGroupPolicyFileAccess files, string root, Func<string, byte[], string?> keep,
        GroupPolicyCaptureLimits? limits = null, GroupPolicyReadLimits? walkLimits = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keep);
        var session = new GroupPolicyCaptureSession(files, root, limits);
        session.List(walkLimits, ct);
        while (Next(session, read => read(), ct) is { } pending)
        {
            string? refused;
            try
            {
                refused = keep(pending.Sha256, pending.Content);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                refused = HandOverFailedText;
            }
            session.Handed(pending, refused);
        }
        return session.Finish();
    }

    /// <summary>
    /// The next file with bytes to hand over, read through <paramref name="run"/> (the file access's sign-in, or
    /// nothing at all). A file that refuses the identity it was read as is read once more through
    /// <paramref name="run"/>: with a stored sign-in that second read is the second identity's; without one it is the
    /// same identity again, and the file is then listed as not kept.
    /// </summary>
    public static GroupPolicyPendingFile? Next(GroupPolicyCaptureSession session, Func<Func<GroupPolicyPendingFile?>, GroupPolicyPendingFile?> run, CancellationToken ct)
    {
        try
        {
            return run(() => session.ReadNext(ct));
        }
        catch (Exception ex) when (WindowsGroupPolicyFileAccess.IsAccessRefused(ex))
        {
            return run(() => session.ReadNext(ct));
        }
    }

    /// <summary>True for the four files this product reads settings from.</summary>
    public static bool IsInterpreted(string relative) =>
        relative.Equals(GroupPolicyFolderReader.GptIniPath, StringComparison.OrdinalIgnoreCase)
        || relative.Equals(GroupPolicyFolderReader.MachineRegistryPath, StringComparison.OrdinalIgnoreCase)
        || relative.Equals(GroupPolicyFolderReader.UserRegistryPath, StringComparison.OrdinalIgnoreCase)
        || relative.Equals(GroupPolicyFolderReader.SecurityTemplatePath, StringComparison.OrdinalIgnoreCase);
}
