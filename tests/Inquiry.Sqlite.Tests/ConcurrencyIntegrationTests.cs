using Inquiry.DependencyInjection;
using Inquiry.Entities;
using Inquiry.Sqlite.DependencyInjection;
using Inquiry.Sqlite.Tests.Fixtures;
using Inquiry.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Inquiry.Sqlite.Tests;

[InquiryTable("ByteVersionDoc")]
public sealed class ByteVersionDoc
{
    [InquiryKey] public int Id { get; set; }
    [InquiryColumn] public string Title { get; set; } = string.Empty;
    [InquiryColumn, InquirySoftDelete] public bool Deleted { get; set; }
    [InquiryConcurrencyToken] public byte Version { get; set; }
}

public partial class ByteVersionDocStore : InquiryStore<ByteVersionDoc>
{
    [InquiryUpdate]
    public partial Task<bool> UpdateAsync(ByteVersionDoc doc, CancellationToken cancellationToken = default);

    [InquiryUpdate]
    public partial Task<ByteVersionDoc?> ReturningAsync(ByteVersionDoc doc, CancellationToken cancellationToken = default);

    [InquirySelectOneByKey]
    public partial Task<ByteVersionDoc?> ReadAsync(int id, CancellationToken cancellationToken = default);

    [InquiryDelete]
    public partial Task<bool> ArchiveAsync(ByteVersionDoc doc, CancellationToken cancellationToken = default);

    [InquiryRestoreOneByKey]
    public partial Task<bool> RestoreAsync(int id, CancellationToken cancellationToken = default);
}

[InquiryTable("VersionedDoc")]
public sealed class VersionedDoc
{
    [InquiryKey(IsGenerated = true)]
    public long Id { get; set; }

    [InquiryColumn("Title")]
    public string Title { get; set; } = string.Empty;

    [InquiryConcurrencyToken]
    public int Version { get; set; }
}

public partial class VersionedDocStore : InquiryStore<VersionedDoc>
{
    [InquiryInsert]
    public partial Task<VersionedDoc?> InsertAsync(VersionedDoc doc, CancellationToken cancellationToken = default);

    [InquirySelectOneByKey]
    public partial Task<VersionedDoc?> ByIdAsync(long id, CancellationToken cancellationToken = default);

    [InquiryUpdate]
    public partial Task<bool> UpdateAsync(VersionedDoc doc, CancellationToken cancellationToken = default);

    [InquiryDelete]
    public partial Task<bool> DeleteAsync(VersionedDoc doc, CancellationToken cancellationToken = default);
}

/// <summary>
/// End-to-end optimistic-concurrency behaviour against real SQLite: an ORM-managed version is bumped
/// on a successful update, a stale version makes update/delete a no-op (false by default, throwing
/// when <c>ThrowOnConcurrencyConflict</c> is enabled), and the version composes into the WHERE so the
/// row is matched only when the in-memory version still equals the stored one.
/// </summary>
public sealed class ConcurrencyIntegrationTests
{
    private const string ByteVersionDdl =
        "CREATE TABLE ByteVersionDoc (Id INTEGER PRIMARY KEY, Title TEXT, Deleted INTEGER NOT NULL, Version INTEGER NOT NULL);" +
        "INSERT INTO ByteVersionDoc VALUES (1, 'initial', 0, 254), (2, 'archived', 1, 255);";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExhaustedVersionLeavesTheLastReadableRevisionIntact(bool returning)
    {
        await using var harness = await SqliteTestHarness.CreateAsync(ByteVersionDdl, "ByteVersion");
        var store = harness.GetRequiredService<ByteVersionDocStore>();
        var doc = await store.ReturningAsync(new ByteVersionDoc { Id = 1, Title = "last", Version = 254 });
        Assert.Equal(byte.MaxValue, doc!.Version);
        doc.Title = "overflow";
        if (returning)
        {
            Assert.Null(await store.ReturningAsync(doc));
        }
        else
        {
            Assert.False(await store.UpdateAsync(doc));
        }

        var saved = await store.ReadAsync(1);
        Assert.Equal(byte.MaxValue, saved!.Version);
        Assert.Equal("last", saved.Title);
    }

    [Fact]
    public async Task ExhaustedVersionBlocksArchiveAndRestore()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(ByteVersionDdl, "ByteVersion");
        var store = harness.GetRequiredService<ByteVersionDocStore>();
        var doc = await store.ReturningAsync(new ByteVersionDoc { Id = 1, Version = 254 });
        Assert.False(await store.ArchiveAsync(doc!));
        Assert.False(await store.RestoreAsync(2));
        Assert.Equal(byte.MaxValue, (await store.ReadAsync(1))!.Version);
        Assert.Equal(255L, await harness.ExecuteScalarAsync("SELECT Version FROM ByteVersionDoc WHERE Id = 2 AND Deleted = 1"));
    }

    private const string Ddl =
        "CREATE TABLE VersionedDoc (Id INTEGER PRIMARY KEY AUTOINCREMENT, Title TEXT NOT NULL, Version INTEGER NOT NULL DEFAULT 0);";

    [Fact]
    public async Task SuccessfulUpdateBumpsVersion()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(Ddl, "Concurrency");
        var store = harness.GetRequiredService<VersionedDocStore>();
        var doc = await store.InsertAsync(new VersionedDoc { Title = "v0" });

        doc!.Title = "v1";
        Assert.True(await store.UpdateAsync(doc));

        var reloaded = await store.ByIdAsync(doc.Id);
        Assert.Equal(1, reloaded!.Version);
        Assert.Equal("v1", reloaded.Title);
    }

    [Fact]
    public async Task StaleUpdateReturnsFalseAndDoesNotApply()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(Ddl, "Concurrency");
        var store = harness.GetRequiredService<VersionedDocStore>();
        var stale = await store.InsertAsync(new VersionedDoc { Title = "v0" });

        // A concurrent writer advances the row to Version 1.
        var fresh = await store.ByIdAsync(stale!.Id);
        fresh!.Title = "winner";
        Assert.True(await store.UpdateAsync(fresh));

        // The stale copy (still Version 0) must not overwrite the winner.
        stale.Title = "loser";
        Assert.False(await store.UpdateAsync(stale));

        var reloaded = await store.ByIdAsync(stale.Id);
        Assert.Equal("winner", reloaded!.Title);
        Assert.Equal(1, reloaded.Version);
    }

    [Fact]
    public async Task StaleDeleteReturnsFalseAndCurrentDeleteSucceeds()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(Ddl, "Concurrency");
        var store = harness.GetRequiredService<VersionedDocStore>();
        var stale = await store.InsertAsync(new VersionedDoc { Title = "v0" });

        var fresh = await store.ByIdAsync(stale!.Id);
        fresh!.Title = "bumped";
        await store.UpdateAsync(fresh); // row now Version 1

        Assert.False(await store.DeleteAsync(stale)); // stale Version 0 — no match
        Assert.NotNull(await store.ByIdAsync(stale.Id));

        var current = await store.ByIdAsync(stale.Id);
        Assert.True(await store.DeleteAsync(current!)); // current Version 1 — deletes
        Assert.Null(await store.ByIdAsync(stale.Id));
    }

    [Fact]
    public async Task StaleUpdateThrowsWhenOptionEnabled()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(Ddl, "Concurrency");

        await using var throwing = new ServiceCollection()
            .AddInquiry(o => o.ThrowOnConcurrencyConflict = true, typeof(VersionedDocStore).Assembly)
            .AddInquirySqlite(harness.ConnectionString)
            .BuildServiceProvider();
        var store = throwing.GetRequiredService<VersionedDocStore>();

        var stale = await store.InsertAsync(new VersionedDoc { Title = "v0" });
        var fresh = await store.ByIdAsync(stale!.Id);
        fresh!.Title = "winner";
        await store.UpdateAsync(fresh); // row now Version 1

        stale.Title = "loser";
        await Assert.ThrowsAsync<InquiryConcurrencyException>(() => store.UpdateAsync(stale));
    }
}
