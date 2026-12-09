using System.ComponentModel;
using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Inquiry.Commands;

/// <summary>Generated-support lifetime scope for resources retained by command parameter binders.</summary>
/// <remarks>
/// Built-in Inquiry pipelines call <see cref="Dispose(DbCommand)"/> in their command cleanup paths.
/// Custom pipelines and direct binder callers must do the same before disposing the command. If both
/// execution and cleanup fail, preserve the execution exception as the first inner exception of an
/// <see cref="AggregateException"/> and append cleanup failures in disposal order.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class InquiryCommandResources
{
    private const int ResourceSignalMask = 1023;
    private static readonly ConditionalWeakTable<DbCommand, ResourceSet> _resources = new();
    private static readonly Lock _resourceSignalGate = new();
    private static readonly WeakReference<DbCommand>[]?[] _resourceSignals = new WeakReference<DbCommand>[ResourceSignalMask + 1][];
    private static int _activeResourceCount;

    internal static void Register(DbCommand command, IInquiryExecutionResource resource)
        => _resources.GetValue(command, static key => new ResourceSet(key)).Add(resource);

    internal static void Unregister(DbCommand command, IInquiryExecutionResource resource)
    {
        if (_resources.TryGetValue(command, out var set))
        {
            set.Remove(resource);
        }
    }

    internal static CommandResourceScope CreateScope(DbCommand command, DbConnection? ownedConnection = null)
    {
        ArgumentNullException.ThrowIfNull(command);

        return new CommandResourceScope(command, ownedConnection);
    }

    /// <summary>Disposes and detaches all binder-owned resources registered for a command.</summary>
    /// <remarks>
    /// This method is idempotent after resources have been detached. It may throw a resource's disposal
    /// exception or an <see cref="AggregateException"/> when multiple resources fail to dispose.
    /// </remarks>
    public static void Dispose(DbCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!HasResourceSignal(command))
        {
            return;
        }

        if (!_resources.TryGetValue(command, out var set))
        {
            return;
        }

        _resources.Remove(command);
        set.Dispose();
    }

    internal static bool HasResourceSignal(DbCommand command)
    {
        if (Volatile.Read(ref _activeResourceCount) == 0)
        {
            return false;
        }

        var signals = Volatile.Read(ref _resourceSignals[GetSignalIndex(command)]);
        if (signals is null)
        {
            return false;
        }

        foreach (var signal in signals)
        {
            if (signal.TryGetTarget(out var target) && ReferenceEquals(target, command))
            {
                return true;
            }
        }
        return false;
    }

    private static int GetSignalIndex(DbCommand command)
        => RuntimeHelpers.GetHashCode(command) & ResourceSignalMask;

    /// <summary>
    /// Releases one execution's resources without allocating a per-command owner on the success path.
    /// The primary exception is not rethrown here unless cleanup also fails; the caller's active throw
    /// retains its original stack. Cleanup failures are appended after the primary in execution order.
    /// </summary>
    internal static ValueTask DisposeExecutionAsync(
        DbCommand command,
        DbDataReader? reader,
        DbConnection? ownedConnection,
        Exception? primaryException)
    {
        List<Exception>? cleanupExceptions = null;
        if (reader is not null)
        {
            try
            {
                var readerDispose = reader.DisposeAsync();
                if (!readerDispose.IsCompletedSuccessfully)
                {
                    return DisposeExecutionAfterReaderAsync(readerDispose, command, ownedConnection, primaryException, cleanupExceptions);
                }

                readerDispose.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception);
            }
        }

        try
        { Dispose(command); }
        catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }

        try
        {
            var commandDispose = command.DisposeAsync();
            if (!commandDispose.IsCompletedSuccessfully)
            {
                return DisposeExecutionAfterCommandAsync(commandDispose, ownedConnection, primaryException, cleanupExceptions);
            }

            commandDispose.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception);
        }

        if (ownedConnection is not null)
        {
            try
            {
                var connectionDispose = ownedConnection.DisposeAsync();
                if (!connectionDispose.IsCompletedSuccessfully)
                {
                    return DisposeExecutionAfterConnectionAsync(connectionDispose, primaryException, cleanupExceptions);
                }

                connectionDispose.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception);
            }
        }

        ThrowCleanupIfNeeded(primaryException, cleanupExceptions);
        return default;
    }

    private static async ValueTask DisposeExecutionAfterReaderAsync(
        ValueTask readerDispose,
        DbCommand command,
        DbConnection? ownedConnection,
        Exception? primaryException,
        List<Exception>? cleanupExceptions)
    {
        try
        { await readerDispose.ConfigureAwait(false); }
        catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }

        try
        { Dispose(command); }
        catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }

        try
        { await command.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }

        try
        {
            if (ownedConnection is not null)
            {
                await ownedConnection.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }

        ThrowCleanupIfNeeded(primaryException, cleanupExceptions);
    }

    private static async ValueTask DisposeExecutionAfterCommandAsync(
        ValueTask commandDispose,
        DbConnection? ownedConnection,
        Exception? primaryException,
        List<Exception>? cleanupExceptions)
    {
        try
        { await commandDispose.ConfigureAwait(false); }
        catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }

        try
        {
            if (ownedConnection is not null)
            {
                await ownedConnection.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }

        ThrowCleanupIfNeeded(primaryException, cleanupExceptions);
    }

    private static async ValueTask DisposeExecutionAfterConnectionAsync(
        ValueTask connectionDispose,
        Exception? primaryException,
        List<Exception>? cleanupExceptions)
    {
        try
        { await connectionDispose.ConfigureAwait(false); }
        catch (Exception exception) { cleanupExceptions = InquiryCleanup.Add(cleanupExceptions, exception); }

        ThrowCleanupIfNeeded(primaryException, cleanupExceptions);
    }

    private static void ThrowCleanupIfNeeded(Exception? primaryException, List<Exception>? cleanupExceptions)
    {
        if (cleanupExceptions is null)
        {
            return;
        }

        if (primaryException is not null)
        {
            InquiryCleanup.ThrowIfCleanupFailed(primaryException, cleanupExceptions);
        }
        else
        {
            InquiryCleanup.ThrowIfAny(cleanupExceptions);
        }
    }

    /// <summary>
    /// Allocation-free mutable execution state. Callers keep this as one ordinary local and invoke
    /// <see cref="DisposeAsync"/> explicitly from finally; it must never be used through a using
    /// declaration or copied after mutation, because either would lose captured reader/exception state.
    /// </summary>
    internal struct CommandResourceScope
    {
        private readonly DbCommand _command;
        private readonly DbConnection? _ownedConnection;
        private DbDataReader? _reader;
        private Exception? _primaryException;

        internal CommandResourceScope(DbCommand command, DbConnection? ownedConnection)
        {
            _command = command;
            _ownedConnection = ownedConnection;
            _reader = null;
            _primaryException = null;
        }

        internal void OwnReader(DbDataReader reader)
            => _reader = reader ?? throw new ArgumentNullException(nameof(reader));

        internal void Capture(Exception primaryException)
            => _primaryException ??= primaryException ?? throw new ArgumentNullException(nameof(primaryException));

        internal ValueTask DisposeAsync()
            => DisposeExecutionAsync(_command, _reader, _ownedConnection, _primaryException);
    }

    private sealed class ResourceSet : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly int _signalIndex;
        private readonly WeakReference<DbCommand> _signal;
        private List<IInquiryExecutionResource>? _items = new();
        private int _signalReleased;

        public ResourceSet(DbCommand command)
        {
            _signalIndex = GetSignalIndex(command);
            _signal = new WeakReference<DbCommand>(command);
            Interlocked.Increment(ref _activeResourceCount);
            AddResourceSignal(_signalIndex, _signal);
        }

        // Finalization removes the weak signal when a command is abandoned without explicit cleanup.
        ~ResourceSet() => ReleaseSignal();

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1513:Use ObjectDisposedException throw helper", Justification = "Published API: keeps the exception message and ObjectName consumers may observe.")]
        public void Add(IInquiryExecutionResource resource)
        {
            lock (_gate)
            {
                if (_items is null)
                {
                    throw new ObjectDisposedException(nameof(ResourceSet));
                }

                _items.Add(resource);
            }
        }

        public void Remove(IInquiryExecutionResource resource)
        {
            lock (_gate)
            {
                _items?.Remove(resource);
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3218:Inner class members should not shadow outer class static or type members", Justification = "IDisposable.Dispose; the outer Dispose(DbCommand) is a different public operation.")]
        public void Dispose()
        {
            ReleaseSignal();
            GC.SuppressFinalize(this);
            List<IInquiryExecutionResource>? items;
            lock (_gate)
            {
                items = _items;
                _items = null;
            }
            if (items is null)
            {
                return;
            }

            List<Exception>? exceptions = null;
            for (var i = items.Count - 1; i >= 0; i--)
            {
                try
                {
                    items[i].Dispose();
                }
                catch (Exception exception)
                {
                    exceptions = InquiryCleanup.Add(exceptions, exception);
                }
            }
            InquiryCleanup.ThrowIfAny(exceptions);
        }

        private void ReleaseSignal()
        {
            if (Interlocked.Exchange(ref _signalReleased, 1) == 0)
            {
                RemoveResourceSignal(_signalIndex, _signal);
                Interlocked.Decrement(ref _activeResourceCount);
            }
        }

        private static void AddResourceSignal(int signalIndex, WeakReference<DbCommand> signal)
        {
            lock (_resourceSignalGate)
            {
                var current = _resourceSignals[signalIndex];
                var next = current is null ? new WeakReference<DbCommand>[1] : new WeakReference<DbCommand>[current.Length + 1];
                if (current is not null)
                {
                    Array.Copy(current, next, current.Length);
                }

                next[^1] = signal;
                Volatile.Write(ref _resourceSignals[signalIndex], next);
            }
        }

        private static void RemoveResourceSignal(int signalIndex, WeakReference<DbCommand> signal)
        {
            lock (_resourceSignalGate)
            {
                var current = _resourceSignals[signalIndex];
                if (current is null)
                {
                    return;
                }

                if (current.Length == 1)
                {
                    Volatile.Write(ref _resourceSignals[signalIndex], null);
                    return;
                }

                var next = new WeakReference<DbCommand>[current.Length - 1];
                var destination = 0;
                foreach (var candidate in current)
                {
                    if (ReferenceEquals(candidate, signal))
                    {
                        continue;
                    }

                    next[destination++] = candidate;
                }
                Volatile.Write(ref _resourceSignals[signalIndex], next);
            }
        }
    }
}

internal interface IInquiryExecutionResource : IDisposable;
