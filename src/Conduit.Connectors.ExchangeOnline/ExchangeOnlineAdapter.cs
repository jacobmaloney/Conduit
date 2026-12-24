using System;
using System.Collections.Generic;
using Conduit.Sync.Connectors;
using Conduit.Sync.Security;
using Microsoft.Extensions.Logging;

namespace Conduit.Connectors.ExchangeOnline;

/// <summary>
/// Exchange Online, SOURCE ONLY and read-only (EXCHANGE-ONLINE-READ-01): mailboxes and their type, send-on-behalf
/// delegates, inbox rules that forward, distribution lists with members, mail contacts and accepted domains; and,
/// when the connection asks for it, what only Exchange PowerShell answers: full access and send-as, litigation hold,
/// archive and mailbox-level forwarding, and distribution list owners.
/// Signs in as its own app registration with a certificate held in the job server's certificate store; the
/// connection stores no secret.
/// </summary>
public sealed class ExchangeOnlineAdapter : IConnectorAdapter
{
    public const string Type = "ExchangeOnline";

    public string SystemType => Type;
    public string DisplayName => "Exchange Online";
    public bool SupportsSource => true;
    public bool SupportsSink => false;

    public ConnectorCapabilities Capabilities { get; } = new()
    {
        SupportsBulk = false,
        MaxBatchSize = 1,
        // Neither service offers a changes-only read of these facts, so every run reads in full.
        SupportsIncremental = false
    };

    public IReadOnlyList<CredentialTypeInfo> CredentialTypes { get; } = new[]
    {
        new CredentialTypeInfo
        {
            Name = ExchangeOnlineCredentialReader.CredentialName,
            DisplayName = "Exchange Online App Registration (certificate)",
            Description = "App-only sign-in with a certificate kept in this job server's certificate store. Read-only. No secret is stored.",
            Fields = new[]
            {
                new CredentialFieldSpec { Key = "TenantId", Label = "Directory (tenant) ID", IsRequired = true, Placeholder = "00000000-0000-0000-0000-000000000000" },
                new CredentialFieldSpec
                {
                    Key = "ClientId", Label = "Application (client) ID", IsRequired = true,
                    Help = "An app registration made for this connection alone. Do not reuse one that can change the directory."
                },
                new CredentialFieldSpec
                {
                    Key = "CertificateThumbprint", Label = "Certificate thumbprint", IsRequired = true,
                    Help = "The thumbprint of a certificate, with its private key, in the Personal store of this job server (computer or service account). Its public half is uploaded to the app registration."
                },
                new CredentialFieldSpec
                {
                    Key = ExchangeOnlineCredentialReader.ReadMailboxAccessKey, Label = "Also read full access, send-as, litigation hold, archive and list owners", IsBoolean = true,
                    Help = "Microsoft offers these only through Exchange PowerShell. Needs the ExchangeOnlineManagement module for Windows PowerShell on this job server, and the Exchange application permission Exchange.ManageAsApp on the app registration. Read-only."
                },
            }
        }
    };

    private readonly CredentialProtector _protector;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IExchangeOnlineShell? _shell;

    /// <param name="shell">The host's PowerShell runner, for the optional full access and send-as read. Absent in a host that has none.</param>
    public ExchangeOnlineAdapter(CredentialProtector protector, ILoggerFactory loggerFactory, IExchangeOnlineShell? shell = null)
    {
        _protector = protector;
        _loggerFactory = loggerFactory;
        _shell = shell;
    }

    public IConnectorSource? CreateSource(Guid tenantId) =>
        new ExchangeOnlineSource(tenantId, _protector, _loggerFactory.CreateLogger<ExchangeOnlineSource>(), _shell);

    public IConnectorSink? CreateSink(Guid tenantId) => null;
}
