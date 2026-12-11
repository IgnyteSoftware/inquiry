using System.Data.Common;
using Inquiry.Connections;
using Microsoft.Data.SqlClient;

namespace Inquiry.SqlServer;

/// <summary>
/// Opens SQL Server connections for generated Inquiry stores.
/// </summary>
internal sealed class SqlServerInquiryConnectionFactory : IInquiryConnectionFactory
{
    // Registering here runs before any instance opens a connection, so the core check can classify
    // this provider's exceptions without a reference to its driver.
    static SqlServerInquiryConnectionFactory() => RegisterErrorClassifiers();

    internal static void RegisterErrorClassifiers()
        => InquiryExceptionExtensions.RegisterUniqueViolationClassifier(IsUniqueViolation);

    // 2601 is a duplicate key in a unique index. 2627 is a PRIMARY KEY or UNIQUE constraint violation.
    // A failed statement can report more than one error, so check each of them.
    private static bool IsUniqueViolation(DbException exception)
    {
        if (exception is SqlException sqlException)
        {
            foreach (SqlError error in sqlException.Errors)
            {
                if (error.Number is 2601 or 2627)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public string ProviderId => "sqlserver";

    private readonly DbDataSource? _dataSource;
    private readonly string _connectionString;
    private readonly string? _failoverConnectionString;
    private readonly SqlServerInquiryOptions _options;
    private readonly RetryingConnectionOpener? _retryingOpener;

    // Cached so the retry path doesn't allocate a closure per open (OpenConnectionAsync runs once
    // per pipeline operation).
    private readonly Func<CancellationToken, ValueTask<DbConnection>> _openPrimary;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerInquiryConnectionFactory"/> class with
    /// default options (<see cref="SqlServerCompatibility.None"/>).
    /// </summary>
    public SqlServerInquiryConnectionFactory(string connectionString)
        : this(connectionString, new SqlServerInquiryOptions())
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="SqlServerInquiryConnectionFactory"/> that opens
    /// connections from an externally owned data source.
    /// </summary>
    public SqlServerInquiryConnectionFactory(DbDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _connectionString = dataSource.ConnectionString;
        _options = new SqlServerInquiryOptions();
        _openPrimary = dataSource.OpenConnectionAsync;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerInquiryConnectionFactory"/> class.
    /// </summary>
    public SqlServerInquiryConnectionFactory(string connectionString, SqlServerInquiryOptions options)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));
        }

        _connectionString = connectionString;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _failoverConnectionString = _options.FailoverConnectionString is { } configured
            && !string.Equals(configured, connectionString, StringComparison.Ordinal)
                ? configured
                : null;
        _openPrimary = ct => OpenCoreAsync(_connectionString, ct);

        if (_options.Compatibility != SqlServerCompatibility.None)
        {
            _retryingOpener = new RetryingConnectionOpener(
                new SqlServerTransientErrorDetector(),
                _options.MaxAttempts,
                _options.RetryBaseDelay,
                maxDelay: _options.RetryMaxDelay);
        }
    }

    /// <inheritdoc />
    public ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_dataSource is not null)
        {
            return _dataSource.OpenConnectionAsync(cancellationToken);
        }

        if (_failoverConnectionString is { } failover)
        {
            return FailoverConnectionOpener.OpenAsync(OpenCoreAsync, _connectionString, failover, _retryingOpener, cancellationToken);
        }

        return _retryingOpener is null
            ? OpenCoreAsync(_connectionString, cancellationToken)
            : _retryingOpener.OpenAsync(_openPrimary, cancellationToken);
    }

    private ValueTask<DbConnection> OpenCoreAsync(string connectionString, CancellationToken cancellationToken)
    {
        if (_options.AccessTokenProvider is not null)
        {
            return OpenWithAccessTokenAsync(connectionString, cancellationToken);
        }

        var connection = new SqlConnection(connectionString);
        Task openTask;
        try
        {
            openTask = connection.OpenAsync(cancellationToken);
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        if (openTask.IsCompletedSuccessfully)
        {
            return new ValueTask<DbConnection>(connection);
        }

        return AwaitOpenAsync(connection, openTask);
    }

    private static async ValueTask<DbConnection> AwaitOpenAsync(SqlConnection connection, Task openTask)
    {
        try
        {
            await openTask.ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<DbConnection> OpenWithAccessTokenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connectionString);

        try
        {
            connection.AccessToken = await _options.AccessTokenProvider!(cancellationToken).ConfigureAwait(false);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
