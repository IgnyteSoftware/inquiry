using Inquiry.Entities;
using Inquiry.Stores;

namespace Inquiry.Tests.AuditClock;

[InquiryTable("OffsetClockNote")]
public sealed class OffsetClockNote
{
    [InquiryKey]
    public long Id { get; set; }

    [InquiryColumn(Length = 100)]
    public string Title { get; set; } = string.Empty;

    [InquiryCreatedAt]
    public DateTimeOffset CreatedAt { get; set; }

    [InquiryModifiedAt]
    public DateTimeOffset ModifiedAt { get; set; }
}

public partial class OffsetClockNoteStore : InquiryStore<OffsetClockNote>
{
    [InquiryInsert]
    public partial Task<int> InsertAsync(OffsetClockNote note, CancellationToken cancellationToken = default);

    [InquiryUpdate]
    public partial Task<bool> UpdateAsync(OffsetClockNote note, CancellationToken cancellationToken = default);

    [InquiryUpsert]
    public partial Task<int> UpsertAsync(OffsetClockNote note, CancellationToken cancellationToken = default);

    [InquiryInsert]
    public partial Task<int> InsertAllAsync(IEnumerable<OffsetClockNote> notes, CancellationToken cancellationToken = default);

    [InquiryUpdate]
    public partial Task<int> UpdateAllAsync(IEnumerable<OffsetClockNote> notes, CancellationToken cancellationToken = default);

    [InquiryBulkInsert]
    public partial Task<long> BulkInsertAsync(IEnumerable<OffsetClockNote> notes, CancellationToken cancellationToken = default);

    [InquiryUpdate(StampModified = true)]
    [InquiryWhere(nameof(OffsetClockNote.Id))]
    public partial Task<int> RenameAsync(string title, long id, CancellationToken cancellationToken = default);

    [InquirySelectOneByKey]
    public partial Task<OffsetClockNote?> ByIdAsync(long id, CancellationToken cancellationToken = default);
}

/// <summary>
/// Fake <see cref="TimeProvider"/> that advances one hour on each read so a second read within one
/// operation produces unequal stamps.
/// </summary>
internal sealed class AuditSteppingClock : TimeProvider
{
    private static readonly DateTimeOffset _start = new(2001, 2, 3, 4, 0, 0, TimeSpan.Zero);

    public int Reads { get; private set; }

    /// <summary>The instant that the most recent read returned.</summary>
    public DateTimeOffset Last => _start.AddHours(Reads - 1);

    public override DateTimeOffset GetUtcNow() => _start.AddHours(Reads++);
}

/// <summary>
/// Shared live checks for injected <see cref="TimeProvider"/> audit stamping on <see cref="DateTimeOffset"/> columns.
/// Every assertion reads the row back from the database to verify the stored instant as well as the caller's entity.
/// </summary>
internal static class AuditClockScenarios
{
    internal static async Task EveryGeneratedDateTimeOffsetStampUsesTheRegisteredClockOncePerOperationAsync(
        OffsetClockNoteStore store,
        AuditSteppingClock clock)
    {
        var note = new OffsetClockNote { Id = 1, Title = "insert" };
        await store.InsertAsync(note);
        Assert.Equal(1, clock.Reads);
        Assert.Equal(clock.Last, note.CreatedAt);
        Assert.Equal(clock.Last, note.ModifiedAt);
        var stored = (await store.ByIdAsync(1))!;
        Assert.Equal(clock.Last, stored.CreatedAt);
        Assert.Equal(clock.Last, stored.ModifiedAt);
        var created = stored.CreatedAt;

        note.Title = "update";
        Assert.True(await store.UpdateAsync(note));
        Assert.Equal(2, clock.Reads);
        Assert.Equal(clock.Last, note.ModifiedAt);
        Assert.Equal(created, note.CreatedAt);
        var updated = (await store.ByIdAsync(1))!;
        Assert.Equal(clock.Last, updated.ModifiedAt);
        Assert.Equal(created, updated.CreatedAt);

        var upserted = new OffsetClockNote { Id = 2, Title = "upsert" };
        await store.UpsertAsync(upserted);
        Assert.Equal(3, clock.Reads);
        Assert.Equal(clock.Last, upserted.CreatedAt);
        Assert.Equal(clock.Last, upserted.ModifiedAt);
        var storedUpserted = (await store.ByIdAsync(2))!;
        Assert.Equal(clock.Last, storedUpserted.CreatedAt);
        Assert.Equal(clock.Last, storedUpserted.ModifiedAt);

        var batch = new[] { new OffsetClockNote { Id = 3, Title = "a" }, new OffsetClockNote { Id = 4, Title = "b" } };
        Assert.Equal(2, await store.InsertAllAsync(batch));
        Assert.Equal(4, clock.Reads);
        var batchCreated = clock.Last;
        foreach (var item in batch)
        {
            Assert.Equal(batchCreated, item.CreatedAt);
            Assert.Equal(batchCreated, item.ModifiedAt);
            var storedItem = (await store.ByIdAsync(item.Id))!;
            Assert.Equal(batchCreated, storedItem.CreatedAt);
            Assert.Equal(batchCreated, storedItem.ModifiedAt);
        }

        batch[0].Title = "a2";
        batch[1].Title = "b2";
        Assert.Equal(2, await store.UpdateAllAsync(batch));
        Assert.Equal(5, clock.Reads);
        foreach (var item in batch)
        {
            Assert.Equal(clock.Last, item.ModifiedAt);
            var storedItem = (await store.ByIdAsync(item.Id))!;
            Assert.Equal(batchCreated, storedItem.CreatedAt);
            Assert.Equal(clock.Last, storedItem.ModifiedAt);
        }

        var bulk = new[] { new OffsetClockNote { Id = 5, Title = "c" }, new OffsetClockNote { Id = 6, Title = "d" } };
        Assert.Equal(2, await store.BulkInsertAsync(bulk));
        Assert.Equal(6, clock.Reads);
        foreach (var item in bulk)
        {
            Assert.Equal(clock.Last, item.CreatedAt);
            Assert.Equal(clock.Last, item.ModifiedAt);
            var storedItem = (await store.ByIdAsync(item.Id))!;
            Assert.Equal(clock.Last, storedItem.CreatedAt);
            Assert.Equal(clock.Last, storedItem.ModifiedAt);
        }

        Assert.Equal(1, await store.RenameAsync("renamed", 1));
        Assert.Equal(7, clock.Reads);
        var renamed = (await store.ByIdAsync(1))!;
        Assert.Equal(clock.Last, renamed.ModifiedAt);
        Assert.Equal(created, renamed.CreatedAt);
    }
}
