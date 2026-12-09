using Inquiry.Entities;
using Inquiry.SqlServer.Tests.Fixtures;
using Inquiry.Stores;
using Inquiry.Tests.UpdateReturning;

namespace Inquiry.SqlServer.Tests;

[InquiryTable("ReturningAccount")]
public sealed class ReturningAccount
{
    [InquiryKey]
    public int Id { get; set; }

    [InquiryColumn(SqlType = "decimal(19,4)")]
    public decimal Balance { get; set; }
}

public partial class ReturningAccountStore : InquiryStore<ReturningAccount>
{
    [InquiryInsert]
    public partial Task<int> InsertAsync(ReturningAccount account, CancellationToken cancellationToken = default);

    [InquiryUpdate]
    [InquirySet(nameof(ReturningAccount.Balance), "{Balance} + @amount")]
    [InquiryWhere(nameof(ReturningAccount.Id))]
    public partial Task<decimal?> DepositAsync(decimal amount, int id, CancellationToken cancellationToken = default);
}

public readonly struct LedgerTick
{
    public long Value { get; init; }
}

public sealed class LedgerTickConverter : IInquiryValueConverter<LedgerTick, long>
{
    public long ToProvider(LedgerTick model) => model.Value;
    public LedgerTick FromProvider(long provider) => new() { Value = provider };
}

[InquiryTable("ReturningLedger")]
public sealed class ReturningLedger
{
    [InquiryKey]
    public int Id { get; set; }

    [InquiryColumn]
    public required string Notes { get; set; }

    [InquiryColumn(Converter = typeof(LedgerTickConverter))]
    public LedgerTick Ticks { get; set; }

    [InquiryColumn, InquiryDateTimeKind(DateTimeKind.Utc)]
    public DateTime? SeenAt { get; set; }
}

public partial class ReturningLedgerStore : InquiryStore<ReturningLedger>
{
    [InquiryInsert]
    public partial Task<int> InsertAsync(ReturningLedger ledger, CancellationToken cancellationToken = default);

    [InquiryUpdate]
    [InquirySet(nameof(ReturningLedger.Ticks), "{Ticks} + 1")]
    [InquiryWhere(nameof(ReturningLedger.Id))]
    public partial Task<LedgerTick?> AdvanceAsync(int id, CancellationToken cancellationToken = default);

    [InquiryUpdate]
    [InquiryWhere(nameof(ReturningLedger.Id))]
    public partial Task<DateTime?> TouchAsync(DateTime? seenAt, int id, CancellationToken cancellationToken = default);
}

/// <summary>
/// Set-based updates that return changed values, read with SQL Server's OUTPUT INSERTED into a typed table
/// variable.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class UpdateReturningIntegrationTests
{
    private const string Ddl =
        "CREATE TABLE [ReturningCounter] ([Id] INT PRIMARY KEY, [Category] NVARCHAR(50) NOT NULL, [Hits] INT NOT NULL); " +
        "CREATE TABLE [ReturningAccount] ([Id] INT PRIMARY KEY, [Balance] DECIMAL(19,4) NOT NULL);";

    // CREATE TRIGGER must be alone in its batch, so it runs through EXEC.
    private const string LedgerDdl =
        "CREATE TABLE [ReturningLedger] ([Id] INT PRIMARY KEY, [Notes] NVARCHAR(MAX) NOT NULL, [Ticks] BIGINT NOT NULL, [SeenAt] DATETIME2(7) NULL); " +
        "CREATE TABLE [ReturningLedgerAudit] ([LedgerId] INT NOT NULL); " +
        "EXEC('CREATE TRIGGER TR_ReturningLedger_Update ON ReturningLedger AFTER UPDATE AS INSERT INTO ReturningLedgerAudit (LedgerId) SELECT Id FROM inserted;');";

    private readonly SqlServerContainerFixture _fixture;
    public UpdateReturningIntegrationTests(SqlServerContainerFixture fixture) => _fixture = fixture;

    private Task<SqlServerTestHarness> CreateAsync()
        => SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl, "updreturning");

    [SkippableFact]
    public async Task SingleValueReturnsTheNewValueOrNull()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await CreateAsync();
        await UpdateReturningScenarios.AssertSingleValueReturnsTheNewValueOrNullAsync(harness.GetRequiredService<ReturningCounterStore>());
    }

    [SkippableFact]
    public async Task ListReturnsOneEntryPerUpdatedRow()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await CreateAsync();
        await UpdateReturningScenarios.AssertListReturnsOneEntryPerUpdatedRowAsync(harness.GetRequiredService<ReturningCounterStore>());
    }

    [SkippableFact]
    public async Task RowsShowAChangedFilterColumn()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await CreateAsync();
        await UpdateReturningScenarios.AssertRowsShowAChangedFilterColumnAsync(harness.GetRequiredService<ReturningCounterStore>());
    }

    // The inferred DECIMAL(18,2) would round 0.0001 away. The table variable must take the declared SqlType.
    [SkippableFact]
    public async Task ReturnedValueKeepsTheDeclaredSqlType()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await CreateAsync();
        var store = harness.GetRequiredService<ReturningAccountStore>();
        await store.InsertAsync(new ReturningAccount { Id = 1, Balance = 1.2345m });

        Assert.Equal(1.2346m, await store.DepositAsync(0.0001m, 1));
    }

    // The value return outputs only its own column. It must still pass through the table variable, the
    // converter and the declared DateTimeKind.
    [SkippableFact]
    public async Task ValueReturnReadsOneColumnOnATableWithATrigger()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, LedgerDdl, "updreturningledger");
        var store = harness.GetRequiredService<ReturningLedgerStore>();
        var inquiry = harness.GetRequiredService<IInquiry>();
        await store.InsertAsync(new ReturningLedger { Id = 1, Notes = "wide", Ticks = new LedgerTick { Value = 5 } });

        Assert.Equal(6, (await store.AdvanceAsync(1))!.Value.Value);
        Assert.Null(await store.AdvanceAsync(99));

        var seenAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var touched = await store.TouchAsync(seenAt, 1);
        Assert.Equal(seenAt, touched);
        Assert.Equal(DateTimeKind.Utc, touched!.Value.Kind);
        Assert.Null(await store.TouchAsync(seenAt, 99));

        Assert.Equal(2, await inquiry.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM ReturningLedgerAudit"));
    }
}
