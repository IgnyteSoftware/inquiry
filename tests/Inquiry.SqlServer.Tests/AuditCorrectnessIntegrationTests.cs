using Inquiry.Entities;
using Inquiry.SqlServer.Tests.Fixtures;
using Inquiry.Stores;
using Microsoft.Data.SqlClient;

namespace Inquiry.SqlServer.Tests;

[InquiryTable("AcAuthors")]
public sealed class AcAuthor
{
    [InquiryKey(Length = 20)] public string Code { get; set; } = string.Empty;
    [InquiryRelation(nameof(AcBook.OwnerCode))] public List<AcBook> Owned { get; set; } = new();
    [InquiryManyToMany(typeof(AcLink), nameof(AcLink.AuthorCode), nameof(AcLink.BookCode))] public List<AcBook> Linked { get; set; } = new();
}

[InquiryTable("AcBooks")]
public sealed class AcBook
{
    [InquiryKey(Length = 20)] public string Code { get; set; } = string.Empty;
    [InquiryColumn(Length = 20)] public string OwnerCode { get; set; } = string.Empty;
    [InquiryRelation(nameof(OwnerCode))] public AcAuthor? Owner { get; set; }
}

[InquiryTable("AcLinks")]
public sealed class AcLink
{
    [InquiryKey(Length = 20)] public string AuthorCode { get; set; } = string.Empty;
    [InquiryKey(Length = 20)] public string BookCode { get; set; } = string.Empty;
}

[InquiryTable("AcRevisions")]
public sealed class AcRevision
{
    [InquiryKey] public int Id { get; set; }
    [InquiryConcurrencyToken] public uint Rev { get; set; }
    [InquiryColumn(Length = 30)] public string Title { get; set; } = string.Empty;
}

[InquiryTable("AcSmallRevisions")]
public sealed class AcSmallRevision
{
    [InquiryKey] public int Id { get; set; }
    [InquiryConcurrencyToken] public sbyte Rev { get; set; }
    [InquiryColumn(Length = 30)] public string Title { get; set; } = string.Empty;
}

[InquiryTable("AcUpsertItems")]
public sealed class AcUpsertItem
{
    [InquiryKey(IsGenerated = true)] public int? Id { get; set; }
    [InquiryColumn(Length = 5)] public string Code { get; set; } = string.Empty;
}

[InquiryTable("AcUpsertAnchor")]
public sealed class AcUpsertAnchor
{
    [InquiryKey] public int Id { get; set; }
    [InquiryColumn(Length = 20)] public string Note { get; set; } = string.Empty;
}

[InquiryTable("AcClientUpsertItems")]
public sealed class AcClientUpsertItem
{
    [InquiryKey] public int Id { get; set; }
    [InquiryColumn(Length = 5)] public string Code { get; set; } = string.Empty;
}

#pragma warning disable IDE1006
[InquiryTable("AcReservedParamItems")]
public sealed class AcReservedParamItem
{
    [InquiryKey(IsGenerated = true)] public int? Id { get; set; }
    [InquiryColumn] public int _inquiry_started_transaction { get; set; }
    [InquiryColumn] public int _inquiry_savepoint_created { get; set; }
    [InquiryColumn(Length = 20)] public string _inquiry_savepoint { get; set; } = string.Empty;
    [InquiryColumn] public int _inquiry_identity_insert { get; set; }
}
#pragma warning restore IDE1006

public partial class AcAuthorStore : InquiryStore<AcAuthor>
{
    [InquirySelectAllEager] public partial Task<IReadOnlyList<AcAuthor>> AllAsync(CancellationToken ct = default);
    [InquirySelectOneByKeyEager] public partial Task<AcAuthor?> GetAsync(string code, CancellationToken ct = default);
}

public partial class AcBookStore : InquiryStore<AcBook>
{
    [InquirySelectAllEager] public partial Task<IReadOnlyList<AcBook>> AllAsync(CancellationToken ct = default);
    [InquirySelectOneByKeyEager] public partial Task<AcBook?> GetAsync(string code, CancellationToken ct = default);
}

public partial class AcRevisionStore : InquiryStore<AcRevision>
{
    [InquiryUpdate] public partial Task<bool> SaveAsync(AcRevision row, CancellationToken ct = default);
    [InquirySelectOneByKey] public partial Task<AcRevision?> GetAsync(int id, CancellationToken ct = default);
}

public partial class AcSmallRevisionStore : InquiryStore<AcSmallRevision>
{
    [InquiryUpdate] public partial Task<bool> SaveAsync(AcSmallRevision row, CancellationToken ct = default);
    [InquirySelectOneByKey] public partial Task<AcSmallRevision?> GetAsync(int id, CancellationToken ct = default);
}

public partial class AcUpsertItemStore : InquiryStore<AcUpsertItem>
{
    [InquiryUpsert] public partial Task<int> UpsertAsync(AcUpsertItem item, CancellationToken ct = default);
    [InquiryUpsert] public partial Task<AcUpsertItem?> UpsertReturningAsync(AcUpsertItem item, CancellationToken ct = default);
}

public partial class AcUpsertAnchorStore : InquiryStore<AcUpsertAnchor>
{
    [InquiryInsert] public partial Task<int> InsertAsync(AcUpsertAnchor item, CancellationToken ct = default);
    [InquirySelectOneByKey] public partial Task<AcUpsertAnchor?> GetAsync(int id, CancellationToken ct = default);
}

public partial class AcClientUpsertItemStore : InquiryStore<AcClientUpsertItem>
{
    [InquiryUpsert] public partial Task<int> UpsertAsync(AcClientUpsertItem item, CancellationToken ct = default);
    [InquiryUpsert] public partial Task<AcClientUpsertItem?> UpsertReturningAsync(AcClientUpsertItem item, CancellationToken ct = default);
}

public partial class AcReservedParamItemStore : InquiryStore<AcReservedParamItem>
{
    [InquiryUpsert] public partial Task<int> UpsertAsync(AcReservedParamItem item, CancellationToken ct = default);
    [InquiryUpsert] public partial Task<AcReservedParamItem?> UpsertReturningAsync(AcReservedParamItem item, CancellationToken ct = default);
}

[Collection(SqlServerCollection.Name)]
public sealed class AuditCorrectnessIntegrationTests
{
    private const string Ddl = """
        CREATE TABLE [AcAuthors] ([Code] VARCHAR(20) COLLATE Latin1_General_100_CI_AS NOT NULL PRIMARY KEY);
        CREATE TABLE [AcBooks] ([Code] VARCHAR(20) COLLATE Latin1_General_100_CI_AS NOT NULL PRIMARY KEY, [OwnerCode] VARCHAR(20) COLLATE Latin1_General_100_CI_AS NOT NULL REFERENCES [AcAuthors]([Code]));
        CREATE TABLE [AcLinks] ([AuthorCode] VARCHAR(20) COLLATE Latin1_General_100_CI_AS NOT NULL REFERENCES [AcAuthors]([Code]), [BookCode] VARCHAR(20) COLLATE Latin1_General_100_CI_AS NOT NULL REFERENCES [AcBooks]([Code]), PRIMARY KEY ([AuthorCode], [BookCode]));
        CREATE TABLE [AcRevisions] ([Id] INT NOT NULL PRIMARY KEY, [Rev] INT NOT NULL, [Title] VARCHAR(30) NOT NULL);
        CREATE TABLE [AcSmallRevisions] ([Id] INT NOT NULL PRIMARY KEY, [Rev] TINYINT NOT NULL, [Title] VARCHAR(30) NOT NULL);
        CREATE TABLE [AcUpsertItems] ([Id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY, [Code] VARCHAR(5) NOT NULL);
        CREATE TABLE [AcUpsertAnchor] ([Id] INT NOT NULL PRIMARY KEY, [Note] VARCHAR(20) NOT NULL);
        CREATE TABLE [AcClientUpsertItems] ([Id] INT NOT NULL PRIMARY KEY, [Code] VARCHAR(5) NOT NULL);
        CREATE TABLE [AcReservedParamItems] ([Id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY, [_inquiry_started_transaction] INT NOT NULL, [_inquiry_savepoint_created] INT NOT NULL, [_inquiry_savepoint] VARCHAR(20) NOT NULL, [_inquiry_identity_insert] INT NOT NULL);
        """;

    private readonly SqlServerContainerFixture _fixture;

    public AuditCorrectnessIntegrationTests(SqlServerContainerFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public async Task EagerLoadMatchesCaseInsensitiveAndTrailingSpaceKeysAcrossDirectAndManyToMany()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl + """
            INSERT INTO [AcAuthors] VALUES ('ALICE'), ('BOB');
            INSERT INTO [AcBooks] VALUES ('RED', 'alice'), ('GOLD', 'ALICE '), ('BLUE', 'BOB');
            INSERT INTO [AcLinks] VALUES ('alice', 'red'), ('ALICE ', 'GOLD'), ('BOB', 'BLUE');
            """, "ac_eager");

        var authors = harness.GetRequiredService<AcAuthorStore>();
        var books = harness.GetRequiredService<AcBookStore>();

        var allAuthors = await authors.AllAsync();
        var alice = Assert.Single(allAuthors, static a => a.Code == "ALICE");
        var aliceByKey = await authors.GetAsync("ALICE");
        Assert.Equal(["GOLD", "RED"], alice.Owned.Select(static b => b.Code).Order());
        Assert.Equal(["GOLD", "RED"], aliceByKey!.Owned.Select(static b => b.Code).Order());
        Assert.Equal(["GOLD", "RED"], alice.Linked.Select(static b => b.Code).Order());
        Assert.Equal(["GOLD", "RED"], aliceByKey.Linked.Select(static b => b.Code).Order());

        var allBooks = await books.AllAsync();
        Assert.Equal(3, allBooks.Count);
        Assert.Equal("ALICE", allBooks.Single(static b => b.Code == "RED").Owner?.Code);
        Assert.Equal("ALICE", allBooks.Single(static b => b.Code == "GOLD").Owner?.Code);
        Assert.Equal("BOB", allBooks.Single(static b => b.Code == "BLUE").Owner?.Code);
    }

    [SkippableFact]
    public async Task UnsignedAndSignedByteConcurrencyTokensRefuseWrapAndOverflow()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl + """
            INSERT INTO [AcRevisions] VALUES (1, -1, 'original'), (2, 2147483647, 'signedmax');
            INSERT INTO [AcSmallRevisions] VALUES (1, 127, 'sbytemax'), (2, 255, 'sbyteneg1');
            """, "ac_conc");

        var revisions = harness.GetRequiredService<AcRevisionStore>();
        Assert.False(await revisions.SaveAsync(new AcRevision { Id = 1, Rev = uint.MaxValue, Title = "wrapped" }));
        Assert.False(await revisions.SaveAsync(new AcRevision { Id = 1, Rev = 0, Title = "stale" }));
        var keptMax = await revisions.GetAsync(1);
        Assert.Equal(uint.MaxValue, keptMax!.Rev);
        Assert.Equal("original", keptMax.Title);

        Assert.False(await revisions.SaveAsync(new AcRevision { Id = 2, Rev = int.MaxValue, Title = "overflowed" }));
        var keptSignedMax = await revisions.GetAsync(2);
        Assert.Equal((uint)int.MaxValue, keptSignedMax!.Rev);
        Assert.Equal("signedmax", keptSignedMax.Title);

        var small = harness.GetRequiredService<AcSmallRevisionStore>();
        Assert.False(await small.SaveAsync(new AcSmallRevision { Id = 1, Rev = sbyte.MaxValue, Title = "wrapped" }));
        Assert.False(await small.SaveAsync(new AcSmallRevision { Id = 2, Rev = -1, Title = "overflowed" }));
        Assert.Equal("sbytemax", (await small.GetAsync(1))!.Title);
        Assert.Equal("sbyteneg1", (await small.GetAsync(2))!.Title);
    }

    [SkippableFact]
    public async Task UpsertFailureInsideCallerTransactionDoesNotLeakTrancountOrIdentityInsert()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl, "ac_upsert");
        var inquiry = harness.GetRequiredService<IInquiry>();
        var items = harness.GetRequiredService<AcUpsertItemStore>();
        var clientItems = harness.GetRequiredService<AcClientUpsertItemStore>();
        var anchors = harness.GetRequiredService<AcUpsertAnchorStore>();

        await using (var tx = await inquiry.BeginTransactionAsync())
        {
            await anchors.InsertAsync(new AcUpsertAnchor { Id = 1, Note = "before" });

            var identityEx = await Assert.ThrowsAsync<SqlException>(() =>
                items.UpsertReturningAsync(new AcUpsertItem { Id = 10, Code = "123456" }));
            Assert.Equal(2628, identityEx.Number);

            await tx.ExecuteAsync(
                $"IF XACT_STATE() <> 1 THROW 51001, 'Expected committable caller transaction', 1; IF @@TRANCOUNT <> 1 THROW 51002, 'Expected single caller transaction', 1;");

            // A generated-key insert omits [Id], which raises SQL Server error 545 if IDENTITY_INSERT leaked ON.
            var generated = await items.UpsertReturningAsync(new AcUpsertItem { Id = null, Code = "AUTO" });
            Assert.NotNull(generated?.Id);

            var clientEx = await Assert.ThrowsAsync<SqlException>(() =>
                clientItems.UpsertAsync(new AcClientUpsertItem { Id = 1, Code = "123456" }));
            Assert.Equal(2628, clientEx.Number);

            var clientReturningEx = await Assert.ThrowsAsync<SqlException>(() =>
                clientItems.UpsertReturningAsync(new AcClientUpsertItem { Id = 2, Code = "123456" }));
            Assert.Equal(2628, clientReturningEx.Number);

            await tx.ExecuteAsync(
                $"IF XACT_STATE() <> 1 THROW 51003, 'Expected committable caller transaction after client upsert', 1; IF @@TRANCOUNT <> 1 THROW 51004, 'Expected single caller transaction after client upsert', 1;");

            var recovered = await clientItems.UpsertReturningAsync(new AcClientUpsertItem { Id = 1, Code = "OK" });
            Assert.Equal("OK", recovered!.Code);
            await tx.CommitAsync();
        }

        // Verify the caller's commit actually persisted on a fresh connection (not silently rolled back).
        Assert.Equal("before", (await anchors.GetAsync(1))?.Note);
    }

    [SkippableFact]
    public async Task UpsertAllocatesLocalVariablesWithoutCollidingWithEntityParameterNames()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl, "ac_reserved");
        var store = harness.GetRequiredService<AcReservedParamItemStore>();

        var inserted = await store.UpsertReturningAsync(new AcReservedParamItem
        {
            Id = 7,
            _inquiry_started_transaction = 11,
            _inquiry_savepoint_created = 22,
            _inquiry_savepoint = "alpha",
            _inquiry_identity_insert = 33,
        });
        Assert.NotNull(inserted);
        Assert.Equal(7, inserted.Id);
        Assert.Equal(11, inserted._inquiry_started_transaction);
        Assert.Equal("alpha", inserted._inquiry_savepoint);

        Assert.Equal(1, await store.UpsertAsync(new AcReservedParamItem
        {
            Id = 7,
            _inquiry_started_transaction = 44,
            _inquiry_savepoint_created = 55,
            _inquiry_savepoint = "beta",
            _inquiry_identity_insert = 66,
        }));
    }

    [SkippableFact]
    public async Task UpsertFailureUnderXactAbortPreservesOriginalErrorAndCleansUpIdentityInsert()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl, "ac_xactabort");
        var inquiry = harness.GetRequiredService<IInquiry>();
        var items = harness.GetRequiredService<AcUpsertItemStore>();

        await using (var tx = await inquiry.BeginTransactionAsync())
        {
            await tx.ExecuteAsync($"SET XACT_ABORT ON;");

            // With XACT_ABORT ON, XACT_STATE() is -1 inside CATCH; the wrapper must skip savepoint
            // rollback (avoiding error 3931), clear IDENTITY_INSERT, and rethrow the original error 2628.
            var ex = await Assert.ThrowsAsync<SqlException>(() =>
                items.UpsertReturningAsync(new AcUpsertItem { Id = 10, Code = "123456" }));
            Assert.Equal(2628, ex.Number);

            await tx.ExecuteAsync(
                $"IF XACT_STATE() <> 0 THROW 51005, 'Expected XACT_ABORT rollback to end transaction', 1; IF @@TRANCOUNT <> 0 THROW 51006, 'Expected zero open transactions after XACT_ABORT', 1;");

            // Verify IDENTITY_INSERT was cleared even when XACT_STATE() was -1 inside CATCH.
            var generated = await items.UpsertReturningAsync(new AcUpsertItem { Id = null, Code = "AUTO" });
            Assert.NotNull(generated?.Id);
        }
    }
}
