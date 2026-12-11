using System.Data.Common;
using System.Text;
using System.Text.Json;
using Inquiry.Batching;
using Inquiry.Commands;
using Inquiry.Connections;
using Inquiry.Pipeline;

namespace Inquiry.Tests;

public sealed class BatchCalibrationTests
{
    [Fact]
    public void CalibrationJsonRoundTripsAllFieldsAndMeasurements()
    {
        var original = new InquiryBatchCalibration
        {
            Provider = "sqlserver",
            CalibratedAtUtc = new DateTimeOffset(2026, 12, 11, 1, 30, 0, TimeSpan.Zero),
            InsertMaxBatchSize = 500,
            UpdateMaxBatchSize = 250,
            SetBasedInsertThreshold = 100,
            SetBasedUpdateMinRows = 4,
            SetBasedUpdateMaxRows = 64,
            RowExecutionMode = InquiryBatchExecutionMode.DbBatch,
            Measurements =
            [
                new InquiryBatchCalibrationMeasurement("insert", "multi-row-values", 2, 100, 1.2345),
                new InquiryBatchCalibrationMeasurement("update", "db-batch", 10, 250, 4.5678),
            ],
        };

        var json = original.ToJson();
        var loaded = InquiryBatchCalibration.ParseJson(json);

        Assert.Equal(InquiryBatchCalibration.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.Equal(original.Provider, loaded.Provider);
        Assert.Equal(original.CalibratedAtUtc, loaded.CalibratedAtUtc);
        Assert.Equal(original.InsertMaxBatchSize, loaded.InsertMaxBatchSize);
        Assert.Equal(original.UpdateMaxBatchSize, loaded.UpdateMaxBatchSize);
        Assert.Equal(original.SetBasedInsertThreshold, loaded.SetBasedInsertThreshold);
        Assert.Equal(original.SetBasedUpdateMinRows, loaded.SetBasedUpdateMinRows);
        Assert.Equal(original.SetBasedUpdateMaxRows, loaded.SetBasedUpdateMaxRows);
        Assert.Equal(original.RowExecutionMode, loaded.RowExecutionMode);
        Assert.Equal(original.Measurements.Count, loaded.Measurements.Count);
        for (var i = 0; i < original.Measurements.Count; i++)
        {
            Assert.Equal(original.Measurements[i].Operation, loaded.Measurements[i].Operation);
            Assert.Equal(original.Measurements[i].Strategy, loaded.Measurements[i].Strategy);
            Assert.Equal(original.Measurements[i].ColumnCount, loaded.Measurements[i].ColumnCount);
            Assert.Equal(original.Measurements[i].RowCount, loaded.Measurements[i].RowCount);
            Assert.Equal(original.Measurements[i].MedianMilliseconds, loaded.Measurements[i].MedianMilliseconds);
        }
    }

    [Fact]
    public void ValidateRejectsInvalidSchemaProviderAndBounds()
    {
        Assert.Throws<InvalidOperationException>(() => new InquiryBatchCalibration { SchemaVersion = 99 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new InquiryBatchCalibration { Provider = "unknown" }.Validate());
        Assert.Throws<InvalidOperationException>(() => new InquiryBatchCalibration { InsertMaxBatchSize = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new InquiryBatchCalibration { UpdateMaxBatchSize = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new InquiryBatchCalibration { SetBasedInsertThreshold = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new InquiryBatchCalibration { SetBasedUpdateMinRows = 1 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new InquiryBatchCalibration { SetBasedUpdateMaxRows = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new InquiryBatchCalibration
        {
            SetBasedUpdateMinRows = 16,
            SetBasedUpdateMaxRows = 8,
        }.Validate());
    }

    [Fact]
    public void UseBatchCalibrationFileSupportsRequiredOptionalAndSaveLoad()
    {
        var tempDir = Directory.CreateTempSubdirectory("inquiry-cal-test-");
        try
        {
            var missing = Path.Combine(tempDir.FullName, "missing.json");
            var options = new InquiryOptions();
            Assert.Throws<FileNotFoundException>(() => options.UseBatchCalibrationFile(missing, optional: false));
            Assert.Same(options, options.UseBatchCalibrationFile(missing, optional: true));
            Assert.Null(options.BatchCalibration);

            var file = Path.Combine(tempDir.FullName, "sub", "calibration.json");
            new InquiryBatchCalibration
            {
                Provider = "sqlite",
                InsertMaxBatchSize = 128,
                RowExecutionMode = InquiryBatchExecutionMode.ReusedCommand,
            }.Save(file);

            options.UseBatchCalibrationFile(file);
            Assert.NotNull(options.BatchCalibration);
            Assert.Equal("sqlite", options.BatchCalibration.Provider);
            Assert.Equal(128, options.BatchCalibration.InsertMaxBatchSize);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void PipelineRejectsMismatchedProviderOrUnsupportedRowModeAtConstruction()
    {
        var factory = new StubConnectionFactory("sqlite", supportsBatch: false, InquiryBatchExecutionMode.ReusedCommand);

        Assert.Throws<InvalidOperationException>(() => new InquiryRequestPipeline(
            factory,
            [],
            new InquiryOptions { BatchCalibration = new InquiryBatchCalibration { Provider = "sqlserver" } }));

        Assert.Throws<InvalidOperationException>(() => new InquiryRequestPipeline(
            factory,
            [],
            new InquiryOptions { BatchCalibration = new InquiryBatchCalibration { RowExecutionMode = InquiryBatchExecutionMode.DbBatch } }));

        Assert.Throws<InvalidOperationException>(() => new InquiryRequestPipeline(
            factory,
            [],
            new InquiryOptions { BatchCalibration = new InquiryBatchCalibration { RowExecutionMode = InquiryBatchExecutionMode.ArrayBinding } }));
    }

    [Fact]
    public void BatchCommandAppliesCalibratedChunkSizesAndSetBasedThresholds()
    {
        var insertCommand = new InquiryBatchCommand<int>(
            commandText: "INSERT INTO T VALUES (@v)",
            bindItem: static (_, _) => { },
            chunkCommandTextFactory: static n => $"INSERT INTO T VALUES ({n})",
            bindChunk: static (_, _) => { },
            useChunk: static items => items.Count < 250,
            parametersPerItem: 1,
            maxItemsPerCommand: 1000,
            setBasedMaxItemsPerCommand: 1000,
            operationKind: InquiryBatchOperationKind.Insert);

        var updateCommand = new InquiryBatchCommand<int>(
            commandText: "UPDATE T SET V = @v WHERE Id = @id",
            bindItem: static (_, _) => { },
            chunkCommandTextFactory: static n => $"UPDATE T JOIN ({n})",
            bindChunk: static (_, _) => { },
            useChunk: static items => items.Count >= 2 && items.Distinct().Count() == items.Count,
            parametersPerItem: 2,
            maxItemsPerCommand: 1000,
            operationKind: InquiryBatchOperationKind.Update);

        // Without calibration, shipped defaults apply unchanged.
        Assert.Equal(1000, insertCommand.GetEffectiveChunkSize(1000, 2000, null));
        Assert.True(insertCommand.ShouldUseChunk(Enumerable.Range(1, 200).ToArray(), 2000, null));
        Assert.False(insertCommand.ShouldUseChunk(Enumerable.Range(1, 250).ToArray(), 2000, null));
        Assert.True(updateCommand.ShouldUseChunk([1, 2, 3], 2000, null));
        Assert.False(updateCommand.ShouldUseChunk([1, 1], 2000, null));

        // With calibration, thresholds and chunk sizes take effect while preserving uniqueness checks.
        var calibration = new InquiryBatchCalibration
        {
            InsertMaxBatchSize = 120,
            UpdateMaxBatchSize = 80,
            SetBasedInsertThreshold = 50,
            SetBasedUpdateMinRows = 4,
            SetBasedUpdateMaxRows = 16,
        };

        Assert.Equal(120, insertCommand.GetEffectiveChunkSize(1000, 2000, calibration));
        Assert.Equal(50, insertCommand.GetEffectiveChunkSize(50, 2000, calibration)); // never exceeds explicit MaxBatchSize
        Assert.Equal(80, updateCommand.GetEffectiveChunkSize(1000, 2000, calibration));
        Assert.Equal(40, updateCommand.GetEffectiveChunkSize(40, 2000, calibration)); // never exceeds explicit MaxBatchSize
        Assert.True(insertCommand.ShouldUseChunk(Enumerable.Range(1, 49).ToArray(), 2000, calibration));
        Assert.False(insertCommand.ShouldUseChunk(Enumerable.Range(1, 50).ToArray(), 2000, calibration));

        Assert.False(updateCommand.ShouldUseChunk([1, 2, 3], 2000, calibration));
        Assert.True(updateCommand.ShouldUseChunk([1, 2, 3, 4], 2000, calibration));
        Assert.False(updateCommand.ShouldUseChunk([1, 2, 3, 3], 2000, calibration)); // duplicate key still rejected
        Assert.False(updateCommand.ShouldUseChunk(Enumerable.Range(1, 17).ToArray(), 2000, calibration));

        // Zero disables set-based path completely.
        var disableSetBased = new InquiryBatchCalibration
        {
            SetBasedInsertThreshold = 0,
            SetBasedUpdateMaxRows = 0,
        };
        Assert.False(insertCommand.ShouldUseChunk([1], 2000, disableSetBased));
        Assert.False(updateCommand.ShouldUseChunk([1, 2, 3, 4], 2000, disableSetBased));
    }

    [Fact]
    public void LoadAcceptsUtf8BomAndSavePreservesExistingFileWhenInvalid()
    {
        var tempDir = Directory.CreateTempSubdirectory("inquiry-cal-bom-");
        try
        {
            var path = Path.Combine(tempDir.FullName, "calibration.json");
            var valid = new InquiryBatchCalibration { Provider = "sqlite", InsertMaxBatchSize = 50 };
            var bomBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(valid.ToJson())).ToArray();
            File.WriteAllBytes(path, bomBytes);

            var loaded = InquiryBatchCalibration.Load(path);
            Assert.Equal("sqlite", loaded.Provider);
            Assert.Equal(50, loaded.InsertMaxBatchSize);

            var invalid = new InquiryBatchCalibration { InsertMaxBatchSize = 0 };
            Assert.Throws<InvalidOperationException>(() => invalid.Save(path));

            // Original valid file must remain intact after failed Save().
            var stillValid = InquiryBatchCalibration.Load(path);
            Assert.Equal(50, stillValid.InsertMaxBatchSize);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"schemaVersion\":\"1\"}", "schemaVersion")]
    [InlineData("{\"schemaVersion\":1,\"insertMaxBatchSize\":99999999999}", "insertMaxBatchSize")]
    [InlineData("{\"schemaVersion\":1,\"insertMaxBatchSize\":1.5}", "insertMaxBatchSize")]
    [InlineData("{\"schemaVersion\":1,\"calibratedAtUtc\":\"not-a-date\"}", "calibratedAtUtc")]
    [InlineData("{\"schemaVersion\":1,\"rowExecutionMode\":\"1\"}", "rowExecutionMode")]
    [InlineData("{\"schemaVersion\":1} trailing", "Expected end of data")]
    [InlineData("{\"schemaVersion\":1}{\"insertMaxBatchSize\":0}", "Expected end of data")]
    public void MalformedCalibrationJsonAlwaysThrowsJsonExceptionWithContext(string json, string expectedFragment)
    {
        var ex = Assert.ThrowsAny<JsonException>(() => InquiryBatchCalibration.ParseJson(json));
        Assert.Contains(expectedFragment, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildCalibrationUsesContiguousRunsAndOmitsChunkCapWhenLargestSizeWins()
    {
        var options = new InquiryBatchCalibrationOptions
        {
            ColumnCounts = [2],
            RowCounts = [10, 50, 100, 250],
        };

        // SQL Server: multi-row wins at 10 and 50, loses at 100, noisy win at 250 -> threshold stops at 51.
        // Largest row count (250) has best ms/row -> InsertMaxBatchSize and UpdateMaxBatchSize stay null.
        var sqlServerMeasurements = new List<InquiryBatchCalibrationMeasurement>
        {
            new("insert", "multi-row-values", 2, 10, 1.0),
            new("insert", "db-batch", 2, 10, 2.0),
            new("insert", "reused-command", 2, 10, 5.0),
            new("insert", "multi-row-values", 2, 50, 3.0),
            new("insert", "db-batch", 2, 50, 4.0),
            new("insert", "reused-command", 2, 50, 10.0),
            new("insert", "multi-row-values", 2, 100, 8.0),
            new("insert", "db-batch", 2, 100, 5.0),
            new("insert", "reused-command", 2, 100, 20.0),
            new("insert", "multi-row-values", 2, 250, 9.0),
            new("insert", "db-batch", 2, 250, 10.0),
            new("insert", "reused-command", 2, 250, 40.0),
            new("update", "db-batch", 2, 10, 2.0),
            new("update", "reused-command", 2, 10, 5.0),
            new("update", "db-batch", 2, 50, 4.0),
            new("update", "reused-command", 2, 50, 10.0),
            new("update", "db-batch", 2, 100, 6.0),
            new("update", "reused-command", 2, 100, 20.0),
            new("update", "db-batch", 2, 250, 10.0),
            new("update", "reused-command", 2, 250, 40.0),
        };

        var sqlServer = InquiryBatchCalibrator.BuildCalibration("sqlserver", supportsDbBatch: true, supportsArrayBinding: false, options, sqlServerMeasurements);
        Assert.Equal(51, sqlServer.SetBasedInsertThreshold);
        Assert.Null(sqlServer.InsertMaxBatchSize);
        Assert.Null(sqlServer.UpdateMaxBatchSize);

        // MariaDB: derived-table wins at 10, loses at 50, wins at 100 and 250 -> longest contiguous run is [100, 250].
        // Best insert ms/row is at interior size 100 -> InsertMaxBatchSize = 100.
        var mariaDbMeasurements = new List<InquiryBatchCalibrationMeasurement>
        {
            new("insert", "multi-row-values", 2, 10, 2.0),
            new("insert", "db-batch", 2, 10, 4.0),
            new("insert", "reused-command", 2, 10, 8.0),
            new("insert", "multi-row-values", 2, 50, 4.0),
            new("insert", "db-batch", 2, 50, 8.0),
            new("insert", "reused-command", 2, 50, 16.0),
            new("insert", "multi-row-values", 2, 100, 5.0),
            new("insert", "db-batch", 2, 100, 12.0),
            new("insert", "reused-command", 2, 100, 24.0),
            new("insert", "multi-row-values", 2, 250, 20.0),
            new("insert", "db-batch", 2, 250, 25.0),
            new("insert", "reused-command", 2, 250, 50.0),
            new("update", "derived-table-update", 2, 10, 1.0),
            new("update", "db-batch", 2, 10, 2.0),
            new("update", "reused-command", 2, 10, 5.0),
            new("update", "derived-table-update", 2, 50, 6.0),
            new("update", "db-batch", 2, 50, 4.0),
            new("update", "reused-command", 2, 50, 10.0),
            new("update", "derived-table-update", 2, 100, 5.0),
            new("update", "db-batch", 2, 100, 8.0),
            new("update", "reused-command", 2, 100, 20.0),
            new("update", "derived-table-update", 2, 250, 10.0),
            new("update", "db-batch", 2, 250, 18.0),
            new("update", "reused-command", 2, 250, 40.0),
        };

        var mariaDb = InquiryBatchCalibrator.BuildCalibration("mariadb", supportsDbBatch: true, supportsArrayBinding: false, options, mariaDbMeasurements);
        Assert.Equal(100, mariaDb.InsertMaxBatchSize);
        Assert.Equal(100, mariaDb.SetBasedUpdateMinRows);
        Assert.Null(mariaDb.SetBasedUpdateMaxRows);
        Assert.Null(mariaDb.UpdateMaxBatchSize);
    }

    [Fact]
    public async Task CalibrateAsyncRejectsExplicitProviderMismatch()
    {
        var factory = new StubConnectionFactory("sqlite", supportsBatch: false, InquiryBatchExecutionMode.ReusedCommand);
        await Assert.ThrowsAsync<InvalidOperationException>(() => InquiryBatchCalibrator.CalibrateAsync(
            factory,
            new InquiryBatchCalibrationOptions { Provider = "sqlserver" }));
    }

    [Fact]
    public void BuildCalibrationKeepsDefaultsWhenSetBasedShapesExceedParameterCap()
    {
        var defaultOptions = new InquiryBatchCalibrationOptions();

        // PostgreSQL default shape: 10-col x 250-row multi-row exceeds 2000 params and is skipped, while
        // multi-row cost per row decreases through 250 rows on 2-col and DbBatch is slower.
        var pgMeasurements = new List<InquiryBatchCalibrationMeasurement>
        {
            new("insert", "multi-row-values", 2, 10, 0.20),
            new("insert", "db-batch", 2, 10, 0.80),
            new("insert", "reused-command", 2, 10, 1.50),
            new("insert", "multi-row-values", 2, 50, 0.50),
            new("insert", "db-batch", 2, 50, 2.00),
            new("insert", "reused-command", 2, 50, 4.00),
            new("insert", "multi-row-values", 2, 100, 0.80),
            new("insert", "db-batch", 2, 100, 3.20),
            new("insert", "reused-command", 2, 100, 6.40),
            new("insert", "multi-row-values", 2, 250, 1.70),
            new("insert", "db-batch", 2, 250, 6.80),
            new("insert", "reused-command", 2, 250, 13.60),
            new("insert", "multi-row-values", 10, 10, 0.30),
            new("insert", "db-batch", 10, 10, 1.20),
            new("insert", "reused-command", 10, 10, 2.40),
            new("insert", "multi-row-values", 10, 50, 0.90),
            new("insert", "db-batch", 10, 50, 3.60),
            new("insert", "reused-command", 10, 50, 7.20),
            new("insert", "multi-row-values", 10, 100, 1.60),
            new("insert", "db-batch", 10, 100, 6.40),
            new("insert", "reused-command", 10, 100, 12.80),
            // No multi-row measurement at 10-col x 250-row (2500 > 2000 params)
            new("insert", "db-batch", 10, 250, 15.00),
            new("insert", "reused-command", 10, 250, 30.00),
        };

        var pg = InquiryBatchCalibrator.BuildCalibration("postgresql", supportsDbBatch: true, supportsArrayBinding: false, defaultOptions, pgMeasurements);
        Assert.Null(pg.InsertMaxBatchSize);

        // Wide-only options where no set-based shape fits the parameter cap must leave thresholds null (shipped defaults), not 0 (disabled).
        var wideOptions = new InquiryBatchCalibrationOptions { ColumnCounts = [50], RowCounts = [50, 100] };
        var rowOnlyMeasurements = new List<InquiryBatchCalibrationMeasurement>
        {
            new("insert", "db-batch", 50, 50, 4.0),
            new("insert", "reused-command", 50, 50, 8.0),
            new("insert", "db-batch", 50, 100, 7.0),
            new("insert", "reused-command", 50, 100, 15.0),
            new("update", "db-batch", 50, 50, 4.0),
            new("update", "reused-command", 50, 50, 8.0),
            new("update", "db-batch", 50, 100, 7.0),
            new("update", "reused-command", 50, 100, 15.0),
        };

        var sqlServerWide = InquiryBatchCalibrator.BuildCalibration("sqlserver", supportsDbBatch: true, supportsArrayBinding: false, wideOptions, rowOnlyMeasurements);
        Assert.Null(sqlServerWide.SetBasedInsertThreshold);

        var mysqlWide = InquiryBatchCalibrator.BuildCalibration("mysql", supportsDbBatch: true, supportsArrayBinding: false, wideOptions, rowOnlyMeasurements);
        Assert.Null(mysqlWide.SetBasedUpdateMinRows);
        Assert.Null(mysqlWide.SetBasedUpdateMaxRows);
    }

    [Fact]
    public void LoadIncludesFilePathOnValidationFailure()
    {
        var tempDir = Directory.CreateTempSubdirectory("inquiry-cal-val-");
        try
        {
            var path = Path.Combine(tempDir.FullName, "bad-bounds.json");
            File.WriteAllText(path, "{\"schemaVersion\":1,\"insertMaxBatchSize\":0}");

            var ex = Assert.Throws<InvalidOperationException>(() => InquiryBatchCalibration.Load(path));
            Assert.Contains(path, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private sealed class StubConnectionFactory(string providerId, bool supportsBatch, InquiryBatchExecutionMode mode) : IInquiryConnectionFactory
    {
        public string ProviderId => providerId;
        public bool SupportsBatchExecution => supportsBatch;
        public InquiryBatchExecutionMode BatchExecutionMode => mode;
        public ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
