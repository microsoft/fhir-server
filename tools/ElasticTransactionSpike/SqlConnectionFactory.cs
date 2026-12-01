// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Azure.Core;
using Azure.Identity;
using Microsoft.Data.SqlClient;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>
/// Creates connections. "Enlisted" connections join the ambient TransactionScope (that is the system under test);
/// "control" connections use Enlist=false and are used for setup, KILL, verification and Begin/Commit bookkeeping,
/// so they can never participate in, or accidentally promote, the transaction being measured.
/// </summary>
internal sealed class SqlConnectionFactory
{
    private static readonly string[] Scopes = ["https://database.windows.net/.default"];
    private readonly SpikeOptions _options;
    private readonly TokenCredential _credential;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> _tokenCallback;
    private readonly Dictionary<int, string> _enlisted = [];
    private readonly Dictionary<int, string> _control = [];
    private AccessToken _token;

    public SqlConnectionFactory(SpikeOptions options)
    {
        _options = options;
        if (options.Auth == AuthMode.Entra)
        {
            _credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions { ManagedIdentityClientId = options.ManagedIdentityClientId });
            _tokenCallback = GetTokenAsync;
        }

        foreach (SqlTarget target in options.Targets)
        {
            _enlisted[target.Index] = BuildConnectionString(target, enlist: true);
            _control[target.Index] = BuildConnectionString(target, enlist: false);
        }
    }

    public IReadOnlyList<SqlTarget> Targets => _options.Targets;

    public async Task<SqlConnection> OpenEnlistedAsync(SqlTarget target, CancellationToken cancellationToken)
    {
        SqlConnection connection = Create(_enlisted[target.Index]);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public async Task<SqlConnection> OpenControlAsync(SqlTarget target, CancellationToken cancellationToken)
    {
        SqlConnection connection = Create(_control[target.Index]);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    /// <summary>Connection string for external tools (SchemaManager), without secrets the tool cannot use.</summary>
    public string BuildToolConnectionString(SqlTarget target)
    {
        var builder = new SqlConnectionStringBuilder(BuildConnectionString(target, enlist: true)) { Pooling = true, ApplicationName = "ElasticTransactionSpike-SchemaManager" };
        builder.Remove("Max Pool Size");

        // SchemaManager's --authentication-type is obsolete and no longer acquires a token, so Entra auth goes in the connection string.
        if (_options.Auth == AuthMode.Entra)
        {
            builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryManagedIdentity;
            if (!string.IsNullOrEmpty(_options.ManagedIdentityClientId))
            {
                builder.UserID = _options.ManagedIdentityClientId;
            }
        }

        return builder.ConnectionString;
    }

    private SqlConnection Create(string connectionString)
    {
        var connection = new SqlConnection(connectionString);
        if (_tokenCallback != null)
        {
            connection.AccessTokenCallback = _tokenCallback;
        }

        return connection;
    }

    private string BuildConnectionString(SqlTarget target, bool enlist)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = target.Server,
            InitialCatalog = target.Database,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = _options.TrustServerCertificate,
            ApplicationName = enlist ? "ElasticTransactionSpike" : "ElasticTransactionSpike-Control",
            ConnectTimeout = 30,
            CommandTimeout = 120,
            Pooling = true,
            MaxPoolSize = 400,
            Enlist = enlist,
        };

        switch (_options.Auth)
        {
            case AuthMode.Integrated:
                builder.IntegratedSecurity = true;
                break;
            case AuthMode.Sql:
                builder.UserID = _options.User;
                builder.Password = _options.Password;
                break;
        }

        return builder.ConnectionString;
    }

    private async Task<SqlAuthenticationToken> GetTokenAsync(SqlAuthenticationParameters parameters, CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_token.ExpiresOn < DateTimeOffset.UtcNow.AddMinutes(5))
            {
                _token = await _credential.GetTokenAsync(new TokenRequestContext(Scopes), cancellationToken);
            }

            return new SqlAuthenticationToken(_token.Token, _token.ExpiresOn);
        }
        finally
        {
            _tokenLock.Release();
        }
    }
}
