using Inquiry.PostgreSql.Tests.Fixtures;
using Inquiry.Tests.AuditClock;
using Microsoft.Extensions.DependencyInjection;

namespace Inquiry.PostgreSql.Tests;

/// <summary>Live injected-clock checks for generated audit stamps. The scenarios live in tests/Shared.</summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class AuditClockIntegrationTests
{
    private const string OffsetDdl =
        "CREATE TABLE \"OffsetClockNote\" (\"Id\" BIGINT PRIMARY KEY, \"Title\" VARCHAR(100) NOT NULL, \"CreatedAt\" TIMESTAMPTZ NOT NULL, \"ModifiedAt\" TIMESTAMPTZ NOT NULL);";

    private readonly PostgreSqlContainerFixture _fixture;
    public AuditClockIntegrationTests(PostgreSqlContainerFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public async Task EveryGeneratedDateTimeOffsetStampUsesTheRegisteredClockOncePerOperation()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        var clock = new AuditSteppingClock();
        await using var harness = await PostgreSqlTestHarness.CreateFromDdlAsync(
            _fixture.AdminConnectionString,
            OffsetDdl,
            "auditclock",
            configureServices: services => services.AddSingleton<TimeProvider>(clock));

        await AuditClockScenarios.EveryGeneratedDateTimeOffsetStampUsesTheRegisteredClockOncePerOperationAsync(
            harness.GetRequiredService<OffsetClockNoteStore>(), clock);
    }
}
