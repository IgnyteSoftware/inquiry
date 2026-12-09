using System.Data;
using System.Data.Common;
using Inquiry.Commands;
using Inquiry.Pipeline;

namespace Inquiry.Transactions;

/// <summary>
/// Default implementation of <see cref="IInquiryTransaction"/>.
/// Rolls back automatically on disposal unless <see cref="CommitAsync"/> has been called.
/// </summary>
internal sealed class InquiryTransaction : InquiryTransactionBase
{
    private readonly DbConnection _connection;
    private readonly DbTransaction _transaction;
    private readonly TransactedInquiryRequestPipeline _pipeline;
    private readonly DefaultInquiry _owner;
    private readonly DefaultInquiry.AmbientTransactionSlot _slot;
    private readonly Lock _lifecycleLock = new();
    private static readonly TimeSpan _cleanupTimeout = TimeSpan.FromSeconds(5);
    private int _closed;
    private Task? _terminalTask;
    private Task? _disposeTask;

    internal InquiryTransaction(
        DbConnection connection,
        DbTransaction transaction,
        TransactedInquiryRequestPipeline pipeline,
        DefaultInquiry inquiry,
        DefaultInquiry.AmbientTransactionSlot slot)
        : base(inquiry, pipeline)
    {
        _connection = connection;
        _transaction = transaction;
        _pipeline = pipeline;
        _owner = inquiry;
        _slot = slot;
    }

    /// <inheritdoc />
    public override IsolationLevel IsolationLevel => _transaction.IsolationLevel;

    /// <inheritdoc />
    public override DbConnection Connection
    {
        get
        {
            ThrowIfClosed();
            return _connection;
        }
    }

    /// <inheritdoc />
    public override DbTransaction Transaction
    {
        get
        {
            ThrowIfClosed();
            return _transaction;
        }
    }

    /// <inheritdoc />
    public override void ThrowIfClosed()
    {
        // _closed is atomically set when a commit, rollback, or disposal wins terminal ownership.
        if (System.Threading.Volatile.Read(ref _closed) != 0)
        {
            throw new ObjectDisposedException(
                nameof(InquiryTransaction),
                "This Inquiry transaction has already been committed, rolled back, or disposed. " +
                "Calls routed through the transaction handle (tx.X) after close are not allowed.");
        }
    }

    /// <inheritdoc />
    public override Task CommitAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifecycleLock)
        {
            ThrowIfClosed();
            var lease = _pipeline.EnterTerminalOperation(); // fail-fast while busy, without poisoning the handle
            _owner.DetachAmbientSlot(_slot);
            Close();
            return _terminalTask = StartTerminalAsync(lease, commit: true, cancellationToken);
        }
    }

    /// <inheritdoc />
    public override Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifecycleLock)
        {
            ThrowIfClosed();
            var lease = _pipeline.EnterTerminalOperation();
            _owner.DetachAmbientSlot(_slot);
            Close();
            return _terminalTask = StartTerminalAsync(lease, commit: false, cancellationToken);
        }
    }

    /// <inheritdoc />
    public override ValueTask DisposeAsync()
    {
        lock (_lifecycleLock)
        {
            if (_disposeTask is not null)
            {
                _owner.DetachAmbientSlot(_slot);
                return new ValueTask(_disposeTask);
            }

            if (_terminalTask is null)
            {
                var lease = _pipeline.EnterTerminalOperation(); // busy disposal is rejected and retryable
                _owner.DetachAmbientSlot(_slot);
                Close();
                _terminalTask = CompleteDisposalAsync(lease);
                _disposeTask = _terminalTask;
                return new ValueTask(_disposeTask);
            }

            // A successful terminal operation defines the database outcome; only DisposeAsync owns
            // ordinary resource cleanup. A failed terminal operation already performed its bounded
            // rollback/cleanup and owns that aggregate failure, so disposal only observes it.
            // A helper can close the shared transaction without clearing its caller's async context.
            _owner.DetachAmbientSlot(_slot);
            if (_terminalTask.IsCompletedSuccessfully)
            {
                var syncTask = TryDisposeResourcesSynchronously();
                if (ReferenceEquals(syncTask, Task.CompletedTask))
                {
                    _disposeTask = Task.CompletedTask;
                    return default;
                }

                _disposeTask = syncTask;
                return new ValueTask(syncTask);
            }

            _disposeTask = DisposeAfterTerminalAsync(_terminalTask);
            return new ValueTask(_disposeTask);
        }
    }

    private Task StartTerminalAsync(
        TransactedInquiryRequestPipeline.InFlightLease lease,
        bool commit,
        CancellationToken cancellationToken)
    {
        Task providerTask;
        try
        {
            providerTask = commit
                ? _transaction.CommitAsync(cancellationToken)
                : _transaction.RollbackAsync(cancellationToken);
        }
        catch (Exception primaryFailure)
        {
            return HandleTerminalFailureAsync(lease, primaryFailure);
        }

        if (providerTask.IsCompletedSuccessfully)
        {
            lease.Dispose();
            return Task.CompletedTask;
        }

        return CompleteTerminalAsync(lease, providerTask);
    }

    private async Task CompleteTerminalAsync(
        TransactedInquiryRequestPipeline.InFlightLease lease,
        Task providerTask)
    {
        using (lease)
        {
            try
            {
                await providerTask.ConfigureAwait(false);
            }
            catch (Exception primaryFailure)
            {
                var failures = new List<Exception> { primaryFailure };
                await RollbackAndCleanupBoundedAsync(failures).ConfigureAwait(false);
                ThrowFailures(failures, "The transaction terminal operation failed and provider cleanup also reported errors.");
            }
        }
    }

    private async Task HandleTerminalFailureAsync(
        TransactedInquiryRequestPipeline.InFlightLease lease,
        Exception primaryFailure)
    {
        using (lease)
        {
            var failures = new List<Exception> { primaryFailure };
            await RollbackAndCleanupBoundedAsync(failures).ConfigureAwait(false);
            ThrowFailures(failures, "The transaction terminal operation failed and provider cleanup also reported errors.");
        }
    }

    /// <summary>
    /// Disposes transaction and connection synchronously when both complete immediately without
    /// error; returns <see cref="Task.CompletedTask"/> on full synchronous success, or a
    /// <see cref="Task"/> representing remaining async work or cleanup failures.
    /// </summary>
    private Task TryDisposeResourcesSynchronously()
    {
        List<Exception>? failures = null;
        try
        {
            var txDispose = _transaction.DisposeAsync();
            if (!txDispose.IsCompletedSuccessfully)
            {
                return DisposeAfterTransactionDisposeAsync(txDispose);
            }

            txDispose.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            failures = InquiryCleanup.Add(failures, exception);
        }

        try
        {
            var connDispose = _connection.DisposeAsync();
            if (!connDispose.IsCompletedSuccessfully)
            {
                return DisposeAfterConnectionDisposeAsync(connDispose, failures);
            }

            connDispose.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            failures = InquiryCleanup.Add(failures, exception);
        }

        if (failures is null)
        {
            return Task.CompletedTask;
        }

        return ThrowFailuresTask(failures, "The database transaction completed successfully, but provider resource cleanup failed.");
    }

    private async Task DisposeAfterTransactionDisposeAsync(ValueTask txDispose)
    {
        var failures = new List<Exception>();
        var transactionDisposeTask = txDispose.AsTask();
        try
        {
            await transactionDisposeTask.WaitAsync(_cleanupTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            failures.Add(new TimeoutException(
                $"Provider transaction disposal did not complete within {_cleanupTimeout.TotalSeconds:0} seconds; connection cleanup will continue sequentially in the background."));
            _ = ContinueConnectionCleanupAsync(transactionDisposeTask);
            ThrowFailures(failures, "The database transaction completed successfully, but provider resource cleanup failed.");
            return;
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }

        await DisposeConnectionBoundedAsync(failures).ConfigureAwait(false);
        ThrowFailures(failures, "The database transaction completed successfully, but provider resource cleanup failed.");
    }

    private static async Task DisposeAfterConnectionDisposeAsync(ValueTask connDispose, List<Exception>? existingFailures)
    {
        var failures = existingFailures ?? new List<Exception>();
        var connectionDisposeTask = connDispose.AsTask();
        try
        {
            await connectionDisposeTask.WaitAsync(_cleanupTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            failures.Add(new TimeoutException(
                $"Provider connection disposal did not complete within {_cleanupTimeout.TotalSeconds:0} seconds; it will continue in the background."));
            _ = ObserveBackgroundAsync(connectionDisposeTask);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }

        ThrowFailures(failures, "The database transaction completed successfully, but provider resource cleanup failed.");
    }

    private static Task ThrowFailuresTask(List<Exception> failures, string aggregateMessage)
    {
        var exception = failures.Count == 1
            ? failures[0]
            : new AggregateException(aggregateMessage, failures);
        return Task.FromException(exception);
    }

    private async Task CompleteDisposalAsync(TransactedInquiryRequestPipeline.InFlightLease lease)
    {
        using (lease)
        {
            var failures = new List<Exception>();
            await RollbackAndCleanupBoundedAsync(failures).ConfigureAwait(false);
            ThrowFailures(failures, "Transaction disposal could not complete rollback and provider cleanup.");
        }
    }

    private async Task DisposeAfterTerminalAsync(Task terminalTask)
    {
        try
        {
            await terminalTask.ConfigureAwait(false);
        }
        catch
        {
            // The CommitAsync/RollbackAsync caller owns the primary failure and its cleanup
            // aggregate. Re-observing it from await using would mask that original call site.
            return;
        }

        var failures = new List<Exception>();
        await DisposeProviderResourcesBoundedAsync(failures).ConfigureAwait(false);
        ThrowFailures(failures, "The database transaction completed successfully, but provider resource cleanup failed.");
    }

    // This rollback is best effort, and its failure is not reported. A driver rejects it when the
    // transaction has already ended or the connection is lost. That error must not replace the
    // failure that caused the cleanup. Disposal still releases the transaction.
    private async Task RollbackAndCleanupBoundedAsync(List<Exception> failures)
    {
        Task rollbackTask;
        try
        {
            rollbackTask = _transaction.RollbackAsync(CancellationToken.None);
        }
        catch
        {
            await DisposeProviderResourcesBoundedAsync(failures).ConfigureAwait(false);
            return;
        }

        try
        {
            await rollbackTask.WaitAsync(_cleanupTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            failures.Add(new TimeoutException(
                $"Provider rollback did not complete within {_cleanupTimeout.TotalSeconds:0} seconds; cleanup will continue sequentially in the background."));
            _ = ContinueCleanupAfterRollbackAsync(rollbackTask);
            return;
        }
        catch
        {
            // Best effort. See the comment on this method.
        }

        await DisposeProviderResourcesBoundedAsync(failures).ConfigureAwait(false);
    }

    private async Task DisposeProviderResourcesBoundedAsync(List<Exception> failures)
    {
        Task transactionDisposeTask;
        try
        {
            transactionDisposeTask = _transaction.DisposeAsync().AsTask();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
            await DisposeConnectionBoundedAsync(failures).ConfigureAwait(false);
            return;
        }

        try
        {
            await transactionDisposeTask.WaitAsync(_cleanupTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            failures.Add(new TimeoutException(
                $"Provider transaction disposal did not complete within {_cleanupTimeout.TotalSeconds:0} seconds; connection cleanup will continue sequentially in the background."));
            _ = ContinueConnectionCleanupAsync(transactionDisposeTask);
            return;
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }

        await DisposeConnectionBoundedAsync(failures).ConfigureAwait(false);
    }

    private async Task DisposeConnectionBoundedAsync(List<Exception> failures)
    {
        Task connectionDisposeTask;
        try
        {
            connectionDisposeTask = _connection.DisposeAsync().AsTask();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
            return;
        }

        try
        {
            await connectionDisposeTask.WaitAsync(_cleanupTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            failures.Add(new TimeoutException(
                $"Provider connection disposal did not complete within {_cleanupTimeout.TotalSeconds:0} seconds; it will continue in the background."));
            _ = ObserveBackgroundAsync(connectionDisposeTask);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
    }

    private async Task ContinueCleanupAfterRollbackAsync(Task rollbackTask)
    {
        try
        { await rollbackTask.ConfigureAwait(false); }
        catch
        {
            // Background cleanup has no caller to report to; the provider resources are still released below.
        }
        await DisposeProviderResourcesUnboundedObservedAsync().ConfigureAwait(false);
    }

    private async Task ContinueConnectionCleanupAsync(Task transactionDisposeTask)
    {
        try
        { await transactionDisposeTask.ConfigureAwait(false); }
        catch
        {
            // Background cleanup has no caller to report to; the connection is still disposed below.
        }
        try
        { await _connection.DisposeAsync().ConfigureAwait(false); }
        catch
        {
            // Background cleanup has no caller to report to.
        }
    }

    private async Task DisposeProviderResourcesUnboundedObservedAsync()
    {
        try
        { await _transaction.DisposeAsync().ConfigureAwait(false); }
        catch
        {
            // Background cleanup has no caller to report to; the connection is still disposed below.
        }
        try
        { await _connection.DisposeAsync().ConfigureAwait(false); }
        catch
        {
            // Background cleanup has no caller to report to.
        }
    }

    private static async Task ObserveBackgroundAsync(Task task)
    {
        try
        { await task.ConfigureAwait(false); }
        catch
        {
            // Observes a background task so its failure does not surface as an unobserved exception.
        }
    }

    private static void ThrowFailures(List<Exception> failures, string aggregateMessage)
    {
        if (failures.Count == 0)
        {
            return;
        }

        if (failures.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
        throw new AggregateException(aggregateMessage, failures);
    }

    /// <summary>
    /// Closes the captured ambient transactional slot (idempotent). Called on the first of
    /// Commit / Rollback / Dispose so that any straggler async work that runs after this
    /// transaction is closed fails fast instead of falling through to the default pipeline.
    /// </summary>
    private void Close()
    {
        if (System.Threading.Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _pipeline.MarkClosed();
        _slot.Close();
    }
}
