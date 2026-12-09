using System.Data;
using System.Data.Common;
using Inquiry.Commands;
using Inquiry.Diagnostics;
using Inquiry.Materialization;

namespace Inquiry.Pipeline;

/// <summary>
/// Hand-written single-allocation <see cref="IAsyncEnumerable{T}"/> / <see cref="IAsyncEnumerator{T}"/>
/// implementations for <see cref="InquiryRequestPipeline"/> streaming queries.
/// </summary>
/// <remarks>
/// Compiler-generated <c>async IAsyncEnumerable&lt;T&gt;</c> state machines reset and signal a
/// <see cref="System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore{TResult}"/> on every
/// <c>yield return</c>. When <see cref="DbDataReader.ReadAsync(CancellationToken)"/> completes
/// synchronously (SQLite always, and networked drivers for buffered rows), these enumerators return
/// <c>new ValueTask&lt;bool&gt;(true)</c> directly with zero per-row state-machine/barrier overhead.
/// </remarks>
internal sealed class InquiryClassQueryStream<T> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    where T : class
{
    private readonly InquiryRequestPipeline _pipeline;
    private readonly InquiryCommand _command;
    private readonly IInquiryEntityMaterializer<T> _initialMaterializer;
    private readonly CancellationToken _methodToken;

    private int _state; // 0 = created, 1 = enumerated/unstarted, 2 = reading, 3 = finished
    private IInquiryEntityMaterializer<T> _materializer;
    private CancellationToken _effectiveToken;
    private CancellationTokenSource? _linkedCts;
    private DbCommand? _dbCommand;
    private DbDataReader? _reader;
    private InquiryCommandResources.CommandResourceScope _commandResources;
    private InquiryTelemetryInterceptor? _telemetry;
    private InquiryTelemetryInterceptor.TelemetryScope _telemetryScope;
    private bool _hasCustomInterceptors;
    private bool _hasScope;
    private T _current = default!;

    internal InquiryClassQueryStream(
        InquiryRequestPipeline pipeline,
        InquiryCommand command,
        IInquiryEntityMaterializer<T> materializer,
        CancellationToken cancellationToken)
    {
        _pipeline = pipeline;
        _command = command;
        _initialMaterializer = materializer;
        _materializer = materializer;
        _methodToken = cancellationToken;
    }

    public T Current => _current;

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var enumerator = Interlocked.CompareExchange(ref _state, 1, 0) == 0
            ? this
            : new InquiryClassQueryStream<T>(_pipeline, _command, _initialMaterializer, _methodToken) { _state = 1 };

        enumerator.BindToken(cancellationToken);
        return enumerator;
    }

    private void BindToken(CancellationToken enumeratorToken)
    {
        if (!enumeratorToken.CanBeCanceled || enumeratorToken == _methodToken)
        {
            _effectiveToken = _methodToken;
        }
        else if (!_methodToken.CanBeCanceled)
        {
            _effectiveToken = enumeratorToken;
        }
        else
        {
            _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_methodToken, enumeratorToken);
            _effectiveToken = _linkedCts.Token;
        }
    }

    public ValueTask<bool> MoveNextAsync()
    {
        var reader = _reader;
        if (reader is not null)
        {
            Task<bool> readTask;
            try
            {
                readTask = reader.ReadAsync(_effectiveToken);
                if (readTask.IsCompletedSuccessfully)
                {
                    if (readTask.Result)
                    {
                        _current = _materializer.Materialize(reader);
                        return new ValueTask<bool>(true);
                    }

                    return CompleteAfterLastRowAsync();
                }
            }
            catch (Exception exception)
            {
                return HandleRowFailureAsync(exception);
            }

            return AwaitReadAndMaterializeAsync(readTask);
        }

        if (_state == 3)
        {
            return new ValueTask<bool>(false);
        }

        return StartAndReadFirstAsync();
    }

    private async ValueTask<bool> StartAndReadFirstAsync()
    {
        try
        {
            ArgumentNullException.ThrowIfNull(_command);
            ArgumentNullException.ThrowIfNull(_initialMaterializer);

            var readBehavior = InquiryRequestPipeline.GetClassReadBehavior(_initialMaterializer);
            var connection = await _pipeline.OpenConnectionAsync(_effectiveToken).ConfigureAwait(false);
            var dbCommand = _pipeline.CreateCommandOrDisposeConnection(connection);
            _dbCommand = dbCommand;
            _commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
            _hasScope = true;

            try
            {
                _pipeline.InitializeCommandSync(dbCommand, _command);
                _telemetry = _pipeline.ActiveTelemetryOnly;
                _hasCustomInterceptors = _telemetry is null && _pipeline.HasActiveInterceptors;
                if (_telemetry is not null)
                {
                    _telemetryScope = _telemetry.Start(dbCommand);
                }
            }
            catch (Exception exception)
            {
                _commandResources.Capture(exception);
                throw;
            }

            if (_hasCustomInterceptors)
            {
                try
                {
                    await _pipeline.InvokeInitializedAndExecutingAsync(_command, dbCommand, _effectiveToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    await FailAndThrowAsync(exception).ConfigureAwait(false);
                }
            }

            try
            {
                await _pipeline.MaybePrepareAsync(dbCommand, _effectiveToken).ConfigureAwait(false);
                var reader = await dbCommand.ExecuteReaderAsync(readBehavior, _effectiveToken).ConfigureAwait(false);
                _commandResources.OwnReader(reader);
                _materializer = InquiryMaterializerBinding.Bind(_initialMaterializer, reader);
                _reader = reader;
                _state = 2;
            }
            catch (Exception exception)
            {
                await FailAndThrowAsync(exception).ConfigureAwait(false);
            }
        }
        catch
        {
            await DisposeResourcesAsync().ConfigureAwait(false);
            throw;
        }

        return await MoveNextAsync().ConfigureAwait(false);
    }

    private async ValueTask<bool> AwaitReadAndMaterializeAsync(Task<bool> readTask)
    {
        bool hasRow;
        try
        {
            hasRow = await readTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return await HandleRowFailureAsync(exception).ConfigureAwait(false);
        }

        if (!hasRow)
        {
            return await CompleteAfterLastRowAsync().ConfigureAwait(false);
        }

        try
        {
            _current = _materializer.Materialize(_reader!);
            return true;
        }
        catch (Exception exception)
        {
            return await HandleRowFailureAsync(exception).ConfigureAwait(false);
        }
    }

    private ValueTask<bool> CompleteAfterLastRowAsync()
    {
        if (_telemetry is not null)
        {
            _telemetry.Complete(in _telemetryScope, recordsAffected: null);
            _telemetryScope = default;
            var disposeTask = DisposeResourcesAsync();
            return disposeTask.IsCompletedSuccessfully
                ? new ValueTask<bool>(false)
                : AwaitDisposeReturnFalseAsync(disposeTask);
        }

        if (!_hasCustomInterceptors)
        {
            var disposeTask = DisposeResourcesAsync();
            return disposeTask.IsCompletedSuccessfully
                ? new ValueTask<bool>(false)
                : AwaitDisposeReturnFalseAsync(disposeTask);
        }

        return CompleteWithInterceptorsAsync();
    }

    private static async ValueTask<bool> AwaitDisposeReturnFalseAsync(ValueTask disposeTask)
    {
        await disposeTask.ConfigureAwait(false);
        return false;
    }

    private async ValueTask<bool> CompleteWithInterceptorsAsync()
    {
        try
        {
            await _pipeline.InvokeExecutedAsync(_command, _dbCommand!, recordsAffected: null, _effectiveToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await FailAndThrowWithDisposeAsync(exception).ConfigureAwait(false);
        }

        await DisposeResourcesAsync().ConfigureAwait(false);
        return false;
    }

    private async ValueTask<bool> HandleRowFailureAsync(Exception exception)
    {
        await FailAndThrowWithDisposeAsync(exception).ConfigureAwait(false);
        return false;
    }

    private async ValueTask FailAndThrowAsync(Exception exception)
    {
        _commandResources.Capture(exception);
        if (_telemetry is not null)
        {
            _telemetry.Fail(in _telemetryScope, exception);
            _telemetryScope = default;
        }
        else if (_hasCustomInterceptors)
        {
            await _pipeline.InvokeFailedAsync(_command, _dbCommand!, exception, _effectiveToken).ConfigureAwait(false);
        }

        InquiryCancellation.ThrowIfRequiresCallerToken(exception, _effectiveToken);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
    }

    private async ValueTask FailAndThrowWithDisposeAsync(Exception exception)
    {
        try
        {
            await FailAndThrowAsync(exception).ConfigureAwait(false);
        }
        finally
        {
            await DisposeResourcesAsync().ConfigureAwait(false);
        }
    }

    private ValueTask DisposeResourcesAsync()
    {
        _state = 3;
        _reader = null;
        _linkedCts?.Dispose();
        _linkedCts = null;
        if (!_hasScope)
        {
            return default;
        }

        _hasScope = false;
        return _commandResources.DisposeAsync();
    }

    public ValueTask DisposeAsync() => DisposeResourcesAsync();
}

internal sealed class InquiryStructQueryStream<T, TMaterializer> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    where T : class
    where TMaterializer : struct, IInquiryEntityMaterializer<T>
{
    private readonly InquiryRequestPipeline _pipeline;
    private readonly InquiryCommand _command;
    private readonly TMaterializer _initialMaterializer;
    private readonly CancellationToken _methodToken;

    private int _state;
    private TMaterializer _materializer;
    private CancellationToken _effectiveToken;
    private CancellationTokenSource? _linkedCts;
    private DbCommand? _dbCommand;
    private DbDataReader? _reader;
    private InquiryCommandResources.CommandResourceScope _commandResources;
    private InquiryTelemetryInterceptor? _telemetry;
    private InquiryTelemetryInterceptor.TelemetryScope _telemetryScope;
    private bool _hasCustomInterceptors;
    private bool _hasScope;
    private T _current = default!;

    internal InquiryStructQueryStream(
        InquiryRequestPipeline pipeline,
        InquiryCommand command,
        TMaterializer materializer,
        CancellationToken cancellationToken)
    {
        _pipeline = pipeline;
        _command = command;
        _initialMaterializer = materializer;
        _materializer = materializer;
        _methodToken = cancellationToken;
    }

    public T Current => _current;

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var enumerator = Interlocked.CompareExchange(ref _state, 1, 0) == 0
            ? this
            : new InquiryStructQueryStream<T, TMaterializer>(_pipeline, _command, _initialMaterializer, _methodToken) { _state = 1 };

        enumerator.BindToken(cancellationToken);
        return enumerator;
    }

    private void BindToken(CancellationToken enumeratorToken)
    {
        if (!enumeratorToken.CanBeCanceled || enumeratorToken == _methodToken)
        {
            _effectiveToken = _methodToken;
        }
        else if (!_methodToken.CanBeCanceled)
        {
            _effectiveToken = enumeratorToken;
        }
        else
        {
            _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_methodToken, enumeratorToken);
            _effectiveToken = _linkedCts.Token;
        }
    }

    public ValueTask<bool> MoveNextAsync()
    {
        var reader = _reader;
        if (reader is not null)
        {
            Task<bool> readTask;
            try
            {
                readTask = reader.ReadAsync(_effectiveToken);
                if (readTask.IsCompletedSuccessfully)
                {
                    if (readTask.Result)
                    {
                        _current = _materializer.Materialize(reader);
                        return new ValueTask<bool>(true);
                    }

                    return CompleteAfterLastRowAsync();
                }
            }
            catch (Exception exception)
            {
                return HandleRowFailureAsync(exception);
            }

            return AwaitReadAndMaterializeAsync(readTask);
        }

        if (_state == 3)
        {
            return new ValueTask<bool>(false);
        }

        return StartAndReadFirstAsync();
    }

    private async ValueTask<bool> StartAndReadFirstAsync()
    {
        try
        {
            ArgumentNullException.ThrowIfNull(_command);

            var connection = await _pipeline.OpenConnectionAsync(_effectiveToken).ConfigureAwait(false);
            var dbCommand = _pipeline.CreateCommandOrDisposeConnection(connection);
            _dbCommand = dbCommand;
            _commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
            _hasScope = true;

            try
            {
                _pipeline.InitializeCommandSync(dbCommand, _command);
                _telemetry = _pipeline.ActiveTelemetryOnly;
                _hasCustomInterceptors = _telemetry is null && _pipeline.HasActiveInterceptors;
                if (_telemetry is not null)
                {
                    _telemetryScope = _telemetry.Start(dbCommand);
                }
            }
            catch (Exception exception)
            {
                _commandResources.Capture(exception);
                throw;
            }

            if (_hasCustomInterceptors)
            {
                try
                {
                    await _pipeline.InvokeInitializedAndExecutingAsync(_command, dbCommand, _effectiveToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    await FailAndThrowAsync(exception).ConfigureAwait(false);
                }
            }

            try
            {
                await _pipeline.MaybePrepareAsync(dbCommand, _effectiveToken).ConfigureAwait(false);
                var reader = await dbCommand.ExecuteReaderAsync(InquiryRequestPipeline.SequentialReadBehavior, _effectiveToken).ConfigureAwait(false);
                _commandResources.OwnReader(reader);
                _materializer = InquiryMaterializerBinding.Bind<T, TMaterializer>(_initialMaterializer, reader);
                _reader = reader;
                _state = 2;
            }
            catch (Exception exception)
            {
                await FailAndThrowAsync(exception).ConfigureAwait(false);
            }
        }
        catch
        {
            await DisposeResourcesAsync().ConfigureAwait(false);
            throw;
        }

        return await MoveNextAsync().ConfigureAwait(false);
    }

    private async ValueTask<bool> AwaitReadAndMaterializeAsync(Task<bool> readTask)
    {
        bool hasRow;
        try
        {
            hasRow = await readTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return await HandleRowFailureAsync(exception).ConfigureAwait(false);
        }

        if (!hasRow)
        {
            return await CompleteAfterLastRowAsync().ConfigureAwait(false);
        }

        try
        {
            _current = _materializer.Materialize(_reader!);
            return true;
        }
        catch (Exception exception)
        {
            return await HandleRowFailureAsync(exception).ConfigureAwait(false);
        }
    }

    private ValueTask<bool> CompleteAfterLastRowAsync()
    {
        if (_telemetry is not null)
        {
            _telemetry.Complete(in _telemetryScope, recordsAffected: null);
            _telemetryScope = default;
            var disposeTask = DisposeResourcesAsync();
            return disposeTask.IsCompletedSuccessfully
                ? new ValueTask<bool>(false)
                : AwaitDisposeReturnFalseAsync(disposeTask);
        }

        if (!_hasCustomInterceptors)
        {
            var disposeTask = DisposeResourcesAsync();
            return disposeTask.IsCompletedSuccessfully
                ? new ValueTask<bool>(false)
                : AwaitDisposeReturnFalseAsync(disposeTask);
        }

        return CompleteWithInterceptorsAsync();
    }

    private static async ValueTask<bool> AwaitDisposeReturnFalseAsync(ValueTask disposeTask)
    {
        await disposeTask.ConfigureAwait(false);
        return false;
    }

    private async ValueTask<bool> CompleteWithInterceptorsAsync()
    {
        try
        {
            await _pipeline.InvokeExecutedAsync(_command, _dbCommand!, recordsAffected: null, _effectiveToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await FailAndThrowWithDisposeAsync(exception).ConfigureAwait(false);
        }

        await DisposeResourcesAsync().ConfigureAwait(false);
        return false;
    }

    private async ValueTask<bool> HandleRowFailureAsync(Exception exception)
    {
        await FailAndThrowWithDisposeAsync(exception).ConfigureAwait(false);
        return false;
    }

    private async ValueTask FailAndThrowAsync(Exception exception)
    {
        _commandResources.Capture(exception);
        if (_telemetry is not null)
        {
            _telemetry.Fail(in _telemetryScope, exception);
            _telemetryScope = default;
        }
        else if (_hasCustomInterceptors)
        {
            await _pipeline.InvokeFailedAsync(_command, _dbCommand!, exception, _effectiveToken).ConfigureAwait(false);
        }

        InquiryCancellation.ThrowIfRequiresCallerToken(exception, _effectiveToken);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
    }

    private async ValueTask FailAndThrowWithDisposeAsync(Exception exception)
    {
        try
        {
            await FailAndThrowAsync(exception).ConfigureAwait(false);
        }
        finally
        {
            await DisposeResourcesAsync().ConfigureAwait(false);
        }
    }

    private ValueTask DisposeResourcesAsync()
    {
        _state = 3;
        _reader = null;
        _linkedCts?.Dispose();
        _linkedCts = null;
        if (!_hasScope)
        {
            return default;
        }

        _hasScope = false;
        return _commandResources.DisposeAsync();
    }

    public ValueTask DisposeAsync() => DisposeResourcesAsync();
}

internal sealed class InquiryGeneratedQueryStream<T, TArgs, TMaterializer> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    where T : class
    where TMaterializer : struct, IInquiryEntityMaterializer<T>
{
    private readonly InquiryRequestPipeline _pipeline;
    private readonly string _commandText;
    private readonly CommandType _commandType;
    private readonly TArgs _args;
    private readonly Action<DbCommand, TArgs> _bindParameters;
    private readonly TMaterializer _initialMaterializer;
    private readonly CancellationToken _methodToken;

    private int _state;
    private TMaterializer _materializer;
    private CancellationToken _effectiveToken;
    private CancellationTokenSource? _linkedCts;
    private DbCommand? _dbCommand;
    private DbDataReader? _reader;
    private InquiryCommand? _interceptorCommand;
    private InquiryTelemetryInterceptor? _telemetry;
    private InquiryTelemetryInterceptor.TelemetryScope _telemetryScope;
    private InquiryCommandResources.CommandResourceScope _commandResources;
    private bool _hasScope;
    private T _current = default!;

    internal InquiryGeneratedQueryStream(
        InquiryRequestPipeline pipeline,
        string commandText,
        CommandType commandType,
        TArgs args,
        Action<DbCommand, TArgs> bindParameters,
        TMaterializer materializer,
        CancellationToken cancellationToken)
    {
        _pipeline = pipeline;
        _commandText = commandText;
        _commandType = commandType;
        _args = args;
        _bindParameters = bindParameters;
        _initialMaterializer = materializer;
        _materializer = materializer;
        _methodToken = cancellationToken;
    }

    public T Current => _current;

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var enumerator = Interlocked.CompareExchange(ref _state, 1, 0) == 0
            ? this
            : new InquiryGeneratedQueryStream<T, TArgs, TMaterializer>(
                _pipeline, _commandText, _commandType, _args, _bindParameters, _initialMaterializer, _methodToken)
            { _state = 1 };

        enumerator.BindToken(cancellationToken);
        return enumerator;
    }

    private void BindToken(CancellationToken enumeratorToken)
    {
        if (!enumeratorToken.CanBeCanceled || enumeratorToken == _methodToken)
        {
            _effectiveToken = _methodToken;
        }
        else if (!_methodToken.CanBeCanceled)
        {
            _effectiveToken = enumeratorToken;
        }
        else
        {
            _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_methodToken, enumeratorToken);
            _effectiveToken = _linkedCts.Token;
        }
    }

    public ValueTask<bool> MoveNextAsync()
    {
        var reader = _reader;
        if (reader is not null)
        {
            Task<bool> readTask;
            try
            {
                readTask = reader.ReadAsync(_effectiveToken);
                if (readTask.IsCompletedSuccessfully)
                {
                    if (readTask.Result)
                    {
                        _current = _materializer.Materialize(reader);
                        return new ValueTask<bool>(true);
                    }

                    return CompleteAfterLastRowAsync();
                }
            }
            catch (Exception exception)
            {
                return HandleRowFailureAsync(exception);
            }

            return AwaitReadAndMaterializeAsync(readTask);
        }

        if (_state == 3)
        {
            return new ValueTask<bool>(false);
        }

        return StartAndReadFirstAsync();
    }

    private async ValueTask<bool> StartAndReadFirstAsync()
    {
        try
        {
            ArgumentNullException.ThrowIfNull(_commandText);
            ArgumentNullException.ThrowIfNull(_bindParameters);

            var connection = await _pipeline.OpenConnectionAsync(_effectiveToken).ConfigureAwait(false);
            var dbCommand = _pipeline.CreateCommandOrDisposeConnection(connection);
            _dbCommand = dbCommand;
            _commandResources = InquiryCommandResources.CreateScope(dbCommand, connection);
            _hasScope = true;

            try
            {
                _telemetry = _pipeline.ActiveTelemetryOnly;
                _interceptorCommand = _telemetry is null && _pipeline.HasActiveInterceptors
                    ? new InquiryCommand(_commandText, _commandType)
                    : null;
                dbCommand.CommandText = _commandText;
                dbCommand.CommandType = _commandType;
                _bindParameters(dbCommand, _args);
                _pipeline.FinalizeCommand(dbCommand);
                if (_telemetry is not null)
                {
                    _telemetryScope = _telemetry.Start(dbCommand);
                }
            }
            catch (Exception exception)
            {
                _commandResources.Capture(exception);
                InquiryCancellation.ThrowIfRequiresCallerToken(exception, _effectiveToken);
                throw;
            }

            if (_interceptorCommand is not null)
            {
                try
                {
                    await _pipeline.InvokeInitializedAndExecutingAsync(_interceptorCommand, dbCommand, _effectiveToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    await FailAndThrowAsync(exception).ConfigureAwait(false);
                }
            }

            try
            {
                await _pipeline.MaybePrepareAsync(dbCommand, _effectiveToken).ConfigureAwait(false);
                var reader = await dbCommand.ExecuteReaderAsync(InquiryRequestPipeline.SequentialReadBehavior, _effectiveToken).ConfigureAwait(false);
                _commandResources.OwnReader(reader);
                _materializer = InquiryMaterializerBinding.Bind<T, TMaterializer>(_initialMaterializer, reader);
                _reader = reader;
                _state = 2;
            }
            catch (Exception exception)
            {
                await FailAndThrowAsync(exception).ConfigureAwait(false);
            }
        }
        catch
        {
            await DisposeResourcesAsync().ConfigureAwait(false);
            throw;
        }

        return await MoveNextAsync().ConfigureAwait(false);
    }

    private async ValueTask<bool> AwaitReadAndMaterializeAsync(Task<bool> readTask)
    {
        bool hasRow;
        try
        {
            hasRow = await readTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return await HandleRowFailureAsync(exception).ConfigureAwait(false);
        }

        if (!hasRow)
        {
            return await CompleteAfterLastRowAsync().ConfigureAwait(false);
        }

        try
        {
            _current = _materializer.Materialize(_reader!);
            return true;
        }
        catch (Exception exception)
        {
            return await HandleRowFailureAsync(exception).ConfigureAwait(false);
        }
    }

    private ValueTask<bool> CompleteAfterLastRowAsync()
    {
        if (_telemetry is not null)
        {
            _telemetry.Complete(in _telemetryScope, recordsAffected: null);
            _telemetryScope = default;
            var disposeTask = DisposeResourcesAsync();
            return disposeTask.IsCompletedSuccessfully
                ? new ValueTask<bool>(false)
                : AwaitDisposeReturnFalseAsync(disposeTask);
        }

        if (_interceptorCommand is null)
        {
            var disposeTask = DisposeResourcesAsync();
            return disposeTask.IsCompletedSuccessfully
                ? new ValueTask<bool>(false)
                : AwaitDisposeReturnFalseAsync(disposeTask);
        }

        return CompleteWithInterceptorsAsync();
    }

    private static async ValueTask<bool> AwaitDisposeReturnFalseAsync(ValueTask disposeTask)
    {
        await disposeTask.ConfigureAwait(false);
        return false;
    }

    private async ValueTask<bool> CompleteWithInterceptorsAsync()
    {
        try
        {
            await _pipeline.InvokeExecutedAsync(_interceptorCommand!, _dbCommand!, recordsAffected: null, _effectiveToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await FailAndThrowWithDisposeAsync(exception).ConfigureAwait(false);
        }

        await DisposeResourcesAsync().ConfigureAwait(false);
        return false;
    }

    private async ValueTask<bool> HandleRowFailureAsync(Exception exception)
    {
        await FailAndThrowWithDisposeAsync(exception).ConfigureAwait(false);
        return false;
    }

    private async ValueTask FailAndThrowAsync(Exception exception)
    {
        _commandResources.Capture(exception);
        if (_telemetry is not null)
        {
            _telemetry.Fail(in _telemetryScope, exception);
            _telemetryScope = default;
        }
        else if (_interceptorCommand is not null)
        {
            await _pipeline.InvokeFailedAsync(_interceptorCommand, _dbCommand!, exception, _effectiveToken).ConfigureAwait(false);
        }

        InquiryCancellation.ThrowIfRequiresCallerToken(exception, _effectiveToken);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
    }

    private async ValueTask FailAndThrowWithDisposeAsync(Exception exception)
    {
        try
        {
            await FailAndThrowAsync(exception).ConfigureAwait(false);
        }
        finally
        {
            await DisposeResourcesAsync().ConfigureAwait(false);
        }
    }

    private ValueTask DisposeResourcesAsync()
    {
        _state = 3;
        _reader = null;
        _linkedCts?.Dispose();
        _linkedCts = null;
        if (!_hasScope)
        {
            return default;
        }

        _hasScope = false;
        return _commandResources.DisposeAsync();
    }

    public ValueTask DisposeAsync() => DisposeResourcesAsync();
}
