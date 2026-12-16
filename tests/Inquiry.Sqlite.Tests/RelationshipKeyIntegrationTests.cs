using System.Reflection;
using Inquiry.Entities;
using Inquiry.FeatureCatalog;
using Inquiry.Generated;
using Inquiry.Sqlite.Tests.Fixtures;
using Inquiry.Stores;
using Microsoft.Data.Sqlite;

namespace Inquiry.Sqlite.Tests;

[InquiryTable("EventSlot")]
public sealed class EventSlot
{
    [InquiryKey] public DateTimeOffset StartsAt { get; set; }
    [InquiryColumn] public string Name { get; set; } = string.Empty;
}

[InquiryTable("Venue")]
public sealed class Venue
{
    [InquiryKey] public string Code { get; set; } = string.Empty;
    [InquiryRelation(nameof(Booking.VenueCode))] public List<Booking> Bookings { get; set; } = new();
}

[InquiryTable("Booking")]
public sealed class Booking
{
    [InquiryKey] public int Id { get; set; }
    [InquiryColumn] public DateTimeOffset StartsAt { get; set; }
    [InquiryColumn] public string VenueCode { get; set; } = string.Empty;
    [InquiryRelation(nameof(StartsAt))] public EventSlot? Slot { get; set; }
    [InquiryRelation(nameof(VenueCode))] public Venue? Venue { get; set; }
}

public partial class BookingStore : InquiryStore<Booking>
{
    [InquirySelectOneByKeyEager]
    public partial Task<Booking?> GetAsync(int id, CancellationToken cancellationToken = default);

    [InquirySelectAllEager]
    public partial Task<IReadOnlyList<Booking>> AllAsync(CancellationToken cancellationToken = default);

    [InquirySelectAllEager]
    public partial IAsyncEnumerable<Booking> StreamAsync(CancellationToken cancellationToken = default);
}

public partial class VenueStore : InquiryStore<Venue>
{
    [InquirySelectOneByKeyEager]
    public partial Task<Venue?> GetAsync(string code, CancellationToken cancellationToken = default);

    [InquirySelectAllEager]
    public partial Task<IReadOnlyList<Venue>> AllAsync(CancellationToken cancellationToken = default);
}

[InquiryTable("M2mCollationAuthor")]
public sealed class M2mCollationAuthor
{
    [InquiryKey] public string Code { get; set; } = string.Empty;
    [InquiryManyToMany(typeof(M2mCollationLink), nameof(M2mCollationLink.AuthorCode), nameof(M2mCollationLink.BookCode))]
    public List<M2mCollationBook> Books { get; set; } = new();
}

[InquiryTable("M2mCollationBook")]
public sealed class M2mCollationBook
{
    [InquiryKey] public string Code { get; set; } = string.Empty;
}

[InquiryTable("M2mCollationLink")]
public sealed class M2mCollationLink
{
    [InquiryKey] public string AuthorCode { get; set; } = string.Empty;
    [InquiryKey] public string BookCode { get; set; } = string.Empty;
}

public partial class M2mCollationAuthorStore : InquiryStore<M2mCollationAuthor>
{
    [InquirySelectOneByKeyEager]
    public partial Task<M2mCollationAuthor?> GetAsync(string code, CancellationToken cancellationToken = default);

    [InquirySelectAllEager]
    public partial Task<IReadOnlyList<M2mCollationAuthor>> AllAsync(CancellationToken cancellationToken = default);
}

// #258: every name differs. The parent key property RegionId is column region_key, and the child
// foreign-key property RegionRef is column region_id. The relation names the property.
[InquiryTable("RkRegion")]
public sealed class RkRegion
{
    [InquiryKey("region_key")] public int RegionId { get; set; }
    [InquiryColumn("Name")] public string Name { get; set; } = string.Empty;

    [InquiryRelation(nameof(RkTerritory.RegionRef))]
    public List<RkTerritory> Territories { get; set; } = new();
}

[InquiryTable("RkTerritory")]
public sealed class RkTerritory
{
    [InquiryKey("territory_key")] public int TerritoryId { get; set; }
    [InquiryColumn("region_id")] public int RegionRef { get; set; }
    [InquiryColumn("Name")] public string Name { get; set; } = string.Empty;

    [InquiryRelation(nameof(RegionRef))]
    public RkRegion? Region { get; set; }
}

public partial class RkRegionStore : InquiryStore<RkRegion>
{
    [InquirySelectOneByKeyEager]
    public partial Task<RkRegion?> GetWithTerritoriesAsync(int regionId, CancellationToken cancellationToken = default);

    [InquirySelectAllEager]
    public partial IAsyncEnumerable<RkRegion> AllWithTerritoriesAsync(CancellationToken cancellationToken = default);
}

public partial class RkTerritoryStore : InquiryStore<RkTerritory>
{
    [InquirySelectOneByKeyEager]
    public partial Task<RkTerritory?> GetWithRegionAsync(int territoryId, CancellationToken cancellationToken = default);

    [InquirySelectAllEager]
    public partial IAsyncEnumerable<RkTerritory> AllWithRegionAsync(CancellationToken cancellationToken = default);
}

// #277: byte[] keys on an ordinary collection, a reference, and a many-to-many association. Every row is
// materialized separately, so equal keys arrive as different array instances.
[InquiryTable("BkDoc")]
public sealed class BkDoc
{
    [InquiryKey(Length = 4)] public byte[] Hash { get; set; } = Array.Empty<byte>();
    [InquiryColumn("Title")] public string Title { get; set; } = string.Empty;

    [InquiryRelation(nameof(BkNote.DocHash))]
    public List<BkNote> Notes { get; set; } = new();

    [InquiryManyToMany(typeof(BkDocTag), nameof(BkDocTag.DocHash), nameof(BkDocTag.TagHash))]
    public List<BkTag> Tags { get; set; } = new();
}

[InquiryTable("BkNote")]
public sealed class BkNote
{
    [InquiryKey] public int Id { get; set; }
    [InquiryColumn("DocHash", Length = 4)] public byte[]? DocHash { get; set; }

    [InquiryRelation(nameof(DocHash))]
    public BkDoc? Doc { get; set; }
}

[InquiryTable("BkTag")]
public sealed class BkTag
{
    [InquiryKey(Length = 4)] public byte[] Hash { get; set; } = Array.Empty<byte>();
    [InquiryColumn("Label")] public string Label { get; set; } = string.Empty;
}

[InquiryTable("BkDocTag")]
public sealed class BkDocTag
{
    [InquiryKey(Length = 4)] public byte[] DocHash { get; set; } = Array.Empty<byte>();
    [InquiryKey(Length = 4)] public byte[] TagHash { get; set; } = Array.Empty<byte>();
}

public partial class BkDocStore : InquiryStore<BkDoc>
{
    [InquirySelectAllEager]
    public partial IAsyncEnumerable<BkDoc> AllAsync(CancellationToken cancellationToken = default);
}

public partial class BkNoteStore : InquiryStore<BkNote>
{
    [InquirySelectAllEager]
    public partial IAsyncEnumerable<BkNote> AllAsync(CancellationToken cancellationToken = default);
}

// #486: a value converter on the foreign key only. SQLite stores a Guid as text, so the converted
// foreign key holds the same text as the native Guid key.
public sealed class OsGuidAsText : IInquiryValueConverter<Guid, string>
{
    public string ToProvider(Guid model) => model.ToString("D").ToUpperInvariant();
    public Guid FromProvider(string provider) => Guid.Parse(provider);
}

[InquiryTable("OsDoc")]
public sealed class OsDoc
{
    [InquiryKey] public Guid Id { get; set; }

    [InquiryRelation(nameof(OsNote.DocId))]
    public List<OsNote> Notes { get; set; } = new();
}

[InquiryTable("OsNote")]
public sealed class OsNote
{
    [InquiryKey] public int Id { get; set; }
    [InquiryColumn(Length = 36, Converter = typeof(OsGuidAsText))] public Guid DocId { get; set; }
}

[InquiryTable("OsShelf")]
public sealed class OsShelf
{
    [InquiryKey] public int Id { get; set; }

    [InquiryManyToMany(typeof(OsShelfDoc), nameof(OsShelfDoc.ShelfId), nameof(OsShelfDoc.DocId))]
    public List<OsDoc> Docs { get; set; } = new();
}

[InquiryTable("OsShelfDoc")]
public sealed class OsShelfDoc
{
    [InquiryKey] public int ShelfId { get; set; }
    [InquiryKey(Length = 36, Converter = typeof(OsGuidAsText))] public Guid DocId { get; set; }
}

public partial class OsDocStore : InquiryStore<OsDoc>
{
    [InquirySelectAllEager]
    public partial IAsyncEnumerable<OsDoc> AllAsync(CancellationToken cancellationToken = default);
}

public partial class OsShelfStore : InquiryStore<OsShelf>
{
    [InquirySelectAllEager]
    public partial IAsyncEnumerable<OsShelf> AllAsync(CancellationToken cancellationToken = default);
}

public sealed class RelationshipKeyIntegrationTests
{
    private const string BookingDdl =
        "CREATE TABLE EventSlot (StartsAt TEXT PRIMARY KEY, Name TEXT);" +
        "CREATE TABLE Venue (Code TEXT COLLATE NOCASE PRIMARY KEY);" +
        "CREATE TABLE Booking (Id INTEGER PRIMARY KEY, StartsAt TEXT REFERENCES EventSlot, VenueCode TEXT COLLATE NOCASE REFERENCES Venue);" +
        "INSERT INTO EventSlot VALUES ('2026-01-01 00:00:00+00:00','A'), ('2026-01-01 01:00:00+01:00','B');" +
        "INSERT INTO Venue VALUES ('ABC');" +
        "INSERT INTO Booking VALUES (1,'2026-01-01 00:00:00+00:00','abc'), (2,'2026-01-01 01:00:00+01:00','ABC');";

    [Fact]
    public async Task EagerReferenceReadsOneVenuePerDistinctKeySpelling()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(BookingDdl +
            "INSERT INTO Booking SELECT Id + 2, StartsAt, VenueCode FROM Booking;", "SharedVenue");
        var field = typeof(BookingStore).GetField("_sql_Venue_All", BindingFlags.NonPublic | BindingFlags.Static);
        var sql = Assert.IsType<string>(field?.GetRawConstantValue());
        Assert.Equal(2L, await harness.ExecuteScalarAsync("SELECT COUNT(*) FROM (" + sql + ")"));
        var bookings = await harness.GetRequiredService<BookingStore>().AllAsync();
        Assert.Equal(4, bookings.Count);
        Assert.All(bookings, static booking => Assert.Equal("ABC", booking.Venue?.Code));
    }

    [Fact]
    public async Task EagerReferencesMatchDatabaseEqualityForOffsetsAndCollation()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(BookingDdl, "Booking");
        var store = harness.GetRequiredService<BookingStore>();
        var streamed = new List<Booking>();
        await foreach (var booking in store.StreamAsync())
        {
            streamed.Add(booking);
        }

        foreach (var rows in new[] { await store.AllAsync(), streamed })
        {
            Assert.Equal(2, rows.Count);
            foreach (var row in rows)
            {
                var single = await store.GetAsync(row.Id);
                Assert.Equal(row.Id == 1 ? "A" : "B", single!.Slot!.Name);
                Assert.Equal(single.Slot.Name, row.Slot?.Name);
                Assert.Equal("ABC", single.Venue!.Code);
                Assert.Equal(single.Venue.Code, row.Venue?.Code);
                Assert.Equal(single.VenueCode, row.VenueCode);
            }
        }
    }

    [Fact]
    public async Task EagerCollectionUsesTheReferencedKeysCollation()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(BookingDdl, "Venue");
        var store = harness.GetRequiredService<VenueStore>();
        var venue = Assert.Single(await store.AllAsync());
        Assert.Equal([1, 2], venue.Bookings.Select(static b => b.Id).Order());
        var single = await store.GetAsync("Abc");
        Assert.Equal([1, 2], single!.Bookings.Select(static b => b.Id).Order());
    }

    [Fact]
    public async Task EagerManyToManyMatchesDatabaseCollationOnAllAndByKey()
    {
        const string ddl =
            "CREATE TABLE M2mCollationAuthor (Code TEXT COLLATE NOCASE NOT NULL PRIMARY KEY);" +
            "CREATE TABLE M2mCollationBook (Code TEXT COLLATE NOCASE NOT NULL PRIMARY KEY);" +
            "CREATE TABLE M2mCollationLink (AuthorCode TEXT NOT NULL REFERENCES M2mCollationAuthor(Code), BookCode TEXT NOT NULL REFERENCES M2mCollationBook(Code), PRIMARY KEY (AuthorCode, BookCode));" +
            "INSERT INTO M2mCollationAuthor VALUES ('ALICE'), ('BOB');" +
            "INSERT INTO M2mCollationBook VALUES ('RED'), ('BLUE');" +
            "INSERT INTO M2mCollationLink VALUES ('alice', 'red'), ('BOB', 'BLUE');";

        await using var harness = await SqliteTestHarness.CreateAsync(ddl, "M2mCollation");
        var store = harness.GetRequiredService<M2mCollationAuthorStore>();

        var all = await store.AllAsync();
        var alice = Assert.Single(all, static a => a.Code == "ALICE");
        var bob = Assert.Single(all, static a => a.Code == "BOB");
        Assert.Equal("RED", Assert.Single(alice.Books).Code);
        Assert.Equal("BLUE", Assert.Single(bob.Books).Code);

        var single = await store.GetAsync("Alice");
        Assert.Equal("RED", Assert.Single(single!.Books).Code);
    }

    private const string OneSidedConverterDdl =
        "CREATE TABLE OsDoc (Id TEXT NOT NULL PRIMARY KEY);" +
        "CREATE TABLE OsNote (Id INTEGER NOT NULL PRIMARY KEY, DocId TEXT NOT NULL);" +
        "CREATE TABLE OsShelf (Id INTEGER NOT NULL PRIMARY KEY);" +
        "CREATE TABLE OsShelfDoc (ShelfId INTEGER NOT NULL, DocId TEXT NOT NULL, PRIMARY KEY (ShelfId, DocId));" +
        "INSERT INTO OsDoc VALUES ('0A0B0C0D-0000-0000-0000-000000000001'), ('0A0B0C0D-0000-0000-0000-000000000002');" +
        "INSERT INTO OsNote VALUES (1, '0A0B0C0D-0000-0000-0000-000000000001');" +
        "INSERT INTO OsShelf VALUES (1);" +
        "INSERT INTO OsShelfDoc VALUES (1, '0A0B0C0D-0000-0000-0000-000000000001');";

    private const string RegionDdl =
        "CREATE TABLE RkRegion (region_key INTEGER NOT NULL PRIMARY KEY, Name TEXT NOT NULL);" +
        "CREATE TABLE RkTerritory (territory_key INTEGER NOT NULL PRIMARY KEY, region_id INTEGER NOT NULL, Name TEXT NOT NULL);" +
        "INSERT INTO RkRegion VALUES (1, 'North'), (2, 'South'), (3, 'Empty');" +
        "INSERT INTO RkTerritory VALUES (10, 1, 'N1'), (11, 1, 'N2'), (20, 2, 'S1');";

    private const string ByteKeyDdl =
        "CREATE TABLE BkDoc (Hash BLOB NOT NULL PRIMARY KEY, Title TEXT NOT NULL);" +
        "CREATE TABLE BkNote (Id INTEGER NOT NULL PRIMARY KEY, DocHash BLOB NULL);" +
        "CREATE TABLE BkTag (Hash BLOB NOT NULL PRIMARY KEY, Label TEXT NOT NULL);" +
        "CREATE TABLE BkDocTag (DocHash BLOB NOT NULL, TagHash BLOB NOT NULL, PRIMARY KEY (DocHash, TagHash));" +
        "INSERT INTO BkDoc VALUES (X'0A0B0C0D', 'Linked'), (X'01020304', 'Alone');" +
        "INSERT INTO BkTag VALUES (X'FFEEDDCC', 'Blue'), (X'00000000', 'Unused');" +
        "INSERT INTO BkDocTag VALUES (X'0A0B0C0D', X'FFEEDDCC');" +
        "INSERT INTO BkNote VALUES (1, X'0A0B0C0D'), (2, NULL);";

    [Fact]
    public async Task RelationForeignKeyWithADifferentColumnNameLoadsBothDirections()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(RegionDdl, "RkNames");
        var regions = harness.GetRequiredService<RkRegionStore>();
        var territories = harness.GetRequiredService<RkTerritoryStore>();

        var north = await regions.GetWithTerritoriesAsync(1);
        Assert.Equal(["N1", "N2"], north!.Territories.Select(static t => t.Name).OrderBy(static n => n));

        var all = new List<RkRegion>();
        await foreach (var region in regions.AllWithTerritoriesAsync())
        {
            all.Add(region);
        }

        Assert.Equal(
            ["North:N1,N2", "South:S1", "Empty:"],
            all.OrderBy(static r => r.RegionId).Select(static r => r.Name + ":" + string.Join(",", r.Territories.Select(static t => t.Name).OrderBy(static n => n))));

        Assert.Equal("South", (await territories.GetWithRegionAsync(20))!.Region!.Name);
        var allTerritories = new List<RkTerritory>();
        await foreach (var territory in territories.AllWithRegionAsync())
        {
            allTerritories.Add(territory);
        }

        Assert.Equal(["North", "North", "South"], allTerritories.OrderBy(static t => t.TerritoryId).Select(static t => t.Region!.Name));
    }

    [Fact]
    public async Task ByteArrayKeysReturnLinksTheDatabaseMatched()
    {
        // Before #277 every list below was empty: the dictionaries compared the arrays by reference.
        await using var harness = await SqliteTestHarness.CreateAsync(ByteKeyDdl, "BkKeys");

        var docs = new List<BkDoc>();
        await foreach (var doc in harness.GetRequiredService<BkDocStore>().AllAsync())
        {
            docs.Add(doc);
        }

        var linked = Assert.Single(docs, static d => d.Title == "Linked");
        Assert.Equal("Blue", Assert.Single(linked.Tags).Label);
        Assert.Equal(1, Assert.Single(linked.Notes).Id);
        var alone = Assert.Single(docs, static d => d.Title == "Alone");
        Assert.Empty(alone.Tags);
        Assert.Empty(alone.Notes);

        var notes = new List<BkNote>();
        await foreach (var note in harness.GetRequiredService<BkNoteStore>().AllAsync())
        {
            notes.Add(note);
        }

        Assert.Equal("Linked", notes.Single(static n => n.Id == 1).Doc!.Title);
        Assert.Null(notes.Single(static n => n.Id == 2).Doc);
    }

    [Fact]
    public async Task GuidToTextConverterOnTheForeignKeyOnlyLoadsRelatedRows()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(OneSidedConverterDdl, "OsKeys");
        var linkedId = Guid.Parse("0A0B0C0D-0000-0000-0000-000000000001");

        var docs = new List<OsDoc>();
        await foreach (var doc in harness.GetRequiredService<OsDocStore>().AllAsync())
        {
            docs.Add(doc);
        }

        Assert.Equal(1, Assert.Single(docs.Single(d => d.Id == linkedId).Notes).Id);
        Assert.Empty(docs.Single(d => d.Id != linkedId).Notes);

        var shelves = new List<OsShelf>();
        await foreach (var shelf in harness.GetRequiredService<OsShelfStore>().AllAsync())
        {
            shelves.Add(shelf);
        }

        Assert.Equal(linkedId, Assert.Single(Assert.Single(shelves).Docs).Id);
    }

    private static string Quote(string identifier) => "\"" + identifier + "\"";

    private static async Task<(SqliteTestHarness Harness, SqliteConnection Connection)> AutoJunctionHarnessAsync(string name)
    {
        var harness = await SqliteTestHarness.CreateAsync(
            GeneratedSchemaDdl.Extract(InquiryGeneratedSchema.Ddl, AutoJunctionKeyFacetAssertions.Tables), name);
        var connection = new SqliteConnection(harness.ConnectionString);
        await connection.OpenAsync();
        return (harness, connection);
    }

    [Fact]
    public async Task AutoJunctionOverNonIntegerKeysKeepsKeyTypesAndForeignKeys()
    {
        var (harness, connection) = await AutoJunctionHarnessAsync("AjFacets");
        await using var _ = harness;
        await using var __ = connection;

        // SQLite stores column types as declared affinities, so length, precision, and scale are not kept.
        await AutoJunctionKeyFacetAssertions.JunctionColumnsMatchKeysAndEnforceForeignKeysAsync(
            connection,
            Quote,
            static (table, column) => $"SELECT type FROM pragma_table_info('{table}') WHERE name = '{column}'",
            new AjKeyTypes(Name: "TEXT", Amount: "NUMERIC", Sku: "TEXT"));
    }

    [Fact]
    public async Task AutoJunctionWithOverriddenColumnsReadsBothNavigations()
    {
        var (harness, connection) = await AutoJunctionHarnessAsync("AjReads");
        await using var _ = harness;
        await using var __ = connection;

        await AutoJunctionKeyFacetAssertions.BothNavigationsReadTheirOwnLinksAsync(
            harness.GetRequiredService<AjCodeStore>(),
            harness.GetRequiredService<AjPriceStore>(),
            harness.GetRequiredService<AjSkuStore>(),
            connection,
            Quote);
    }
}
