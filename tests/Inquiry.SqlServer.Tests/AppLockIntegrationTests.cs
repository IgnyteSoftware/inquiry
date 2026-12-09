using System.Diagnostics;
using Inquiry.DependencyInjection;
using Inquiry.SqlServer.DependencyInjection;
using Inquiry.SqlServer.Tests.Fixtures;
using Inquiry.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Inquiry.SqlServer.Tests;

/// <summary>
/// Runs the <c>AcquireAppLockAsync</c> and <c>AcquireSessionAppLockAsync</c> overloads against a
/// live engine (#611, #638, #658). Each transaction uses its own DI scope, so it has its own connection.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class AppLockIntegrationTests
{
    private static readonly TimeSpan _completesWithin = TimeSpan.FromSeconds(30);

    private readonly SqlServerContainerFixture _fixture;
    public AppLockIntegrationTests(SqlServerContainerFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public async Task ExclusiveWaiterTimesOutWhileHeld()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:timeout";

        await using var holder = await BeginAsync(harness);
        await holder.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
        Assert.Equal("Exclusive", await LockModeAsync(holder.Transaction, resource));

        var elapsed = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => Task.Run(() => AcquireInNewTransactionAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.FromMilliseconds(500))).WaitAsync(_completesWithin));
        elapsed.Stop();

        Assert.Equal(SqlServerAppLockFailure.Timeout, error.Failure);
        Assert.Equal(-1, error.ReturnCode);
        Assert.Equal(resource, error.Resource);
        Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(450), $"The waiter returned after {elapsed.Elapsed}.");
    }

    [SkippableFact]
    public async Task ExclusiveWaiterIsGrantedWhenHolderCommits()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:commit";

        await using var waiter = await BeginAsync(harness);
        Task waiting;
        await using (var holder = await BeginAsync(harness))
        {
            await holder.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
            waiting = Task.Run(() => waiter.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, _completesWithin));
            await WaitUntilBlockedAsync(holder.Transaction, waiting);
            await holder.Transaction.CommitAsync();
        }

        await waiting.WaitAsync(_completesWithin);
        Assert.Equal("Exclusive", await LockModeAsync(waiter.Transaction, resource));
    }

    [SkippableFact]
    public async Task LockIsReleasedWhenHolderRollsBack()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:rollback";

        await using (var holder = await BeginAsync(harness))
        {
            await holder.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
            await holder.Transaction.RollbackAsync();
        }

        Assert.Equal("Exclusive", await AcquireInNewTransactionAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero));

        // Disposal without commit is the other rollback path.
        await using (var holder = await BeginAsync(harness))
        {
            await holder.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
        }

        Assert.Equal("Exclusive", await AcquireInNewTransactionAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero));
    }

    [SkippableFact]
    public async Task SavepointRollbackReleasesItsLockAndCommitKeepsIt()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string rolledBack = "applock:savepoint-rollback";
        const string committed = "applock:savepoint-commit";

        await using var holder = await BeginAsync(harness);
        await using (var savepoint = await holder.Transaction.BeginTransactionAsync())
        {
            await savepoint.AcquireAppLockAsync(rolledBack, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
            await savepoint.RollbackAsync();
        }

        await using (var savepoint = await holder.Transaction.BeginTransactionAsync())
        {
            await savepoint.AcquireAppLockAsync(committed, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
            await savepoint.CommitAsync();
        }

        Assert.Equal("NoLock", await LockModeAsync(holder.Transaction, rolledBack));
        Assert.Equal("Exclusive", await Task.Run(() => AcquireInNewTransactionAsync(harness, rolledBack, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));

        Assert.Equal("Exclusive", await LockModeAsync(holder.Transaction, committed));
        var error = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => Task.Run(() => AcquireInNewTransactionAsync(harness, committed, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));
        Assert.Equal(SqlServerAppLockFailure.Timeout, error.Failure);
    }

    [SkippableFact]
    public async Task SavepointRollbackKeepsAConvertedMode()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:savepoint-convert";

        await using var holder = await BeginAsync(harness);
        await holder.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Shared, TimeSpan.Zero);
        await using (var savepoint = await holder.Transaction.BeginTransactionAsync())
        {
            await savepoint.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
            await savepoint.RollbackAsync();
        }

        Assert.Equal("Exclusive", await LockModeAsync(holder.Transaction, resource));
    }

    [SkippableFact]
    public async Task SharedHoldersCoexistAndBlockExclusive()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:shared";

        await using var first = await BeginAsync(harness);
        await first.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Shared, TimeSpan.Zero);
        await using var second = await BeginAsync(harness);
        await second.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Shared, TimeSpan.Zero);

        var error = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => Task.Run(() => AcquireInNewTransactionAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));
        Assert.Equal(SqlServerAppLockFailure.Timeout, error.Failure);

        // A refused upgrade keeps the Shared lock the transaction already held.
        var upgrade = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => first.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero));
        Assert.Equal(SqlServerAppLockFailure.Timeout, upgrade.Failure);
        Assert.Equal("Shared", await LockModeAsync(first.Transaction, resource));
    }

    [SkippableFact]
    public async Task DeadlockVictimGetsDeadlockFailure()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        using var bothHoldFirstLock = new Barrier(2);

        async Task<SqlServerAppLockException?> RunAsync(string first, string second)
        {
            await using var worker = await BeginAsync(harness);
            await worker.Transaction.AcquireAppLockAsync(first, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
            Assert.True(bothHoldFirstLock.SignalAndWait(_completesWithin), "The other worker did not take its first lock.");
            try
            {
                await worker.Transaction.AcquireAppLockAsync(second, SqlServerAppLockMode.Exclusive, _completesWithin);
                return null;
            }
            catch (SqlServerAppLockException error)
            {
                // The victim's transaction stays open and still holds its first lock.
                Assert.Equal(1, await worker.Transaction.ExecuteScalarAsync<int>($"SELECT @@TRANCOUNT"));
                Assert.Equal("Exclusive", await LockModeAsync(worker.Transaction, first));

                // Disposal rolls back and releases the first lock, so the other worker can finish.
                return error;
            }
        }

        var outcomes = await Task.WhenAll(
            Task.Run(() => RunAsync("applock:a", "applock:b")),
            Task.Run(() => RunAsync("applock:b", "applock:a"))).WaitAsync(_completesWithin * 2);

        var failure = Assert.Single(outcomes, outcome => outcome is not null);
        Assert.Equal(SqlServerAppLockFailure.Deadlock, failure!.Failure);
        Assert.Equal(-3, failure.ReturnCode);
    }

    [SkippableFact]
    public async Task RequestWithoutAnActiveServerTransactionIsInvalid()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");

        // SQL Server reports this case as an informational message (15626, level 0) and returns -999.
        await using var worker = await BeginAsync(harness);
        await worker.Transaction.ExecuteAsync($"IF @@TRANCOUNT > 0 ROLLBACK");
        var error = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => worker.Transaction.AcquireAppLockAsync("applock:invalid", SqlServerAppLockMode.Exclusive, TimeSpan.Zero));

        Assert.Equal(SqlServerAppLockFailure.InvalidRequest, error.Failure);
        Assert.Equal(-999, error.ReturnCode);
    }

    [SkippableFact]
    public async Task CallerCancellationStopsTheWait()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:cancel";

        await using var holder = await BeginAsync(harness);
        await holder.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);

        await using var waiter = await BeginAsync(harness);
        using var cancel = new CancellationTokenSource();
        var waiting = Task.Run(() => waiter.Transaction.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, Timeout.InfiniteTimeSpan, cancel.Token));

        // Cancel only after SQL Server reports the wait, so the token stops a wait on the server.
        await WaitUntilBlockedAsync(holder.Transaction, waiting);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(_completesWithin));
    }

    [SkippableFact]
    public async Task AmbientOverloadTakesATransactionOwnedLock()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:ambient";

        await using var scope = harness.Services.CreateAsyncScope();
        var inquiry = scope.ServiceProvider.GetRequiredService<IInquiry>();
        await using (var transaction = await inquiry.BeginTransactionAsync())
        {
            await inquiry.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);

            Assert.Equal("Exclusive", await LockModeAsync(transaction, resource));
            Assert.Equal("NoLock", await transaction.ExecuteScalarAsync<string>($"SELECT APPLOCK_MODE('public', {resource}, 'Session')"));
            var error = await Assert.ThrowsAsync<SqlServerAppLockException>(
                () => Task.Run(() => AcquireInNewTransactionAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));
            Assert.Equal(SqlServerAppLockFailure.Timeout, error.Failure);

            await transaction.CommitAsync();
        }

        Assert.Equal("Exclusive", await Task.Run(() => AcquireInNewTransactionAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));
    }

    [SkippableFact]
    public async Task AmbientOverloadInASavepointScopeLocksForTheOuterTransaction()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string rolledBack = "applock:ambient-savepoint-rollback";
        const string committed = "applock:ambient-savepoint-commit";

        await using var scope = harness.Services.CreateAsyncScope();
        var inquiry = scope.ServiceProvider.GetRequiredService<IInquiry>();
        await using (var transaction = await inquiry.BeginTransactionAsync())
        {
            await using (var savepoint = await inquiry.BeginTransactionAsync())
            {
                await inquiry.AcquireAppLockAsync(rolledBack, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
                await savepoint.RollbackAsync();
            }

            await using (var savepoint = await inquiry.BeginTransactionAsync())
            {
                await inquiry.AcquireAppLockAsync(committed, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
                await savepoint.CommitAsync();
            }

            Assert.Equal("NoLock", await LockModeAsync(transaction, rolledBack));
            Assert.Equal("Exclusive", await LockModeAsync(transaction, committed));
            Assert.Equal("NoLock", await transaction.ExecuteScalarAsync<string>($"SELECT APPLOCK_MODE('public', {committed}, 'Session')"));
            var error = await Assert.ThrowsAsync<SqlServerAppLockException>(
                () => Task.Run(() => AcquireInNewTransactionAsync(harness, committed, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));
            Assert.Equal(SqlServerAppLockFailure.Timeout, error.Failure);

            await transaction.CommitAsync();
        }

        Assert.Equal("Exclusive", await Task.Run(() => AcquireInNewTransactionAsync(harness, committed, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));
    }

    [SkippableFact]
    public async Task SessionLockSpansMultipleIndependentTransactionsAndBlocksContenders()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:session-span";

        await using var scope = harness.Services.CreateAsyncScope();
        var inquiry = scope.ServiceProvider.GetRequiredService<IInquiry>();

        await using (var appLock = await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero))
        {
            Assert.Equal(resource, appLock.Resource);
            Assert.Equal(SqlServerAppLockMode.Exclusive, appLock.Mode);

            // Standalone queries, committed transactions, and rolled-back transactions all run on
            // independent connections while the dedicated session connection holds the lock.
            Assert.Equal(1, await inquiry.ExecuteScalarAsync<int>($"SELECT 1"));

            await inquiry.ExecuteInTransactionAsync(async tx =>
            {
                Assert.Equal(1, await tx.ExecuteScalarAsync<int>($"SELECT @@TRANCOUNT"));
            });

            await using (var rolledBack = await inquiry.BeginTransactionAsync())
            {
                Assert.Equal(1, await rolledBack.ExecuteScalarAsync<int>($"SELECT @@TRANCOUNT"));
                await rolledBack.RollbackAsync();
            }

            // Another session-lock contender times out and respects the requested timeout.
            var elapsed = Stopwatch.StartNew();
            var sessionError = await Assert.ThrowsAsync<SqlServerAppLockException>(
                () => Task.Run(() => AcquireSessionInNewScopeAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.FromMilliseconds(500))).WaitAsync(_completesWithin));
            elapsed.Stop();

            Assert.Equal(SqlServerAppLockFailure.Timeout, sessionError.Failure);
            Assert.Equal(-1, sessionError.ReturnCode);
            Assert.Equal(resource, sessionError.Resource);
            Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(450), $"The waiter returned after {elapsed.Elapsed}.");

            // A transaction-owned contender is blocked by the same resource too.
            var txError = await Assert.ThrowsAsync<SqlServerAppLockException>(
                () => Task.Run(() => AcquireInNewTransactionAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));
            Assert.Equal(SqlServerAppLockFailure.Timeout, txError.Failure);
        }

        // After disposal the lock is free immediately.
        await using var nextLock = await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
        Assert.Equal(resource, nextLock.Resource);
    }

    [SkippableFact]
    public async Task DisposingSessionLockReleasesImmediatelyWithConnectionPoolingEnabled()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:session-pooling";

        var pooledConnectionString = new SqlConnectionStringBuilder(harness.ConnectionString)
        {
            Pooling = true,
        }.ToString();
        await using var services = CreateServices(pooledConnectionString);

        // Open the contender's transaction BEFORE releasing the session lock so the contender keeps
        // its own physical connection and never checks out the pooled connection that held the lock
        // (which would otherwise run sp_reset_connection on reuse).
        await using var contenderScope = services.CreateAsyncScope();
        await using var contenderTx = await contenderScope.ServiceProvider.GetRequiredService<IInquiry>().BeginTransactionAsync();

        await using var holderScope = services.CreateAsyncScope();
        var holderInquiry = holderScope.ServiceProvider.GetRequiredService<IInquiry>();
        await using (await holderInquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero))
        {
            var blocked = await Assert.ThrowsAsync<SqlServerAppLockException>(
                () => contenderTx.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero));
            Assert.Equal(SqlServerAppLockFailure.Timeout, blocked.Failure);
        }

        // DisposeAsync ran sp_releaseapplock before returning the connection to the pool, so the
        // already-open contender acquires immediately with TimeSpan.Zero.
        await contenderTx.AcquireAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
        Assert.Equal("Exclusive", await LockModeAsync(contenderTx, resource));
    }

    [SkippableFact]
    public async Task SessionLockSharedHoldersCoexistAndBlockExclusive()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:session-shared";

        await using var scope = harness.Services.CreateAsyncScope();
        var inquiry = scope.ServiceProvider.GetRequiredService<IInquiry>();

        await using (await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Shared, TimeSpan.Zero))
        await using (await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Shared, TimeSpan.Zero))
        {
            var blocked = await Assert.ThrowsAsync<SqlServerAppLockException>(
                () => inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero));
            Assert.Equal(SqlServerAppLockFailure.Timeout, blocked.Failure);
        }

        await using var exclusive = await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
        var sharedBlocked = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Shared, TimeSpan.Zero));
        Assert.Equal(SqlServerAppLockFailure.Timeout, sharedBlocked.Failure);
    }

    [SkippableFact]
    public async Task SessionLockRefusedAcquireDoesNotLeakPooledConnections()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:session-no-leak";

        var constrainedPool = new SqlConnectionStringBuilder(harness.ConnectionString)
        {
            Pooling = true,
            MaxPoolSize = 2,
            ConnectTimeout = 5,
        }.ToString();
        await using var services = CreateServices(constrainedPool);
        await using var scope = services.CreateAsyncScope();
        var inquiry = scope.ServiceProvider.GetRequiredService<IInquiry>();

        // Holder occupies 1 of 2 pool slots. If any refused acquire leaked its connection, the
        // pool would exhaust on the second attempt instead of completing all 6.
        await using (await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero))
        {
            for (var i = 0; i < 6; i++)
            {
                var error = await Assert.ThrowsAsync<SqlServerAppLockException>(
                    () => inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero));
                Assert.Equal(SqlServerAppLockFailure.Timeout, error.Failure);
            }
        }

        await using var reacquired = await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
        Assert.Equal(resource, reacquired.Resource);
    }

    [SkippableFact]
    public async Task SessionLockCancellationStopsTheWaitAndDoesNotLeakLockOrConnection()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:session-cancel";

        await using var observer = await BeginAsync(harness);
        await using var scope = harness.Services.CreateAsyncScope();
        var inquiry = scope.ServiceProvider.GetRequiredService<IInquiry>();

        await using (await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero))
        {
            using var cancel = new CancellationTokenSource();
            var waiting = Task.Run(() => AcquireSessionInNewScopeAsync(harness, resource, SqlServerAppLockMode.Exclusive, Timeout.InfiniteTimeSpan, cancel.Token));

            await WaitUntilBlockedAsync(observer.Transaction, waiting);
            await cancel.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(_completesWithin));
            Assert.Equal(cancel.Token, error.CancellationToken);
        }

        await using var afterCancel = await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
        Assert.Equal(resource, afterCancel.Resource);
    }

    [SkippableFact]
    public async Task SessionLockDisposeAsyncIsIdempotentAndDoesNotDisturbNextHolder()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:session-idempotent";

        await using var scope = harness.Services.CreateAsyncScope();
        var inquiry = scope.ServiceProvider.GetRequiredService<IInquiry>();

        var first = await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
        await first.DisposeAsync();

        await using var second = await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);

        // Disposing the first handle again must be a no-op and leave the second handle's lock intact.
        await first.DisposeAsync();

        var blocked = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero));
        Assert.Equal(SqlServerAppLockFailure.Timeout, blocked.Failure);
    }

    [SkippableFact]
    public async Task SessionLockAcquiredInsideAmbientTransactionSurvivesTransactionCommit()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateAsync(_fixture.AdminConnectionString, "AppLock");
        const string resource = "applock:session-ambient-independent";

        await using var scope = harness.Services.CreateAsyncScope();
        var inquiry = scope.ServiceProvider.GetRequiredService<IInquiry>();

        SqlServerSessionAppLock appLock;
        await using (var transaction = await inquiry.BeginTransactionAsync())
        {
            appLock = await inquiry.AcquireSessionAppLockAsync(resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero);
            await transaction.CommitAsync();
        }

        await using (appLock)
        {
            var blocked = await Assert.ThrowsAsync<SqlServerAppLockException>(
                () => Task.Run(() => AcquireInNewTransactionAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));
            Assert.Equal(SqlServerAppLockFailure.Timeout, blocked.Failure);
        }

        Assert.Equal("Exclusive", await Task.Run(() => AcquireInNewTransactionAsync(harness, resource, SqlServerAppLockMode.Exclusive, TimeSpan.Zero)).WaitAsync(_completesWithin));
    }

    private static ServiceProvider CreateServices(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddInquiry();
        services.AddInquirySqlServer(connectionString);
        return services.BuildServiceProvider();
    }

    private static async Task AcquireSessionInNewScopeAsync(
        SqlServerTestHarness harness,
        string resource,
        SqlServerAppLockMode mode,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        await using var scope = harness.Services.CreateAsyncScope();
        var inquiry = scope.ServiceProvider.GetRequiredService<IInquiry>();
        await using var appLock = await inquiry.AcquireSessionAppLockAsync(resource, mode, timeout, cancellationToken);
    }

    private static async Task<ScopedTransaction> BeginAsync(SqlServerTestHarness harness)
    {
        var scope = harness.Services.CreateAsyncScope();
        try
        {
            var transaction = await scope.ServiceProvider.GetRequiredService<IInquiry>().BeginTransactionAsync();
            return new ScopedTransaction(scope, transaction);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    // Returns the mode the new transaction holds after the call, as SQL Server reports it.
    private static async Task<string> AcquireInNewTransactionAsync(
        SqlServerTestHarness harness, string resource, SqlServerAppLockMode mode, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await using var worker = await BeginAsync(harness);
        await worker.Transaction.AcquireAppLockAsync(resource, mode, timeout, cancellationToken);
        var held = await LockModeAsync(worker.Transaction, resource);
        await worker.Transaction.CommitAsync(CancellationToken.None);
        return held;
    }

    private static Task<string> LockModeAsync(IInquiryTransaction transaction, string resource)
        => transaction.ExecuteScalarAsync<string>($"SELECT APPLOCK_MODE('public', {resource}, 'Transaction')");

    // Polls from the observer's connection until SQL Server shows an application-lock request
    // that waits in this database. A waiter task that ends first fails the test.
    private static async Task WaitUntilBlockedAsync(IInquiryTransaction observer, Task waiter)
    {
        using var timeout = new CancellationTokenSource(_completesWithin);
        while (true)
        {
            if (waiter.IsCompleted)
            {
                await waiter;
                Assert.Fail("The waiter finished while another transaction held the lock.");
            }

            var waits = await observer.ExecuteScalarAsync<int>(
                $"SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()");
            if (waits > 0)
            {
                return;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class ScopedTransaction(AsyncServiceScope scope, IInquiryTransaction transaction) : IAsyncDisposable
    {
        public IInquiryTransaction Transaction { get; } = transaction;

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await scope.DisposeAsync();
        }
    }
}
