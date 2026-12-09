using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Inquiry.Commands;
using Inquiry.Connections;
using Inquiry.Parameters;
using Microsoft.Data.SqlClient;

namespace Inquiry.SqlServer;

/// <summary>
/// Holds a session-owned SQL Server application lock (<c>sp_getapplock</c> with
/// <c>@LockOwner = N'Session'</c>) on a dedicated connection opened through Inquiry.
/// Dispose the handle with <see cref="DisposeAsync"/> to release the lock with
/// <c>sp_releaseapplock</c> and close the dedicated connection.
/// </summary>
public sealed class SqlServerSessionAppLock : IAsyncDisposable
{
    private const string ReleaseSql =
        "DECLARE @result int; " +
        "EXEC @result = sys.sp_releaseapplock @Resource = @resource, @LockOwner = N'Session'; " +
        "SELECT @result;";

    private readonly DbConnection _connection;
    private readonly IInquiryConnectionFactory _connectionFactory;
    private readonly Action<DbConnection>? _discardConnection;
    private readonly Lock _lifecycleLock = new();
    private Task? _disposeTask;
    private bool _disposed;

    internal SqlServerSessionAppLock(
        DbConnection connection,
        IInquiryConnectionFactory connectionFactory,
        string resource,
        SqlServerAppLockMode mode,
        Action<DbConnection>? discardConnection = null)
    {
        _connection = connection;
        _connectionFactory = connectionFactory;
        Resource = resource;
        Mode = mode;
        _discardConnection = discardConnection;
    }

    /// <summary>Gets the lock resource name.</summary>
    public string Resource { get; }

    /// <summary>Gets the lock mode acquired on <see cref="Resource"/>.</summary>
    public SqlServerAppLockMode Mode { get; }

    /// <summary>
    /// Releases the session-owned application lock via <c>sys.sp_releaseapplock</c> and closes the
    /// dedicated connection. Safe to call more than once: concurrent calls await the same release,
    /// and calls after disposal completes are a no-op.
    /// </summary>
    /// <remarks>
    /// Returning a pooled SQL Server connection without releasing its session lock would leave the
    /// lock held while the connection sits idle in the pool, because <c>sp_reset_connection</c> runs
    /// only when the connection is next checked out. If <c>sp_releaseapplock</c> fails or the
    /// connection is no longer open, the pool is cleared before the connection is disposed so the
    /// physical session is closed rather than returned to the pool holding the lock.
    /// </remarks>
    /// <returns>A value task that completes when the lock has been released and the connection disposed.</returns>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? owner = null;
        Task disposeTask;

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            if (_disposeTask is not null)
            {
                return new ValueTask(_disposeTask);
            }

            owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            disposeTask = owner.Task;
            _disposeTask = disposeTask;
        }

        _ = RunDisposeAsync(owner);
        return new ValueTask(disposeTask);
    }

    private async Task RunDisposeAsync(TaskCompletionSource owner)
    {
        Exception? failure = null;
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            lock (_lifecycleLock)
            {
                _disposed = true;
                _disposeTask = null;
            }
        }

        if (failure is null)
        {
            owner.SetResult();
        }
        else
        {
            owner.SetException(failure);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Exception? releaseFailure = null;
        try
        {
            if (_connection.State != ConnectionState.Open)
            {
                throw new InvalidOperationException(
                    $"The dedicated connection holding session application lock '{Resource}' is no longer open (state: {_connection.State}).");
            }

            await using var dbCommand = _connection.CreateCommand();
            _connectionFactory.InitializeCommand(dbCommand);
            dbCommand.CommandText = ReleaseSql;
            InquiryParameterBinder.Bind(
                dbCommand,
                [new InquiryParameter("resource", Resource, DbType.String, size: SqlServerInquiryTransactionExtensions.MaxResourceLength)]);
            _connectionFactory.FinalizeCommand(dbCommand);

            var value = await dbCommand.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            if (value is null or DBNull)
            {
                throw new InvalidOperationException("sp_releaseapplock did not return a result code.");
            }

            var result = Convert.ToInt32(value, CultureInfo.InvariantCulture);
            if (result < 0)
            {
                throw new InvalidOperationException(
                    $"Session application lock '{Resource}' could not be released (sp_releaseapplock returned {result}).");
            }
        }
        catch (Exception exception)
        {
            releaseFailure = exception;
        }

        if (releaseFailure is null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            return;
        }

        // Releasing failed, so the server session may still hold the lock. Clear the pool before
        // disposing so SqlClient physically closes the connection instead of parking it idle.
        await DiscardAndDisposeConnectionAsync(_connection, releaseFailure, _discardConnection).ConfigureAwait(false);
        ExceptionDispatchInfo.Capture(releaseFailure).Throw();
    }

    internal static async Task DiscardAndDisposeConnectionAsync(
        DbConnection connection,
        Exception primaryException,
        Action<DbConnection>? discardConnection = null)
    {
        List<Exception>? cleanupExceptions = null;
        try
        {
            if (discardConnection is not null)
            {
                discardConnection(connection);
            }
            else if (connection is SqlConnection sqlConnection)
            {
                SqlConnection.ClearPool(sqlConnection);
            }
        }
        catch (Exception exception)
        {
            cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception);
        }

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
