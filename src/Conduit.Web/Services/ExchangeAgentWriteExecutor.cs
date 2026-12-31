using System.Text.Json;
using System.Text.Json.Serialization;
using Conduit.Connectors.EntraID;
using Conduit.Connectors.ExchangeOnline;
using Conduit.DataAccess.Repositories;
using Conduit.Readers.ActiveDirectory;
using Conduit.Sync.Security;

namespace Conduit.Web.Services;

/// <summary>The agent command IdentityCenter queues for a change to an Exchange Online mailbox. Never logged.</summary>
public sealed class ApplyExchangeWritePayload
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("sourceConnectionName")] public string? SourceConnectionName { get; set; }
    [JsonPropertyName("operation")] public string? Operation { get; set; }
    /// <summary>The mailbox, by the Microsoft Entra object id of its user.</summary>
    [JsonPropertyName("mailboxObjectGuid")] public string? MailboxObjectGuid { get; set; }
    [JsonPropertyName("address")] public string? Address { get; set; }
    [JsonPropertyName("hidden")] public bool? Hidden { get; set; }
    [JsonPropertyName("forwardTo")] public string? ForwardTo { get; set; }
    /// <summary>
    /// SetForwarding: whose address <see cref="ForwardTo"/> must be, by Microsoft Entra object id. Version 2 of the
    /// command always carries it; version 1 need not (an administrator's own forward to an address they typed).
    /// </summary>
    [JsonPropertyName("forwardToObjectGuid")] public string? ForwardToObjectGuid { get; set; }
    [JsonPropertyName("keepCopy")] public bool? KeepCopy { get; set; }
    /// <summary>SetAutoReply: the reply to people inside the organisation, as plain text.</summary>
    [JsonPropertyName("internalReply")] public string? InternalReply { get; set; }
    /// <summary>SetAutoReply: the reply to everybody else, as plain text. The same as inside when the command does not say.</summary>
    [JsonPropertyName("externalReply")] public string? ExternalReply { get; set; }
    /// <summary>FullAccess, SendAs or SendOnBehalf.</summary>
    [JsonPropertyName("accessKind")] public string? AccessKind { get; set; }
    /// <summary>The other account, by its Microsoft Entra object id.</summary>
    [JsonPropertyName("trusteeObjectGuid")] public string? TrusteeObjectGuid { get; set; }
}

/// <summary>
/// The rules of the Exchange Online write door that need no database, no credential and no call to Exchange: what
/// may be asked for, in what shape, and the words of each refusal. Pure, so every rule is proven by a test.
/// </summary>
public static class ExchangeWriteGate
{
    public const string CommandType = "ApplyExchangeWrite";

    public const string AddAddress = "AddAddress";
    public const string RemoveAddress = "RemoveAddress";
    public const string SetPrimaryAddress = "SetPrimaryAddress";
    public const string SetHiddenFromAddressLists = "SetHiddenFromAddressLists";
    public const string SetForwarding = "SetForwarding";
    public const string ClearForwarding = "ClearForwarding";
    /// <summary>MAILBOX-TO-SHARED-01: under the first switch, as hiding is. It hands the mailbox's mail to nobody.</summary>
    public const string ConvertToShared = "ConvertToShared";
    /// <summary>AUTO-REPLY-01: under the first switch, as hiding is. It answers mail; it hands the mailbox's mail to nobody.</summary>
    public const string SetAutoReply = "SetAutoReply";
    /// <summary>AUTO-REPLY-OFF-01: under the first switch too. It stops a reply; it gives nobody anything.</summary>
    public const string ClearAutoReply = "ClearAutoReply";
    public const string GrantAccess = "GrantAccess";
    public const string RemoveAccess = "RemoveAccess";

    public static readonly IReadOnlyList<string> Operations = new[]
    {
        AddAddress, RemoveAddress, SetPrimaryAddress, SetHiddenFromAddressLists, SetForwarding, ClearForwarding, GrantAccess, RemoveAccess, ConvertToShared, SetAutoReply, ClearAutoReply
    };

    public static readonly IReadOnlyList<string> AccessKinds = new[] { "FullAccess", "SendAs", "SendOnBehalf" };

    public const string SwitchedOff =
        "ApplyExchangeWrite: refused: this job server does not make Exchange Online mailbox changes yet. An administrator switches that on in Conduit, under Configuration, General.";
    public const string AccessSwitchedOff =
        "ApplyExchangeWrite: refused: this job server does not change who may use a mailbox, or where its mail is forwarded, yet. An administrator switches that on in Conduit, under Configuration, General.";

    /// <summary>The command's largest size, and the longest connection name, this job server reads.</summary>
    public const int MaxPayloadLength = 8192;
    public const int MaxConnectionNameLength = 256;

    /// <summary>How many grants of access and forwards one job server makes in an hour, all connections together.</summary>
    public const int MaxHandoversPerHour = 30;

    public const string NoDirectory =
        "ApplyExchangeWrite: refused: this job server has no Microsoft Entra connection that knows this mailbox's account, so it cannot check whose mailbox it is. Add the Entra connection for the same organisation here first.";
    public const string DirectoryUnread =
        "ApplyExchangeWrite: refused: the mailbox's account could not be read in Microsoft Entra, so nothing was changed.";
    public const string TooMany =
        "ApplyExchangeWrite: refused: this job server has made as many grants of mailbox access and forwards as it makes in an hour. Try again later.";

    public static string Refused(string why) => "ApplyExchangeWrite: refused: " + why;

    /// <summary>True for the two operations that change who may use a mailbox.</summary>
    public static bool IsAccess(string operation) => operation is GrantAccess or RemoveAccess;

    /// <summary>
    /// What the second switch governs: who may use a mailbox, and setting a forward. Both hand a mailbox's mail to
    /// somebody else. Clearing a forward does not, so it needs only the first.
    /// </summary>
    public static bool NeedsSecondSwitch(string operation) => operation is GrantAccess or RemoveAccess or SetForwarding;

    /// <summary>True for what gives somebody a mailbox's mail: counted against the hourly ceiling.</summary>
    public static bool IsHandover(string operation) => operation is GrantAccess or SetForwarding;

    /// <summary>
    /// The live check of whose mailbox it is, before anything about it changes. Null when the change may proceed.
    /// An administrator's mailbox receives password resets and sign-in codes, and its addresses are what people
    /// trust: it is changed in Exchange, by somebody who signs in there.
    /// </summary>
    public static string? CheckMailboxAccount(EntraDirectoryWriter.AccountFacts? live, bool eligibleForRole = false)
    {
        if (live is null) return NoDirectory;
        if (live.HoldsAdminRole)
            return "ApplyExchangeWrite: refused: this mailbox belongs to an account that holds an admin role. Change an administrator's mailbox in Exchange.";
        // An administrator who switches the role on only when needed holds none at this moment, and is one all the same.
        if (eligibleForRole)
            return "ApplyExchangeWrite: refused: this mailbox belongs to an account that can switch an admin role on for itself. Change an administrator's mailbox in Exchange.";
        if (live.InAdminRoleGroup)
            return "ApplyExchangeWrite: refused: this mailbox belongs to an account in a group that can be given admin roles. Change it in Exchange.";
        if (live.SyncedFromOnPremises)
            return "ApplyExchangeWrite: refused: this account is synced from on-premises Active Directory; change its mailbox there.";
        return null;
    }

    /// <summary>The live check of the account being given a mailbox. Null when it may be; otherwise the refusal.</summary>
    public static string? CheckHolder(EntraDirectoryWriter.OwnerFacts? live)
    {
        if (live is null) return "ApplyExchangeWrite: refused: access is given only to a user account in this organisation, and no such user was found. A group is not given a mailbox from here.";
        if (!live.IsMember) return "ApplyExchangeWrite: refused: a guest is not given access to a mailbox from here.";
        if (!live.Enabled) return "ApplyExchangeWrite: refused: a switched-off account is not given access to a mailbox.";
        return null;
    }

    /// <summary>The live check of the account mail is forwarded to, the same as a holder's. Null when it may be; otherwise the refusal.</summary>
    public static string? CheckForwardTarget(EntraDirectoryWriter.OwnerFacts? live)
    {
        if (live is null) return "ApplyExchangeWrite: refused: the account mail is forwarded to is not a user account in this organisation.";
        if (!live.IsMember) return "ApplyExchangeWrite: refused: mail is not forwarded to a guest from here.";
        if (!live.Enabled) return "ApplyExchangeWrite: refused: mail is not forwarded to a switched-off account.";
        return null;
    }

    /// <summary>The other account a change is held to, by Microsoft Entra object id: who is given access, or whose address mail goes to. Null when there is none to check.</summary>
    public static string? OtherAccount(ApplyExchangeWritePayload p) => p.Operation switch
    {
        GrantAccess => p.TrusteeObjectGuid,
        SetForwarding => p.ForwardToObjectGuid,
        _ => null
    };

    /// <summary>What the audit line says was asked for, beyond the operation and the mailbox.</summary>
    public static string AuditDetail(ApplyExchangeWritePayload p) => p.Operation switch
    {
        AddAddress or RemoveAddress or SetPrimaryAddress => "address " + p.Address,
        SetHiddenFromAddressLists => p.Hidden == true ? "hidden" : "shown",
        SetForwarding => string.Concat("to ", p.ForwardTo, p.ForwardToObjectGuid is null ? "" : string.Concat(" of ", p.ForwardToObjectGuid), p.KeepCopy == false ? ", no copy kept" : ", copy kept"),
        GrantAccess or RemoveAccess => string.Concat(p.AccessKind, " for ", p.TrusteeObjectGuid),
        ConvertToShared => "to a shared mailbox",
        // The words of a reply are not written to the audit line: they can name people.
        SetAutoReply => string.Concat("an automatic reply of ", p.InternalReply?.Length ?? 0, " characters inside, ", p.ExternalReply?.Length ?? 0, " outside"),
        ClearAutoReply => "the automatic reply switched off",
        _ => "-"
    };

    public static bool IsAddressChange(string operation) => operation is AddAddress or RemoveAddress or SetPrimaryAddress;

    /// <summary>
    /// Steps 0 and 1 of the door as one pure decision: the first switch before the payload is even read, then its
    /// shape, then the second switch for what it governs. Nothing is looked up and no credential is touched.
    /// </summary>
    public static (ApplyExchangeWritePayload? Payload, string? Refusal) Admit(bool changesOn, bool accessOn, string? payloadJson)
    {
        if (!changesOn) return (null, SwitchedOff);
        var (payload, refusal) = Parse(payloadJson);
        if (payload is null) return (null, refusal);
        if (NeedsSecondSwitch(payload.Operation!) && !accessOn) return (null, AccessSwitchedOff);
        return (payload, null);
    }

    /// <summary>The payload, or the refusal. Everything is checked for shape here; nothing is looked up.</summary>
    public static (ApplyExchangeWritePayload? Payload, string? Refusal) Parse(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return (null, Refused("the command carried nothing."));
        if (payloadJson.Length > MaxPayloadLength) return (null, Refused("the command is larger than any change this job server makes."));
        ApplyExchangeWritePayload? p;
        try
        {
            p = JsonSerializer.Deserialize<ApplyExchangeWritePayload>(payloadJson);
        }
        catch (JsonException)
        {
            return (null, Refused("the command could not be read."));
        }
        if (p is null) return (null, Refused("the command could not be read."));
        if (p.SchemaVersion is not (1 or 2)) return (null, Refused("the command is of a version this job server does not know."));
        if (string.IsNullOrWhiteSpace(p.SourceConnectionName)) return (null, Refused("the command names no connection."));
        if (p.SourceConnectionName.Length > MaxConnectionNameLength || p.SourceConnectionName.Any(char.IsControl))
            return (null, Refused("the command names no connection."));
        if (p.Operation is null || !Operations.Contains(p.Operation)) return (null, Refused("that is not a change this job server makes to a mailbox."));
        // Version 2 is a forward that says whose address it goes to, and nothing else. A job server from before it refuses it.
        if (p.SchemaVersion == 2 && p.Operation != SetForwarding) return (null, Refused("the command is of a version this job server does not know."));
        if (!Guid.TryParse(p.MailboxObjectGuid, out var mailbox)) return (null, Refused("the mailbox is not named by its Microsoft Entra object id."));
        p.MailboxObjectGuid = mailbox.ToString("D");

        switch (p.Operation)
        {
            case AddAddress or RemoveAddress or SetPrimaryAddress:
                p.Address = p.Address?.Trim();
                if (!AddressListChange.IsAddress(p.Address)) return (null, Refused("that is not an e-mail address (name@domain)."));
                break;
            case SetHiddenFromAddressLists:
                if (p.Hidden is null) return (null, Refused("hidden or shown was not said."));
                break;
            case SetForwarding:
                p.ForwardTo = p.ForwardTo?.Trim();
                if (!AddressListChange.IsAddress(p.ForwardTo)) return (null, Refused("the forwarding address is not an e-mail address (name@domain)."));
                if (p.ForwardToObjectGuid is null)
                {
                    if (p.SchemaVersion == 2) return (null, Refused("the command does not say whose address mail is forwarded to."));
                    break;
                }
                if (!Guid.TryParse(p.ForwardToObjectGuid, out var target)) return (null, Refused("the account mail is forwarded to is not named by its Microsoft Entra object id."));
                if (target == mailbox) return (null, Refused("a mailbox is not forwarded to itself."));
                p.ForwardToObjectGuid = target.ToString("D");
                break;
            case SetAutoReply:
                p.ExternalReply = string.IsNullOrWhiteSpace(p.ExternalReply) ? p.InternalReply : p.ExternalReply;
                try
                {
                    ExchangeMailboxWrite.ReplyAsHtml(p.InternalReply, "inside the organisation");
                    ExchangeMailboxWrite.ReplyAsHtml(p.ExternalReply, "outside the organisation");
                }
                catch (ArgumentException ex) { return (null, Refused(char.ToLowerInvariant(ex.Message[0]) + ex.Message[1..])); }
                break;
            case GrantAccess or RemoveAccess:
                if (p.AccessKind is null || !AccessKinds.Contains(p.AccessKind)) return (null, Refused("the kind of access is not one of full access, send as, send on behalf."));
                if (!Guid.TryParse(p.TrusteeObjectGuid, out var trustee)) return (null, Refused("the other account is not named by its Microsoft Entra object id."));
                if (trustee == mailbox) return (null, Refused("a mailbox is not given access to itself."));
                p.TrusteeObjectGuid = trustee.ToString("D");
                break;
        }
        return (p, null);
    }

    public static AddressListChangeKind KindOf(string operation) => operation switch
    {
        AddAddress => AddressListChangeKind.Add,
        RemoveAddress => AddressListChangeKind.Remove,
        _ => AddressListChangeKind.MakePrimary
    };

    /// <summary>The write script's operation for an access change.</summary>
    public static string ScriptOperationFor(string operation, string accessKind) => (operation, accessKind) switch
    {
        (GrantAccess, "FullAccess") => ExchangeMailboxWrite.GrantFullAccess,
        (RemoveAccess, "FullAccess") => ExchangeMailboxWrite.RemoveFullAccess,
        (GrantAccess, "SendAs") => ExchangeMailboxWrite.GrantSendAs,
        (RemoveAccess, "SendAs") => ExchangeMailboxWrite.RemoveSendAs,
        (GrantAccess, _) => ExchangeMailboxWrite.GrantSendOnBehalf,
        _ => ExchangeMailboxWrite.RemoveSendOnBehalf
    };

    /// <summary>What the settler in IdentityCenter reads back: the mailbox as Exchange reported it after the change.</summary>
    public static string ResultJson(ExchangeMailboxWriteResult after) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["proxyAddresses"] = after.Addresses,
        ["primarySmtpAddress"] = after.PrimaryAddress,
        ["hiddenFromAddressListsEnabled"] = after.Hidden,
        ["forwardingSmtpAddress"] = after.ForwardingSmtpAddress,
        ["forwardingAddress"] = after.ForwardingAddress,
        ["deliverToMailboxAndForward"] = after.KeepCopy
    });
}

/// <summary>What Microsoft Entra says, now, about the mailbox's own account and about an account being given it.</summary>
/// <remarks>
/// <paramref name="EligibleForRole"/>: the account can switch an admin role on for itself, though it holds none right now.
/// <paramref name="EligibilityNotLicensed"/>: role eligibility was not read, because Entra answered that the
/// organisation has no licence for it; nobody was taken as eligible. The caller writes that to its audit line.
/// </remarks>
public sealed record ExchangeAccountLook(bool DirectoryFound, EntraDirectoryWriter.AccountFacts? Mailbox, EntraDirectoryWriter.OwnerFacts? Holder, bool EligibleForRole = false, bool EligibilityNotLicensed = false);

/// <summary>
/// Whose mailbox it is. The Exchange Online app cannot read directory roles (it holds no such permission, on
/// purpose), so the question goes to a Microsoft Entra connection this job server already holds.
/// </summary>
public interface IExchangeAccountGuard
{
    /// <summary>Throws when Entra could not be read: the caller refuses.</summary>
    Task<ExchangeAccountLook> LookAsync(string mailboxId, string? holderId, CancellationToken ct);
}

/// <summary>
/// Asks each active Entra connection of this job server for the mailbox's account; the one that knows it is the
/// mailbox's directory (an Entra object id belongs to one directory only), and the holder is looked up there too.
/// </summary>
public sealed class EntraExchangeAccountGuard : IExchangeAccountGuard
{
    private readonly CredentialProtector _protector;
    private readonly TenantRepository _tenants;

    public EntraExchangeAccountGuard(CredentialProtector protector, TenantRepository tenants)
    {
        _protector = protector;
        _tenants = tenants;
    }

    /// <summary>
    /// True only for Graph's own code for "this organisation has no licence for role eligibility". With no such
    /// licence there are no eligible role assignments to hold, so the read's refusal answers the question.
    /// </summary>
    public static bool NoRoleEligibilityHere(string? graphErrorCode) =>
        string.Equals(graphErrorCode, "AadPremiumLicenseRequired", StringComparison.Ordinal);

    public async Task<ExchangeAccountLook> LookAsync(string mailboxId, string? holderId, CancellationToken ct)
    {
        Exception? unread = null;
        foreach (var tenant in await _tenants.GetAllAsync())
        {
            if (!tenant.IsActive || !string.Equals(tenant.SystemType, "EntraID", StringComparison.OrdinalIgnoreCase)) continue;
            EntraDirectoryWriter? directory;
            EntraDirectoryWriter.AccountFacts? account;
            try
            {
                directory = await EntraDirectoryWriter.CreateAsync(_protector, tenant.Id);
                if (directory is null) continue;
                account = await directory.GetAccountFactsAsync(mailboxId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Another organisation's connection, or one whose secret ran out, must not stop the one that knows
                // the account from answering. Remembered: if none answers, the caller is told Entra could not be read.
                unread = ex;
                continue;
            }
            if (account is null) continue;
            // From here on this IS the account's directory: any read that fails throws, and the caller refuses.
            bool eligible;
            var notLicensed = false;
            try
            {
                eligible = (await directory.GetRemovalFactsAsync(mailboxId, ct)).EligibleForRole;
            }
            catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (NoRoleEligibilityHere(ex.Error?.Code))
            {
                // First live run: an organisation without the licence for role eligibility is refused the whole
                // read. That IS the answer: nobody there can be made eligible for a role. Any other failure of this
                // read still throws, and the caller refuses.
                eligible = false;
                notLicensed = true;
            }
            var holder = holderId is null ? null : await directory.GetOwnerFactsAsync(holderId, ct);
            return new ExchangeAccountLook(true, account, holder, eligible, notLicensed);
        }
        if (unread is not null) throw new InvalidOperationException("No Microsoft Entra connection of this job server could be read for the account.", unread);
        return new ExchangeAccountLook(false, null, null);
    }
}

/// <summary>
/// EXCHANGE-ONLINE-WRITE-01: carries out one change to an Exchange Online mailbox that IdentityCenter queued as
/// <c>ApplyExchangeWrite</c>. IdentityCenter is a separate trust domain, and the app's Exchange role allows far
/// more than this: the door below is the limit. In order:
///   0  this job server's switch, before anything is read; and its second switch for who may use a mailbox and
///      for setting a forward, since both hand a mailbox's mail to somebody else;
///   1  the payload's shape (<see cref="ExchangeWriteGate.Parse"/>): a known operation, a mailbox and a holder only
///      by Entra object id, an address that is an address;
///   2  the credential comes from the connection the payload NAMES, resolved here; it must be an active Exchange
///      Online connection of this job server. Nothing in the payload carries or selects a credential;
///   3  whose mailbox it is, read live in Microsoft Entra: the mailbox of an account that holds an admin role, can
///      switch one on for itself, or is in a group that can be given admin roles, is never changed from here; and a mailbox is given only to an enabled member user,
///      never a guest, a group or a switched-off account. The account a forward says it goes to is held to the same.
///      No answer from Entra is a refusal;
///   4  an hourly ceiling on grants of access and forwards;
///   5  an address change is worked out by the one address-list rule both products use
///      (<see cref="AddressListChange.Apply"/>) from the list read live just before, and the script writes it
///      only while the mailbox still has that list;
///   6  the writer forwards only inside the organisation's own domains, and, when the command says whose address it
///      is, only to an address that account's own mailbox has at that moment; and the script refuses a synced mailbox,
///      a system mailbox, and any mailbox or holder whose Entra object id is not the one named;
///   7  never throws to the caller, never logs the payload, never passes on what Exchange itself said;
///   8  every change writes a structured audit line (command id, operation, mailbox, what was asked, outcome).
/// </summary>
public sealed class ExchangeAgentWriteExecutor
{
    private static readonly SlidingCeiling HandoverCeiling = new(ExchangeWriteGate.MaxHandoversPerHour, TimeSpan.FromHours(1));

    private readonly CredentialProtector _protector;
    private readonly SinkConnectionCredentialMapRepository _credentialMap;
    private readonly TenantRepository _tenants;
    private readonly ExchangeOnlineWriteSwitch _switch;
    private readonly IExchangeOnlineShell _shell;
    private readonly IExchangeAccountGuard _guard;
    private readonly SinkRecordHashRepository _syncMemory;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger<ExchangeAgentWriteExecutor> _logger;

    public ExchangeAgentWriteExecutor(
        CredentialProtector protector,
        SinkConnectionCredentialMapRepository credentialMap,
        TenantRepository tenants,
        ExchangeOnlineWriteSwitch writeSwitch,
        IExchangeOnlineShell shell,
        IExchangeAccountGuard guard,
        ILoggerFactory loggers,
        SinkRecordHashRepository syncMemory)
    {
        _protector = protector;
        _credentialMap = credentialMap;
        _tenants = tenants;
        _switch = writeSwitch;
        _shell = shell;
        _guard = guard;
        _syncMemory = syncMemory;
        _loggers = loggers;
        _logger = loggers.CreateLogger<ExchangeAgentWriteExecutor>();
    }

    /// <summary>The mailbox after the last successful change, for the completion body. Null after a refusal or failure, and when the mailbox could not be read afterwards.</summary>
    public string? LastResultJson { get; private set; }

    public async Task<(bool Success, string Message)> ExecuteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        LastResultJson = null;

        // (0) and (1): the switches and the shape, before anything else is read.
        var (changes, access) = await _switch.ReadPositionsAsync();
        var (payload, refusal) = ExchangeWriteGate.Admit(changes, access, payloadJson);
        if (payload is null)
        {
            // Nothing of the command itself is written: it was not admitted, so nothing in it is trusted. The
            // reason is one of this door's own fixed sentences.
            _logger.LogWarning("AUDIT ApplyExchangeWrite {CommandId}: refused before anything was read: {Reason}", commandId, refusal);
            return (false, refusal!);
        }
        var op = payload.Operation!;
        var mailbox = payload.MailboxObjectGuid!;
        var asked = ExchangeWriteGate.AuditDetail(payload);

        // (2) The credential, from the named connection.
        var connection = payload.SourceConnectionName!.Trim();
        var noMapping = $"ApplyExchangeWrite: No Conduit credential mapping for source connection '{connection}'. Run a sync from this connection to register it.";
        Guid tenantId;
        try
        {
            var mappedId = await _credentialMap.GetTenantIdByNameAsync(connection);
            if (mappedId is null || mappedId.Value == Guid.Empty) return (false, noMapping);
            var mapped = await _tenants.GetByIdAsync(mappedId.Value);
            if (mapped is null || !mapped.IsActive) return (false, noMapping);
            if (!string.Equals(mapped.SystemType, ExchangeOnlineAdapter.Type, StringComparison.OrdinalIgnoreCase))
                return (false, $"ApplyExchangeWrite: source connection '{connection}' is not an Exchange Online connection.");
            tenantId = mappedId.Value;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ApplyExchangeWrite {CommandId}: failed reading the connection mapping.", commandId);
            return (false, "ApplyExchangeWrite: could not read this job server's connection mapping.");
        }

        // (3) Whose mailbox it is, and who is being given it, as Microsoft Entra has them now.
        try
        {
            var look = await _guard.LookAsync(mailbox, ExchangeWriteGate.OtherAccount(payload), ct);
            // Written whether the change then goes ahead or is refused: the log shows every time this door relied
            // on that answer in place of the read.
            if (look.EligibilityNotLicensed)
                _logger.LogWarning(
                    "AUDIT ApplyExchangeWrite {CommandId}: {Operation} on mailbox {Mailbox} through connection '{Connection}': role eligibility was not read. Microsoft Entra answered that this organisation has no licence for it, so nobody is taken as eligible.",
                    commandId, op, mailbox, connection);
            var accountRefusal = !look.DirectoryFound ? ExchangeWriteGate.NoDirectory : ExchangeWriteGate.CheckMailboxAccount(look.Mailbox, look.EligibleForRole)
                ?? (op == ExchangeWriteGate.GrantAccess ? ExchangeWriteGate.CheckHolder(look.Holder)
                    : ExchangeWriteGate.OtherAccount(payload) is not null ? ExchangeWriteGate.CheckForwardTarget(look.Holder) : null);
            if (accountRefusal is not null) return Refuse(commandId, op, mailbox, connection, asked, accountRefusal);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ApplyExchangeWrite {CommandId}: the account of mailbox {Mailbox} could not be read in Microsoft Entra.", commandId, mailbox);
            return Refuse(commandId, op, mailbox, connection, asked, ExchangeWriteGate.DirectoryUnread);
        }

        // (4) The hourly ceiling on handing a mailbox's mail to somebody.
        if (ExchangeWriteGate.IsHandover(op) && !HandoverCeiling.TryTake(DateTime.UtcNow))
            return Refuse(commandId, op, mailbox, connection, asked, ExchangeWriteGate.TooMany);

        // Set the moment a change is sent to Exchange, whatever then comes back.
        var sent = false;
        try
        {
            var writer = ExchangeOnlineMailboxWriter.Create(tenantId, _protector, _shell, _loggers.CreateLogger<ExchangeOnlineSource>());

            ExchangeMailboxWriteResult result;
            if (ExchangeWriteGate.IsAddressChange(op))
            {
                // (5) The list as it is now, then the one shared rule, then the whole new list, written only while
                //     the mailbox still has the list it was worked out from.
                var now = await writer.RunAsync(ExchangeMailboxWrite.ReadOf(mailbox), ct);
                if (!now.Ok) return Fail(commandId, op, mailbox, connection, asked, now);
                if (now.Addresses.Count(a => a.StartsWith("SMTP:", StringComparison.Ordinal)) != 1)
                    return Refuse(commandId, op, mailbox, connection, asked,
                        ExchangeWriteGate.Refused("the mailbox's address list names no single primary address as Exchange reports it, so it is not rewritten from here."));
                var outcome = AddressListChange.Apply(now.Addresses, ExchangeWriteGate.KindOf(op), payload.Address);
                if (outcome.Refusal is not null) return Refuse(commandId, op, mailbox, connection, asked, ExchangeWriteGate.Refused(outcome.Refusal));
                if (outcome.NewList is null)
                {
                    result = now;   // the list already shows the change: nothing is written
                }
                else
                {
                    sent = true;
                    result = await writer.RunAsync(ExchangeMailboxWrite.AddressesOf(mailbox, outcome.NewList, now.Addresses), ct);
                }
            }
            else
            {
                var request = op switch
                {
                    ExchangeWriteGate.SetHiddenFromAddressLists => ExchangeMailboxWrite.HiddenOf(mailbox, payload.Hidden!.Value),
                    ExchangeWriteGate.SetForwarding => ExchangeMailboxWrite.ForwardingOf(mailbox, payload.ForwardTo!, payload.KeepCopy ?? true, payload.ForwardToObjectGuid),
                    ExchangeWriteGate.ClearForwarding => ExchangeMailboxWrite.NoForwardingOf(mailbox),
                    ExchangeWriteGate.ConvertToShared => ExchangeMailboxWrite.SharedOf(mailbox),
                    ExchangeWriteGate.SetAutoReply => ExchangeMailboxWrite.AutoReplyOf(mailbox, payload.InternalReply!, payload.ExternalReply!),
                    ExchangeWriteGate.ClearAutoReply => ExchangeMailboxWrite.NoAutoReplyOf(mailbox),
                    _ => ExchangeMailboxWrite.AccessOf(ExchangeWriteGate.ScriptOperationFor(op, payload.AccessKind!), mailbox, payload.TrusteeObjectGuid!)
                };
                sent = true;
                result = await writer.RunAsync(request, ct);
            }

            if (!result.Ok) return Fail(commandId, op, mailbox, connection, asked, result);

            if (!result.AfterKnown)
            {
                // Made, but the read after it failed: a success, with nothing for IdentityCenter to record.
                _logger.LogWarning(
                    "AUDIT ApplyExchangeWrite {CommandId}: {Operation} ({Asked}) on mailbox {Mailbox} through connection '{Connection}': done, not read back: {Detail}",
                    commandId, op, asked, mailbox, connection, result.Detail);
                return (true, $"ApplyExchangeWrite: {op} done. The mailbox could not be read afterwards; the next sync shows it.");
            }

            LastResultJson = ExchangeWriteGate.ResultJson(result);
            _logger.LogWarning(
                "AUDIT ApplyExchangeWrite {CommandId}: {Operation} ({Asked}) on mailbox {Mailbox} through connection '{Connection}': done.",
                commandId, op, asked, mailbox, connection);
            return (true, $"ApplyExchangeWrite: {op} done.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ApplyExchangeWrite {CommandId}: {Operation} on mailbox {Mailbox} failed.", commandId, op, mailbox);
            return (false, "ApplyExchangeWrite: the change failed on this job server. Its log has the reason.");
        }
        finally
        {
            if (sent) await ForgetSyncedMailboxAsync(commandId, tenantId, mailbox, IsAccessChange(op));
        }
    }

    /// <summary>
    /// Once a change has been sent to Exchange, the sync's saved fingerprint of this mailbox no longer vouches for
    /// what IdentityCenter holds: IdentityCenter records a confirmed change itself, and an answer can be lost on
    /// the way. Marking it makes the next sync send the mailbox again even when Exchange looks unchanged. A
    /// failure here never changes the outcome of the command.
    /// </summary>
    private async Task ForgetSyncedMailboxAsync(Guid commandId, Guid tenantId, string mailbox, bool accessToo)
    {
        try
        {
            var id = ExchangeOnlineMailboxWriter.SyncedRecordIdOf(mailbox);
            await _syncMemory.MarkNotTrustedAsync(tenantId, new[] { id });
            // Who may use a mailbox is kept as records of its own, one per person and kind.
            if (accessToo) await _syncMemory.MarkNotTrustedByPrefixAsync(tenantId, ExchangeOnlineMailboxWriter.SyncedAccessIdPrefixOf(mailbox));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ApplyExchangeWrite {CommandId}: the sync's saved fingerprint of mailbox {Mailbox} could not be marked. A full sync of the connection re-sends it.", commandId, mailbox);
        }
    }

    private static bool IsAccessChange(string op) => op is ExchangeWriteGate.GrantAccess or ExchangeWriteGate.RemoveAccess;

    /// <summary>A refusal by this door: the sentence is this job server's own and is passed on whole.</summary>
    private (bool, string) Refuse(Guid commandId, string op, string mailbox, string connection, string asked, string refusal)
    {
        _logger.LogWarning(
            "AUDIT ApplyExchangeWrite {CommandId}: {Operation} ({Asked}) on mailbox {Mailbox} through connection '{Connection}': refused: {Reason}",
            commandId, op, asked, mailbox, connection, refusal);
        return (false, refusal);
    }

    /// <summary>A failure at Exchange: the fixed sentence is passed on; what Exchange said stays in this log.</summary>
    private (bool, string) Fail(Guid commandId, string op, string mailbox, string connection, string asked, ExchangeMailboxWriteResult result)
    {
        var said = string.IsNullOrWhiteSpace(result.Failure) ? ExchangeOnlineMailboxWriter.NotSaid : result.Failure!.Trim();
        _logger.LogWarning(
            "AUDIT ApplyExchangeWrite {CommandId}: {Operation} ({Asked}) on mailbox {Mailbox} through connection '{Connection}': failed: {Reason} Exchange said: {Detail}",
            commandId, op, asked, mailbox, connection, said, result.Detail ?? "-");
        return (false, "ApplyExchangeWrite: " + said);
    }
}
