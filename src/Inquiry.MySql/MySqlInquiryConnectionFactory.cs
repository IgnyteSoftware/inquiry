using System.Data.Common;
using Inquiry.Connections;
using MySqlConnector;

namespace Inquiry.MySql;

/// <summary>
/// Opens MySQL connections for the Inquiry request pipeline.
/// </summary>
/// <remarks>
/// Connections are opened from a single, app-lifetime <see cref="MySqlDataSource"/> built once in
/// the constructor (MySqlConnector's recommended model since 2.2). The data source owns the
/// connection pool, so building it once — rather than constructing a fresh <see cref="MySqlConnection"/>
/// from the string per operation — is both the idiomatic shape and the foundation the
/// <c>Inquiry.Aspire</c> integration builds on (Aspire registers a <see cref="DbDataSource"/>).
/// The factory is a DI singleton, so the data source lives for the container's lifetime and is
/// disposed with it (see <see cref="DisposeAsync"/>).
/// </remarks>
internal sealed class MySqlInquiryConnectionFactory : IInquiryConnectionFactory, IAsyncDisposable, IDisposable
{
    // Registering here runs before any instance opens a connection, so the core check can classify
    // this provider's exceptions without a reference to its driver.
    static MySqlInquiryConnectionFactory() => RegisterErrorClassifiers();

    internal static void RegisterErrorClassifiers()
        => InquiryExceptionExtensions.RegisterUniqueViolationClassifier(IsUniqueViolation);

    // 1062 is ER_DUP_ENTRY, 1022 is ER_DUP_KEY and 1169 is ER_DUP_UNIQUE. Their SQLSTATE, 23000, also
    // covers foreign-key errors, so check the number.
    private static bool IsUniqueViolation(DbException exception)
        => exception is MySqlException { Number: 1062 or 1022 or 1169 };

    public string ProviderId => "mysql";

    private readonly string _connectionString;
    private readonly string? _failoverConnectionString;
    private readonly RetryingConnectionOpener? _retryingOpener;

    private readonly MySqlDataSource _primaryDataSource;
    private readonly MySqlDataSource? _failoverDataSource;
    private readonly bool _ownsDataSources;
    private readonly bool _externalDataSourceAllowsLocalInfile;

    private readonly Func<CancellationToken, ValueTask<DbConnection>> _openPrimary;

    /// <summary>
    /// Initializes a new instance of <see cref="MySqlInquiryConnectionFactory"/> with default options.
    /// </summary>
    public MySqlInquiryConnectionFactory(string connectionString)
        : this(connectionString, new MySqlInquiryOptions())
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="MySqlInquiryConnectionFactory"/>.
    /// </summary>
    public MySqlInquiryConnectionFactory(string connectionString, MySqlInquiryOptions options)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));
        }

        ArgumentNullException.ThrowIfNull(options);

        // Inquiry's emulated RETURNING for a database-generated GUID key captures the value in a
        // @_inquiry_genkey user variable; MySqlConnector only treats an unmatched @name as a user
        // variable when AllowUserVariables is enabled (otherwise it throws).
        _connectionString = WithUserVariables(connectionString);

        var failoverConnectionString = options.FailoverConnectionString is { } failover
            && !string.Equals(failover, connectionString, StringComparison.Ordinal)
                ? WithUserVariables(failover)
                : null;
        _failoverConnectionString = failoverConnectionString;

        _primaryDataSource = new MySqlDataSourceBuilder(_connectionString).Build();
        _failoverDataSource = failoverConnectionString is { } fcs
            ? new MySqlDataSourceBuilder(fcs).Build()
            : null;
        _ownsDataSources = true;
        _openPrimary = ct => OpenCoreAsync(_connectionString, ct);

        if (options.Compatibility != MySqlCompatibility.None)
        {
            _retryingOpener = new RetryingConnectionOpener(
                new MySqlTransientErrorDetector(),
                options.MaxAttempts,
                options.RetryBaseDelay,
                maxDelay: options.RetryMaxDelay);
        }
    }

    /// <summary>
    /// Initializes a new instance of <see cref="MySqlInquiryConnectionFactory"/> that opens
    /// connections from an externally owned data source.
    /// </summary>
    public MySqlInquiryConnectionFactory(MySqlDataSource dataSource)
    {
        _primaryDataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _connectionString = dataSource.ConnectionString;
        _externalDataSourceAllowsLocalInfile = new MySqlConnectionStringBuilder(_connectionString).AllowLoadLocalInfile;
        _openPrimary = ct => OpenCoreAsync(_connectionString, ct);
    }

    private static string WithUserVariables(string connectionString)
        => new MySqlConnectionStringBuilder(connectionString) { AllowUserVariables = true }.ConnectionString;

    // AllowLoadLocalInfile is required by MySqlBulkCopy ([InquiryBulkInsert]), which streams rows
    // via LOAD DATA LOCAL INFILE — but it also widens the blast radius of any SQL-injection bug
    // (a malicious LOAD DATA LOCAL statement could read files off the app host). So it is NOT set
    // on regular pipeline connections; only the dedicated bulk-insert connection opts in, and the
    // server still rejects local data unless local_infile=1. Bulk copy connections open outside the
    // data source pool intentionally — pool isolation matches their distinct security posture.
    private static string WithLocalInfile(string connectionString)
        => new MySqlConnectionStringBuilder(connectionString) { AllowLoadLocalInfile = true }.ConnectionString;

    /// <inheritdoc />
    public ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_failoverConnectionString is { } failover)
        {
            return FailoverConnectionOpener.OpenAsync(OpenCoreAsync, _connectionString, failover, _retryingOpener, cancellationToken);
        }

        return _retryingOpener is null
            ? OpenCoreAsync(_connectionString, cancellationToken)
            : _retryingOpener.OpenAsync(_openPrimary, cancellationToken);
    }

    /// <summary>
    /// Opens the dedicated bulk-insert connection — the regular connection string plus
    /// <c>AllowLoadLocalInfile=true</c>, scoped to this connection only (see
    /// <see cref="WithLocalInfile"/> for why the flag is not global). Consumed by
    /// <see cref="MySqlBulkCopier"/>.
    /// </summary>
    internal ValueTask<DbConnection> OpenBulkCopyConnectionAsync(CancellationToken cancellationToken = default)
    {
        // An externally owned data source can hold credentials that its connection string does not,
        // such as a password provider or a client certificate callback. When that data source already
        // allows local infile, the bulk connection comes from it. Otherwise the flag must stay off the
        // caller's pool, so the bulk connection opens from the connection string alone.
        if (_externalDataSourceAllowsLocalInfile)
        {
            return OpenCoreAsync(_connectionString, cancellationToken);
        }

        var bulkConnectionString = WithLocalInfile(_connectionString);
        if (_failoverConnectionString is { } failover)
        {
            return FailoverConnectionOpener.OpenAsync(OpenBulkCoreAsync, bulkConnectionString, WithLocalInfile(failover), _retryingOpener, cancellationToken);
        }

        // The retry policy applies to this open as it does to an ordinary one.
        return _retryingOpener is null
            ? OpenBulkCoreAsync(bulkConnectionString, cancellationToken)
            : _retryingOpener.OpenAsync(token => OpenBulkCoreAsync(bulkConnectionString, token), cancellationToken);
    }

    private ValueTask<DbConnection> OpenCoreAsync(string connectionString, CancellationToken cancellationToken)
    {
        DbDataSource dataSource = _failoverDataSource is not null
            && !string.Equals(connectionString, _connectionString, StringComparison.Ordinal)
                ? _failoverDataSource
                : _primaryDataSource;

        return dataSource.OpenConnectionAsync(cancellationToken);
    }

    private static async ValueTask<DbConnection> OpenBulkCoreAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Disposes the underlying data source(s), draining their connection pools.</summary>
    public async ValueTask DisposeAsync()
    {
        if (!_ownsDataSources)
        {
            return;
        }

        await _primaryDataSource.DisposeAsync().ConfigureAwait(false);
        if (_failoverDataSource is not null)
        {
            await _failoverDataSource.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Disposes the underlying data source(s), draining their connection pools.</summary>
    public void Dispose()
    {
        if (!_ownsDataSources)
        {
            return;
        }

        _primaryDataSource.Dispose();
        _failoverDataSource?.Dispose();
    }
}
