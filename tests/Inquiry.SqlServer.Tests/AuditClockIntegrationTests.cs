using Inquiry.SqlServer.Tests.Fixtures;
using Inquiry.Tests.AuditClock;
using Microsoft.Extensions.DependencyInjection;

namespace Inquiry.SqlServer.Tests;

/// <summary>Live injected-clock checks for generated audit stamps. The scenarios live in tests/Shared.</summary>
[Collection(SqlServerCollection.Name)]
public sealed class AuditClockIntegrationTests
{
    private const string OffsetDdl =
        "CREATE TABLE [OffsetClockNote] ([Id] BIGINT PRIMARY KEY, [Title] NVARCHAR(100) NOT NULL, [CreatedAt] DATETIMEOFFSET(7) NOT NULL, [ModifiedAt] DATETIMEOFFSET(7) NOT NULL);";

    private readonly SqlServerContainerFixture _fixture;
    public AuditClockIntegrationTests(SqlServerContainerFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public async Task EveryGeneratedDateTimeOffsetStampUsesTheRegisteredClockOncePerOperation()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        var clock = new AuditSteppingClock();
        await using var harness = await SqlServerTestHarness.CreateFromDdlAsync(
            _fixture.AdminConnectionString,
            OffsetDdl,
            "auditclock",
            configureServices: services => services.AddSingleton<TimeProvider>(clock));

        await AuditClockScenarios.EveryGeneratedDateTimeOffsetStampUsesTheRegisteredClockOncePerOperationAsync(
            harness.GetRequiredService<OffsetClockNoteStore>(), clock);
    }
}
