using Inquiry.Batching;
using Inquiry.Commands;
using Inquiry.Northwind;
using Inquiry.Northwind.Models;
using Inquiry.Northwind.Stores;
using Inquiry.Sqlite.Tests.Fixtures;
using Microsoft.Data.Sqlite;

namespace Inquiry.Sqlite.Tests;

public sealed class BatchCalibrationIntegrationTests
{
    [Fact]
    public async Task CalibrateBatchStrategiesCreatesRemovesScratchTableAndAppliesSavedConfig()
    {
        await using var harness = await SqliteTestHarness.CreateAsync(NorthwindSchema.SqliteDdl, "BatchCalibration");
        var inquiry = harness.GetRequiredService<IInquiry>();

        var tempDir = Directory.CreateTempSubdirectory("inquiry-sqlite-cal-");
        try
        {
            var outputPath = Path.Combine(tempDir.FullName, "sqlite-calibration.json");
            var calibration = await inquiry.CalibrateBatchStrategiesToFileAsync(
                outputPath,
                new InquiryBatchCalibrationOptions
                {
                    ColumnCounts = [2, 6],
                    RowCounts = [10, 25],
                    WarmupIterations = 1,
                    MeasuredIterations = 2,
                });

            Assert.Equal("sqlite", calibration.Provider);
            Assert.Equal(InquiryBatchExecutionMode.ReusedCommand, calibration.RowExecutionMode);
            Assert.True(calibration.InsertMaxBatchSize is null or 10);
            Assert.True(calibration.UpdateMaxBatchSize is null or 10);
            Assert.NotEmpty(calibration.Measurements);
            Assert.True(File.Exists(outputPath));

            // Scratch tables must be completely cleaned up after calibration.
            await using (var conn = new SqliteConnection(harness.ConnectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name LIKE 'inquiry_cal_%'";
                Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
            }

            // Re-load the saved file into a new service container and execute real generated batch writes.
            await using var configured = await SqliteTestHarness.CreateAsync(
                NorthwindSchema.SqliteDdl,
                "BatchCalibrationConfigured",
                configureOptions: options => options.UseBatchCalibrationFile(outputPath));
            var shippers = configured.GetRequiredService<ShipperStore>();
            var inserted = Enumerable.Range(1, 30)
                .Select(i => new Shipper { CompanyName = $"Calibrated {i}", Phone = $"555-{i:D4}" })
                .ToList();
            Assert.Equal(30, await shippers.InsertAllAsync(inserted));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
