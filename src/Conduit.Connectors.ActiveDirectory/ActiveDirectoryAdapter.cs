using System;
using System.Collections.Generic;
using Conduit.Core.Models;
using Conduit.DataAccess.Repositories;
using Conduit.Sync.Connectors;
using Conduit.Sync.Security;
using Microsoft.Extensions.Logging;

namespace Conduit.Connectors.ActiveDirectory;

/// <summary>
/// Active Directory adapter. Phase 1B: source AND sink. The sink resolves its
/// default target OU from the SyncProject scope at run time — orchestrator
/// stamps "targetOU" on each ConnectorObject before handing to the sink.
/// </summary>
public sealed class ActiveDirectoryAdapter : IConnectorAdapter
{
    public string SystemType => "ActiveDirectory";
    public string DisplayName => "Active Directory";
    public bool SupportsSource => true;
    public bool SupportsSink => true;

    /// <summary>
    /// Phase 2: AD declares incremental support via whenChanged filter splice
    /// (RFC 4517 generalizedTime). Bulk is not supported — System.DirectoryServices.Protocols
    /// is single-record per LDAP modify request.
    /// </summary>
    public ConnectorCapabilities Capabilities { get; } = new()
    {
        SupportsBulk = false,
        MaxBatchSize = 1,
        SupportsIncremental = true,
        // Phase 7: AD writes manager/managedBy as LDAP attributes. No PersonMatch/
        // PersonCreate — AD has no IC-shaped Person concept.
        SupportsAssignManager = true,
        SupportsAssignGroupOwner = true,
        // Phase 5: AD supports the full provisioning trifecta (Add / ModifyDN /
        // unicodePwd over LDAPS).
        SupportsCreate = true,
        // Phase 2 inbound proxy: AD's UpsertAsync already finds an existing object
        // (DN → GUID → sAMAccountName → UPN) and issues a ModifyRequest, so the
        // default UpdateViaUpsert delegate is a genuine in-place modify. Honored as
        // a PARTIAL modify of the supplied attributes (PUT does not clear omitted
        // attributes — AD has no whole-object replace via this path).
        SupportsUpdate = true,
        // Phase 2 inbound proxy: AD implements DeleteAsync (LDAP DeleteRequest by
        // DN, resolving an objectGUID source id first).
        SupportsDelete = true,
        SupportsMove = true,
        SupportsResetPassword = true
    };

    /// <summary>
    /// Phase 6. AD needs a routable LDAP host on the Tenant before either Source
    /// or Sink can bind — both <see cref="ActiveDirectorySource.ParseHostPort"/>
    /// and <see cref="ActiveDirectorySink"/> throw when Tenant.Domain is empty.
    /// Declaring it here lets the connection form block Save and lets Quick Sync
    /// pre-flight-validate.
    /// </summary>
    public IReadOnlyList<TenantFieldRequirement> TenantFieldRequirements { get; } = new[]
    {
        new TenantFieldRequirement
        {
            FieldName = "Domain",
            Required = true,
            HelpText = "LDAP server host. Format: 'dc01.demo.local' or 'dc01.demo.local:636' for LDAPS.",
            Placeholder = "dc01.example.com or dc01.example.com:636"
        }
    };

    public IReadOnlyList<CredentialTypeInfo> CredentialTypes { get; } = new[]
    {
        new CredentialTypeInfo
        {
            Name = "ldap",
            DisplayName = "Active Directory Bind",
            Description = "LDAP simple-bind username + password against an AD domain controller.",
            Fields = new[]
            {
                new CredentialFieldSpec { Key = "Username", Label = "Username (UPN or DOMAIN\\user)", IsRequired = true },
                new CredentialFieldSpec { Key = "Password", Label = "Password", IsRequired = true, IsSecret = true },
                new CredentialFieldSpec
                {
                    Key = "ExpectedServerCertificateThumbprint",
                    Label = "Pinned server certificate SHA-256 thumbprint",
                    Placeholder = "hex, e.g. A1B2C3… (preferred over AllowUntrustedCertificate)",
                    Help = "When set, accepts an untrusted-root chain only if the DC certificate's SHA-256 thumbprint matches exactly. Hostname is still enforced."
                },
                new CredentialFieldSpec
                {
                    Key = "AllowUntrustedCertificate",
                    Label = "Allow untrusted server certificate (LAB ONLY)",
                    IsBoolean = true,
                    Help = "Last-resort blanket bypass of certificate validation. Defaults to off. Prefer thumbprint pinning."
                },
            }
        }
    };

    private readonly TenantRepository _tenantRepo;
    private readonly CredentialProtector _protector;
    private readonly ILoggerFactory _loggerFactory;

    public ActiveDirectoryAdapter(
        TenantRepository tenantRepo,
        CredentialProtector protector,
        ILoggerFactory loggerFactory)
    {
        _tenantRepo = tenantRepo;
        _protector = protector;
        _loggerFactory = loggerFactory;
    }

    public IConnectorSource? CreateSource(Guid tenantId) =>
        new ActiveDirectorySource(
            tenantId,
            _tenantRepo,
            _protector,
            _loggerFactory.CreateLogger<ActiveDirectorySource>());

    public IConnectorSink? CreateSink(Guid tenantId) =>
        new ActiveDirectorySink(
            tenantId,
            _tenantRepo,
            _protector,
            _loggerFactory.CreateLogger<ActiveDirectorySink>());

    /// <summary>
    /// Live OU/container browse for the wizard Scope step's Base DN picker.
    /// Binds the tenant's stored 'ldap' credentials and enumerates one level of
    /// containers at a time (lazy drill-down).
    /// </summary>
    public IConnectorContainerBrowser? CreateContainerBrowser(Guid tenantId) =>
        new ActiveDirectoryContainerBrowser(
            tenantId,
            _tenantRepo,
            _protector,
            _loggerFactory.CreateLogger<ActiveDirectoryContainerBrowser>());

    /// <summary>DYNAMIC-GROUPS-01 (UC034-D12): the read-only rule evaluator, on the sink's bind.</summary>
    public IConnectorDynamicGroupEvaluator? CreateDynamicGroupEvaluator(Guid tenantId)
    {
        var sink = new ActiveDirectorySink(tenantId, _tenantRepo, _protector, _loggerFactory.CreateLogger<ActiveDirectorySink>());
        return new ActiveDirectoryDynamicGroupEvaluator(sink.OpenConnectionAsync, _loggerFactory.CreateLogger<ActiveDirectoryDynamicGroupEvaluator>());
    }

    /// <summary>The directory's own schema, on the sink's bind.</summary>
    public IConnectorSchemaReader? CreateSchemaReader(Guid tenantId)
    {
        var sink = new ActiveDirectorySink(tenantId, _tenantRepo, _protector, _loggerFactory.CreateLogger<ActiveDirectorySink>());
        return new ActiveDirectorySchemaReader(sink.OpenConnectionAsync, _loggerFactory.CreateLogger<ActiveDirectorySchemaReader>());
    }
}
