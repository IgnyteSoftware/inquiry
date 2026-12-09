using System.Data;
using System.Data.Common;
using System.Globalization;
using Inquiry.Commands;
using Inquiry.Parameters;
using Inquiry.Pipeline;
using Inquiry.Transactions;
using Microsoft.Data.SqlClient;

namespace Inquiry.SqlServer;

/// <summary>
/// SQL Server application locks (<c>sp_getapplock</c>) scoped to an Inquiry transaction or a
/// dedicated SQL Server session.
/// </summary>
public static class SqlServerInquiryTransactionExtensions
{
    internal const int MaxResourceLength = 255;

    // The client command timeout must outlast the server-side lock wait, or SqlClient cancels the
    // wait first and reports a command timeout instead of the lock timeout.
    private const int CommandTimeoutMarginSeconds = 30;

    private const string AcquireTransactionSql =
        "DECLARE @result int; " +
        "EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = @mode, @LockOwner = N'Transaction', @LockTimeout = @timeout; " +
        "SELECT @result;";

    private const string AcquireSessionSql =
        "DECLARE @result int; " +
        "EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = @mode, @LockOwner = N'Session', @LockTimeout = @timeout; " +
        "SELECT @result;";

    /// <summary>
    /// Acquires a SQL Server application lock owned by this transaction. SQL Server releases the
    /// lock when the outermost transaction commits or rolls back. A rollback to a savepoint also
    /// releases a lock first acquired after that savepoint. It does not undo a mode change: a lock
    /// held before the savepoint and converted after it keeps the converted mode.
    /// </summary>
    /// <param name="transaction">An Inquiry transaction on a SQL Server connection. A savepoint
    /// handle acquires the lock for its outer transaction.</param>
    /// <param name="resource">The lock name, 1 to 255 characters. SQL Server compares names
    /// binary, so the comparison is case-sensitive.</param>
    /// <param name="mode">The lock mode.</param>
    /// <param name="timeout">How long to wait for the lock. <see cref="TimeSpan.Zero"/> does not
    /// wait. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> waits until the lock is granted
    /// or <paramref name="cancellationToken"/> is canceled. Sub-millisecond values round up.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task that completes when the lock is granted (return code 0 or 1).</returns>
    /// <exception cref="SqlServerAppLockException"><c>sp_getapplock</c> returned -1, -2, -3 or -999.
    /// <see cref="SqlServerAppLockException.Failure"/> names the outcome.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource"/> is empty or longer than 255 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is undefined, or
    /// <paramref name="timeout"/> is negative (other than infinite) or longer than <see cref="int.MaxValue"/> milliseconds.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static async Task AcquireAppLockAsync(
        this IInquiryTransaction transaction,
        string resource,
        SqlServerAppLockMode mode,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        await AcquireAsync(transaction.ExecuteScalarAsync<int>, resource, mode, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Acquires a SQL Server application lock owned by the Inquiry transaction that is active on the
    /// current async flow. Use it in code that runs inside a transaction but holds only the
    /// <see cref="IInquiry"/>. The lock, its release and the failures are the same as for
    /// <see cref="AcquireAppLockAsync(IInquiryTransaction, string, SqlServerAppLockMode, TimeSpan, CancellationToken)"/>.
    /// </summary>
    /// <param name="inquiry">The Inquiry facade that began the transaction.</param>
    /// <param name="resource">The lock name, 1 to 255 characters. SQL Server compares names
    /// binary, so the comparison is case-sensitive.</param>
    /// <param name="mode">The lock mode.</param>
    /// <param name="timeout">How long to wait for the lock. <see cref="TimeSpan.Zero"/> does not
    /// wait. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> waits until the lock is granted
    /// or <paramref name="cancellationToken"/> is canceled. Sub-millisecond values round up.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task that completes when the lock is granted (return code 0 or 1).</returns>
    /// <exception cref="InvalidOperationException">No Inquiry transaction is active on the current
    /// async flow. No SQL is sent.</exception>
    /// <exception cref="NotSupportedException"><paramref name="inquiry"/> is not the built-in
    /// implementation, so its active transaction is unknown.</exception>
    /// <exception cref="SqlServerAppLockException"><c>sp_getapplock</c> returned -1, -2, -3 or -999.
    /// <see cref="SqlServerAppLockException.Failure"/> names the outcome.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource"/> is empty or longer than 255 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is undefined, or
    /// <paramref name="timeout"/> is negative (other than infinite) or longer than <see cref="int.MaxValue"/> milliseconds.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static async Task AcquireAppLockAsync(
        this IInquiry inquiry,
        string resource,
        SqlServerAppLockMode mode,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inquiry);
        if (inquiry is not DefaultInquiry defaultInquiry)
        {
            throw new NotSupportedException("An application lock on the active transaction requires the built-in DefaultInquiry.");
        }

        // Run on the transaction's own pipeline, so the lock request can never go to a connection outside the transaction.
        var pipeline = defaultInquiry.AmbientTransactionPipeline
            ?? throw new InvalidOperationException(
                "An application lock is owned by a transaction, but no Inquiry transaction is active. " +
                "Call AcquireAppLockAsync inside IInquiry.BeginTransactionAsync or ExecuteInTransactionAsync.");

        await AcquireAsync(pipeline.ExecuteScalarAsync<int>, resource, mode, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Acquires a session-owned SQL Server application lock (<c>sp_getapplock</c> with
    /// <c>@LockOwner = N'Session'</c>) on a dedicated SQL Server connection opened through Inquiry.
    /// Use it to serialize work that spans multiple independent transactions (such as a migration
    /// runner). Dispose the returned <see cref="SqlServerSessionAppLock"/> to release the lock with
    /// <c>sp_releaseapplock</c> and close the dedicated connection.
    /// </summary>
    /// <param name="inquiry">The Inquiry facade whose connection factory opens the dedicated session.</param>
    /// <param name="resource">The lock name, 1 to 255 characters. SQL Server compares names
    /// binary, so the comparison is case-sensitive.</param>
    /// <param name="mode">The lock mode.</param>
    /// <param name="timeout">How long to wait for the lock. <see cref="TimeSpan.Zero"/> does not
    /// wait. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> waits until the lock is granted
    /// or <paramref name="cancellationToken"/> is canceled. Sub-millisecond values round up.</param>
    /// <param name="cancellationToken">Cancels connection opening or the lock wait.</param>
    /// <returns>A disposable handle that holds the dedicated connection and releases the session lock
    /// when disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="inquiry"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException"><paramref name="inquiry"/> is not the built-in
    /// implementation, or its connection factory returned a connection other than
    /// <see cref="SqlConnection"/> (so Inquiry cannot guarantee the physical session is discarded if
    /// release or cancellation fails).</exception>
    /// <exception cref="SqlServerAppLockException"><c>sp_getapplock</c> returned -1, -2, -3 or -999.
    /// <see cref="SqlServerAppLockException.Failure"/> names the outcome. The dedicated connection is
    /// closed before the exception is thrown.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource"/> is empty or longer than 255 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is undefined, or
    /// <paramref name="timeout"/> is negative (other than infinite) or longer than <see cref="int.MaxValue"/> milliseconds.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<SqlServerSessionAppLock> AcquireSessionAppLockAsync(
        this IInquiry inquiry,
        string resource,
        SqlServerAppLockMode mode,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => AcquireSessionAppLockCoreAsync(inquiry, resource, mode, timeout, discardConnection: null, cancellationToken);

    internal static async Task<SqlServerSessionAppLock> AcquireSessionAppLockCoreAsync(
        IInquiry inquiry,
        string resource,
        SqlServerAppLockMode mode,
        TimeSpan timeout,
        Action<DbConnection>? discardConnection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inquiry);
        if (inquiry is not DefaultInquiry defaultInquiry)
        {
            throw new NotSupportedException("A session application lock requires the built-in DefaultInquiry.");
        }

        var (modeName, lockTimeoutMs, commandTimeoutSeconds) = ValidateAndPrepare(resource, mode, timeout);
        cancellationToken.ThrowIfCancellationRequested();

        var connectionFactory = defaultInquiry.ConnectionFactory;
        DbConnection connection;
        try
        {
            connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            throw InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
        }

        if (discardConnection is null && connection is not SqlConnection)
        {
            var unsupported = new NotSupportedException(
                $"A session application lock requires a {nameof(SqlConnection)} so Inquiry can discard the physical session if release or cancellation fails, but received {connection.GetType().Name}.");
            await DisposeConnectionOrAggregateAsync(connection, unsupported).ConfigureAwait(false);
            throw unsupported;
        }

        int result;
        try
        {
            await using var dbCommand = connection.CreateCommand();
            connectionFactory.InitializeCommand(dbCommand);
            dbCommand.CommandText = AcquireSessionSql;
            dbCommand.CommandTimeout = commandTimeoutSeconds;
            InquiryParameterBinder.Bind(dbCommand, CreateAcquireParameters(resource, modeName, lockTimeoutMs));
            connectionFactory.FinalizeCommand(dbCommand);

            var value = await InquiryCancellation.AwaitExecutionAsync(
                dbCommand.ExecuteScalarAsync(cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (value is null or DBNull)
            {
                throw new InvalidOperationException("sp_getapplock did not return a result code.");
            }

            result = Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            // Cancellation may have raced with SQL Server granting the lock, so discard the pool
            // entry before disposing to guarantee no lock-holding session sits idle in the pool.
            await SqlServerSessionAppLock.DiscardAndDisposeConnectionAsync(connection, normalized, discardConnection).ConfigureAwait(false);
            throw normalized;
        }
        catch (Exception exception)
        {
            await SqlServerSessionAppLock.DiscardAndDisposeConnectionAsync(connection, exception, discardConnection).ConfigureAwait(false);
            throw;
        }

        if (result is 0 or 1)
        {
            return new SqlServerSessionAppLock(connection, connectionFactory, resource, mode, discardConnection);
        }

        var refused = new SqlServerAppLockException(resource, (SqlServerAppLockFailure)result);
        await DisposeConnectionOrAggregateAsync(connection, refused).ConfigureAwait(false);
        throw refused;
    }

    private static async Task AcquireAsync(
        Func<InquiryCommand, CancellationToken, Task<int>> executeScalarAsync,
        string resource,
        SqlServerAppLockMode mode,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var (modeName, lockTimeoutMs, commandTimeoutSeconds) = ValidateAndPrepare(resource, mode, timeout);

        var command = new InquiryCommand(
            AcquireTransactionSql,
            CreateAcquireParameters(resource, modeName, lockTimeoutMs),
            commandTimeout: commandTimeoutSeconds);

        var result = await executeScalarAsync(command, cancellationToken).ConfigureAwait(false);
        if (result is 0 or 1)
        {
            return;
        }

        throw new SqlServerAppLockException(resource, (SqlServerAppLockFailure)result);
    }

    private static (string ModeName, int LockTimeoutMs, int CommandTimeoutSeconds) ValidateAndPrepare(
        string resource,
        SqlServerAppLockMode mode,
        TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        if (resource.Length > MaxResourceLength)
        {
            throw new ArgumentException($"The application lock resource name cannot be longer than {MaxResourceLength} characters.", nameof(resource));
        }

        var modeName = mode switch
        {
            SqlServerAppLockMode.Shared => "Shared",
            SqlServerAppLockMode.Update => "Update",
            SqlServerAppLockMode.IntentShared => "IntentShared",
            SqlServerAppLockMode.IntentExclusive => "IntentExclusive",
            SqlServerAppLockMode.Exclusive => "Exclusive",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown application lock mode."),
        };

        int lockTimeoutMs;
        int commandTimeoutSeconds;
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            lockTimeoutMs = -1;
            commandTimeoutSeconds = 0;
        }
        else if (timeout < TimeSpan.Zero || Math.Ceiling(timeout.TotalMilliseconds) > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The lock timeout must be zero or positive and at most int.MaxValue milliseconds, or Timeout.InfiniteTimeSpan.");
        }
        else
        {
            lockTimeoutMs = (int)Math.Ceiling(timeout.TotalMilliseconds);
            commandTimeoutSeconds = (int)Math.Ceiling(lockTimeoutMs / 1000d) + CommandTimeoutMarginSeconds;
        }

        return (modeName, lockTimeoutMs, commandTimeoutSeconds);
    }

    private static InquiryParameter[] CreateAcquireParameters(string resource, string modeName, int lockTimeoutMs)
        =>
        [
            new InquiryParameter("resource", resource, DbType.String, size: MaxResourceLength),
            new InquiryParameter("mode", modeName, DbType.AnsiString, size: 32),
            new InquiryParameter("timeout", lockTimeoutMs, DbType.Int32),
        ];

    private static async Task DisposeConnectionOrAggregateAsync(DbConnection connection, Exception primaryException)
    {
        List<Exception>? cleanupExceptions = null;
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception);
        }

        InquiryCleanup.ThrowIfCleanupFailed(primaryException, cleanupExceptions);
    }
}
