using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Inquiry.Commands;
using Inquiry.Connections;

namespace Inquiry.Batching;

/// <summary>
/// Runs an offline, bounded benchmark of Inquiry's batch insert and update strategies against a target
/// database using a scratch table it creates and drops, returning reviewable constants that can be
/// saved to JSON and applied at startup.
/// </summary>
public static class InquiryBatchCalibrator
{
    private const string OperationInsert = "insert";
    private const string OperationUpdate = "update";
    private const string StrategyMultiRowValues = "multi-row-values";
    private const string StrategyDbBatch = "db-batch";
    private const string StrategyReusedCommand = "reused-command";
    private const string StrategyDerivedTableUpdate = "derived-table-update";
    private const string StrategyArrayBinding = "array-binding";

    /// <summary>
    /// Runs the batch strategy calibration against the database served by <paramref name="connectionFactory"/>.
    /// </summary>
    public static async Task<InquiryBatchCalibration> CalibrateAsync(
        IInquiryConnectionFactory connectionFactory,
        InquiryBatchCalibrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        options ??= new InquiryBatchCalibrationOptions();

        var provider = ResolveProvider(options.Provider, connectionFactory.ProviderId);
        var measurements = new List<InquiryBatchCalibrationMeasurement>();
        var dialect = DialectProfile.ForProvider(provider);

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var supportsDbBatch = connectionFactory.SupportsBatchExecution && connection.CanCreateBatch;
        var arrayCalibrator = connectionFactory as IInquiryArrayBatchCalibration;

        foreach (var columnCount in options.ColumnCounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tableName = string.Concat("inquiry_cal_", Guid.NewGuid().ToString("N").AsSpan(0, 12));
            var quotedTable = dialect.QuoteIdentifier(tableName);
            var completed = false;
            try
            {
                await ExecuteNonQueryAsync(connection, null, connectionFactory, dialect.BuildCreateTableSql(quotedTable, columnCount), cancellationToken).ConfigureAwait(false);

                foreach (var rowCount in options.RowCounts)
                {
                    await MeasureInsertStrategiesAsync(
                        connection, connectionFactory, dialect, quotedTable, columnCount, rowCount,
                        supportsDbBatch, arrayCalibrator, options, measurements, cancellationToken).ConfigureAwait(false);

                    await MeasureUpdateStrategiesAsync(
                        connection, connectionFactory, dialect, quotedTable, columnCount, rowCount,
                        supportsDbBatch, arrayCalibrator, options, measurements, cancellationToken).ConfigureAwait(false);
                }

                completed = true;
            }
            finally
            {
                await DropScratchTableAsync(connection, connectionFactory, dialect.BuildDropTableSql(quotedTable), suppressErrors: !completed).ConfigureAwait(false);
            }
        }

        return BuildCalibration(provider, supportsDbBatch, arrayCalibrator is not null, options, measurements);
    }

    /// <summary>
    /// Runs the batch strategy calibration and writes the validated JSON configuration to <paramref name="outputPath"/>.
    /// </summary>
    public static async Task<InquiryBatchCalibration> CalibrateToFileAsync(
        IInquiryConnectionFactory connectionFactory,
        string outputPath,
        InquiryBatchCalibrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var calibration = await CalibrateAsync(connectionFactory, options, cancellationToken).ConfigureAwait(false);
        calibration.Save(outputPath);
        return calibration;
    }

    /// <summary>
    /// Runs the batch strategy calibration against the database configured on <paramref name="inquiry"/>.
    /// </summary>
    public static Task<InquiryBatchCalibration> CalibrateBatchStrategiesAsync(
        this IInquiry inquiry,
        InquiryBatchCalibrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inquiry);
        if (inquiry is not DefaultInquiry defaultInquiry)
        {
            throw new NotSupportedException("Batch strategy calibration requires the built-in DefaultInquiry implementation.");
        }

        return CalibrateAsync(defaultInquiry.ConnectionFactory, options, cancellationToken);
    }

    /// <summary>
    /// Runs the batch strategy calibration against the database configured on <paramref name="inquiry"/>
    /// and saves the validated JSON configuration to <paramref name="outputPath"/>.
    /// </summary>
    public static Task<InquiryBatchCalibration> CalibrateBatchStrategiesToFileAsync(
        this IInquiry inquiry,
        string outputPath,
        InquiryBatchCalibrationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inquiry);
        if (inquiry is not DefaultInquiry defaultInquiry)
        {
            throw new NotSupportedException("Batch strategy calibration requires the built-in DefaultInquiry implementation.");
        }

        return CalibrateToFileAsync(defaultInquiry.ConnectionFactory, outputPath, options, cancellationToken);
    }

    private static async Task MeasureInsertStrategiesAsync(
        DbConnection connection,
        IInquiryConnectionFactory connectionFactory,
        DialectProfile dialect,
        string quotedTable,
        int columnCount,
        int rowCount,
        bool supportsDbBatch,
        IInquiryArrayBatchCalibration? arrayCalibrator,
        InquiryBatchCalibrationOptions options,
        List<InquiryBatchCalibrationMeasurement> measurements,
        CancellationToken cancellationToken)
    {
        var singleInsertSql = dialect.BuildSingleInsertSql(quotedTable, columnCount);
        var paramNames = BuildSingleRowParameterNames(dialect, columnCount);

        var reusedMs = await MeasureStrategyAsync(
            connection, connectionFactory, dialect, quotedTable, options,
            async (tx, token) =>
            {
                await using var cmd = CreateCommand(connection, tx, connectionFactory, singleInsertSql);
                var parameters = new DbParameter[columnCount];
                for (var c = 0; c < columnCount; c++)
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = paramNames[c];
                    p.DbType = DbType.Int32;
                    p.Value = 0;
                    cmd.Parameters.Add(p);
                    parameters[c] = p;
                }

                connectionFactory.FinalizeCommand(cmd);
                if (dialect.PrepareReusedInsert)
                {
                    await cmd.PrepareAsync(token).ConfigureAwait(false);
                }

                for (var r = 1; r <= rowCount; r++)
                {
                    parameters[0].Value = r;
                    for (var c = 1; c < columnCount; c++)
                    {
                        parameters[c].Value = r + c;
                    }

                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            },
            seedBefore: false, rowCount: 0, columnCount, cancellationToken).ConfigureAwait(false);
        measurements.Add(new InquiryBatchCalibrationMeasurement(OperationInsert, StrategyReusedCommand, columnCount, rowCount, reusedMs));

        if (supportsDbBatch)
        {
            var dbBatchMs = await MeasureStrategyAsync(
                connection, connectionFactory, dialect, quotedTable, options,
                async (tx, token) =>
                {
                    await using var batch = connection.CreateBatch();
                    batch.Transaction = tx;
                    for (var r = 1; r <= rowCount; r++)
                    {
                        var cmd = batch.CreateBatchCommand();
                        cmd.CommandText = singleInsertSql;
                        for (var c = 0; c < columnCount; c++)
                        {
                            var p = cmd.CreateParameter();
                            p.ParameterName = paramNames[c];
                            p.DbType = DbType.Int32;
                            p.Value = c == 0 ? r : r + c;
                            cmd.Parameters.Add(p);
                        }

                        batch.BatchCommands.Add(cmd);
                    }

                    await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                },
                seedBefore: false, rowCount: 0, columnCount, cancellationToken).ConfigureAwait(false);
            measurements.Add(new InquiryBatchCalibrationMeasurement(OperationInsert, StrategyDbBatch, columnCount, rowCount, dbBatchMs));
        }

        var effectiveMaxParameters = Math.Min(options.MaxParametersPerCommand, dialect.HardMaxParametersPerCommand);
        if (dialect.SupportsMultiRowInsert && rowCount * columnCount <= effectiveMaxParameters)
        {
            var multiRowSql = dialect.BuildMultiRowInsertSql(quotedTable, columnCount, rowCount);
            var multiRowMs = await MeasureStrategyAsync(
                connection, connectionFactory, dialect, quotedTable, options,
                async (tx, token) =>
                {
                    await using var cmd = CreateCommand(connection, tx, connectionFactory, multiRowSql);
                    for (var r = 0; r < rowCount; r++)
                    {
                        for (var c = 0; c < columnCount; c++)
                        {
                            var p = cmd.CreateParameter();
                            p.ParameterName = dialect.RuntimeParameterPrefix + "p" + r.ToString(CultureInfo.InvariantCulture) + "_" + c.ToString(CultureInfo.InvariantCulture);
                            p.DbType = DbType.Int32;
                            p.Value = c == 0 ? r + 1 : r + 1 + c;
                            cmd.Parameters.Add(p);
                        }
                    }

                    connectionFactory.FinalizeCommand(cmd);
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                },
                seedBefore: false, rowCount: 0, columnCount, cancellationToken).ConfigureAwait(false);
            measurements.Add(new InquiryBatchCalibrationMeasurement(OperationInsert, StrategyMultiRowValues, columnCount, rowCount, multiRowMs));
        }

        if (arrayCalibrator is not null)
        {
            var columns = BuildInsertColumns(columnCount, rowCount);
            var arrayMs = await MeasureStrategyAsync(
                connection, connectionFactory, dialect, quotedTable, options,
                (tx, token) => arrayCalibrator.ExecuteCalibrationArrayBatchAsync(connection, tx, singleInsertSql, paramNames, columns, token),
                seedBefore: false, rowCount: 0, columnCount, cancellationToken).ConfigureAwait(false);
            measurements.Add(new InquiryBatchCalibrationMeasurement(OperationInsert, StrategyArrayBinding, columnCount, rowCount, arrayMs));
        }
    }

    private static async Task MeasureUpdateStrategiesAsync(
        DbConnection connection,
        IInquiryConnectionFactory connectionFactory,
        DialectProfile dialect,
        string quotedTable,
        int columnCount,
        int rowCount,
        bool supportsDbBatch,
        IInquiryArrayBatchCalibration? arrayCalibrator,
        InquiryBatchCalibrationOptions options,
        List<InquiryBatchCalibrationMeasurement> measurements,
        CancellationToken cancellationToken)
    {
        var singleUpdateSql = dialect.BuildSingleUpdateSql(quotedTable, columnCount);
        var updateParamNames = BuildUpdateParameterNames(dialect, columnCount);

        var reusedMs = await MeasureStrategyAsync(
            connection, connectionFactory, dialect, quotedTable, options,
            async (tx, token) =>
            {
                await using var cmd = CreateCommand(connection, tx, connectionFactory, singleUpdateSql);
                var parameters = new DbParameter[columnCount];
                for (var i = 0; i < columnCount; i++)
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = updateParamNames[i];
                    p.DbType = DbType.Int32;
                    p.Value = 0;
                    cmd.Parameters.Add(p);
                    parameters[i] = p;
                }

                connectionFactory.FinalizeCommand(cmd);
                for (var r = 1; r <= rowCount; r++)
                {
                    for (var c = 1; c < columnCount; c++)
                    {
                        parameters[c - 1].Value = r + c + 1000;
                    }

                    parameters[columnCount - 1].Value = r;
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            },
            seedBefore: true, rowCount, columnCount, cancellationToken).ConfigureAwait(false);
        measurements.Add(new InquiryBatchCalibrationMeasurement(OperationUpdate, StrategyReusedCommand, columnCount, rowCount, reusedMs));

        if (supportsDbBatch)
        {
            var dbBatchMs = await MeasureStrategyAsync(
                connection, connectionFactory, dialect, quotedTable, options,
                async (tx, token) =>
                {
                    await using var batch = connection.CreateBatch();
                    batch.Transaction = tx;
                    for (var r = 1; r <= rowCount; r++)
                    {
                        var cmd = batch.CreateBatchCommand();
                        cmd.CommandText = singleUpdateSql;
                        for (var c = 1; c < columnCount; c++)
                        {
                            var p = cmd.CreateParameter();
                            p.ParameterName = updateParamNames[c - 1];
                            p.DbType = DbType.Int32;
                            p.Value = r + c + 1000;
                            cmd.Parameters.Add(p);
                        }

                        var keyParam = cmd.CreateParameter();
                        keyParam.ParameterName = updateParamNames[columnCount - 1];
                        keyParam.DbType = DbType.Int32;
                        keyParam.Value = r;
                        cmd.Parameters.Add(keyParam);
                        batch.BatchCommands.Add(cmd);
                    }

                    await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                },
                seedBefore: true, rowCount, columnCount, cancellationToken).ConfigureAwait(false);
            measurements.Add(new InquiryBatchCalibrationMeasurement(OperationUpdate, StrategyDbBatch, columnCount, rowCount, dbBatchMs));
        }

        var effectiveMaxParameters = Math.Min(options.MaxParametersPerCommand, dialect.HardMaxParametersPerCommand);
        if (dialect.SupportsDerivedTableUpdate && rowCount * columnCount <= effectiveMaxParameters)
        {
            var derivedSql = dialect.BuildDerivedTableUpdateSql(quotedTable, columnCount, rowCount);
            var derivedMs = await MeasureStrategyAsync(
                connection, connectionFactory, dialect, quotedTable, options,
                async (tx, token) =>
                {
                    await using var cmd = CreateCommand(connection, tx, connectionFactory, derivedSql);
                    for (var r = 0; r < rowCount; r++)
                    {
                        for (var c = 0; c < columnCount; c++)
                        {
                            var p = cmd.CreateParameter();
                            p.ParameterName = "@_u" + r.ToString(CultureInfo.InvariantCulture) + "_" + c.ToString(CultureInfo.InvariantCulture);
                            p.DbType = DbType.Int32;
                            p.Value = c == 0 ? r + 1 : r + 1 + c + 1000;
                            cmd.Parameters.Add(p);
                        }
                    }

                    connectionFactory.FinalizeCommand(cmd);
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                },
                seedBefore: true, rowCount, columnCount, cancellationToken).ConfigureAwait(false);
            measurements.Add(new InquiryBatchCalibrationMeasurement(OperationUpdate, StrategyDerivedTableUpdate, columnCount, rowCount, derivedMs));
        }

        if (arrayCalibrator is not null)
        {
            var columns = BuildUpdateColumns(columnCount, rowCount);
            var arrayMs = await MeasureStrategyAsync(
                connection, connectionFactory, dialect, quotedTable, options,
                (tx, token) => arrayCalibrator.ExecuteCalibrationArrayBatchAsync(connection, tx, singleUpdateSql, updateParamNames, columns, token),
                seedBefore: true, rowCount, columnCount, cancellationToken).ConfigureAwait(false);
            measurements.Add(new InquiryBatchCalibrationMeasurement(OperationUpdate, StrategyArrayBinding, columnCount, rowCount, arrayMs));
        }
    }

    private static async Task<double> MeasureStrategyAsync(
        DbConnection connection,
        IInquiryConnectionFactory connectionFactory,
        DialectProfile dialect,
        string quotedTable,
        InquiryBatchCalibrationOptions options,
        Func<DbTransaction, CancellationToken, Task> execute,
        bool seedBefore,
        int rowCount,
        int columnCount,
        CancellationToken cancellationToken)
    {
        if (seedBefore)
        {
            await SeedRowsAsync(connection, connectionFactory, dialect, quotedTable, columnCount, rowCount, cancellationToken).ConfigureAwait(false);
        }

        var completed = false;
        try
        {
            for (var i = 0; i < options.WarmupIterations; i++)
            {
                await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
                await execute(tx, cancellationToken).ConfigureAwait(false);
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            var samples = new double[options.MeasuredIterations];
            for (var i = 0; i < options.MeasuredIterations; i++)
            {
                await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
                var start = Stopwatch.GetTimestamp();
                await execute(tx, cancellationToken).ConfigureAwait(false);
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            completed = true;
            Array.Sort(samples);
            return samples[samples.Length / 2];
        }
        finally
        {
            if (seedBefore)
            {
                try
                {
                    if (connection.State == ConnectionState.Open)
                    {
                        await ExecuteNonQueryAsync(connection, null, connectionFactory, "DELETE FROM " + quotedTable, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception) when (!completed)
                {
                    // Never mask an in-flight exception during scratch-row cleanup; outer finally drops the table.
                }
                catch (DbException)
                {
                    // Outer finally drops the scratch table; avoid failing a completed sample on cleanup.
                }
                catch (InvalidOperationException)
                {
                    // Outer finally drops the scratch table on a fresh connection if this one closed.
                }
            }
        }
    }

    private static async Task SeedRowsAsync(
        DbConnection connection,
        IInquiryConnectionFactory connectionFactory,
        DialectProfile dialect,
        string quotedTable,
        int columnCount,
        int rowCount,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(connection, null, connectionFactory, "DELETE FROM " + quotedTable, cancellationToken).ConfigureAwait(false);
        var sql = dialect.BuildSingleInsertSql(quotedTable, columnCount);
        var paramNames = BuildSingleRowParameterNames(dialect, columnCount);

        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await using var cmd = CreateCommand(connection, tx, connectionFactory, sql);
        var parameters = new DbParameter[columnCount];
        for (var c = 0; c < columnCount; c++)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = paramNames[c];
            p.DbType = DbType.Int32;
            p.Value = 0;
            cmd.Parameters.Add(p);
            parameters[c] = p;
        }

        connectionFactory.FinalizeCommand(cmd);
        for (var r = 1; r <= rowCount; r++)
        {
            parameters[0].Value = r;
            for (var c = 1; c < columnCount; c++)
            {
                parameters[c].Value = r + c;
            }

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static InquiryBatchCalibration BuildCalibration(
        string provider,
        bool supportsDbBatch,
        bool supportsArrayBinding,
        InquiryBatchCalibrationOptions options,
        List<InquiryBatchCalibrationMeasurement> measurements)
    {
        var rowMode = SelectRowExecutionMode(supportsDbBatch, supportsArrayBinding, measurements);
        var rowStrategyName = rowMode switch
        {
            InquiryBatchExecutionMode.DbBatch => StrategyDbBatch,
            InquiryBatchExecutionMode.ArrayBinding => StrategyArrayBinding,
            _ => StrategyReusedCommand,
        };

        int? setBasedInsertThreshold = null;
        if (string.Equals(provider, "sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            setBasedInsertThreshold = SelectSqlServerInsertThreshold(options.RowCounts, rowStrategyName, measurements);
        }

        int? setBasedUpdateMinRows = null;
        int? setBasedUpdateMaxRows = null;
        if (provider is "mysql" or "mariadb")
        {
            (setBasedUpdateMinRows, setBasedUpdateMaxRows) = SelectDerivedTableUpdateBounds(options.RowCounts, rowStrategyName, measurements);
        }

        var insertMaxBatchSize = SelectBestChunkSize(
            provider, OperationInsert, options.RowCounts, rowStrategyName,
            setBasedInsertThreshold, setBasedUpdateMinRows, setBasedUpdateMaxRows, measurements);
        var updateMaxBatchSize = SelectBestChunkSize(
            provider, OperationUpdate, options.RowCounts, rowStrategyName,
            setBasedInsertThreshold, setBasedUpdateMinRows, setBasedUpdateMaxRows, measurements);

        var calibration = new InquiryBatchCalibration
        {
            SchemaVersion = InquiryBatchCalibration.CurrentSchemaVersion,
            Provider = provider,
            CalibratedAtUtc = DateTimeOffset.UtcNow,
            InsertMaxBatchSize = insertMaxBatchSize,
            UpdateMaxBatchSize = updateMaxBatchSize,
            SetBasedInsertThreshold = setBasedInsertThreshold,
            SetBasedUpdateMinRows = setBasedUpdateMinRows,
            SetBasedUpdateMaxRows = setBasedUpdateMaxRows,
            RowExecutionMode = rowMode,
            Measurements = measurements,
        };
        calibration.Validate();
        return calibration;
    }

    private static InquiryBatchExecutionMode SelectRowExecutionMode(
        bool supportsDbBatch,
        bool supportsArrayBinding,
        List<InquiryBatchCalibrationMeasurement> measurements)
    {
        if (supportsArrayBinding)
        {
            var arrayTotal = SumStrategyMs(StrategyArrayBinding, measurements);
            var reusedTotal = SumStrategyMs(StrategyReusedCommand, measurements);
            return arrayTotal <= reusedTotal
                ? InquiryBatchExecutionMode.ArrayBinding
                : InquiryBatchExecutionMode.ReusedCommand;
        }

        if (supportsDbBatch)
        {
            var batchTotal = SumStrategyMs(StrategyDbBatch, measurements);
            var reusedTotal = SumStrategyMs(StrategyReusedCommand, measurements);
            return batchTotal <= reusedTotal
                ? InquiryBatchExecutionMode.DbBatch
                : InquiryBatchExecutionMode.ReusedCommand;
        }

        return InquiryBatchExecutionMode.ReusedCommand;
    }

    private static int? SelectSqlServerInsertThreshold(
        IReadOnlyList<int> rowCounts,
        string rowStrategy,
        List<InquiryBatchCalibrationMeasurement> measurements)
    {
        // Require a contiguous winning run from the smallest measured row count so a single noisy win
        // at a larger size does not force multi-row VALUES across smaller sizes where it measured slower.
        var highestWinningRowCount = 0;
        var anyMeasured = false;

        foreach (var rowCount in rowCounts)
        {
            if (!TryGetPairedAverageMs(OperationInsert, StrategyMultiRowValues, rowStrategy, rowCount, measurements, out var multiRow, out var rowBased))
            {
                continue;
            }

            anyMeasured = true;
            if (multiRow <= rowBased)
            {
                highestWinningRowCount = rowCount;
            }
            else
            {
                break;
            }
        }

        if (!anyMeasured)
        {
            return null;
        }

        return highestWinningRowCount == 0 ? 0 : highestWinningRowCount + 1;
    }

    private static (int? MinRows, int? MaxRows) SelectDerivedTableUpdateBounds(
        IReadOnlyList<int> rowCounts,
        string rowStrategy,
        List<InquiryBatchCalibrationMeasurement> measurements)
    {
        // Pick the longest contiguous winning run so an isolated loss in the middle is not bridged.
        var measuredRows = new List<(int RowCount, bool DerivedWon)>();
        foreach (var rowCount in rowCounts)
        {
            if (TryGetPairedAverageMs(OperationUpdate, StrategyDerivedTableUpdate, rowStrategy, rowCount, measurements, out var derived, out var rowBased))
            {
                measuredRows.Add((rowCount, derived <= rowBased));
            }
        }

        if (measuredRows.Count == 0)
        {
            return (null, null);
        }

        var bestStart = -1;
        var bestEnd = -1;
        var currentStart = -1;
        for (var i = 0; i < measuredRows.Count; i++)
        {
            if (measuredRows[i].DerivedWon)
            {
                if (currentStart < 0)
                {
                    currentStart = i;
                }

                if (bestStart < 0 || (i - currentStart) >= (bestEnd - bestStart))
                {
                    bestStart = currentStart;
                    bestEnd = i;
                }
            }
            else
            {
                currentStart = -1;
            }
        }

        if (bestStart < 0)
        {
            return (null, 0);
        }

        var minRows = bestStart == 0 ? 2 : measuredRows[bestStart].RowCount;
        int? maxRows = bestEnd == measuredRows.Count - 1 ? null : measuredRows[bestEnd].RowCount;
        return (minRows, maxRows);
    }

    private static int? SelectBestChunkSize(
        string provider,
        string operation,
        IReadOnlyList<int> rowCounts,
        string rowStrategyName,
        int? setBasedInsertThreshold,
        int? setBasedUpdateMinRows,
        int? setBasedUpdateMaxRows,
        List<InquiryBatchCalibrationMeasurement> measurements)
    {
        var allowsRowFallback = (provider == "sqlserver" && operation == OperationInsert)
            || (provider is "mysql" or "mariadb" && operation == OperationUpdate);

        var rowTimings = new List<(int RowCount, Dictionary<int, double> PerColumn)>();
        foreach (var rowCount in rowCounts)
        {
            var preferredStrategy = GetSelectedStrategyForSize(
                provider, operation, rowCount, rowStrategyName,
                setBasedInsertThreshold, setBasedUpdateMinRows, setBasedUpdateMaxRows);

            var perColumn = new Dictionary<int, double>();
            for (var i = 0; i < measurements.Count; i++)
            {
                var m = measurements[i];
                if (m.Operation == operation && m.RowCount == rowCount && m.Strategy == preferredStrategy)
                {
                    perColumn[m.ColumnCount] = m.MedianMilliseconds;
                }
            }

            // Adaptive SQL Server inserts and MySQL/MariaDB updates fall back to the row strategy when a wide
            // table exceeds the set-based parameter cap. PostgreSQL/MySQL/MariaDB inserts stay multi-row with
            // smaller chunks, so they must not mix row-strategy timings into chunk-size selection.
            if (allowsRowFallback && preferredStrategy != rowStrategyName)
            {
                for (var i = 0; i < measurements.Count; i++)
                {
                    var m = measurements[i];
                    if (m.Operation == operation && m.RowCount == rowCount && m.Strategy == rowStrategyName && !perColumn.ContainsKey(m.ColumnCount))
                    {
                        perColumn[m.ColumnCount] = m.MedianMilliseconds;
                    }
                }
            }

            if (perColumn.Count > 0)
            {
                rowTimings.Add((rowCount, perColumn));
            }
        }

        if (rowTimings.Count == 0)
        {
            return null;
        }

        // Compare row counts across the intersection of column counts measured at every candidate row count
        // so skipping a wide table at larger row counts cannot bias the average ms/row.
        var commonColumns = new HashSet<int>(rowTimings[0].PerColumn.Keys);
        for (var i = 1; i < rowTimings.Count; i++)
        {
            commonColumns.IntersectWith(rowTimings[i].PerColumn.Keys);
        }

        if (commonColumns.Count == 0)
        {
            return null;
        }

        var maxMeasuredRowCount = rowTimings[rowTimings.Count - 1].RowCount;
        int? bestRowCount = null;
        var bestMsPerRow = double.MaxValue;

        for (var i = 0; i < rowTimings.Count; i++)
        {
            var (rowCount, perColumn) = rowTimings[i];
            var totalMs = 0d;
            foreach (var columnCount in commonColumns)
            {
                totalMs += perColumn[columnCount];
            }

            var averageMsPerRow = totalMs / commonColumns.Count / rowCount;
            if (averageMsPerRow < bestMsPerRow)
            {
                bestMsPerRow = averageMsPerRow;
                bestRowCount = rowCount;
            }
        }

        // Only emit an explicit chunk cap when an interior sampled size outperformed the largest measured size;
        // otherwise keep null so InquiryOptions.MaxBatchSize applies unchanged.
        return bestRowCount is { } winner && winner < maxMeasuredRowCount ? winner : null;
    }

    private static string GetSelectedStrategyForSize(
        string provider,
        string operation,
        int rowCount,
        string rowStrategyName,
        int? setBasedInsertThreshold,
        int? setBasedUpdateMinRows,
        int? setBasedUpdateMaxRows)
    {
        if (operation == OperationInsert)
        {
            if (provider is "postgresql" or "mysql" or "mariadb")
            {
                return StrategyMultiRowValues;
            }

            if (provider == "sqlserver" && setBasedInsertThreshold is { } threshold && rowCount < threshold)
            {
                return StrategyMultiRowValues;
            }

            return rowStrategyName;
        }

        if (provider is "mysql" or "mariadb")
        {
            var minRows = setBasedUpdateMinRows ?? 2;
            var withinMax = setBasedUpdateMaxRows is null || (setBasedUpdateMaxRows.Value > 0 && rowCount <= setBasedUpdateMaxRows.Value);
            if (withinMax && rowCount >= minRows)
            {
                return StrategyDerivedTableUpdate;
            }
        }

        return rowStrategyName;
    }

    private static double SumStrategyMs(string strategy, List<InquiryBatchCalibrationMeasurement> measurements)
    {
        var sum = 0d;
        for (var i = 0; i < measurements.Count; i++)
        {
            if (measurements[i].Strategy == strategy)
            {
                sum += measurements[i].MedianMilliseconds;
            }
        }

        return sum;
    }

    private static bool TryGetPairedAverageMs(
        string operation,
        string strategyA,
        string strategyB,
        int rowCount,
        List<InquiryBatchCalibrationMeasurement> measurements,
        out double averageA,
        out double averageB)
    {
        var byColumnA = new Dictionary<int, double>();
        var byColumnB = new Dictionary<int, double>();
        for (var i = 0; i < measurements.Count; i++)
        {
            var m = measurements[i];
            if (m.Operation != operation || m.RowCount != rowCount)
            {
                continue;
            }

            if (m.Strategy == strategyA)
            {
                byColumnA[m.ColumnCount] = m.MedianMilliseconds;
            }
            else if (m.Strategy == strategyB)
            {
                byColumnB[m.ColumnCount] = m.MedianMilliseconds;
            }
        }

        var sumA = 0d;
        var sumB = 0d;
        var paired = 0;
        foreach (var pair in byColumnA)
        {
            if (byColumnB.TryGetValue(pair.Key, out var msB))
            {
                sumA += pair.Value;
                sumB += msB;
                paired++;
            }
        }

        if (paired == 0)
        {
            averageA = 0;
            averageB = 0;
            return false;
        }

        averageA = sumA / paired;
        averageB = sumB / paired;
        return true;
    }

    private static int[][] BuildInsertColumns(int columnCount, int rowCount)
    {
        var columns = new int[columnCount][];
        for (var c = 0; c < columnCount; c++)
        {
            var values = new int[rowCount];
            for (var r = 0; r < rowCount; r++)
            {
                values[r] = c == 0 ? r + 1 : r + 1 + c;
            }

            columns[c] = values;
        }

        return columns;
    }

    private static int[][] BuildUpdateColumns(int columnCount, int rowCount)
    {
        var columns = new int[columnCount][];
        for (var c = 1; c < columnCount; c++)
        {
            var values = new int[rowCount];
            for (var r = 0; r < rowCount; r++)
            {
                values[r] = r + 1 + c + 1000;
            }

            columns[c - 1] = values;
        }

        var keys = new int[rowCount];
        for (var r = 0; r < rowCount; r++)
        {
            keys[r] = r + 1;
        }

        columns[columnCount - 1] = keys;
        return columns;
    }

    private static string[] BuildSingleRowParameterNames(DialectProfile dialect, int columnCount)
    {
        var names = new string[columnCount];
        for (var c = 0; c < columnCount; c++)
        {
            names[c] = dialect.RuntimeParameterPrefix + "c" + c.ToString(CultureInfo.InvariantCulture);
        }

        return names;
    }

    private static string[] BuildUpdateParameterNames(DialectProfile dialect, int columnCount)
    {
        var names = new string[columnCount];
        for (var c = 1; c < columnCount; c++)
        {
            names[c - 1] = dialect.RuntimeParameterPrefix + "c" + c.ToString(CultureInfo.InvariantCulture);
        }

        names[columnCount - 1] = dialect.RuntimeParameterPrefix + "c0";
        return names;
    }

    private static DbCommand CreateCommand(
        DbConnection connection,
        DbTransaction? transaction,
        IInquiryConnectionFactory connectionFactory,
        string sql)
    {
        var command = connection.CreateCommand();
        connectionFactory.InitializeCommand(command);
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static async Task ExecuteNonQueryAsync(
        DbConnection connection,
        DbTransaction? transaction,
        IInquiryConnectionFactory connectionFactory,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var cmd = CreateCommand(connection, transaction, connectionFactory, sql);
        connectionFactory.FinalizeCommand(cmd);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DropScratchTableAsync(
        DbConnection connection,
        IInquiryConnectionFactory connectionFactory,
        string dropSql,
        bool suppressErrors)
    {
        try
        {
            if (connection.State == ConnectionState.Open)
            {
                await ExecuteNonQueryAsync(connection, null, connectionFactory, dropSql, CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception) when (suppressErrors)
        {
            // Fall through to retry drop on a fresh connection without masking the in-flight exception.
        }
        catch (DbException)
        {
            // Fall through to retry drop on a fresh connection.
        }
        catch (InvalidOperationException)
        {
            // Fall through to retry drop on a fresh connection.
        }

        try
        {
            await using var cleanupConnection = await connectionFactory.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            await ExecuteNonQueryAsync(cleanupConnection, null, connectionFactory, dropSql, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) when (suppressErrors)
        {
            // Never replace the original calibration failure with a cleanup exception.
        }
    }

    private static string ResolveProvider(string? explicitProvider, string? factoryProvider)
    {
        var normalizedExplicit = string.IsNullOrWhiteSpace(explicitProvider) ? null : NormalizeProvider(explicitProvider);
        var normalizedFactory = string.IsNullOrWhiteSpace(factoryProvider) ? null : NormalizeProvider(factoryProvider);

        if (normalizedExplicit is not null
            && normalizedFactory is not null
            && !string.Equals(normalizedExplicit, normalizedFactory, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Calibration options specify provider '{normalizedExplicit}', which does not match connection factory provider '{normalizedFactory}'.");
        }

        return normalizedExplicit ?? normalizedFactory ?? NormalizeProvider(null);
    }

    private static string NormalizeProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            throw new InvalidOperationException(
                "Unable to determine the database provider for calibration. Set InquiryBatchCalibrationOptions.Provider explicitly for custom connection factories.");
        }

        var normalized = provider.Trim().ToLowerInvariant();
        return normalized switch
        {
            "sqlite" or "sqlserver" or "postgresql" or "mysql" or "mariadb" or "oracle" => normalized,
            _ => throw new InvalidOperationException($"Unsupported calibration provider '{provider}'."),
        };
    }

    private sealed class DialectProfile
    {
        public required string SqlParameterPrefix { get; init; }
        public required string RuntimeParameterPrefix { get; init; }
        public required string IntColumnType { get; init; }
        public required bool SupportsMultiRowInsert { get; init; }
        public required bool SupportsDerivedTableUpdate { get; init; }
        public required bool PrepareReusedInsert { get; init; }
        public required int HardMaxParametersPerCommand { get; init; }
        public required Func<string, string> QuoteIdentifier { get; init; }
        public required Func<string, string> BuildDropTableSql { get; init; }

        public static DialectProfile ForProvider(string provider) => provider switch
        {
            "sqlite" => new DialectProfile
            {
                SqlParameterPrefix = "@",
                RuntimeParameterPrefix = "@",
                IntColumnType = "INTEGER",
                SupportsMultiRowInsert = false,
                SupportsDerivedTableUpdate = false,
                PrepareReusedInsert = true,
                HardMaxParametersPerCommand = 32766,
                QuoteIdentifier = static name => "\"" + name + "\"",
                BuildDropTableSql = static table => "DROP TABLE IF EXISTS " + table,
            },
            "sqlserver" => new DialectProfile
            {
                SqlParameterPrefix = "@",
                RuntimeParameterPrefix = "@",
                IntColumnType = "INT",
                SupportsMultiRowInsert = true,
                SupportsDerivedTableUpdate = false,
                PrepareReusedInsert = false,
                HardMaxParametersPerCommand = 2100,
                QuoteIdentifier = static name => "[" + name + "]",
                BuildDropTableSql = static table => "DROP TABLE IF EXISTS " + table,
            },
            "postgresql" => new DialectProfile
            {
                SqlParameterPrefix = "@",
                RuntimeParameterPrefix = "@",
                IntColumnType = "INTEGER",
                SupportsMultiRowInsert = true,
                SupportsDerivedTableUpdate = false,
                PrepareReusedInsert = false,
                HardMaxParametersPerCommand = 65535,
                QuoteIdentifier = static name => "\"" + name + "\"",
                BuildDropTableSql = static table => "DROP TABLE IF EXISTS " + table,
            },
            "mysql" or "mariadb" => new DialectProfile
            {
                SqlParameterPrefix = "@",
                RuntimeParameterPrefix = "@",
                IntColumnType = "INT",
                SupportsMultiRowInsert = true,
                SupportsDerivedTableUpdate = true,
                PrepareReusedInsert = false,
                HardMaxParametersPerCommand = 65535,
                QuoteIdentifier = static name => "`" + name + "`",
                BuildDropTableSql = static table => "DROP TABLE IF EXISTS " + table,
            },
            "oracle" => new DialectProfile
            {
                SqlParameterPrefix = ":",
                RuntimeParameterPrefix = string.Empty,
                IntColumnType = "NUMBER(10)",
                SupportsMultiRowInsert = false,
                SupportsDerivedTableUpdate = false,
                PrepareReusedInsert = false,
                HardMaxParametersPerCommand = 65535,
                QuoteIdentifier = static name => name.ToUpperInvariant(),
                BuildDropTableSql = static table => "DROP TABLE " + table + " PURGE",
            },
            _ => throw new InvalidOperationException($"Unsupported calibration provider '{provider}'."),
        };

        public string BuildCreateTableSql(string quotedTable, int columnCount)
        {
            var sb = new StringBuilder();
            sb.Append("CREATE TABLE ").Append(quotedTable).Append(" (");
            sb.Append(QuoteIdentifier("c0")).Append(' ').Append(IntColumnType).Append(" PRIMARY KEY");
            for (var c = 1; c < columnCount; c++)
            {
                sb.Append(", ").Append(QuoteIdentifier("c" + c.ToString(CultureInfo.InvariantCulture)))
                    .Append(' ').Append(IntColumnType).Append(" NOT NULL");
            }

            sb.Append(')');
            return sb.ToString();
        }

        public string BuildSingleInsertSql(string quotedTable, int columnCount)
        {
            var sb = new StringBuilder();
            sb.Append("INSERT INTO ").Append(quotedTable).Append(" (");
            for (var c = 0; c < columnCount; c++)
            {
                if (c > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(QuoteIdentifier("c" + c.ToString(CultureInfo.InvariantCulture)));
            }

            sb.Append(") VALUES (");
            for (var c = 0; c < columnCount; c++)
            {
                if (c > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(SqlParameterPrefix).Append('c').Append(c.ToString(CultureInfo.InvariantCulture));
            }

            sb.Append(')');
            return sb.ToString();
        }

        public string BuildMultiRowInsertSql(string quotedTable, int columnCount, int rowCount)
        {
            var sb = new StringBuilder(64 + rowCount * columnCount * 10);
            sb.Append("INSERT INTO ").Append(quotedTable).Append(" (");
            for (var c = 0; c < columnCount; c++)
            {
                if (c > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(QuoteIdentifier("c" + c.ToString(CultureInfo.InvariantCulture)));
            }

            sb.Append(") VALUES ");
            for (var r = 0; r < rowCount; r++)
            {
                if (r > 0)
                {
                    sb.Append(", ");
                }

                sb.Append('(');
                for (var c = 0; c < columnCount; c++)
                {
                    if (c > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append(SqlParameterPrefix).Append('p').Append(r.ToString(CultureInfo.InvariantCulture))
                        .Append('_').Append(c.ToString(CultureInfo.InvariantCulture));
                }

                sb.Append(')');
            }

            return sb.ToString();
        }

        public string BuildSingleUpdateSql(string quotedTable, int columnCount)
        {
            var sb = new StringBuilder();
            sb.Append("UPDATE ").Append(quotedTable).Append(" SET ");
            for (var c = 1; c < columnCount; c++)
            {
                if (c > 1)
                {
                    sb.Append(", ");
                }

                var col = "c" + c.ToString(CultureInfo.InvariantCulture);
                sb.Append(QuoteIdentifier(col)).Append(" = ").Append(SqlParameterPrefix).Append(col);
            }

            sb.Append(" WHERE ").Append(QuoteIdentifier("c0")).Append(" = ").Append(SqlParameterPrefix).Append("c0");
            return sb.ToString();
        }

        public string BuildDerivedTableUpdateSql(string quotedTable, int columnCount, int rowCount)
        {
            var sb = new StringBuilder(128 + rowCount * columnCount * 16);
            sb.Append("UPDATE ").Append(quotedTable).Append(" AS `_t` INNER JOIN (");
            for (var r = 0; r < rowCount; r++)
            {
                sb.Append(r == 0 ? "SELECT " : " UNION ALL SELECT ");
                for (var c = 0; c < columnCount; c++)
                {
                    if (c > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append("@_u").Append(r.ToString(CultureInfo.InvariantCulture))
                        .Append('_').Append(c.ToString(CultureInfo.InvariantCulture));
                    if (r == 0)
                    {
                        sb.Append(" AS ").Append(QuoteIdentifier("c" + c.ToString(CultureInfo.InvariantCulture)));
                    }
                }
            }

            sb.Append(") AS `_v` ON `_t`.").Append(QuoteIdentifier("c0")).Append(" = `_v`.").Append(QuoteIdentifier("c0")).Append(" SET ");
            for (var c = 1; c < columnCount; c++)
            {
                if (c > 1)
                {
                    sb.Append(", ");
                }

                var q = QuoteIdentifier("c" + c.ToString(CultureInfo.InvariantCulture));
                sb.Append("`_t`.").Append(q).Append(" = `_v`.").Append(q);
            }

            return sb.ToString();
        }
    }
}
