using Inquiry.Interceptors;
using Inquiry.MariaDb.Tests.Fixtures;
using Inquiry.Testing;
using Inquiry.Tests.InLists;
using Microsoft.Extensions.DependencyInjection;

namespace Inquiry.MariaDb.Tests;

/// <summary>
/// Live #509 checks: an IN list up to the dialect threshold binds as padded scalar parameters, and longer,
/// empty and negated lists keep the collection transport. The scenarios live in tests/Shared.
/// </summary>
[Collection(MariaDbCollection.Name)]
public sealed class SmallInListIntegrationTests
{
    // Matches the dialect's ScalarInListMaxLength.
    private const int ScalarLimit = 8;
    private const string TransportMarker = "JSON_TABLE(";
    private const string Ddl = "CREATE TABLE `SmallInItem` (`Id` INT PRIMARY KEY, `CategoryId` INT NULL, `Code` VARCHAR(20) NULL)";

    private readonly MariaDbContainerFixture _fixture;
    public SmallInListIntegrationTests(MariaDbContainerFixture fixture) => _fixture = fixture;

    private Task<MariaDbTestHarness> CreateAsync(RecordingCommandInterceptor recorder)
        => MariaDbTestHarness.CreateFromDdlAsync(_fixture.AdminConnectionString, Ddl, "smallin", configureServices: services => services.AddSingleton<IInquiryCommandInterceptor>(recorder));

    [SkippableFact]
    public async Task ShortListsBindOnePaddedBucketEach()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        var recorder = new RecordingCommandInterceptor();
        await using var harness = await CreateAsync(recorder);
        var store = harness.GetRequiredService<SmallInItemStore>();
        await SmallInListScenarios.ShortListsBindScalarBucketsAsync(store, recorder, ScalarLimit, TransportMarker);
    }

    [SkippableFact]
    public async Task EmptyAndNegatedListsKeepTheirMeaning()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        var recorder = new RecordingCommandInterceptor();
        await using var harness = await CreateAsync(recorder);
        var store = harness.GetRequiredService<SmallInItemStore>();
        await SmallInListScenarios.EmptyAndNegatedListsKeepTheirMeaningAsync(store, ScalarLimit);
    }

    [SkippableFact]
    public async Task PagedTotalsMatchOnBothPaths()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        var recorder = new RecordingCommandInterceptor();
        await using var harness = await CreateAsync(recorder);
        var store = harness.GetRequiredService<SmallInItemStore>();
        await SmallInListScenarios.PagedTotalsMatchOnBothPathsAsync(store, ScalarLimit);
    }

    [SkippableFact]
    public async Task TwoListsBindIndependently()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        var recorder = new RecordingCommandInterceptor();
        await using var harness = await CreateAsync(recorder);
        var store = harness.GetRequiredService<SmallInItemStore>();
        await SmallInListScenarios.TwoListsBindIndependentlyAsync(store, ScalarLimit);
    }

    [SkippableFact]
    public async Task ShortStringListsBindScalarBucketsAndMatchTransport()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        var recorder = new RecordingCommandInterceptor();
        await using var harness = await CreateAsync(recorder);
        var store = harness.GetRequiredService<SmallInItemStore>();
        await SmallInListScenarios.ShortStringListsBindScalarBucketsAndMatchTransportAsync(store, recorder, ScalarLimit, TransportMarker);
    }

    [SkippableFact]
    public async Task ShortStringListsMatchTransportAcrossCollationsAndFixedChar()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        var ddls = new[]
        {
            "CREATE TABLE `SmallInItem` (`Id` INT PRIMARY KEY, `CategoryId` INT NULL, `Code` VARCHAR(20) COLLATE utf8mb4_unicode_ci NULL)",
            "CREATE TABLE `SmallInItem` (`Id` INT PRIMARY KEY, `CategoryId` INT NULL, `Code` VARCHAR(20) COLLATE utf8mb4_uca1400_ai_ci NULL)",
            "CREATE TABLE `SmallInItem` (`Id` INT PRIMARY KEY, `CategoryId` INT NULL, `Code` VARCHAR(20) COLLATE utf8mb4_uca1400_as_cs NULL)",
            "CREATE TABLE `SmallInItem` (`Id` INT PRIMARY KEY, `CategoryId` INT NULL, `Code` VARCHAR(20) CHARACTER SET latin1 COLLATE latin1_swedish_ci NULL)",
            "CREATE TABLE `SmallInItem` (`Id` INT PRIMARY KEY, `CategoryId` INT NULL, `Code` CHAR(20) COLLATE utf8mb4_unicode_ci NULL)",
        };

        for (var i = 0; i < ddls.Length; i++)
        {
            var recorder = new RecordingCommandInterceptor();
            await using var harness = await MariaDbTestHarness.CreateFromDdlAsync(
                _fixture.AdminConnectionString, ddls[i], $"smallin_p{i}",
                configureServices: services => services.AddSingleton<IInquiryCommandInterceptor>(recorder));
            var store = harness.GetRequiredService<SmallInItemStore>();
            await SmallInListScenarios.ShortStringListsBindScalarBucketsAndMatchTransportAsync(store, recorder, ScalarLimit, TransportMarker);
        }
    }

    [SkippableFact]
    public async Task DeletesRemoveListedRowsOnBothPaths()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.SkipReason);
        var recorder = new RecordingCommandInterceptor();
        await using var harness = await CreateAsync(recorder);
        var store = harness.GetRequiredService<SmallInItemStore>();
        await SmallInListScenarios.DeletesRemoveListedRowsOnBothPathsAsync(store, ScalarLimit);
    }
}
