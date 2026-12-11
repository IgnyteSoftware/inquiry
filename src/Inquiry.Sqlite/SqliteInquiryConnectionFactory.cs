using System.Data.Common;
using Inquiry.Connections;
using Microsoft.Data.Sqlite;

namespace Inquiry.Sqlite;

/// <summary>
/// Opens SQLite connections for generated Inquiry stores.
/// </summary>
internal sealed class SqliteInquiryConnectionFactory : IInquiryConnectionFactory
{
    // Registering here runs before any instance opens a connection, so the core check can classify
    // this provider's exceptions without a reference to its driver.
    static SqliteInquiryConnectionFactory() => RegisterErrorClassifiers();

    internal static void RegisterErrorClassifiers()
        => InquiryExceptionExtensions.RegisterUniqueViolationClassifier(IsUniqueViolation);

    // The primary code, SQLITE_CONSTRAINT, covers every constraint kind, so check the extended code.
    // SQLITE_CONSTRAINT_ROWID is a duplicate rowid on a table without a declared primary key.
    private static bool IsUniqueViolation(DbException exception)
        => exception is SqliteException
        {
            SqliteExtendedErrorCode: SQLitePCL.raw.SQLITE_CONSTRAINT_UNIQUE
                or SQLitePCL.raw.SQLITE_CONSTRAINT_PRIMARYKEY
                or SQLitePCL.raw.SQLITE_CONSTRAINT_ROWID,
        };

    public string ProviderId => "sqlite";

    private readonly DbDataSource? _dataSource;
    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteInquiryConnectionFactory"/> class.
    /// </summary>
    public SqliteInquiryConnectionFactory(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));
        }

        _connectionString = connectionString;
    }

    /// <summary>
    /// Initializes a new instance of <see cref="SqliteInquiryConnectionFactory"/> that opens
    /// connections from an externally owned data source.
    /// </summary>
    public SqliteInquiryConnectionFactory(DbDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _connectionString = dataSource.ConnectionString;
    }

    /// <inheritdoc />
    public ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_dataSource is not null)
        {
            return _dataSource.OpenConnectionAsync(cancellationToken);
        }

        var connection = new SqliteConnection(_connectionString);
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

    private static async ValueTask<DbConnection> AwaitOpenAsync(SqliteConnection connection, Task openTask)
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
}
