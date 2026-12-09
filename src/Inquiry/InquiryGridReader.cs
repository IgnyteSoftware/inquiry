using System.Data.Common;
using System.Diagnostics;
using Inquiry.Commands;
using Inquiry.Diagnostics;
using Inquiry.Materialization;
using Inquiry.Pipeline;

namespace Inquiry;

/// <summary>
/// Reads multiple result sets produced by a single executed command (one round trip), materializing each
/// set in order with a struct materializer. Returned by
/// <see cref="IInquiry.QueryMultipleAsync(Inquiry.Commands.InquiryCommand, System.Threading.CancellationToken)"/>
/// and consumed by generated eager-load stores to fetch a parent entity and its key-filterable child
/// collections in a single round trip — the equivalent of Dapper's <c>QueryMultiple</c> / a multi-result
/// stored procedure. Dispose to release the reader, command, and (when the grid owns it) the connection.
/// </summary>
/// <remarks>
/// Result sets must be read exactly once, in declaration order, with the matching entity + materializer.
/// Reads use <see cref="System.Data.CommandBehavior.SequentialAccess"/> (generated materializers read each
/// column once in ascending ordinal order), so a forward-only read of each set is safe. When telemetry is
/// enabled, the grid span covers the entire reader lifetime — from command execution to disposal.
/// Registered command interceptors observe the same lifetime: <c>CommandExecutedAsync</c> runs when the
/// grid is disposed, and <c>CommandFailedAsync</c> runs instead when a read fails.
/// </remarks>
public sealed class InquiryGridReader : IAsyncDisposable
{
    private readonly DbDataReader _reader;
    private readonly DbCommand _command;
    private readonly DbConnection? _ownedConnection;
    private readonly IDisposable? _lease;
    private readonly Activity? _activity;
    private readonly long _startTimestamp;
    private readonly bool _recordTelemetryDetails;
    private readonly GridCommandInterception? _interception;
    private bool _hasResultSet;
    private bool _disposed;
    private bool _faulted;
    private Exception? _readFailure;
    private bool _streaming;

    internal InquiryGridReader(DbDataReader reader, DbCommand command, DbConnection? ownedConnection, IDisposable? lease,
        Activity? activity = null, long startTimestamp = 0, bool recordTelemetryDetails = true,
        GridCommandInterception? interception = null)
    {
        _reader = reader;
        _command = command;
        _ownedConnection = ownedConnection;
        _lease = lease;
        _activity = activity;
        _startTimestamp = startTimestamp;
        _recordTelemetryDetails = recordTelemetryDetails;
        _interception = interception;
        _hasResultSet = true;
    }

    /// <summary>
    /// Materializes the sole row of the current result set (or <see langword="null"/> when empty), then
    /// advances to the next result set. A second row is an error, not a first-row selection.
    /// </summary>
    /// <exception cref="InvalidOperationException">The result set contains multiple rows, is exhausted, or has an unfinished stream.</exception>
    /// <exception cref="ObjectDisposedException">The grid reader has been disposed.</exception>
    public async Task<TEntity?> ReadSingleOrDefaultAsync<TEntity, TMaterializer>(
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where TEntity : class
        where TMaterializer : struct, IInquiryEntityMaterializer<TEntity>
    {
        EnsureResultSet();
        try
        {
            materializer = InquiryMaterializerBinding.Bind<TEntity, TMaterializer>(materializer, _reader);
            TEntity? result = null;
            if (await ReadRowAsync(cancellationToken).ConfigureAwait(false))
            {
                result = materializer.Materialize(_reader);
                // Match QuerySingleOrDefaultAsync: a "single" read rejects a second row rather than silently
                // truncating the set. SequentialAccess only forbids re-reading columns, not advancing rows, so
                // the materializer has already consumed row 1's columns and this Read just probes for a second.
                if (await ReadRowAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException(
                        "ReadSingleOrDefaultAsync expected zero or one row, but the result set returned multiple rows.");
                }
            }

            await AdvanceAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (Exception exception)
        {
            await FailAsync(exception, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Reads a generator-proven single-row result set without issuing a duplicate probe, then
    /// advances to the next result set.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public async Task<TEntity?> ReadGeneratedSingleOrDefaultAsync<TEntity, TMaterializer>(
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where TEntity : class
        where TMaterializer : struct, IInquiryEntityMaterializer<TEntity>
    {
        EnsureResultSet();
        try
        {
            materializer = InquiryMaterializerBinding.Bind<TEntity, TMaterializer>(materializer, _reader);
            TEntity? result = null;
            if (await ReadRowAsync(cancellationToken).ConfigureAwait(false))
            {
                result = materializer.Materialize(_reader);
            }

            await AdvanceAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (Exception exception)
        {
            await FailAsync(exception, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Materializes each row of the current result set and passes it to <paramref name="action"/> without
    /// buffering an intermediate list, then advances to the next result set. Used by generated eager-load
    /// stores to build grouping dictionaries directly from the reader.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public async Task ReadForEachAsync<TEntity, TMaterializer>(
        TMaterializer materializer,
        Action<TEntity> action,
        CancellationToken cancellationToken = default)
        where TEntity : class
        where TMaterializer : struct, IInquiryEntityMaterializer<TEntity>
    {
        EnsureResultSet();
        try
        {
            materializer = InquiryMaterializerBinding.Bind<TEntity, TMaterializer>(materializer, _reader);
            while (await ReadRowAsync(cancellationToken).ConfigureAwait(false))
            {
                action(materializer.Materialize(_reader));
            }

            await AdvanceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await FailAsync(exception, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Hands each row of the current result set to <paramref name="onRow"/> as a raw
    /// <see cref="DbDataReader"/> — no entity is materialized — then advances to the next result set.
    /// Used by generated eager-load stores to read a many-to-many junction's two foreign-key columns
    /// directly: the batch loader only groups child keys under parent keys, so materializing a junction
    /// row would allocate an object and fetch columns nobody reads.
    /// </summary>
    /// <remarks>
    /// <paramref name="onRow"/> must read each column at most once, in ascending ordinal order — the grid
    /// reads with <see cref="System.Data.CommandBehavior.SequentialAccess"/> — and must not retain the
    /// reader past the callback: it is the grid's own reader, positioned on the current row only.
    /// </remarks>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public async Task ReadRowsAsync(Action<DbDataReader> onRow, CancellationToken cancellationToken = default)
    {
        EnsureResultSet();
        try
        {
            while (await ReadRowAsync(cancellationToken).ConfigureAwait(false))
            {
                onRow(_reader);
            }

            await AdvanceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await FailAsync(exception, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Streams each row of the current result set as it is materialized — no intermediate list — then
    /// advances to the next result set once enumeration completes. The pull-based counterpart to
    /// <see cref="ReadForEachAsync{TEntity, TMaterializer}"/>, used by generated eager-load stores to
    /// yield parent entities straight out of the grid's last result set.
    /// </summary>
    /// <remarks>
    /// Enumerate the returned sequence exactly once and to completion before reading any further result
    /// set. Abandoning it early (a <c>break</c>, or <c>Take(n)</c>) leaves the reader positioned mid-set;
    /// the grid then refuses every subsequent read and may only be disposed. Without that guard the next
    /// read would silently return the tail of this set as though it were the following one.
    /// Enumerating the sequence a second time throws for the same reason — it would read the grid's
    /// <em>next</em> result set through this materializer.
    /// </remarks>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public IAsyncEnumerable<TEntity> ReadStreamAsync<TEntity, TMaterializer>(
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where TEntity : class
        where TMaterializer : struct, IInquiryEntityMaterializer<TEntity>
    {
        // Validate eagerly, like every sibling read: an iterator body would not run until the first
        // MoveNextAsync, so a disposed grid or an exhausted result set would surface late.
        EnsureResultSet();
        return new GridStream<TEntity, TMaterializer>(this, materializer, cancellationToken);
    }

    private sealed class GridStream<TEntity, TMaterializer> : IAsyncEnumerable<TEntity>, IAsyncEnumerator<TEntity>
        where TEntity : class
        where TMaterializer : struct, IInquiryEntityMaterializer<TEntity>
    {
        private readonly InquiryGridReader _grid;
        private readonly TMaterializer _initialMaterializer;
        private readonly CancellationToken _methodToken;

        private int _entered;
        private int _state; // 0 = unstarted, 1 = reading, 2 = finished
        private TMaterializer _materializer;
        private CancellationToken _effectiveToken;
        private CancellationTokenSource? _linkedCts;
        private TEntity _current = default!;

        internal GridStream(InquiryGridReader grid, TMaterializer materializer, CancellationToken cancellationToken)
        {
            _grid = grid;
            _initialMaterializer = materializer;
            _materializer = materializer;
            _methodToken = cancellationToken;
        }

        public TEntity Current => _current;

        public IAsyncEnumerator<TEntity> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            // A second GetAsyncEnumerator on the returned sequence would re-run against an already-advanced
            // reader — materializing the FOLLOWING result set through this materializer. Reject single-use
            // re-entry on first MoveNextAsync to match iterator semantics.
            if (Interlocked.Exchange(ref _entered, 1) != 0)
            {
                return new DuplicateEnumerator();
            }

            if (!cancellationToken.CanBeCanceled || cancellationToken == _methodToken)
            {
                _effectiveToken = _methodToken;
            }
            else if (!_methodToken.CanBeCanceled)
            {
                _effectiveToken = cancellationToken;
            }
            else
            {
                _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_methodToken, cancellationToken);
                _effectiveToken = _linkedCts.Token;
            }

            return this;
        }

        public ValueTask<bool> MoveNextAsync()
        {
            if (_state == 1)
            {
                var reader = _grid._reader;
                Task<bool> readTask;
                try
                {
                    readTask = reader.ReadAsync(_effectiveToken);
                }
                catch (Exception exception)
                {
                    return HandleReadFailureAsync(exception);
                }

                if (readTask.IsCompletedSuccessfully)
                {
                    if (readTask.Result)
                    {
                        try
                        {
                            _current = _materializer.Materialize(reader);
                        }
                        catch (Exception exception)
                        {
                            return HandleMaterializeFailureAsync(exception);
                        }

                        return new ValueTask<bool>(true);
                    }

                    return FinishAsync();
                }

                return AwaitReadAsync(readTask);
            }

            if (_state == 2)
            {
                return new ValueTask<bool>(false);
            }

            return StartAndReadFirstAsync();
        }

        private async ValueTask<bool> StartAndReadFirstAsync()
        {
            // Re-validate: the eager check ran when the sequence was created, and the grid may have been
            // disposed between then and the first MoveNextAsync.
            _grid.EnsureResultSet();
            _grid._streaming = true;

            try
            {
                _materializer = InquiryMaterializerBinding.Bind<TEntity, TMaterializer>(_initialMaterializer, _grid._reader);
            }
            catch (Exception exception)
            {
                _state = 2;
                await _grid.FailAsync(exception, _effectiveToken).ConfigureAwait(false);
                throw;
            }

            _state = 1;
            return await MoveNextAsync().ConfigureAwait(false);
        }

        private async ValueTask<bool> AwaitReadAsync(Task<bool> readTask)
        {
            bool hasRow;
            try
            {
                hasRow = await AwaitProviderAsync(readTask, _effectiveToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _state = 2;
                await _grid.FailAsync(exception, _effectiveToken).ConfigureAwait(false);
                throw;
            }

            if (!hasRow)
            {
                return await FinishAsync().ConfigureAwait(false);
            }

            try
            {
                _current = _materializer.Materialize(_grid._reader);
                return true;
            }
            catch (Exception exception)
            {
                _state = 2;
                await _grid.FailAsync(exception, _effectiveToken).ConfigureAwait(false);
                throw;
            }
        }

        private async ValueTask<bool> FinishAsync()
        {
            _state = 2;
            try
            {
                await _grid.AdvanceAsync(_effectiveToken).ConfigureAwait(false);
                _grid._streaming = false;
                return false;
            }
            catch (Exception exception)
            {
                await _grid.FailAsync(exception, _effectiveToken).ConfigureAwait(false);
                throw;
            }
        }

        private async ValueTask<bool> HandleReadFailureAsync(Exception exception)
        {
            _state = 2;
            var failure = NormalizeCancellation(exception, _effectiveToken) ?? exception;
            await _grid.FailAsync(failure, _effectiveToken).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            return false;
        }

        private async ValueTask<bool> HandleMaterializeFailureAsync(Exception exception)
        {
            _state = 2;
            await _grid.FailAsync(exception, _effectiveToken).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
            return false;
        }

        public ValueTask DisposeAsync()
        {
            _state = 2;
            _linkedCts?.Dispose();
            _linkedCts = null;
            return default;
        }

        private sealed class DuplicateEnumerator : IAsyncEnumerator<TEntity>
        {
            public TEntity Current => default!;

            public ValueTask<bool> MoveNextAsync()
                => throw new InvalidOperationException(
                    "The sequence returned by ReadStreamAsync can only be enumerated once. Enumerating it " +
                    "again would read the grid's next result set through this materializer.");

            public ValueTask DisposeAsync() => default;
        }
    }

    /// <summary>
    /// Materializes the current result set into a list, then advances to the next result set.
    /// </summary>
    public async Task<List<TEntity>> ReadListAsync<TEntity, TMaterializer>(
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where TEntity : class
        where TMaterializer : struct, IInquiryEntityMaterializer<TEntity>
    {
        EnsureResultSet();
        object? rows = null;
        try
        {
            materializer = InquiryMaterializerBinding.Bind<TEntity, TMaterializer>(materializer, _reader);
            var list = new List<TEntity>();
            rows = list;
            while (await ReadRowAsync(cancellationToken).ConfigureAwait(false))
            {
                var item = materializer.Materialize(_reader);
                if (list.Count == list.Capacity && list.Count >= InquiryBufferedList<TEntity>.PoolThreshold)
                {
                    var pooled = InquiryBufferedList<TEntity>.Promote(list, item);
                    rows = pooled;
                    var segment = pooled.CurrentSegment;
                    var index = pooled.CurrentIndex;
                    while (await ReadRowAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if ((uint)index >= (uint)segment.Length)
                        {
                            segment = pooled.AdvanceSegment(index);
                            index = 0;
                        }

                        segment[index++] = materializer.Materialize(_reader);
                    }

                    pooled.CommitIndex(index);
                    break;
                }

                list.Add(item);
            }

            await AdvanceAsync(cancellationToken).ConfigureAwait(false);
            return InquiryBufferedList<TEntity>.Complete(rows);
        }
        catch (Exception exception)
        {
            await FailAsync(exception, cancellationToken).ConfigureAwait(false);
            throw;
        }
        finally
        {
            InquiryBufferedList<TEntity>.Release(rows);
        }
    }

    /// <summary>
    /// Reads the first column of the first row of the current result set as <typeparamref name="T"/>
    /// (or <c>default(T)</c> when empty or null), then advances to the next result set.
    /// </summary>
    public async Task<T> ReadScalarAsync<T>(CancellationToken cancellationToken = default)
    {
        EnsureResultSet();
        try
        {
            var result = default(T);
            if (await ReadRowAsync(cancellationToken).ConfigureAwait(false))
            {
                result = ScalarConvert.From<T>(GetScalarValue(cancellationToken));
            }

            await AdvanceAsync(cancellationToken).ConfigureAwait(false);
            return result!;
        }
        catch (Exception exception)
        {
            await FailAsync(exception, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    // Every provider call reports cancellation as the single-command paths do: as a cancellation with
    // the caller's token, whether the provider reports its own token or a native error. Materializers
    // and callbacks run outside these calls, so their failures surface unchanged. The token is checked
    // only when an exception is caught, and a row that is already available completes synchronously,
    // so this adds no work per row.
    private ValueTask<bool> ReadRowAsync(CancellationToken cancellationToken)
    {
        Task<bool> read;
        try
        {
            read = _reader.ReadAsync(cancellationToken);
        }
        catch (Exception exception) when (NormalizeCancellation(exception, cancellationToken) is { } normalized)
        {
            throw normalized;
        }

        return read.IsCompletedSuccessfully
            ? new ValueTask<bool>(read)
            : new ValueTask<bool>(AwaitProviderAsync(read, cancellationToken));
    }

    // GetValue is a driver call too. The conversion that follows it is not, so it stays outside.
    private object GetScalarValue(CancellationToken cancellationToken)
    {
        try
        {
            return _reader.GetValue(0);
        }
        catch (Exception exception) when (NormalizeCancellation(exception, cancellationToken) is { } normalized)
        {
            throw normalized;
        }
    }

    private static async Task<bool> AwaitProviderAsync(Task<bool> providerCall, CancellationToken cancellationToken)
    {
        try
        {
            return await providerCall.ConfigureAwait(false);
        }
        catch (Exception exception) when (NormalizeCancellation(exception, cancellationToken) is { } normalized)
        {
            throw normalized;
        }
    }

    private static OperationCanceledException? NormalizeCancellation(Exception exception, CancellationToken cancellationToken)
        => exception switch
        {
            OperationCanceledException canceled when InquiryCancellation.RequiresCallerToken(canceled, cancellationToken)
                => InquiryCancellation.AssociateWithCallerToken(canceled, cancellationToken),
            not OperationCanceledException when cancellationToken.IsCancellationRequested
                => InquiryCancellation.NormalizeNativeError(exception, cancellationToken),
            _ => null,
        };

    private void EnsureResultSet()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_streaming)
        {
            // Either a streaming read is still being enumerated, or it was abandoned before completing.
            // Both leave the reader mid-set, so any further read would silently return this set's tail.
            throw new InvalidOperationException(
                "A streaming read of the current Inquiry grid result set is still in progress or was " +
                "abandoned before completion. Enumerate ReadStreamAsync exactly once, to completion, " +
                "before reading another result set.");
        }

        if (!_hasResultSet)
        {
            throw new InvalidOperationException(
                "The Inquiry grid reader has no more result sets. Read each result set exactly once, in order.");
        }
    }

    private ValueTask AdvanceAsync(CancellationToken cancellationToken)
    {
        Task<bool> next;
        try
        {
            next = _reader.NextResultAsync(cancellationToken);
        }
        catch (Exception exception) when (NormalizeCancellation(exception, cancellationToken) is { } normalized)
        {
            throw normalized;
        }

        if (next.IsCompletedSuccessfully)
        {
            _hasResultSet = next.Result;
            return default;
        }

        return AwaitAdvanceAsync(next, cancellationToken);
    }

    private async ValueTask AwaitAdvanceAsync(Task<bool> next, CancellationToken cancellationToken)
    {
        _hasResultSet = await AwaitProviderAsync(next, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        List<Exception>? exceptions = null;
        if (_interception is { HasFailed: false })
        {
            // Disposal ends the grid command, early or not. The reader stays open for these callbacks,
            // as it does on single-result paths, so interceptors still see a live command. They run
            // before the span ends, so a throwing callback is recorded as a grid failure.
            try
            { await _interception.ExecutedAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception)
            {
                exceptions = InquiryCleanup.Add(exceptions, exception);
                try
                { RecordFailure(exception); }
                catch (Exception telemetryException) { exceptions = InquiryCleanup.Add(exceptions, telemetryException); }
                try
                { await _interception.FailedAsync(exception, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception failedException) { exceptions = InquiryCleanup.Add(exceptions, failedException); }
            }
        }

        try
        {
            if (_startTimestamp != 0)
            {
                var dbSystem = InquiryTelemetry.MapDbSystem(_command);
                if (!_faulted)
                {
                    InquiryTelemetry._commandDuration.Record(
                        Stopwatch.GetElapsedTime(_startTimestamp).TotalSeconds,
                        new KeyValuePair<string, object?>("db.system.name", dbSystem),
                        new KeyValuePair<string, object?>("db.operation.name", "QUERY_MULTIPLE"));
                }

                _activity?.Dispose();
            }
        }
        catch (Exception exception) { exceptions = InquiryCleanup.Add(exceptions, exception); }

        try
        {
            await _reader.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            exceptions = InquiryCleanup.Add(exceptions, exception);
        }
        try
        { InquiryCommandResources.Dispose(_command); }
        catch (Exception exception) { exceptions = InquiryCleanup.Add(exceptions, exception); }
        try
        { await _command.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { exceptions = InquiryCleanup.Add(exceptions, exception); }
        try
        {
            if (_ownedConnection is not null)
            {
                await _ownedConnection.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) { exceptions = InquiryCleanup.Add(exceptions, exception); }
        try
        { _lease?.Dispose(); }
        catch (Exception exception) { exceptions = InquiryCleanup.Add(exceptions, exception); }

        // Generated stores dispose the grid with await using, so a cleanup failure would otherwise
        // replace the read failure. Keep the read failure first, as the single-command paths do.
        if (_readFailure is not null)
        {
            InquiryCleanup.ThrowIfCleanupFailed(_readFailure, exceptions);
            return;
        }

        InquiryCleanup.ThrowIfAny(exceptions);
    }

    private async ValueTask FailAsync(Exception exception, CancellationToken cancellationToken)
    {
        _readFailure ??= exception;

        // Telemetry and callback failures must not hide the read failure or skip the failed callbacks.
        List<Exception>? secondary = null;
        try
        { RecordFailure(exception); }
        catch (Exception telemetryException) { secondary = InquiryCleanup.Add(secondary, telemetryException); }
        if (_interception is not null)
        {
            try
            { await _interception.FailedAsync(exception, cancellationToken).ConfigureAwait(false); }
            catch (Exception callbackException) { secondary = InquiryCleanup.Add(secondary, callbackException); }
        }

        if (secondary is not null)
        {
            secondary.Insert(0, exception);
            var aggregate = new AggregateException(
                "An Inquiry grid read failed and its failure telemetry or command interceptor also failed.", secondary);
            _readFailure = aggregate;
            throw aggregate;
        }
    }

    internal void RecordFailure(Exception exception)
    {
        if (_startTimestamp == 0 || _faulted)
        {
            return;
        }

        _faulted = true;
        var errorType = InquiryTelemetry.ErrorType(exception);
        var dbSystem = InquiryTelemetry.MapDbSystem(_command);
        InquiryTelemetry._commandDuration.Record(
            Stopwatch.GetElapsedTime(_startTimestamp).TotalSeconds,
            new KeyValuePair<string, object?>("db.system.name", dbSystem),
            new KeyValuePair<string, object?>("db.operation.name", "QUERY_MULTIPLE"),
            new KeyValuePair<string, object?>("error.type", errorType));
        if (_activity is { } activity)
        {
            InquiryTelemetry.SetError(activity, exception, _recordTelemetryDetails);
        }
    }
}
