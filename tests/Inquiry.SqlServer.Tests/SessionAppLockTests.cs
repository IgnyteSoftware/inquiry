using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Inquiry.BulkCopy;
using Inquiry.Commands;
using Inquiry.DependencyInjection;
using Inquiry.Materialization;
using Inquiry.SqlServer.DependencyInjection;
using Inquiry.Testing;
using Inquiry.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Inquiry.SqlServer.Tests;

/// <summary>
/// Unit tests for <see cref="SqlServerInquiryTransactionExtensions.AcquireSessionAppLockAsync"/>
/// and <see cref="SqlServerSessionAppLock"/> (#658).
/// </summary>
public sealed class SessionAppLockTests
{
    private static readonly object?[] _expectedAcquireValues = ["migrations:app", "Exclusive", 5000];
    private static readonly DbType[] _expectedAcquireTypes = [DbType.String, DbType.AnsiString, DbType.Int32];
    private static readonly int[] _expectedAcquireSizes = [255, 32, 0];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task GrantedCodesReturnLeaseAndReleaseCleanlyOnDispose(int returnCode)
    {
        var source = new TrackingDataSource();
        source.EnqueueScalar(returnCode);
        source.EnqueueScalar(0);
        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        var discarded = new List<DbConnection>();

        var appLock = await SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
            inquiry,
            "migrations:app",
            SqlServerAppLockMode.Exclusive,
            TimeSpan.FromSeconds(5),
            discarded.Add,
            CancellationToken.None);

        Assert.Equal("migrations:app", appLock.Resource);
        Assert.Equal(SqlServerAppLockMode.Exclusive, appLock.Mode);

        var connection = Assert.Single(source.Connections);
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal(0, connection.DisposeCount);

        var acquireCommand = Assert.Single(connection.ExecutedCommands);
        Assert.Contains("sys.sp_getapplock", acquireCommand.CommandText, StringComparison.Ordinal);
        Assert.Contains("@LockOwner = N'Session'", acquireCommand.CommandText, StringComparison.Ordinal);
        Assert.Null(acquireCommand.Transaction);
        Assert.Equal(35, acquireCommand.CommandTimeout);
        Assert.Equal(_expectedAcquireValues, acquireCommand.Parameters.Select(p => p.Value));
        Assert.Equal(_expectedAcquireTypes, acquireCommand.Parameters.Select(p => p.DbType));
        Assert.Equal(_expectedAcquireSizes, acquireCommand.Parameters.Select(p => p.Size));

        await appLock.DisposeAsync();

        Assert.Equal(2, connection.ExecutedCommands.Count);
        var releaseCommand = connection.ExecutedCommands[1];
        Assert.Contains("sys.sp_releaseapplock", releaseCommand.CommandText, StringComparison.Ordinal);
        Assert.Contains("@LockOwner = N'Session'", releaseCommand.CommandText, StringComparison.Ordinal);
        Assert.Null(releaseCommand.Transaction);
        var resourceParameter = Assert.Single(releaseCommand.Parameters);
        Assert.Equal("migrations:app", resourceParameter.Value);
        Assert.Equal(DbType.String, resourceParameter.DbType);
        Assert.Equal(255, resourceParameter.Size);

        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(1, connection.DisposeCount);
        Assert.Empty(discarded);
    }

    [Fact]
    public async Task InfiniteTimeoutWaitsWithoutClientTimeout()
    {
        var source = new TrackingDataSource();
        source.EnqueueScalar(0);
        source.EnqueueScalar(0);
        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();

        await using var appLock = await SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
            inquiry,
            "migrations:infinite",
            SqlServerAppLockMode.Update,
            Timeout.InfiniteTimeSpan,
            discardConnection: static _ => { },
            CancellationToken.None);

        var connection = Assert.Single(source.Connections);
        var command = Assert.Single(connection.ExecutedCommands);
        Assert.Equal(-1, command.Parameters[2].Value);
        Assert.Equal(0, command.CommandTimeout);
    }

    [Theory]
    [InlineData(-1, SqlServerAppLockFailure.Timeout)]
    [InlineData(-2, SqlServerAppLockFailure.Canceled)]
    [InlineData(-3, SqlServerAppLockFailure.Deadlock)]
    [InlineData(-999, SqlServerAppLockFailure.InvalidRequest)]
    public async Task RefusedCodesThrowTypedExceptionAndCloseConnectionWithoutClearingPool(
        int returnCode,
        SqlServerAppLockFailure expected)
    {
        var source = new TrackingDataSource();
        source.EnqueueScalar(returnCode);
        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        var discarded = new List<DbConnection>();

        var error = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
                inquiry,
                "migrations:refused",
                SqlServerAppLockMode.Shared,
                TimeSpan.Zero,
                discarded.Add,
                CancellationToken.None));

        Assert.Equal(expected, error.Failure);
        Assert.Equal(returnCode, error.ReturnCode);
        Assert.Equal("migrations:refused", error.Resource);

        var connection = Assert.Single(source.Connections);
        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(1, connection.DisposeCount);
        Assert.Empty(discarded);
    }

    [Fact]
    public async Task InvalidArgumentsAndCustomInquiryThrowBeforeOpeningConnection()
    {
        var source = new TrackingDataSource();
        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => SqlServerInquiryTransactionExtensions.AcquireSessionAppLockAsync(
                null!, "migrations", SqlServerAppLockMode.Exclusive, TimeSpan.Zero));
        await Assert.ThrowsAsync<NotSupportedException>(
            () => new StubInquiry().AcquireSessionAppLockAsync(
                "migrations", SqlServerAppLockMode.Exclusive, TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => inquiry.AcquireSessionAppLockAsync(null!, SqlServerAppLockMode.Shared, TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentException>(
            () => inquiry.AcquireSessionAppLockAsync("", SqlServerAppLockMode.Shared, TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentException>(
            () => inquiry.AcquireSessionAppLockAsync(new string('x', 256), SqlServerAppLockMode.Shared, TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => inquiry.AcquireSessionAppLockAsync("migrations", (SqlServerAppLockMode)99, TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => inquiry.AcquireSessionAppLockAsync("migrations", SqlServerAppLockMode.Shared, TimeSpan.FromMilliseconds(-2)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => inquiry.AcquireSessionAppLockAsync("migrations", SqlServerAppLockMode.Shared, TimeSpan.FromDays(25)));

        Assert.Empty(source.Connections);
    }

    [Fact]
    public async Task PreCanceledTokenThrowsBeforeOpeningConnection()
    {
        var source = new TrackingDataSource();
        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var error = await Assert.ThrowsAsync<OperationCanceledException>(
            () => inquiry.AcquireSessionAppLockAsync("migrations", SqlServerAppLockMode.Exclusive, TimeSpan.FromSeconds(5), cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Empty(source.Connections);
    }

    [Fact]
    public async Task InFlightCancellationDiscardsAndDisposesConnection()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new TrackingDataSource();
        source.EnqueueHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        });

        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        var events = new List<string>();
        using var cts = new CancellationTokenSource();

        var pending = SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
            inquiry,
            "migrations:cancel",
            SqlServerAppLockMode.Exclusive,
            Timeout.InfiniteTimeSpan,
            conn =>
            {
                Assert.Equal(ConnectionState.Open, conn.State);
                events.Add("discard");
            },
            cts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var connection = Assert.Single(source.Connections);
        connection.OnDispose = () => events.Add("dispose");

        await cts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal(["discard", "dispose"], events);
        Assert.Equal(1, connection.DisposeCount);
    }

    [Fact]
    public async Task AcquireExecutionExceptionDiscardsAndDisposesConnection()
    {
        var expected = new InvalidOperationException("Simulated SQL execution failure.");
        var source = new TrackingDataSource();
        source.EnqueueHandler((_, _) => Task.FromException<object?>(expected));
        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        var events = new List<string>();
        source.OnConnectionCreated = conn => conn.OnDispose = () => events.Add("dispose");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
                inquiry,
                "migrations:boom",
                SqlServerAppLockMode.Exclusive,
                TimeSpan.Zero,
                _ => events.Add("discard"),
                CancellationToken.None));

        Assert.Same(expected, error);
        Assert.Equal(["discard", "dispose"], events);
        Assert.Equal(1, Assert.Single(source.Connections).DisposeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NullOrDbNullScalarOnAcquireThrowsAndDiscardsConnection(bool useDbNull)
    {
        var source = new TrackingDataSource();
        source.EnqueueScalar(useDbNull ? DBNull.Value : null);
        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        var discarded = new List<DbConnection>();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
                inquiry,
                "migrations:null",
                SqlServerAppLockMode.Exclusive,
                TimeSpan.Zero,
                discarded.Add,
                CancellationToken.None));

        var connection = Assert.Single(source.Connections);
        Assert.Single(discarded, connection);
        Assert.Equal(1, connection.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsyncIsIdempotentSequentiallyAndConcurrently()
    {
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var source = new TrackingDataSource();
        source.EnqueueScalar(0);
        source.EnqueueHandler(async (_, _) =>
        {
            releaseStarted.TrySetResult();
            await allowRelease.Task;
            return 0;
        });

        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        var appLock = await SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
            inquiry,
            "migrations:idempotent",
            SqlServerAppLockMode.Exclusive,
            TimeSpan.Zero,
            discardConnection: static _ => { },
            CancellationToken.None);

        static async Task DisposeHandleAsync(SqlServerSessionAppLock handle) => await handle.DisposeAsync();

        var firstDispose = DisposeHandleAsync(appLock);
        await releaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondDispose = DisposeHandleAsync(appLock);
        Assert.False(secondDispose.IsCompleted);

        allowRelease.SetResult();
        await Task.WhenAll(firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(5));

        // Subsequent sequential calls are no-ops.
        await appLock.DisposeAsync();
        await appLock.DisposeAsync();

        var connection = Assert.Single(source.Connections);
        Assert.Equal(2, connection.ExecutedCommands.Count);
        Assert.Equal(1, connection.DisposeCount);
    }

    [Fact]
    public async Task ReleaseCommandExceptionDiscardsPoolBeforeDisposingAndPropagates()
    {
        var expected = new InvalidOperationException("Simulated release failure.");
        var source = new TrackingDataSource();
        source.EnqueueScalar(0);
        source.EnqueueHandler((_, _) => Task.FromException<object?>(expected));

        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        var events = new List<string>();
        source.OnConnectionCreated = conn => conn.OnDispose = () => events.Add("dispose");

        var appLock = await SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
            inquiry,
            "migrations:release-throw",
            SqlServerAppLockMode.Exclusive,
            TimeSpan.Zero,
            conn =>
            {
                Assert.Equal(ConnectionState.Open, conn.State);
                events.Add("discard");
            },
            CancellationToken.None);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => appLock.DisposeAsync().AsTask());
        Assert.Same(expected, error);
        Assert.Equal(["discard", "dispose"], events);

        // A second disposal (e.g. from an outer await using) is an idempotent no-op.
        await appLock.DisposeAsync();

        var connection = Assert.Single(source.Connections);
        Assert.Equal(2, connection.ExecutedCommands.Count);
        Assert.Equal(1, connection.DisposeCount);
    }

    [Theory]
    [InlineData(-999)]
    [InlineData(null)]
    public async Task ReleaseNegativeOrNullResultDiscardsPoolBeforeDisposingAndThrows(object? releaseReturnCode)
    {
        var source = new TrackingDataSource();
        source.EnqueueScalar(0);
        source.EnqueueScalar(releaseReturnCode);

        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        var events = new List<string>();
        source.OnConnectionCreated = conn => conn.OnDispose = () => events.Add("dispose");

        var appLock = await SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
            inquiry,
            "migrations:release-bad-code",
            SqlServerAppLockMode.Exclusive,
            TimeSpan.Zero,
            _ => events.Add("discard"),
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => appLock.DisposeAsync().AsTask());
        Assert.Equal(["discard", "dispose"], events);

        await appLock.DisposeAsync();
        Assert.Equal(1, Assert.Single(source.Connections).DisposeCount);
    }

    [Fact]
    public async Task ClosedConnectionOnDisposeDiscardsPoolAndThrowsWithoutExecutingRelease()
    {
        var source = new TrackingDataSource();
        source.EnqueueScalar(0);

        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();
        var events = new List<string>();
        source.OnConnectionCreated = conn => conn.OnDispose = () => events.Add("dispose");

        var appLock = await SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
            inquiry,
            "migrations:broken",
            SqlServerAppLockMode.Exclusive,
            TimeSpan.Zero,
            _ => events.Add("discard"),
            CancellationToken.None);

        var connection = Assert.Single(source.Connections);
        connection.SimulateBroken();

        await Assert.ThrowsAsync<InvalidOperationException>(() => appLock.DisposeAsync().AsTask());
        Assert.Equal(["discard", "dispose"], events);
        Assert.Single(connection.ExecutedCommands);
        Assert.Equal(1, connection.DisposeCount);
    }

    [Fact]
    public async Task SessionLockInsideAmbientTransactionDoesNotEnlistInTransaction()
    {
        var database = new ScriptedDatabase(SqlClientFactory.Instance)
            .Enqueue(ScriptedResult.Scalar(0))
            .Enqueue(ScriptedResult.Scalar(0));

        var services = new ServiceCollection();
        services.AddInquiry();
        services.AddInquirySqlServer(database.DataSource);
        await using var provider = services.BuildServiceProvider();
        var inquiry = provider.GetRequiredService<IInquiry>();

        await inquiry.ExecuteInTransactionAsync(async _ =>
        {
            await using var appLock = await SqlServerInquiryTransactionExtensions.AcquireSessionAppLockCoreAsync(
                inquiry,
                "migrations:ambient",
                SqlServerAppLockMode.Exclusive,
                TimeSpan.Zero,
                discardConnection: static _ => { },
                CancellationToken.None);
            Assert.Equal("migrations:ambient", appLock.Resource);
        });

        Assert.Single(database.Transactions);
        Assert.Equal(2, database.Commands.Count);
        Assert.All(database.Commands, command => Assert.Null(command.Transaction));
        Assert.Contains("@LockOwner = N'Session'", database.Commands[0].CommandText, StringComparison.Ordinal);
        Assert.Contains("sys.sp_releaseapplock", database.Commands[1].CommandText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WrappedNonSqlConnectionThrowsNotSupportedAndClosesWithoutExecutingSql()
    {
        var source = new TrackingDataSource();
        await using var services = CreateServices(source);
        var inquiry = services.GetRequiredService<IInquiry>();

        var error = await Assert.ThrowsAsync<NotSupportedException>(
            () => inquiry.AcquireSessionAppLockAsync(
                "migrations:wrapped",
                SqlServerAppLockMode.Exclusive,
                TimeSpan.Zero));

        Assert.Contains(nameof(SqlConnection), error.Message, StringComparison.Ordinal);
        var connection = Assert.Single(source.Connections);
        Assert.Empty(connection.ExecutedCommands);
        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(1, connection.DisposeCount);
    }

    private static ServiceProvider CreateServices(DbDataSource dataSource)
    {
        var services = new ServiceCollection();
        services.AddInquiry();
        services.AddInquirySqlServer(dataSource);
        return services.BuildServiceProvider();
    }

    private sealed class TrackingDataSource : DbDataSource
    {
        private readonly Queue<Func<TrackingCommand, CancellationToken, Task<object?>>> _handlers = new();

        public List<TrackingConnection> Connections { get; } = [];
        public Action<TrackingConnection>? OnConnectionCreated { get; set; }
        public override string ConnectionString => "Data Source=tracking";

        public void EnqueueScalar(object? value)
            => _handlers.Enqueue((_, _) => Task.FromResult(value));

        public void EnqueueHandler(Func<TrackingCommand, CancellationToken, Task<object?>> handler)
            => _handlers.Enqueue(handler);

        internal Func<TrackingCommand, CancellationToken, Task<object?>> NextHandler()
            => _handlers.Count > 0
                ? _handlers.Dequeue()
                : throw new InvalidOperationException("No scripted scalar handler remaining.");

        protected override DbConnection CreateDbConnection()
        {
            var connection = new TrackingConnection(this);
            Connections.Add(connection);
            OnConnectionCreated?.Invoke(connection);
            return connection;
        }
    }

    private sealed record CapturedCommand(
        string CommandText,
        int CommandTimeout,
        DbTransaction? Transaction,
        IReadOnlyList<CapturedParameter> Parameters);

    private sealed record CapturedParameter(string Name, object? Value, DbType DbType, int Size);

    private sealed class TrackingConnection(TrackingDataSource dataSource) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;
        private string _connectionString = "Data Source=tracking";

        public List<CapturedCommand> ExecutedCommands { get; } = [];
        public int DisposeCount { get; private set; }
        public Action? OnDispose { get; set; }

        [AllowNull]
        public override string ConnectionString
        {
            get => _connectionString;
            set => _connectionString = value ?? string.Empty;
        }

        public override string Database => "tracking";
        public override string DataSource => "tracking";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => _state;

        public void SimulateBroken() => _state = ConnectionState.Broken;

        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => _state = ConnectionState.Closed;
        public override void Open() => _state = ConnectionState.Open;

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Open();
            return Task.CompletedTask;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new TrackingCommand(this, dataSource);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
                _state = ConnectionState.Closed;
                OnDispose?.Invoke();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class TrackingCommand(TrackingConnection connection, TrackingDataSource dataSource) : DbCommand
    {
        private readonly TrackingParameterCollection _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; } = 30;
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object? ExecuteScalar() => ExecuteScalarAsync(CancellationToken.None).GetAwaiter().GetResult();

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            var captured = new CapturedCommand(
                CommandText,
                CommandTimeout,
                DbTransaction,
                _parameters.Items.Select(p => new CapturedParameter(p.ParameterName, p.Value, p.DbType, p.Size)).ToArray());
            connection.ExecutedCommands.Add(captured);
            return dataSource.NextHandler()(this, cancellationToken);
        }

        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new TrackingParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }

    private sealed class TrackingParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() => DbType = DbType.String;
    }

    private sealed class TrackingParameterCollection : DbParameterCollection
    {
        public List<DbParameter> Items { get; } = [];
        public override int Count => Items.Count;
        public override object SyncRoot => Items;
        public override int Add(object value) { Items.Add((DbParameter)value); return Items.Count - 1; }
        public override void AddRange(Array values) { foreach (var value in values) { Add(value); } }
        public override void Clear() => Items.Clear();
        public override bool Contains(object value) => value is DbParameter parameter && Items.Contains(parameter);
        public override bool Contains(string value) => IndexOf(value) >= 0;
        public override void CopyTo(Array array, int index) => ((System.Collections.ICollection)Items).CopyTo(array, index);
        public override System.Collections.IEnumerator GetEnumerator() => Items.GetEnumerator();
        public override int IndexOf(object value) => value is DbParameter parameter ? Items.IndexOf(parameter) : -1;
        public override int IndexOf(string parameterName) => Items.FindIndex(p => string.Equals(p.ParameterName, parameterName, StringComparison.OrdinalIgnoreCase));
        public override void Insert(int index, object value) => Items.Insert(index, (DbParameter)value);
        public override void Remove(object value) => Items.Remove((DbParameter)value);
        public override void RemoveAt(int index) => Items.RemoveAt(index);
        public override void RemoveAt(string parameterName) => Items.RemoveAt(IndexOf(parameterName));
        protected override DbParameter GetParameter(int index) => Items[index];
        protected override DbParameter GetParameter(string parameterName) => Items[IndexOf(parameterName)];
        protected override void SetParameter(int index, DbParameter value) => Items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) => Items[IndexOf(parameterName)] = value;
    }

    private sealed class StubInquiry : IInquiry
    {
        public bool ThrowOnConcurrencyConflict => false;
        public TimeProvider TimeProvider => TimeProvider.System;
        public int MaxParametersPerCommand => InquiryOptions.DefaultMaxParametersPerCommand;
        public int MaxBatchSize => InquiryOptions.DefaultMaxBatchSize;
        public IAsyncEnumerable<TEntity> QueryAsync<TEntity>(FormattableString commandText, CancellationToken cancellationToken = default) where TEntity : class => throw new NotSupportedException();
        public IAsyncEnumerable<TEntity> QueryAsync<TEntity>(InquiryCommand command, CancellationToken cancellationToken = default) where TEntity : class => throw new NotSupportedException();
        public IAsyncEnumerable<TEntity> QueryAsync<TEntity, TMaterializer>(InquiryCommand command, TMaterializer materializer, CancellationToken cancellationToken = default) where TEntity : class where TMaterializer : struct, IInquiryEntityMaterializer<TEntity> => throw new NotSupportedException();
        public IAsyncEnumerable<TEntity> QueryAsync<TEntity, TArgs, TMaterializer>(InquiryGeneratedCommand<TArgs> command, TMaterializer materializer, CancellationToken cancellationToken = default) where TEntity : class where TMaterializer : struct, IInquiryEntityMaterializer<TEntity> => throw new NotSupportedException();
        public Task<IReadOnlyList<TEntity>> QueryListAsync<TEntity>(FormattableString commandText, CancellationToken cancellationToken = default) where TEntity : class => throw new NotSupportedException();
        public Task<IReadOnlyList<TEntity>> QueryListAsync<TEntity>(InquiryCommand command, CancellationToken cancellationToken = default) where TEntity : class => throw new NotSupportedException();
        public Task<IReadOnlyList<TEntity>> QueryListAsync<TEntity, TMaterializer>(InquiryCommand command, TMaterializer materializer, CancellationToken cancellationToken = default, int capacityHint = -1) where TEntity : class where TMaterializer : struct, IInquiryEntityMaterializer<TEntity> => throw new NotSupportedException();
        public Task<IReadOnlyList<TEntity>> QueryListAsync<TEntity, TArgs, TMaterializer>(InquiryGeneratedCommand<TArgs> command, TMaterializer materializer, CancellationToken cancellationToken = default, int capacityHint = -1) where TEntity : class where TMaterializer : struct, IInquiryEntityMaterializer<TEntity> => throw new NotSupportedException();
        public Task<TEntity?> QuerySingleOrDefaultAsync<TEntity>(FormattableString commandText, CancellationToken cancellationToken = default) where TEntity : class => throw new NotSupportedException();
        public Task<TEntity?> QuerySingleOrDefaultAsync<TEntity>(InquiryCommand command, CancellationToken cancellationToken = default) where TEntity : class => throw new NotSupportedException();
        public Task<TEntity?> QuerySingleOrDefaultAsync<TEntity, TMaterializer>(InquiryCommand command, TMaterializer materializer, CancellationToken cancellationToken = default) where TEntity : class where TMaterializer : struct, IInquiryEntityMaterializer<TEntity> => throw new NotSupportedException();
        public Task<TEntity?> QuerySingleOrDefaultAsync<TEntity, TArgs, TMaterializer>(InquiryGeneratedCommand<TArgs> command, TMaterializer materializer, CancellationToken cancellationToken = default) where TEntity : class where TMaterializer : struct, IInquiryEntityMaterializer<TEntity> => throw new NotSupportedException();
        public Task<InquiryGridReader> QueryMultipleAsync(InquiryCommand command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<InquiryGridReader> QueryMultipleAsync<TArgs>(InquiryGeneratedCommand<TArgs> command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TEntity?> QueryGeneratedSingleOrDefaultAsync<TEntity, TArgs, TMaterializer>(InquiryGeneratedCommand<TArgs> command, TMaterializer materializer, CancellationToken cancellationToken = default) where TEntity : class where TMaterializer : struct, IInquiryEntityMaterializer<TEntity> => throw new NotSupportedException();
        public Task<int> ExecuteAsync(FormattableString commandText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ExecuteAsync(InquiryCommand command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ExecuteAsync<TArgs>(InquiryGeneratedCommand<TArgs> command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ExecuteBatchAsync<TItem>(string commandText, IReadOnlyList<TItem> items, Action<InquiryParameterTarget, TItem> bindParameters, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ExecuteBatchAsync<TItem>(InquiryBatchCommand<TItem> command, IEnumerable<TItem> items, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<T> ExecuteScalarAsync<T>(FormattableString commandText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<T> ExecuteScalarAsync<T>(InquiryCommand command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<T> ExecuteScalarAsync<T, TArgs>(InquiryGeneratedCommand<TArgs> command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<T> ExecuteProcedureScalarAsync<T>(InquiryCommand command, string readBackParameterName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<T> ExecuteProcedureScalarAsync<T, TArgs>(InquiryGeneratedCommand<TArgs> command, string readBackParameterName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long> BulkInsertAsync<TEntity>(InquiryBulkInsertDefinition<TEntity> definition, IEnumerable<TEntity> rows, InquiryBulkInsertOptions? options = null, CancellationToken cancellationToken = default) where TEntity : class => throw new NotSupportedException();
        public Task<IInquiryTransaction> BeginTransactionAsync(IsolationLevel isolationLevel = IsolationLevel.ReadCommitted, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
