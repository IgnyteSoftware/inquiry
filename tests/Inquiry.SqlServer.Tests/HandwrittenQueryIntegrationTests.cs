using System.Data;
using Inquiry.Entities;
using Inquiry.SqlServer.Tests.Fixtures;
using Inquiry.Stores;
using Inquiry.Tests.HandwrittenQueries;

namespace Inquiry.SqlServer.Tests;

[InquiryTable("query_checkin")]
public sealed class QueryCheckIn
{
    [InquiryKey("id")]
    public int Id { get; set; }

    [InquiryColumn("checked_in")]
    public DateTime CheckedIn { get; set; }
}

[InquiryAdHoc]
public sealed class QueryCheckInMatchedRow
{
    public int Id { get; set; }

    public DateTime CheckedIn { get; set; }
}

[InquiryAdHoc]
public sealed class QuerySchemaProbeRow
{
    public int SchemaId { get; set; }

    public bool IsLive { get; set; }
}

public partial class QueryCheckInStore : InquiryStore<QueryCheckIn>
{
    private const string ParameterType = "SELECT CAST(SQL_VARIANT_PROPERTY(@value, 'BaseType') AS NVARCHAR(128))";
    private const string CountAt = "SELECT COUNT(*) FROM query_checkin WHERE checked_in = @value";

    [InquiryInsert]
    public partial Task<int> InsertAsync(QueryCheckIn item, CancellationToken cancellationToken = default);

    [InquiryQuery(ParameterType)]
    public partial Task<string> DefaultTypeAsync(DateTime value, CancellationToken cancellationToken = default);

    [InquiryQuery(ParameterType)]
    public partial Task<string> DeclaredTypeAsync([InquiryParameter(DbType = DbType.DateTime)] DateTime value, CancellationToken cancellationToken = default);

    [InquiryQuery(CountAt)]
    public partial Task<long> CountDefaultAsync(DateTime value, CancellationToken cancellationToken = default);

    [InquiryQuery(CountAt)]
    public partial Task<long> CountDeclaredAsync([InquiryParameter(DbType = DbType.DateTime)] DateTime value, CancellationToken cancellationToken = default);

    [InquiryQuery("""
        DECLARE @Matched TABLE (id INT NOT NULL, checked_in DATETIME NOT NULL)
        INSERT INTO @Matched (id, checked_in)
        SELECT id, checked_in FROM query_checkin WHERE id >= @minId
        SELECT id AS Id, checked_in AS CheckedIn FROM @matched ORDER BY id
        """)]
    public partial Task<IReadOnlyList<QueryCheckInMatchedRow>> ListMatchedWithTableVariableAsync(int minId, CancellationToken cancellationToken = default);

    [InquiryQuery("""
        DECLARE @id int = SCHEMA_ID(@schema),
                @isDbo bit = CASE WHEN @schema = N'dbo' THEN 1 ELSE 0 END
        DECLARE @live bit = 0
        IF EXISTS (SELECT 1 FROM sys.tables WHERE schema_id = @id AND name = @tableName)
            SET @live = 1
        SELECT @id AS SchemaId, CAST(CASE WHEN @isDbo = 1 AND @live = 1 THEN 1 ELSE 0 END AS bit) AS IsLive
        """)]
    public partial Task<QuerySchemaProbeRow?> ProbeSchemaWithMultiDeclareAsync(string schema, string tableName, CancellationToken cancellationToken = default);
}

/// <summary>Live #620 checks for [InquiryQuery]. The scenarios live in tests/Shared.</summary>
[Collection(SqlServerCollection.Name)]
public sealed class HandwrittenQueryIntegrationTests
{
    private const string Ddl = "CREATE TABLE query_item (id INT PRIMARY KEY, name NVARCHAR(50) NOT NULL, score INT NOT NULL, recorded_at DATETIME2 NOT NULL)";

    private readonly SqlServerContainerFixture _fixture;
    public HandwrittenQueryIntegrationTests(SqlServerContainerFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public async Task ReturnShapesBindByName()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl, "query");
        await HandwrittenQueryScenarios.ReturnShapesBindByNameAsync(harness.GetRequiredService<QueryItemStore>());
    }

    [SkippableFact]
    public async Task CallsJoinTheActiveTransaction()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl, "query");
        await HandwrittenQueryScenarios.CallsJoinTheActiveTransactionAsync(harness.GetRequiredService<IInquiry>(), harness.GetRequiredService<QueryItemStore>());
    }

    [SkippableFact]
    public async Task DeclaredDbTypeReturnsMatchingRows()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl, "query");
        await HandwrittenQueryScenarios.DeclaredDbTypeReturnsMatchingRowsAsync(harness.GetRequiredService<QueryItemStore>());
    }

    [SkippableFact]
    public async Task CollectionParametersFilterInAndNotIn()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl, "query");
        await HandwrittenQueryScenarios.CollectionParametersFilterInAndNotInAsync(harness.GetRequiredService<QueryItemStore>());
    }

    // #637: a DATETIME column holds .003 as 1/300 s, so a datetime2 parameter of .003 does not equal it.
    [SkippableFact]
    public async Task DeclaredDbTypeBindsADateTimeParameterAsDatetime()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(
            _fixture.AdminConnectionString, "CREATE TABLE query_checkin (id INT PRIMARY KEY, checked_in DATETIME NOT NULL)", "querydt");
        var store = harness.GetRequiredService<QueryCheckInStore>();
        var checkedIn = new DateTime(2024, 1, 2, 3, 4, 5, 3, DateTimeKind.Unspecified);
        await store.InsertAsync(new QueryCheckIn { Id = 1, CheckedIn = checkedIn });

        Assert.Equal("datetime2", await store.DefaultTypeAsync(checkedIn));
        Assert.Equal("datetime", await store.DeclaredTypeAsync(checkedIn));
        Assert.Equal(0, await store.CountDefaultAsync(checkedIn));
        Assert.Equal(1, await store.CountDeclaredAsync(checkedIn));
    }

    // #661: SQL Server [InquiryQuery] accepts DECLARE scalar and table variables alongside bound parameters.
    [SkippableFact]
    public async Task DeclareLocalAndTableVariablesExecuteAgainstSqlServer()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(
            _fixture.AdminConnectionString, "CREATE TABLE query_checkin (id INT PRIMARY KEY, checked_in DATETIME NOT NULL)", "querydecl");
        var store = harness.GetRequiredService<QueryCheckInStore>();
        var t1 = new DateTime(2024, 1, 2, 3, 4, 5, 0, DateTimeKind.Unspecified);
        var t2 = new DateTime(2024, 1, 2, 4, 5, 6, 0, DateTimeKind.Unspecified);
        await store.InsertAsync(new QueryCheckIn { Id = 1, CheckedIn = t1 });
        await store.InsertAsync(new QueryCheckIn { Id = 2, CheckedIn = t2 });

        var matched = await store.ListMatchedWithTableVariableAsync(2);
        var row = Assert.Single(matched);
        Assert.Equal(2, row.Id);
        Assert.Equal(t2, row.CheckedIn);

        var probe = await store.ProbeSchemaWithMultiDeclareAsync("dbo", "query_checkin");
        Assert.NotNull(probe);
        Assert.True(probe.SchemaId > 0);
        Assert.True(probe.IsLive);
    }
}
