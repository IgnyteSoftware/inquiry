using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Inquiry.Batching;
using Inquiry.Commands;
using Inquiry.Connections;
using Inquiry.Diagnostics;
using Inquiry.Interceptors;
using Inquiry.Materialization;
using Inquiry.Parameters;

namespace Inquiry.Pipeline;

/// <summary>
/// Default implementation of the Inquiry request pipeline.
/// </summary>
/// <remarks>
/// Each read method exists in two flavours — one taking <see cref="IInquiryEntityMaterializer{T}"/>
/// (class), one taking a struct-constrained generic materializer. The struct variant is what
/// generated stores call; the JIT emits a separate body per concrete struct so the per-row
/// <c>materializer.Materialize(reader)</c> call inlines instead of going through an interface
/// dispatch.
///
/// The class-materializer read methods always pass <see cref="CommandBehavior.SingleResult"/> and add
/// <see cref="CommandBehavior.SequentialAccess"/> only when the materializer declares that its reads are
/// forward-only. Struct-materializer overloads always add <see cref="CommandBehavior.SequentialAccess"/>
/// because generated materializers read each column in ascending ordinal order.
///
/// Generated query bodies snapshot <see cref="HasActiveInterceptors"/> before allocating interceptor
/// state. With no active interceptor, command-context allocations and notification awaits are omitted.
/// </remarks>
internal sealed class InquiryRequestPipeline : IInquiryRequestPipeline
{
    private const CommandBehavior ReadBehavior = CommandBehavior.SingleResult;

    // Single-row reads deliberately omit CommandBehavior.SingleRow. The QuerySingleOrDefaultAsync
    // contract throws if the query returns more than one row, and that detection requires a second
    // ReadAsync call to observe the extra row. SingleRow gives providers permission to stop after the
    // first row, silently suppressing the detection on providers that honour the hint (audit P2 #5).
    private const CommandBehavior SingleRowBehavior = CommandBehavior.SingleResult;

    // Struct-materializer overloads always add SequentialAccess. Class-materializer overloads add it only
    // when the materializer declares forward-only ordinal safety; arbitrary custom materializers default to
    // buffered behavior because they may read columns out of order.
    internal const CommandBehavior SequentialReadBehavior = CommandBehavior.SingleResult | CommandBehavior.SequentialAccess;
    private const CommandBehavior SequentialSingleRowBehavior = CommandBehavior.SingleResult | CommandBehavior.SequentialAccess;

    private readonly IInquiryConnectionFactory _connectionFactory;
    private readonly IInquiryCommandInterceptor[] _interceptors;
    private readonly InquiryTelemetryInterceptor? _telemetryOnly;

    // True when Auto preparation is configured AND the provider's prepared state survives the
    // connection lifecycle. The per-command StoredProcedure check is applied at the call site.
    private readonly bool _prepareEnabled;
    private readonly bool _autoPrepareConfigured;

    // Whole seconds from InquiryOptions.DefaultCommandTimeout; 0 = not configured (provider default).
    private readonly int _defaultCommandTimeoutSeconds;
    private readonly int _maxBatchSize;
    private readonly int _maxParametersPerCommand;
    private readonly InquiryBatchCalibration? _batchCalibration;
    private readonly bool _recordTelemetryDetails;

    /// <summary>
    /// Initializes a new instance of the <see cref="InquiryRequestPipeline"/> class.
    /// </summary>
    public InquiryRequestPipeline(
        IInquiryConnectionFactory connectionFactory,
        IEnumerable<IInquiryCommandInterceptor> interceptors)
        : this(connectionFactory, interceptors, options: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="InquiryRequestPipeline"/> class with options.
    /// </summary>
    public InquiryRequestPipeline(
        IInquiryConnectionFactory connectionFactory,
        IEnumerable<IInquiryCommandInterceptor> interceptors,
        InquiryOptions? options)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _interceptors = interceptors?.ToArray() ?? throw new ArgumentNullException(nameof(interceptors));
        _telemetryOnly = _interceptors.Length == 1 ? _interceptors[0] as InquiryTelemetryInterceptor : null;
        _autoPrepareConfigured = (options?.PrepareStatements ?? PreparedStatementMode.Auto) == PreparedStatementMode.Auto;
        _prepareEnabled = _autoPrepareConfigured
            && _connectionFactory.SupportsPersistentPreparedStatements;
        _defaultCommandTimeoutSeconds = options?.DefaultCommandTimeout is { } timeout
            ? (int)Math.Ceiling(timeout.TotalSeconds)
            : 0;
        _maxBatchSize = options?.MaxBatchSize ?? InquiryOptions.DefaultMaxBatchSize;
        _maxParametersPerCommand = options?.MaxParametersPerCommand ?? InquiryOptions.DefaultMaxParametersPerCommand;
        _batchCalibration = options?.BatchCalibration;
        _batchCalibration?.ValidateForConnectionFactory(_connectionFactory);
        _recordTelemetryDetails = InquiryTelemetry.RecordsCommandDetails(_interceptors);
    }

    internal bool HasInterceptors => _interceptors.Length > 0;

    internal InquiryTelemetryInterceptor? ActiveTelemetryOnly
        => _telemetryOnly is { IsActive: true } telemetry ? telemetry : null;

    internal bool HasActiveInterceptors
    {
        get
        {
            if (_telemetryOnly is not null)
            {
                return _telemetryOnly.IsActive;
            }

            var interceptors = _interceptors;
            for (var i = 0; i < interceptors.Length; i++)
            {
                if (interceptors[i] is not IInquiryInterceptorActivation activation || activation.IsActive)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal static CommandBehavior GetClassReadBehavior<T>(IInquiryEntityMaterializer<T> materializer)
        where T : class
        => materializer.IsInquirySequentialAccessSafe ? SequentialReadBehavior : ReadBehavior;

    internal ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
        => _connectionFactory.OpenConnectionAsync(cancellationToken);

    internal void FinalizeCommand(DbCommand dbCommand)
        => _connectionFactory.FinalizeCommand(dbCommand);

    /// <summary>
    /// Creates a command on <paramref name="connection"/> and runs the factory's
    /// <see cref="IInquiryConnectionFactory.InitializeCommand"/> hook.
    /// </summary>
    private DbCommand CreateCommand(DbConnection connection)
    {
        var dbCommand = connection.CreateCommand();
        // Applied here (the chokepoint every path passes through) so the TArgs fast paths get it
        // too; an explicit InquiryCommand.CommandTimeout overrides it in InitializeCommandSync.
        if (_defaultCommandTimeoutSeconds > 0)
        {
            dbCommand.CommandTimeout = _defaultCommandTimeoutSeconds;
        }

        _connectionFactory.InitializeCommand(dbCommand);
        return dbCommand;
    }

    internal DbCommand CreateCommandOrDisposeConnection(DbConnection connection)
    {
        try
        {
            return CreateCommand(connection);
        }
        catch (Exception primaryException)
        {
            List<Exception>? cleanupExceptions = null;
            try
            { connection.Dispose(); }
            catch (Exception cleanupException) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, cleanupException); }
            InquiryCleanup.ThrowIfCleanupFailed(primaryException, cleanupExceptions);
            throw;
        }
    }

    // Prepares the command when enabled and it is not a stored procedure. Kept as a single guarded
    // statement so unsupported providers and explicit opt-outs stay branch-cheap.
    internal ValueTask MaybePrepareAsync(DbCommand dbCommand, CancellationToken cancellationToken)
    {
        if (_prepareEnabled && dbCommand.CommandType != CommandType.StoredProcedure)
        {
            return new ValueTask(dbCommand.PrepareAsync(cancellationToken));
        }

        return default;
    }

    private static (Activity? activity, long startTimestamp) StartGridActivity(DbCommand dbCommand)
    {
        if (!InquiryTelemetry._activitySource.HasListeners() && !InquiryTelemetry._commandDuration.Enabled)
        {
            return (null, 0);
        }

        var startTimestamp = Stopwatch.GetTimestamp();
        Activity? activity = null;
        if (InquiryTelemetry._activitySource.HasListeners())
        {
            activity = InquiryTelemetry._activitySource.StartActivity("QUERY_MULTIPLE", ActivityKind.Client);
            if (activity is not null)
            {
                var dbSystem = InquiryTelemetry.MapDbSystem(dbCommand);
                activity.SetTag("db.system.name", dbSystem);
                activity.SetTag("db.operation.name", "QUERY_MULTIPLE");
            }
        }

        return (activity, startTimestamp);
    }

    private void RecordGridFailure(Activity? activity, DbCommand? dbCommand, long startTimestamp, Exception exception)
    {
        var errorType = InquiryTelemetry.ErrorType(exception);

        if (startTimestamp != 0 && dbCommand is not null)
        {
            InquiryTelemetry._commandDuration.Record(
                Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                new KeyValuePair<string, object?>("db.system.name", InquiryTelemetry.MapDbSystem(dbCommand)),
                new KeyValuePair<string, object?>("db.operation.name", "QUERY_MULTIPLE"),
                new KeyValuePair<string, object?>("error.type", errorType));
        }

        if (activity is not null)
        {
            InquiryTelemetry.SetError(activity, exception, _recordTelemetryDetails);
            activity.Dispose();
        }
    }

    private (Activity? activity, long startTimestamp, string dbSystem) StartBatchActivity(
        DbConnection connection, string? commandText)
    {
        if (!InquiryTelemetry._activitySource.HasListeners() && !InquiryTelemetry._commandDuration.Enabled)
        {
            return (null, 0, "");
        }

        var dbSystem = InquiryTelemetry.MapDbSystem(connection);
        var startTimestamp = Stopwatch.GetTimestamp();
        Activity? activity = null;
        if (InquiryTelemetry._activitySource.HasListeners())
        {
            activity = InquiryTelemetry._activitySource.StartActivity("EXECUTE_BATCH", ActivityKind.Client);
            if (activity is not null)
            {
                activity.SetTag("db.system.name", dbSystem);
                activity.SetTag("db.operation.name", "EXECUTE_BATCH");
                var table = _recordTelemetryDetails ? InquiryTelemetry.ExtractTableName(commandText) : null;
                if (table is not null)
                {
                    activity.SetTag("db.collection.name", table);
                }
            }
        }

        return (activity, startTimestamp, dbSystem);
    }

    private static void RecordBatchCompletion(Activity? activity, long startTimestamp, string dbSystem, int total)
    {
        if (startTimestamp == 0)
        {
            return;
        }

        InquiryTelemetry._commandDuration.Record(
            Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
            new KeyValuePair<string, object?>("db.system.name", dbSystem),
            new KeyValuePair<string, object?>("db.operation.name", "EXECUTE_BATCH"));

        if (activity is not null)
        {
            activity.SetTag("db.response.affected_rows", total);
            activity.Dispose();
        }
    }

    private void RecordBatchFailure(Activity? activity, long startTimestamp, string dbSystem, Exception exception)
    {
        var errorType = InquiryTelemetry.ErrorType(exception);

        if (startTimestamp != 0)
        {
            InquiryTelemetry._commandDuration.Record(
                Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                new KeyValuePair<string, object?>("db.system.name", dbSystem),
                new KeyValuePair<string, object?>("db.operation.name", "EXECUTE_BATCH"),
                new KeyValuePair<string, object?>("error.type", errorType));
        }

        if (activity is not null)
        {
            InquiryTelemetry.SetError(activity, exception, _recordTelemetryDetails);
            activity.Dispose();
        }
    }

    // ---- Class-materializer overloads (ad-hoc IInquiry path) -----------------------------

    /// <inheritdoc />
    public IAsyncEnumerable<T> QueryAsync<T>(
        InquiryCommand command,
        IInquiryEntityMaterializer<T> materializer,
        CancellationToken cancellationToken = default)
        where T : class
        => new InquiryClassQueryStream<T>(this, command, materializer, cancellationToken);

    // ---- Struct-materializer overloads (generated-store path) -----------------------------
    //
    // Bodies mirror the class overloads but `materializer.Materialize(reader)` inlines because
    // the JIT specializes per TMaterializer. Keeping the bodies separate (rather than calling
    // a shared inner method) preserves that inlining.

    /// <inheritdoc />
    public IAsyncEnumerable<T> QueryAsync<T, TMaterializer>(
        InquiryCommand command,
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
        => new InquiryStructQueryStream<T, TMaterializer>(this, command, materializer, cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<T> QueryAsync<T, TArgs, TMaterializer>(
        string commandText,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
        => QueryGeneratedCore<T, TArgs, TMaterializer>(commandText, CommandType.Text, args, bindParameters, materializer, cancellationToken);

    public IAsyncEnumerable<T> QueryAsync<T, TArgs, TMaterializer>(
        InquiryGeneratedCommand<TArgs> command,
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
    {
        command.Validate();
        return QueryGeneratedCore<T, TArgs, TMaterializer>(command.CommandText, command.CommandType, command.Args, command.BindParameters, materializer, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<T>> QueryListAsync<T>(
        InquiryCommand command,
        IInquiryEntityMaterializer<T> materializer,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(command);

        ArgumentNullException.ThrowIfNull(materializer);

        var readBehavior = materializer.IsInquirySequentialAccessSafe ? SequentialReadBehavior : ReadBehavior;

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        var hasCustomInterceptors = telemetry is null && HasActiveInterceptors;

        object? rows = null;
        try
        {
            InitializeCommandSync(dbCommand, command);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeInitializedAndExecutingAsync(command, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var reader = await dbCommand.ExecuteReaderAsync(readBehavior, cancellationToken).ConfigureAwait(false);
            commandResources.OwnReader(reader);
            materializer = InquiryMaterializerBinding.Bind(materializer, reader);
            var list = new List<T>();
            rows = list;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var item = materializer.Materialize(reader);
                if (list.Count == list.Capacity && list.Count >= InquiryBufferedList<T>.PoolThreshold)
                {
                    var pooled = InquiryBufferedList<T>.Promote(list, item);
                    rows = pooled;
                    var segment = pooled.CurrentSegment;
                    var index = pooled.CurrentIndex;
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if ((uint)index >= (uint)segment.Length)
                        {
                            segment = pooled.AdvanceSegment(index);
                            index = 0;
                        }

                        segment[index++] = materializer.Materialize(reader);
                    }

                    pooled.CommitIndex(index);
                    break;
                }

                list.Add(item);
            }

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected: null);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeExecutedAsync(command, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
            }

            return InquiryBufferedList<T>.Complete(rows);
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            InquiryBufferedList<T>.Release(rows);
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<T>> QueryListAsync<T, TMaterializer>(
        InquiryCommand command,
        TMaterializer materializer,
        CancellationToken cancellationToken = default,
        int capacityHint = -1)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
    {
        ArgumentNullException.ThrowIfNull(command);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        var hasCustomInterceptors = telemetry is null && HasActiveInterceptors;

        object? rows = null;
        try
        {
            InitializeCommandSync(dbCommand, command);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeInitializedAndExecutingAsync(command, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var reader = await dbCommand.ExecuteReaderAsync(SequentialReadBehavior, cancellationToken).ConfigureAwait(false);
            commandResources.OwnReader(reader);
            materializer = InquiryMaterializerBinding.Bind<T, TMaterializer>(materializer, reader);
            var list = capacityHint > 0 ? new List<T>(capacityHint) : new List<T>();
            rows = list;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var item = materializer.Materialize(reader);
                if (list.Count == list.Capacity && list.Count >= InquiryBufferedList<T>.PoolThreshold)
                {
                    var pooled = InquiryBufferedList<T>.Promote(list, item);
                    rows = pooled;
                    var segment = pooled.CurrentSegment;
                    var index = pooled.CurrentIndex;
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if ((uint)index >= (uint)segment.Length)
                        {
                            segment = pooled.AdvanceSegment(index);
                            index = 0;
                        }

                        segment[index++] = materializer.Materialize(reader);
                    }

                    pooled.CommitIndex(index);
                    break;
                }

                list.Add(item);
            }

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected: null);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeExecutedAsync(command, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
            }

            return InquiryBufferedList<T>.Complete(rows);
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            InquiryBufferedList<T>.Release(rows);
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<T>> QueryListAsync<T, TArgs, TMaterializer>(
        string commandText,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
        => QueryListGeneratedCore<T, TArgs, TMaterializer>(commandText, CommandType.Text, args, bindParameters, materializer, -1, cancellationToken);

    public Task<IReadOnlyList<T>> QueryListAsync<T, TArgs, TMaterializer>(
        InquiryGeneratedCommand<TArgs> command,
        TMaterializer materializer,
        CancellationToken cancellationToken = default,
        int capacityHint = -1)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
    {
        command.Validate();
        return QueryListGeneratedCore<T, TArgs, TMaterializer>(command.CommandText, command.CommandType, command.Args, command.BindParameters, materializer, capacityHint, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<T?> QuerySingleOrDefaultAsync<T>(
        InquiryCommand command,
        IInquiryEntityMaterializer<T> materializer,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(command);

        ArgumentNullException.ThrowIfNull(materializer);

        var readBehavior = materializer.IsInquirySequentialAccessSafe ? SequentialSingleRowBehavior : SingleRowBehavior;

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        var hasCustomInterceptors = telemetry is null && HasActiveInterceptors;

        try
        {
            InitializeCommandSync(dbCommand, command);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeInitializedAndExecutingAsync(command, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var reader = await dbCommand.ExecuteReaderAsync(readBehavior, cancellationToken).ConfigureAwait(false);
            commandResources.OwnReader(reader);
            materializer = InquiryMaterializerBinding.Bind(materializer, reader);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (telemetry is not null)
                {
                    telemetry.Complete(in telemetryScope, recordsAffected: null);
                }
                else if (hasCustomInterceptors)
                {
                    await InvokeExecutedAsync(command, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
                }

                return default;
            }

            var result = materializer.Materialize(reader);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("QuerySingleOrDefaultAsync expected zero or one row, but the query returned multiple rows.");
            }

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected: null);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeExecutedAsync(command, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<T?> QuerySingleOrDefaultAsync<T, TMaterializer>(
        InquiryCommand command,
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
    {
        ArgumentNullException.ThrowIfNull(command);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        var hasCustomInterceptors = telemetry is null && HasActiveInterceptors;

        try
        {
            InitializeCommandSync(dbCommand, command);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeInitializedAndExecutingAsync(command, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var reader = await dbCommand.ExecuteReaderAsync(SequentialSingleRowBehavior, cancellationToken).ConfigureAwait(false);
            commandResources.OwnReader(reader);
            materializer = InquiryMaterializerBinding.Bind<T, TMaterializer>(materializer, reader);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (telemetry is not null)
                {
                    telemetry.Complete(in telemetryScope, recordsAffected: null);
                }
                else if (hasCustomInterceptors)
                {
                    await InvokeExecutedAsync(command, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
                }

                return default;
            }

            var result = materializer.Materialize(reader);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("QuerySingleOrDefaultAsync expected zero or one row, but the query returned multiple rows.");
            }

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected: null);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeExecutedAsync(command, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<T?> QuerySingleOrDefaultAsync<T, TArgs, TMaterializer>(
        string commandText,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
        => QueryValidatingSingleGeneratedCore<T, TArgs, TMaterializer>(commandText, CommandType.Text, args, bindParameters, materializer, cancellationToken);

    public Task<T?> QuerySingleOrDefaultAsync<T, TArgs, TMaterializer>(
        InquiryGeneratedCommand<TArgs> command,
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
    {
        command.Validate();
        return QueryValidatingSingleGeneratedCore<T, TArgs, TMaterializer>(command.CommandText, command.CommandType, command.Args, command.BindParameters, materializer, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InquiryGridReader> QueryMultipleAsync(
        InquiryCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        DbCommand? dbCommand = null;
        DbDataReader? reader = null;
        Activity? activity = null;
        long startTimestamp = 0;
        GridCommandInterception? interception = null;
        try
        {
            dbCommand = CreateCommand(connection);
            InitializeCommandSync(dbCommand, command);
            // Start the span before the interceptors run, so they observe the grid span as the
            // current activity and the span covers the same window as their callbacks.
            (activity, startTimestamp) = StartGridActivity(dbCommand);
            interception = GridCommandInterception.Create(_interceptors, dbCommand, command);
            if (interception is not null)
            {
                await interception.ExecutingAsync(cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            reader = await dbCommand.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
            var grid = new InquiryGridReader(reader, dbCommand, ownedConnection: connection, lease: null,
                activity, startTimestamp, _recordTelemetryDetails, interception);
            activity = null;
            return grid;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            var exceptions = new List<Exception> { normalized };
            // A throwing telemetry listener must not skip the failed callbacks or resource cleanup.
            try
            { RecordGridFailure(activity, dbCommand, startTimestamp, normalized); }
            catch (Exception ex) { exceptions.Add(ex); }
            try
            {
                if (interception is not null)
                {
                    await interception.FailedAsync(normalized, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { exceptions.Add(ex); }
            try
            {
                if (reader is not null)
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) { exceptions.Add(ex); }
            if (dbCommand is not null)
            {
                try
                { InquiryCommandResources.Dispose(dbCommand); }
                catch (Exception ex) { exceptions.Add(ex); }
                try
                { await dbCommand.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { exceptions.Add(ex); }
            }
            try
            { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { exceptions.Add(ex); }
            InquiryCleanup.ThrowIfAny(exceptions);
            throw;
        }
        catch (Exception primaryException)
        {
            var exceptions = new List<Exception> { primaryException };
            try
            { RecordGridFailure(activity, dbCommand, startTimestamp, primaryException); }
            catch (Exception exception) { exceptions.Add(exception); }
            try
            {
                if (interception is not null)
                {
                    await interception.FailedAsync(primaryException, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) { exceptions.Add(exception); }
            try
            {
                if (reader is not null)
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) { exceptions.Add(exception); }
            if (dbCommand is not null)
            {
                try
                { InquiryCommandResources.Dispose(dbCommand); }
                catch (Exception exception) { exceptions.Add(exception); }
                try
                { await dbCommand.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) { exceptions.Add(exception); }
            }
            try
            { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { exceptions.Add(exception); }
            InquiryCleanup.ThrowIfAny(exceptions);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<InquiryGridReader> QueryMultipleAsync<TArgs>(
        InquiryGeneratedCommand<TArgs> command,
        CancellationToken cancellationToken = default)
    {
        command.Validate();
        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        DbCommand? dbCommand = null;
        DbDataReader? reader = null;
        Activity? activity = null;
        long startTimestamp = 0;
        GridCommandInterception? interception = null;
        try
        {
            dbCommand = CreateCommand(connection);
            dbCommand.CommandText = command.CommandText;
            dbCommand.CommandType = command.CommandType;
            command.BindParameters(dbCommand, command.Args);
            _connectionFactory.FinalizeCommand(dbCommand);
            (activity, startTimestamp) = StartGridActivity(dbCommand);
            interception = GridCommandInterception.Create(_interceptors, dbCommand, command.CommandText, command.CommandType);
            if (interception is not null)
            {
                await interception.ExecutingAsync(cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            reader = await dbCommand.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
            var grid = new InquiryGridReader(reader, dbCommand, ownedConnection: connection, lease: null,
                activity, startTimestamp, _recordTelemetryDetails, interception);
            activity = null;
            return grid;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            var exceptions = new List<Exception> { normalized };
            // A throwing telemetry listener must not skip the failed callbacks or resource cleanup.
            try
            { RecordGridFailure(activity, dbCommand, startTimestamp, normalized); }
            catch (Exception ex) { exceptions.Add(ex); }
            try
            {
                if (interception is not null)
                {
                    await interception.FailedAsync(normalized, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { exceptions.Add(ex); }
            try
            {
                if (reader is not null)
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) { exceptions.Add(ex); }
            if (dbCommand is not null)
            {
                try
                { InquiryCommandResources.Dispose(dbCommand); }
                catch (Exception ex) { exceptions.Add(ex); }
                try
                { await dbCommand.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { exceptions.Add(ex); }
            }
            try
            { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { exceptions.Add(ex); }
            InquiryCleanup.ThrowIfAny(exceptions);
            throw;
        }
        catch (Exception primaryException)
        {
            var exceptions = new List<Exception> { primaryException };
            try
            { RecordGridFailure(activity, dbCommand, startTimestamp, primaryException); }
            catch (Exception exception) { exceptions.Add(exception); }
            try
            {
                if (interception is not null)
                {
                    await interception.FailedAsync(primaryException, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) { exceptions.Add(exception); }
            try
            {
                if (reader is not null)
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) { exceptions.Add(exception); }
            if (dbCommand is not null)
            {
                try
                { InquiryCommandResources.Dispose(dbCommand); }
                catch (Exception exception) { exceptions.Add(exception); }
                try
                { await dbCommand.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) { exceptions.Add(exception); }
            }
            try
            { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { exceptions.Add(exception); }
            InquiryCleanup.ThrowIfAny(exceptions);
            throw;
        }
    }

    private InquiryGeneratedQueryStream<T, TArgs, TMaterializer> QueryGeneratedCore<T, TArgs, TMaterializer>(
        string commandText,
        CommandType commandType,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        TMaterializer materializer,
        CancellationToken cancellationToken)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
        => new(this, commandText, commandType, args, bindParameters, materializer, cancellationToken);

    private async Task<IReadOnlyList<T>> QueryListGeneratedCore<T, TArgs, TMaterializer>(
        string commandText,
        CommandType commandType,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        TMaterializer materializer,
        int capacityHint,
        CancellationToken cancellationToken)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
    {
        ArgumentNullException.ThrowIfNull(commandText);

        ArgumentNullException.ThrowIfNull(bindParameters);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        InquiryCommand? interceptorCommand = null;

        object? rows = null;
        try
        {
            // Lazy: only allocate the InquiryCommand if custom interceptors need to observe the command.
            interceptorCommand = telemetry is null && HasActiveInterceptors ? new InquiryCommand(commandText, commandType) : null;
            dbCommand.CommandText = commandText;
            dbCommand.CommandType = commandType;
            bindParameters(dbCommand, args);
            _connectionFactory.FinalizeCommand(dbCommand);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeInitializedAndExecutingAsync(interceptorCommand, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var reader = await dbCommand.ExecuteReaderAsync(SequentialReadBehavior, cancellationToken).ConfigureAwait(false);
            commandResources.OwnReader(reader);
            materializer = InquiryMaterializerBinding.Bind<T, TMaterializer>(materializer, reader);
            var list = capacityHint > 0 ? new List<T>(capacityHint) : new List<T>();
            rows = list;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var item = materializer.Materialize(reader);
                if (list.Count == list.Capacity && list.Count >= InquiryBufferedList<T>.PoolThreshold)
                {
                    var pooled = InquiryBufferedList<T>.Promote(list, item);
                    rows = pooled;
                    var segment = pooled.CurrentSegment;
                    var index = pooled.CurrentIndex;
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if ((uint)index >= (uint)segment.Length)
                        {
                            segment = pooled.AdvanceSegment(index);
                            index = 0;
                        }

                        segment[index++] = materializer.Materialize(reader);
                    }

                    pooled.CommitIndex(index);
                    break;
                }

                list.Add(item);
            }

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected: null);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeExecutedAsync(interceptorCommand, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
            }

            return InquiryBufferedList<T>.Complete(rows);
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            InquiryBufferedList<T>.Release(rows);
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    public Task<T?> QueryGeneratedSingleOrDefaultAsync<T, TArgs, TMaterializer>(
        InquiryGeneratedCommand<TArgs> command,
        TMaterializer materializer,
        CancellationToken cancellationToken = default)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
    {
        command.Validate();
        return QueryKnownSingleGeneratedCore<T, TArgs, TMaterializer>(command.CommandText, command.CommandType, command.Args, command.BindParameters, materializer, cancellationToken);
    }

    private async Task<T?> QueryValidatingSingleGeneratedCore<T, TArgs, TMaterializer>(
        string commandText,
        CommandType commandType,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        TMaterializer materializer,
        CancellationToken cancellationToken)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
    {
        ArgumentNullException.ThrowIfNull(commandText);

        ArgumentNullException.ThrowIfNull(bindParameters);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        InquiryCommand? interceptorCommand = null;

        try
        {
            interceptorCommand = telemetry is null && HasActiveInterceptors ? new InquiryCommand(commandText, commandType) : null;
            dbCommand.CommandText = commandText;
            dbCommand.CommandType = commandType;
            bindParameters(dbCommand, args);
            _connectionFactory.FinalizeCommand(dbCommand);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeInitializedAndExecutingAsync(interceptorCommand, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var reader = await dbCommand.ExecuteReaderAsync(SequentialSingleRowBehavior, cancellationToken).ConfigureAwait(false);
            commandResources.OwnReader(reader);
            materializer = InquiryMaterializerBinding.Bind<T, TMaterializer>(materializer, reader);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (telemetry is not null)
                {
                    telemetry.Complete(in telemetryScope, recordsAffected: null);
                }
                else if (interceptorCommand is not null)
                {
                    await InvokeExecutedAsync(interceptorCommand, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
                }

                return default;
            }

            var result = materializer.Materialize(reader);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("QuerySingleOrDefaultAsync expected zero or one row, but the query returned multiple rows.");
            }

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected: null);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeExecutedAsync(interceptorCommand, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(InquiryCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        var hasCustomInterceptors = telemetry is null && HasActiveInterceptors;

        try
        {
            InitializeCommandSync(dbCommand, command);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeInitializedAndExecutingAsync(command, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var recordsAffected = await InquiryCancellation.AwaitExecutionAsync(dbCommand.ExecuteNonQueryAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeExecutedAsync(command, dbCommand, recordsAffected, cancellationToken).ConfigureAwait(false);
            }

            return recordsAffected;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<int> ExecuteAsync<TArgs>(
        string commandText,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        CancellationToken cancellationToken = default)
        => ExecuteGeneratedCore(commandText, CommandType.Text, args, bindParameters, cancellationToken);

    public Task<int> ExecuteAsync<TArgs>(
        InquiryGeneratedCommand<TArgs> command,
        CancellationToken cancellationToken = default)
    {
        command.Validate();
        return ExecuteGeneratedCore(command.CommandText, command.CommandType, command.Args, command.BindParameters, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<T> ExecuteScalarAsync<T>(InquiryCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        var hasCustomInterceptors = telemetry is null && HasActiveInterceptors;

        try
        {
            InitializeCommandSync(dbCommand, command);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeInitializedAndExecutingAsync(command, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var value = await InquiryCancellation.AwaitExecutionAsync(dbCommand.ExecuteScalarAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

            // Convert before Executed. A conversion failure must report Failed only.
            var result = ScalarConvert.From<T>(value);

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected: null);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeExecutedAsync(command, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            // Some providers (notably ODP.NET) translate their native cancellation error into an
            // OperationCanceledException carrying an internal/default token. Preserve the public
            // Inquiry contract by associating the failure with the caller token that reached ADO.NET.
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (hasCustomInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<T> ExecuteScalarAsync<T, TArgs>(
        string commandText,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        CancellationToken cancellationToken = default)
        => ExecuteScalarGeneratedCore<T, TArgs>(commandText, CommandType.Text, args, bindParameters, cancellationToken);

    public Task<T> ExecuteScalarAsync<T, TArgs>(
        InquiryGeneratedCommand<TArgs> command,
        CancellationToken cancellationToken = default)
    {
        command.Validate();
        return ExecuteScalarGeneratedCore<T, TArgs>(command.CommandText, command.CommandType, command.Args, command.BindParameters, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<T> ExecuteProcedureScalarAsync<T>(InquiryCommand command, string readBackParameterName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (string.IsNullOrWhiteSpace(readBackParameterName))
        {
            throw new ArgumentException("Read-back parameter name cannot be empty.", nameof(readBackParameterName));
        }

        // Normalize the lookup name the same way the binder normalizes the bound parameter's name,
        // so a caller-supplied "Total" still matches the bound "@Total".
        readBackParameterName = InquiryParameterBinder.NormalizeName(readBackParameterName);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);

        try
        {
            InitializeCommandSync(dbCommand, command);
            if (HasInterceptors)
            {
                await InvokeInitializedAndExecutingAsync(command, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            // No Prepare: a procedure call with output parameters runs once; preparing it adds a
            // round trip with no reuse benefit.
            var recordsAffected = await InquiryCancellation.AwaitExecutionAsync(dbCommand.ExecuteNonQueryAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

            // ADO.NET populates output / return-value DbParameters after ExecuteNonQuery; read the
            // named one back and convert it the same way as a scalar result.
            var readBack = ScalarConvert.From<T>(InquiryParameterBinder.FindByLogicalName(dbCommand.Parameters, readBackParameterName).Value);

            if (HasInterceptors)
            {
                await InvokeExecutedAsync(command, dbCommand, recordsAffected, cancellationToken).ConfigureAwait(false);
            }

            return readBack;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (HasInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (HasInterceptors)
            {
                await InvokeFailedAsync(command, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<T> ExecuteProcedureScalarAsync<T, TArgs>(
        InquiryGeneratedCommand<TArgs> command,
        string readBackParameterName,
        CancellationToken cancellationToken = default)
    {
        command.Validate();
        if (string.IsNullOrWhiteSpace(readBackParameterName))
        {
            throw new ArgumentException("Read-back parameter name cannot be empty.", nameof(readBackParameterName));
        }

        readBackParameterName = InquiryParameterBinder.NormalizeName(readBackParameterName);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        InquiryCommand? interceptorCommand = null;
        try
        {
            interceptorCommand = HasActiveInterceptors ? new InquiryCommand(command.CommandText, command.CommandType) : null;
            dbCommand.CommandText = command.CommandText;
            dbCommand.CommandType = command.CommandType;
            command.BindParameters(dbCommand, command.Args);
            _connectionFactory.FinalizeCommand(dbCommand);
            if (interceptorCommand is not null)
            {
                await InvokeInitializedAndExecutingAsync(interceptorCommand, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            var recordsAffected = await InquiryCancellation.AwaitExecutionAsync(dbCommand.ExecuteNonQueryAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            var readBack = ScalarConvert.From<T>(InquiryParameterBinder.FindByLogicalName(dbCommand.Parameters, readBackParameterName).Value);
            if (interceptorCommand is not null)
            {
                await InvokeExecutedAsync(interceptorCommand, dbCommand, recordsAffected, cancellationToken).ConfigureAwait(false);
            }

            return readBack;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<T?> QueryKnownSingleGeneratedCore<T, TArgs, TMaterializer>(
        string commandText,
        CommandType commandType,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        TMaterializer materializer,
        CancellationToken cancellationToken)
        where T : class
        where TMaterializer : struct, IInquiryEntityMaterializer<T>
    {
        ArgumentNullException.ThrowIfNull(commandText);

        ArgumentNullException.ThrowIfNull(bindParameters);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        InquiryCommand? interceptorCommand = null;

        try
        {
            interceptorCommand = telemetry is null && HasActiveInterceptors ? new InquiryCommand(commandText, commandType) : null;
            dbCommand.CommandText = commandText;
            dbCommand.CommandType = commandType;
            bindParameters(dbCommand, args);
            _connectionFactory.FinalizeCommand(dbCommand);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeInitializedAndExecutingAsync(interceptorCommand, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var reader = await dbCommand.ExecuteReaderAsync(
                CommandBehavior.SingleResult | CommandBehavior.SingleRow | CommandBehavior.SequentialAccess,
                cancellationToken).ConfigureAwait(false);
            commandResources.OwnReader(reader);
            materializer = InquiryMaterializerBinding.Bind<T, TMaterializer>(materializer, reader);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (telemetry is not null)
                {
                    telemetry.Complete(in telemetryScope, recordsAffected: null);
                }
                else if (interceptorCommand is not null)
                {
                    await InvokeExecutedAsync(interceptorCommand, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
                }

                return default;
            }

            var result = materializer.Materialize(reader);
            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected: null);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeExecutedAsync(interceptorCommand, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<T> ExecuteScalarGeneratedCore<T, TArgs>(
        string commandText,
        CommandType commandType,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commandText);

        ArgumentNullException.ThrowIfNull(bindParameters);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        InquiryCommand? interceptorCommand = null;

        try
        {
            interceptorCommand = telemetry is null && HasActiveInterceptors ? new InquiryCommand(commandText, commandType) : null;
            dbCommand.CommandText = commandText;
            dbCommand.CommandType = commandType;
            bindParameters(dbCommand, args);
            _connectionFactory.FinalizeCommand(dbCommand);
            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeInitializedAndExecutingAsync(interceptorCommand, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var value = await InquiryCancellation.AwaitExecutionAsync(dbCommand.ExecuteScalarAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

            // Convert before Executed. A conversion failure must report Failed only.
            var result = ScalarConvert.From<T>(value);

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected: null);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeExecutedAsync(interceptorCommand, dbCommand, recordsAffected: null, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<int> ExecuteGeneratedCore<TArgs>(
        string commandText,
        CommandType commandType,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commandText);

        ArgumentNullException.ThrowIfNull(bindParameters);

        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dbCommand = CreateCommandOrDisposeConnection(connection);
        var commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
        var telemetry = ActiveTelemetryOnly;
        InquiryTelemetryInterceptor.TelemetryScope telemetryScope = default;
        InquiryCommand? interceptorCommand = null;

        try
        {
            // Lazy: only allocate the InquiryCommand if custom interceptors are present.
            interceptorCommand = telemetry is null && HasActiveInterceptors ? new InquiryCommand(commandText, commandType) : null;
            dbCommand.CommandText = commandText;
            dbCommand.CommandType = commandType;
            bindParameters(dbCommand, args);
            _connectionFactory.FinalizeCommand(dbCommand);

            if (telemetry is not null)
            {
                telemetryScope = telemetry.Start(dbCommand);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeInitializedAndExecutingAsync(interceptorCommand, dbCommand, cancellationToken).ConfigureAwait(false);
            }

            await MaybePrepareAsync(dbCommand, cancellationToken).ConfigureAwait(false);
            var recordsAffected = await InquiryCancellation.AwaitExecutionAsync(dbCommand.ExecuteNonQueryAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

            if (telemetry is not null)
            {
                telemetry.Complete(in telemetryScope, recordsAffected);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeExecutedAsync(interceptorCommand, dbCommand, recordsAffected, cancellationToken).ConfigureAwait(false);
            }

            return recordsAffected;
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            var normalized = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            commandResources.Capture(normalized);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, normalized);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, normalized, cancellationToken).ConfigureAwait(false);
            }

            throw normalized;
        }
        catch (Exception exception)
        {
            commandResources.Capture(exception);
            if (telemetry is not null)
            {
                telemetry.Fail(in telemetryScope, exception);
            }
            else if (interceptorCommand is not null)
            {
                await InvokeFailedAsync(interceptorCommand, dbCommand, exception, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await commandResources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// When available, bounded chunks execute through <see cref="DbBatch"/>. Otherwise the pipeline
    /// reuses one command and parameter set. The whole operation owns one transaction; active
    /// interceptors retain a per-physical-command lifecycle.
    /// </remarks>
    public Task<int> ExecuteBatchAsync<TItem>(
        string commandText,
        IReadOnlyList<TItem> items,
        Action<InquiryParameterTarget, TItem> bindParameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commandText);

        ArgumentNullException.ThrowIfNull(items);

        ArgumentNullException.ThrowIfNull(bindParameters);

        return ExecuteBatchAsync(new InquiryBatchCommand<TItem>(commandText, bindParameters), items, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> ExecuteBatchAsync<TItem>(
        InquiryBatchCommand<TItem> command,
        IEnumerable<TItem> items,
        CancellationToken cancellationToken = default)
    {
        command.Validate();
        ArgumentNullException.ThrowIfNull(items);

        var executionMode = _batchCalibration?.RowExecutionMode ?? _connectionFactory.BatchExecutionMode;

        using var chunks = new InquiryBatchChunkReader<TItem>(items,
            command.GetEffectiveChunkSize(_maxBatchSize, _maxParametersPerCommand, _batchCalibration), cancellationToken);
        if (!chunks.MoveNext(out var firstChunk))
        {
            return 0;
        }

        DbConnection? connection = null;
        DbTransaction? transaction = null;
        var committed = false;
        Exception? primaryException = null;
        List<Exception>? cleanupExceptions = null;
        Activity? batchActivity = null;
        long batchStartTimestamp = 0;
        string batchDbSystem = "";
        try
        {
            connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            (batchActivity, batchStartTimestamp, batchDbSystem) =
                StartBatchActivity(connection, command.CommandText);
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            var telemetry = ActiveTelemetryOnly;
            Func<IReadOnlyList<TItem>, CancellationToken, Task<int>>? interceptedRows = null;
            Func<IReadOnlyList<TItem>, CancellationToken, Task<int>>? interceptedChunk = null;
            if (telemetry is not null)
            {
                interceptedRows = ExecuteTelemetryRowsAsync;
                interceptedChunk = ExecuteTelemetryWholeChunkAsync;
            }
            else if (HasActiveInterceptors)
            {
                interceptedRows = ExecuteInterceptedChunkAsync;
                interceptedChunk = ExecuteInterceptedWholeChunkAsync;
            }
            var total = await InquiryBatchCommandExecutor.ExecuteAsync(
                connection, transaction, _connectionFactory, executionMode, _defaultCommandTimeoutSeconds,
                _prepareEnabled,
                _autoPrepareConfigured && command.PreferPrepareOnce,
                _maxParametersPerCommand,
                command, chunks, firstChunk, interceptedRows, interceptedChunk, cancellationToken, _batchCalibration).ConfigureAwait(false);
            chunks.Dispose();
            // The commit is race-guarded like the single-command awaits: a driver that lies success
            // for a KILL-interrupted COMMIT would otherwise report a fully-committed batch the server
            // rolled back. Register-first form — the commit is the operation's last provider call, so
            // no downstream token check backstops the start-vs-register window the way the chunk
            // reader does for the executes. One registration per batch; the per-item hot-loop cost
            // argument does not apply here.
            await InquiryCancellation.AwaitEnforcingCallerToken(
                transaction.CommitAsync, cancellationToken).ConfigureAwait(false);
            committed = true;
            RecordBatchCompletion(batchActivity, batchStartTimestamp, batchDbSystem, total);
            batchActivity = null;
            return total;

            async Task<int> ExecuteTelemetryRowsAsync(IReadOnlyList<TItem> chunk, CancellationToken token)
            {
                var dbCommand = CreateCommand(connection);
                var resources = InquiryCommandResources.CreateScope(dbCommand);
                InquiryTelemetryInterceptor.TelemetryScope scope = default;
                try
                {
                    dbCommand.Transaction = transaction;
                    dbCommand.CommandText = command.CommandText;
                    dbCommand.CommandType = command.CommandType;
                    command.BindItem!(new InquiryParameterTarget(dbCommand), chunk[0]);
                    _connectionFactory.FinalizeCommand(dbCommand);

                    scope = telemetry.Start(dbCommand);
                    await MaybePrepareAsync(dbCommand, token).ConfigureAwait(false);
                    var totalAffected = await dbCommand.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    telemetry.Complete(in scope, totalAffected);
                    scope = default;

                    if (chunk.Count > 1)
                    {
                        var reuseState = new InquiryParameterReuseState(dbCommand);
                        var reuseTarget = new InquiryParameterTarget(reuseState);
                        for (var i = 1; i < chunk.Count; i++)
                        {
                            reuseState.BeginItem();
                            command.BindItem(reuseTarget, chunk[i]);
                            reuseState.CompleteItem();
                            _connectionFactory.FinalizeCommand(dbCommand);
                            scope = telemetry.Start(dbCommand);
                            var affected = await dbCommand.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                            telemetry.Complete(in scope, affected);
                            scope = default;
                            totalAffected += affected;
                        }
                    }

                    return totalAffected;
                }
                catch (Exception exception)
                {
                    resources.Capture(exception);
                    telemetry.Fail(in scope, exception);
                    throw;
                }
                finally
                {
                    await resources.DisposeAsync().ConfigureAwait(false);
                }
            }

            async Task<int> ExecuteTelemetryWholeChunkAsync(IReadOnlyList<TItem> chunk, CancellationToken token)
            {
                var commandText = command.GetChunkCommandText(chunk.Count);
                var dbCommand = CreateCommand(connection);
                var resources = InquiryCommandResources.CreateScope(dbCommand);
                InquiryTelemetryInterceptor.TelemetryScope scope = default;
                try
                {
                    dbCommand.Transaction = transaction;
                    dbCommand.CommandText = commandText;
                    dbCommand.CommandType = command.CommandType;
                    _connectionFactory.InitializeBatchChunkCommand(dbCommand, chunk.Count);
                    command.BindChunk!(dbCommand, chunk);
                    _connectionFactory.FinalizeCommand(dbCommand);
                    scope = telemetry.Start(dbCommand);
                    await MaybePrepareAsync(dbCommand, token).ConfigureAwait(false);
                    var affected = await dbCommand.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    telemetry.Complete(in scope, affected);
                    scope = default;
                    return affected;
                }
                catch (Exception exception)
                {
                    resources.Capture(exception);
                    telemetry.Fail(in scope, exception);
                    throw;
                }
                finally
                {
                    await resources.DisposeAsync().ConfigureAwait(false);
                }
            }

            async Task<int> ExecuteInterceptedChunkAsync(IReadOnlyList<TItem> chunk, CancellationToken token)
            {
                var totalAffected = 0;
                var interceptorCommand = new InquiryCommand(command.CommandText!, command.CommandType);
                for (var i = 0; i < chunk.Count; i++)
                {
                    var dbCommand = CreateCommand(connection);
                    var resources = InquiryCommandResources.CreateScope(dbCommand);
                    try
                    {
                        dbCommand.Transaction = transaction;
                        dbCommand.CommandText = command.CommandText;
                        dbCommand.CommandType = command.CommandType;
                        command.BindItem!(new InquiryParameterTarget(dbCommand), chunk[i]);
                        _connectionFactory.FinalizeCommand(dbCommand);
                        await InvokeInitializedAndExecutingAsync(interceptorCommand, dbCommand, token).ConfigureAwait(false);
                        await MaybePrepareAsync(dbCommand, token).ConfigureAwait(false);
                        var affected = await dbCommand.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        await InvokeExecutedAsync(interceptorCommand, dbCommand, affected, token).ConfigureAwait(false);
                        totalAffected += affected;
                    }
                    catch (Exception exception)
                    {
                        resources.Capture(exception);
                        await InvokeFailedAsync(interceptorCommand, dbCommand, exception, token).ConfigureAwait(false);
                        throw;
                    }
                    finally
                    {
                        await resources.DisposeAsync().ConfigureAwait(false);
                    }
                }

                return totalAffected;
            }

            async Task<int> ExecuteInterceptedWholeChunkAsync(IReadOnlyList<TItem> chunk, CancellationToken token)
            {
                var commandText = command.GetChunkCommandText(chunk.Count);
                var dbCommand = CreateCommand(connection);
                var resources = InquiryCommandResources.CreateScope(dbCommand);
                InquiryCommand? interceptorCommand = null;
                try
                {
                    interceptorCommand = new InquiryCommand(commandText, command.CommandType);
                    dbCommand.Transaction = transaction;
                    dbCommand.CommandText = commandText;
                    dbCommand.CommandType = command.CommandType;
                    _connectionFactory.InitializeBatchChunkCommand(dbCommand, chunk.Count);
                    command.BindChunk!(dbCommand, chunk);
                    _connectionFactory.FinalizeCommand(dbCommand);
                    await InvokeInitializedAndExecutingAsync(interceptorCommand, dbCommand, token).ConfigureAwait(false);
                    await MaybePrepareAsync(dbCommand, token).ConfigureAwait(false);
                    var affected = await dbCommand.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    await InvokeExecutedAsync(interceptorCommand, dbCommand, affected, token).ConfigureAwait(false);
                    return affected;
                }
                catch (Exception exception)
                {
                    resources.Capture(exception);
                    if (interceptorCommand is not null)
                    {
                        await InvokeFailedAsync(interceptorCommand, dbCommand, exception, token).ConfigureAwait(false);
                    }

                    throw;
                }
                finally
                {
                    await resources.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException exception)
            when (InquiryCancellation.RequiresCallerToken(exception, cancellationToken))
        {
            primaryException = InquiryCancellation.AssociateWithCallerToken(exception, cancellationToken);
            RecordBatchFailure(batchActivity, batchStartTimestamp, batchDbSystem, primaryException);
            batchActivity = null;
            throw primaryException;
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException && !committed && cancellationToken.IsCancellationRequested)
        {
            // The batch analog of the single-command native-error arm: a chunk's driver failure that
            // surfaced after the caller cancelled (SqlClient's attention-cancel SqlException) owes the
            // caller an OCE with their token. The lying-SUCCESS face needs no counterpart here — every
            // chunk execute is followed by the chunk reader's MoveNext token check, and the commit is
            // race-guarded above, so a post-cancel success can never complete the batch. The !committed
            // gate keeps a POST-commit failure (a throwing telemetry listener in RecordBatchCompletion)
            // from re-labelling durably committed work as cancelled.
            primaryException = InquiryCancellation.NormalizeNativeError(exception, cancellationToken);
            RecordBatchFailure(batchActivity, batchStartTimestamp, batchDbSystem, primaryException);
            batchActivity = null;
            throw primaryException;
        }
        catch (Exception exception)
        {
            primaryException = exception;
            RecordBatchFailure(batchActivity, batchStartTimestamp, batchDbSystem, exception);
            batchActivity = null;
            throw;
        }
        finally
        {
            batchActivity?.Dispose();
            try
            { chunks.Dispose(); }
            catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }
            try
            {
                if (transaction is not null && !committed && primaryException is not null)
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                // This rollback is best effort. A driver rejects it after a failed commit or on a lost
                // connection, and that error must not turn the primary failure into an aggregate.
                // Disposal below still releases the transaction.
            }
            try
            {
                if (transaction is not null)
                {
                    await transaction.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }
            try
            {
                if (connection is not null)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }
            if (primaryException is not null)
            {
                InquiryCleanup.ThrowIfCleanupFailed(primaryException, cleanupExceptions);
            }
            else
            {
                InquiryCleanup.ThrowIfAny(cleanupExceptions);
            }
        }
    }

    // ---- Synchronous setup + interceptor slow paths --------------------------------------

    internal void InitializeCommandSync(DbCommand dbCommand, InquiryCommand command)
    {
        dbCommand.CommandText = command.CommandText;
        if (command.CommandType is not null)
        {
            dbCommand.CommandType = command.CommandType.Value;
        }

        if (command.CommandTimeout is not null)
        {
            dbCommand.CommandTimeout = command.CommandTimeout.Value;
        }

        InquiryParameterBinder.Bind(dbCommand, command.ParametersArray);
        command.DbCommandBinder?.Invoke(dbCommand);
        _connectionFactory.FinalizeCommand(dbCommand);
    }

    internal async ValueTask InvokeInitializedAndExecutingAsync(InquiryCommand command, DbCommand dbCommand, CancellationToken cancellationToken)
    {
        var context = new InquiryCommandContext(command, dbCommand);
        var interceptors = _interceptors;
        for (var i = 0; i < interceptors.Length; i++)
        {
            var interceptor = interceptors[i];
            if (interceptor is IInquiryInterceptorActivation { IsActive: false })
            {
                continue;
            }

            await interceptor.CommandInitializedAsync(context, cancellationToken).ConfigureAwait(false);
        }

        for (var i = 0; i < interceptors.Length; i++)
        {
            var interceptor = interceptors[i];
            if (interceptor is IInquiryInterceptorActivation { IsActive: false })
            {
                continue;
            }

            await interceptor.CommandExecutingAsync(context, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask InvokeExecutedAsync(InquiryCommand command, DbCommand dbCommand, int? recordsAffected, CancellationToken cancellationToken)
    {
        var context = new InquiryCommandExecutedContext(command, dbCommand, recordsAffected);
        var interceptors = _interceptors;
        for (var i = 0; i < interceptors.Length; i++)
        {
            await interceptors[i].CommandExecutedAsync(context, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask InvokeFailedAsync(InquiryCommand command, DbCommand dbCommand, Exception exception, CancellationToken cancellationToken)
    {
        var context = new InquiryCommandFailedContext(command, dbCommand, exception);
        var interceptors = _interceptors;
        for (var i = 0; i < interceptors.Length; i++)
        {
            await interceptors[i].CommandFailedAsync(context, cancellationToken).ConfigureAwait(false);
        }
    }
}
