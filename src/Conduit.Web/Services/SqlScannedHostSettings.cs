using Conduit.Connectors.SqlDiscovery;

namespace Conduit.Web.Services;

/// <summary>SQL-HOST-SCANNED-01: the record of scanned SQL servers, kept in this job server's settings table.</summary>
public sealed class SqlScannedHostSettings : ISqlScannedHostStore
{
    private readonly SystemConfigurationService _configuration;

    public SqlScannedHostSettings(SystemConfigurationService configuration) => _configuration = configuration;

    public Task<string?> ReadAsync() => _configuration.GetAsync(SqlScannedHosts.Key);

    public Task WriteAsync(string value) => _configuration.SetAsync(SqlScannedHosts.Key, value, "String",
        "The SQL servers this job server's SQL discovery reached, with the connection and the time. Changes to SQL servers are carried out only on these.");
}
