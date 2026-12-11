using System.Data;
using Inquiry.Entities;
using Inquiry.Stores;

namespace Inquiry.Tests.HandwrittenQueries;

// Lower-case names let the same unquoted SQL run on every dialect, because PostgreSQL folds unquoted
// names to lower case and Oracle does not quote these names.
[InquiryTable("query_item")]
public sealed class QueryItem
{
    [InquiryKey("id")]
    public int Id { get; set; }

    [InquiryColumn("name", Length = 50)]
    public string Name { get; set; } = string.Empty;

    [InquiryColumn("score")]
    public int Score { get; set; }

    [InquiryColumn("recorded_at")]
    public DateTime RecordedAt { get; set; }
}

[InquiryAdHoc]
public sealed class QueryItemSummary
{
    public string Name { get; set; } = string.Empty;

    public int Score { get; set; }
}

public partial class QueryItemStore : InquiryStore<QueryItem>
{
    private const string FromMinScore = " FROM query_item WHERE score >= @minScore AND name <> '@nobody'";

    [InquiryInsert]
    public partial Task<int> InsertAsync(QueryItem item, CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT name AS Name, score AS Score" + FromMinScore + " ORDER BY score")]
    public partial Task<IReadOnlyList<QueryItemSummary>> ListAsync(int minScore, CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT score, id, recorded_at, name FROM query_item WHERE id = @id")]
    public partial Task<QueryItem?> FindAsync(int id, CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT COUNT(*)" + FromMinScore)]
    public partial Task<long> CountAsync(int minScore, CancellationToken cancellationToken = default);

    // The parameters are declared in the opposite order to the SQL, so only name binding passes.
    [InquiryQuery("UPDATE query_item SET score = score + @delta WHERE name = @name")]
    public partial Task<int> AddScoreAsync(string name, int delta, CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT name AS Name, score AS Score FROM query_item WHERE name = @name ORDER BY score")]
    public partial Task<IReadOnlyList<QueryItemSummary>> FindByAnsiNameAsync(
        [InquiryParameter(DbType = DbType.AnsiString, Length = 50)] string name,
        CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT name AS Name, score AS Score FROM query_item WHERE recorded_at >= @since ORDER BY score")]
    public partial Task<IReadOnlyList<QueryItemSummary>> ListSinceAsync(
        [InquiryParameter(DbType = DbType.DateTime)] DateTime since,
        CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT name AS Name, score AS Score FROM query_item WHERE id IN (@ids) ORDER BY id")]
    public partial Task<IReadOnlyList<QueryItemSummary>> ListByIdsAsync(
        IReadOnlyList<int>? ids,
        CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT name AS Name, score AS Score FROM query_item WHERE id IN (@ids) ORDER BY id")]
    public partial Task<IReadOnlyList<QueryItemSummary>> ListByEnumerableIdsAsync(
        IEnumerable<int> ids,
        CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT name AS Name, score AS Score FROM query_item WHERE id NOT IN (@excluded) ORDER BY id")]
    public partial Task<IReadOnlyList<QueryItemSummary>> ListExcludingIdsAsync(
        IReadOnlyList<int>? excluded,
        CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT name AS Name, score AS Score FROM query_item WHERE name IN (@names) ORDER BY score")]
    public partial Task<IReadOnlyList<QueryItemSummary>> ListByNamesAsync(
        [InquiryParameter(Length = 50)] IReadOnlyList<string>? names,
        CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT name AS Name, score AS Score FROM query_item WHERE id IN (@ids) AND score >= @minScore ORDER BY id")]
    public partial Task<IReadOnlyList<QueryItemSummary>> ListByIdsAndMinScoreAsync(
        IReadOnlyList<int> ids,
        int minScore,
        CancellationToken cancellationToken = default);

    [InquiryQuery("SELECT COUNT(*) FROM query_item WHERE id IN (@values) OR score IN (@values)")]
    public partial Task<long> CountByIdOrScoreAsync(
        IReadOnlyList<int> values,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Shared live checks for #620 and #637. Each <c>[InquiryQuery]</c> return shape runs on the real engine,
/// binds its parameters by name (including declared <see cref="DbType"/> overrides) and joins an active
/// <c>ExecuteInTransactionAsync</c> transaction.
/// </summary>
internal static class HandwrittenQueryScenarios
{
    private static async Task SeedAsync(QueryItemStore store)
    {
        await store.InsertAsync(new QueryItem { Id = 1, Name = "alpha", Score = 10, RecordedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Unspecified) });
        await store.InsertAsync(new QueryItem { Id = 2, Name = "beta", Score = 20, RecordedAt = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Unspecified) });
        await store.InsertAsync(new QueryItem { Id = 3, Name = "gamma", Score = 30, RecordedAt = new DateTime(2024, 1, 3, 0, 0, 0, DateTimeKind.Unspecified) });
    }

    internal static async Task ReturnShapesBindByNameAsync(QueryItemStore store)
    {
        await SeedAsync(store);

        var rows = await store.ListAsync(20);
        Assert.Equal(["beta", "gamma"], rows.Select(static row => row.Name));
        Assert.Equal([20, 30], rows.Select(static row => row.Score));

        var found = await store.FindAsync(2);
        Assert.NotNull(found);
        Assert.Equal((2, "beta", 20), (found.Id, found.Name, found.Score));
        Assert.Null(await store.FindAsync(99));

        Assert.Equal(2L, await store.CountAsync(20));
        Assert.Equal(1, await store.AddScoreAsync("alpha", 15));
        Assert.Equal(3L, await store.CountAsync(20));
    }

    internal static async Task CallsJoinTheActiveTransactionAsync(IInquiry inquiry, QueryItemStore store)
    {
        await SeedAsync(store);

        var rollback = await Assert.ThrowsAsync<InvalidOperationException>(() => inquiry.ExecuteInTransactionAsync(async _ =>
        {
            Assert.Equal(1, await store.AddScoreAsync("alpha", 100));

            // Only a command on the transaction's connection sees the uncommitted update.
            Assert.Equal(1L, await store.CountAsync(100));
            throw new InvalidOperationException("roll back");
        }));

        Assert.Equal("roll back", rollback.Message);
        Assert.Equal(0L, await store.CountAsync(100));
    }

    internal static async Task DeclaredDbTypeReturnsMatchingRowsAsync(QueryItemStore store)
    {
        await SeedAsync(store);

        var byName = await store.FindByAnsiNameAsync("beta");
        var single = Assert.Single(byName);
        Assert.Equal(("beta", 20), (single.Name, single.Score));
        Assert.Empty(await store.FindByAnsiNameAsync("missing"));

        var since = await store.ListSinceAsync(new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Unspecified));
        Assert.Equal(["beta", "gamma"], since.Select(static row => row.Name));
        Assert.Equal([20, 30], since.Select(static row => row.Score));
        Assert.Empty(await store.ListSinceAsync(new DateTime(2024, 1, 4, 0, 0, 0, DateTimeKind.Unspecified)));
    }

    internal static async Task CollectionParametersFilterInAndNotInAsync(QueryItemStore store)
    {
        await SeedAsync(store);

        // Short lists exercise scalar IN-list buckets (1, 2, 3->4); > 128 exercises the collection transport on every provider.
        Assert.Equal(["beta"], (await store.ListByIdsAsync([2])).Select(static row => row.Name));
        Assert.Equal(["alpha", "gamma"], (await store.ListByIdsAsync([1, 3])).Select(static row => row.Name));
        Assert.Equal(["alpha", "beta", "gamma"], (await store.ListByIdsAsync([1, 2, 3])).Select(static row => row.Name));
        var longIds = Enumerable.Range(1, 130).ToArray();
        Assert.Equal(["alpha", "beta", "gamma"], (await store.ListByIdsAsync(longIds)).Select(static row => row.Name));

        // Lazy IEnumerable has no non-enumerated count and always runs through the collection transport.
        Assert.Equal(["alpha", "gamma"], (await store.ListByEnumerableIdsAsync(YieldIds())).Select(static row => row.Name));

        // Empty and null collections never emit invalid IN () SQL.
        Assert.Empty(await store.ListByIdsAsync(Array.Empty<int>()));
        Assert.Empty(await store.ListByIdsAsync(null));

        // NOT IN excludes listed rows and returns all rows for an empty or null list.
        Assert.Equal(["beta"], (await store.ListExcludingIdsAsync([1, 3])).Select(static row => row.Name));
        Assert.Equal(["alpha", "beta", "gamma"], (await store.ListExcludingIdsAsync(Array.Empty<int>())).Select(static row => row.Name));
        Assert.Equal(["alpha", "beta", "gamma"], (await store.ListExcludingIdsAsync(null)).Select(static row => row.Name));

        // String collection always uses the collection transport.
        Assert.Equal(["alpha", "gamma"], (await store.ListByNamesAsync(["gamma", "alpha"])).Select(static row => row.Name));
        Assert.Empty(await store.ListByNamesAsync(Array.Empty<string>()));
        Assert.Empty(await store.ListByNamesAsync(null));

        // Mixed collection + scalar parameter and repeated collection parameter.
        Assert.Equal(["beta", "gamma"], (await store.ListByIdsAndMinScoreAsync([1, 2, 3], 20)).Select(static row => row.Name));
        Assert.Equal(2L, await store.CountByIdOrScoreAsync([1, 20]));

        static IEnumerable<int> YieldIds()
        {
            yield return 1;
            yield return 3;
        }
    }
}
