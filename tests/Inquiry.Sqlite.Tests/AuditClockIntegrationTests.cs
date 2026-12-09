using Inquiry.Entities;
using Inquiry.Sqlite.Tests.Fixtures;
using Inquiry.Stores;
using Inquiry.Tests.AuditClock;
using Microsoft.Extensions.DependencyInjection;

namespace Inquiry.Sqlite.Tests;

[InquiryTable("ClockNote")]
public sealed class ClockNote
{
    [InquiryKey]
    public long Id { get; set; }

    [InquiryColumn]
    public string Title { get; set; } = string.Empty;

    [InquiryCreatedAt]
    public DateTime CreatedAt { get; set; }

    [InquiryModifiedAt]
    public DateTime ModifiedAt { get; set; }
}

public partial class ClockNoteStore : InquiryStore<ClockNote>
{
    [InquiryInsert]
    public partial Task<int> InsertAsync(ClockNote note, CancellationToken cancellationToken = default);

    [InquiryUpdate]
    public partial Task<bool> UpdateAsync(ClockNote note, CancellationToken cancellationToken = default);

    [InquiryUpsert]
    public partial Task<int> UpsertAsync(ClockNote note, CancellationToken cancellationToken = default);

    [InquiryInsert]
    public partial Task<int> InsertAllAsync(IEnumerable<ClockNote> notes, CancellationToken cancellationToken = default);

    [InquiryUpdate]
    public partial Task<int> UpdateAllAsync(IEnumerable<ClockNote> notes, CancellationToken cancellationToken = default);

    [InquiryBulkInsert]
    public partial Task<long> BulkInsertAsync(IEnumerable<ClockNote> notes, CancellationToken cancellationToken = default);

    [InquiryUpdate(StampModified = true)]
    [InquiryWhere(nameof(ClockNote.Id))]
    public partial Task<int> RenameAsync(string title, long id, CancellationToken cancellationToken = default);

    [InquirySelectOneByKey]
    public partial Task<ClockNote?> ByIdAsync(long id, CancellationToken cancellationToken = default);
}

/// <summary>
/// Generated stamps read the <see cref="TimeProvider"/> registered in DI, once per operation. The test
/// clock moves one hour on each read, so a second read in one operation would give unequal stamps.
/// </summary>
public sealed class AuditClockIntegrationTests
{
    private const string Ddl =
        "CREATE TABLE ClockNote (Id INTEGER PRIMARY KEY, Title TEXT NOT NULL, CreatedAt TEXT NOT NULL, ModifiedAt TEXT NOT NULL);";

    private const string OffsetDdl =
        "CREATE TABLE \"OffsetClockNote\" (\"Id\" INTEGER PRIMARY KEY, \"Title\" TEXT NOT NULL, \"CreatedAt\" TEXT NOT NULL, \"ModifiedAt\" TEXT NOT NULL);";

    private sealed class SteppingClock : TimeProvider
    {
        private static readonly DateTimeOffset _start = new(2001, 2, 3, 4, 0, 0, TimeSpan.Zero);

        public int Reads { get; private set; }

        /// <summary>The instant that the most recent read returned.</summary>
        public DateTime Last => _start.AddHours(Reads - 1).UtcDateTime;

        public override DateTimeOffset GetUtcNow() => _start.AddHours(Reads++);
    }

    [Fact]
    public async Task EveryGeneratedStampUsesTheRegisteredClockOncePerOperation()
    {
        var clock = new SteppingClock();
        await using var harness = await SqliteTestHarness.CreateAsync(
            Ddl, "AuditClock", configureServices: services => services.AddSingleton<TimeProvider>(clock));
        var store = harness.GetRequiredService<ClockNoteStore>();

        var note = new ClockNote { Id = 1, Title = "insert" };
        await store.InsertAsync(note);
        Assert.Equal(1, clock.Reads);
        Assert.Equal(clock.Last, note.CreatedAt);
        Assert.Equal(clock.Last, note.ModifiedAt);
        var created = note.CreatedAt;

        Assert.True(await store.UpdateAsync(note));
        Assert.Equal(2, clock.Reads);
        Assert.Equal(clock.Last, note.ModifiedAt);
        Assert.Equal(created, note.CreatedAt);

        var upserted = new ClockNote { Id = 2, Title = "upsert" };
        await store.UpsertAsync(upserted);
        Assert.Equal(3, clock.Reads);
        Assert.Equal(clock.Last, upserted.CreatedAt);
        Assert.Equal(clock.Last, upserted.ModifiedAt);

        var batch = new[] { new ClockNote { Id = 3, Title = "a" }, new ClockNote { Id = 4, Title = "b" } };
        Assert.Equal(2, await store.InsertAllAsync(batch));
        Assert.Equal(4, clock.Reads);
        Assert.All(batch, item =>
        {
            Assert.Equal(clock.Last, item.CreatedAt);
            Assert.Equal(clock.Last, item.ModifiedAt);
        });

        Assert.Equal(2, await store.UpdateAllAsync(batch));
        Assert.Equal(5, clock.Reads);
        Assert.All(batch, item => Assert.Equal(clock.Last, item.ModifiedAt));

        var bulk = new[] { new ClockNote { Id = 5, Title = "c" }, new ClockNote { Id = 6, Title = "d" } };
        Assert.Equal(2, await store.BulkInsertAsync(bulk));
        Assert.Equal(6, clock.Reads);
        Assert.All(bulk, item =>
        {
            Assert.Equal(clock.Last, item.CreatedAt);
            Assert.Equal(clock.Last, item.ModifiedAt);
        });

        Assert.Equal(1, await store.RenameAsync("renamed", 1));
        Assert.Equal(7, clock.Reads);
        var renamed = (await store.ByIdAsync(1))!;
        Assert.Equal(clock.Last, renamed.ModifiedAt);
        Assert.Equal(created, renamed.CreatedAt);
    }

    [Fact]
    public async Task EveryGeneratedDateTimeOffsetStampUsesTheRegisteredClockOncePerOperation()
    {
        var clock = new AuditSteppingClock();
        await using var harness = await SqliteTestHarness.CreateAsync(
            OffsetDdl, "AuditClockOffset", configureServices: services => services.AddSingleton<TimeProvider>(clock));

        await AuditClockScenarios.EveryGeneratedDateTimeOffsetStampUsesTheRegisteredClockOncePerOperationAsync(
            harness.GetRequiredService<OffsetClockNoteStore>(), clock);
    }
}
