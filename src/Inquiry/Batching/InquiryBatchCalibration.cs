using System.Globalization;
using System.Text;
using System.Text.Json;
using Inquiry.Commands;
using Inquiry.Connections;

namespace Inquiry.Batching;

/// <summary>
/// One measured timing entry recorded by <see cref="InquiryBatchCalibrator"/> for a specific
/// batch operation, strategy, schema width, and row count.
/// </summary>
public sealed class InquiryBatchCalibrationMeasurement
{
    /// <summary>Initializes a new <see cref="InquiryBatchCalibrationMeasurement"/>.</summary>
    public InquiryBatchCalibrationMeasurement(
        string operation,
        string strategy,
        int columnCount,
        int rowCount,
        double medianMilliseconds)
    {
        Operation = operation ?? throw new ArgumentNullException(nameof(operation));
        Strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
        ColumnCount = columnCount;
        RowCount = rowCount;
        MedianMilliseconds = medianMilliseconds;
    }

    /// <summary>Gets the batch operation name (<c>"insert"</c> or <c>"update"</c>).</summary>
    public string Operation { get; }

    /// <summary>Gets the measured strategy name.</summary>
    public string Strategy { get; }

    /// <summary>Gets the scratch-table column count including the primary key.</summary>
    public int ColumnCount { get; }

    /// <summary>Gets the batch row count.</summary>
    public int RowCount { get; }

    /// <summary>Gets the median elapsed time in milliseconds.</summary>
    public double MedianMilliseconds { get; }
}

/// <summary>
/// Offline-calibrated batch strategy constants produced by <see cref="InquiryBatchCalibrator"/>
/// and loaded at startup through <see cref="InquiryOptions.BatchCalibration"/> or
/// <see cref="InquiryOptions.UseBatchCalibrationFile"/>.
/// </summary>
public sealed class InquiryBatchCalibration
{
    /// <summary>The supported JSON configuration schema version.</summary>
    public const int CurrentSchemaVersion = 1;

    private static readonly HashSet<string> _knownProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "sqlite",
        "sqlserver",
        "postgresql",
        "mysql",
        "mariadb",
        "oracle",
    };

    private int _schemaVersion = CurrentSchemaVersion;
    private string? _provider;
    private int? _insertMaxBatchSize;
    private int? _updateMaxBatchSize;
    private int? _setBasedInsertThreshold;
    private int? _setBasedUpdateMinRows;
    private int? _setBasedUpdateMaxRows;
    private InquiryBatchExecutionMode? _rowExecutionMode;
    private IInquiryConnectionFactory? _validatedFactory;

    /// <summary>Gets or sets the configuration schema version. Must equal <see cref="CurrentSchemaVersion"/>.</summary>
    public int SchemaVersion
    {
        get => _schemaVersion;
        set
        {
            _schemaVersion = value;
            Volatile.Write(ref _validatedFactory, null);
        }
    }

    /// <summary>
    /// Gets or sets the target provider identifier (for example <c>"sqlserver"</c> or <c>"oracle"</c>).
    /// When set, Inquiry verifies it matches the registered provider.
    /// </summary>
    public string? Provider
    {
        get => _provider;
        set
        {
            _provider = value;
            Volatile.Write(ref _validatedFactory, null);
        }
    }

    /// <summary>Gets or sets the UTC timestamp when the calibration was recorded.</summary>
    public DateTimeOffset? CalibratedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the calibrated maximum chunk size for batch inserts.
    /// At run time this caps <see cref="InquiryOptions.MaxBatchSize"/> without exceeding it;
    /// when <see langword="null"/>, <see cref="InquiryOptions.MaxBatchSize"/> applies unchanged.
    /// </summary>
    public int? InsertMaxBatchSize
    {
        get => _insertMaxBatchSize;
        set
        {
            _insertMaxBatchSize = value;
            Volatile.Write(ref _validatedFactory, null);
        }
    }

    /// <summary>
    /// Gets or sets the calibrated maximum chunk size for batch updates.
    /// At run time this caps <see cref="InquiryOptions.MaxBatchSize"/> without exceeding it;
    /// when <see langword="null"/>, <see cref="InquiryOptions.MaxBatchSize"/> applies unchanged.
    /// </summary>
    public int? UpdateMaxBatchSize
    {
        get => _updateMaxBatchSize;
        set
        {
            _updateMaxBatchSize = value;
            Volatile.Write(ref _validatedFactory, null);
        }
    }

    /// <summary>
    /// Gets or sets the row-count threshold below which adaptive batch inserts (SQL Server) choose
    /// multi-row <c>VALUES</c> over fixed-row batching. Set to <c>0</c> to always use the fixed-row
    /// path. When <see langword="null"/>, the shipped provider default applies.
    /// </summary>
    public int? SetBasedInsertThreshold
    {
        get => _setBasedInsertThreshold;
        set
        {
            _setBasedInsertThreshold = value;
            Volatile.Write(ref _validatedFactory, null);
        }
    }

    /// <summary>
    /// Gets or sets the minimum chunk row count required before set-based batch updates (MySQL / MariaDB)
    /// are selected. Must be at least <c>2</c> when specified. When <see langword="null"/>, the shipped default applies.
    /// </summary>
    public int? SetBasedUpdateMinRows
    {
        get => _setBasedUpdateMinRows;
        set
        {
            _setBasedUpdateMinRows = value;
            Volatile.Write(ref _validatedFactory, null);
        }
    }

    /// <summary>
    /// Gets or sets the maximum chunk row count eligible for set-based batch updates (MySQL / MariaDB).
    /// Set to <c>0</c> to disable set-based updates and always use the fixed-row path. When <see langword="null"/>,
    /// only the provider and parameter limits cap set-based updates.
    /// </summary>
    public int? SetBasedUpdateMaxRows
    {
        get => _setBasedUpdateMaxRows;
        set
        {
            _setBasedUpdateMaxRows = value;
            Volatile.Write(ref _validatedFactory, null);
        }
    }

    /// <summary>
    /// Gets or sets the fixed-row execution mode (<see cref="InquiryBatchExecutionMode.DbBatch"/>,
    /// <see cref="InquiryBatchExecutionMode.ReusedCommand"/>, or <see cref="InquiryBatchExecutionMode.ArrayBinding"/>).
    /// When <see langword="null"/>, the provider's default mode applies.
    /// </summary>
    public InquiryBatchExecutionMode? RowExecutionMode
    {
        get => _rowExecutionMode;
        set
        {
            _rowExecutionMode = value;
            Volatile.Write(ref _validatedFactory, null);
        }
    }

    /// <summary>Gets or sets the measured strategy timings recorded during calibration for review.</summary>
    public IReadOnlyList<InquiryBatchCalibrationMeasurement> Measurements { get; set; } = [];

    /// <summary>Validates that all fields and bounds are well-formed and self-consistent.</summary>
    public void Validate()
    {
        if (SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Unsupported batch calibration schema version {SchemaVersion}. Expected {CurrentSchemaVersion}.");
        }

        if (Provider is not null && (string.IsNullOrWhiteSpace(Provider) || !_knownProviders.Contains(Provider)))
        {
            throw new InvalidOperationException(
                $"Unknown batch calibration provider '{Provider}'. Expected one of: sqlite, sqlserver, postgresql, mysql, mariadb, oracle.");
        }

        if (InsertMaxBatchSize is <= 0)
        {
            throw new InvalidOperationException("Batch calibration InsertMaxBatchSize must be positive.");
        }

        if (UpdateMaxBatchSize is <= 0)
        {
            throw new InvalidOperationException("Batch calibration UpdateMaxBatchSize must be positive.");
        }

        if (SetBasedInsertThreshold is < 0)
        {
            throw new InvalidOperationException("Batch calibration SetBasedInsertThreshold cannot be negative.");
        }

        if (SetBasedUpdateMinRows is < 2)
        {
            throw new InvalidOperationException("Batch calibration SetBasedUpdateMinRows must be at least 2.");
        }

        if (SetBasedUpdateMaxRows is < 0)
        {
            throw new InvalidOperationException("Batch calibration SetBasedUpdateMaxRows cannot be negative.");
        }

        if (SetBasedUpdateMinRows is { } minRows && SetBasedUpdateMaxRows is > 0 && SetBasedUpdateMaxRows < minRows)
        {
            throw new InvalidOperationException(
                $"Batch calibration SetBasedUpdateMaxRows ({SetBasedUpdateMaxRows}) cannot be less than SetBasedUpdateMinRows ({minRows}).");
        }

        if (RowExecutionMode is { } mode && !Enum.IsDefined(mode))
        {
            throw new InvalidOperationException($"Batch calibration RowExecutionMode '{mode}' is not defined.");
        }
    }

    internal void ValidateForConnectionFactory(IInquiryConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        if (ReferenceEquals(Volatile.Read(ref _validatedFactory), connectionFactory))
        {
            return;
        }

        Validate();

        if (Provider is not null
            && connectionFactory.ProviderId is { } actualProvider
            && !string.Equals(Provider, actualProvider, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Batch calibration targets provider '{Provider}', but the registered connection factory is '{actualProvider}'.");
        }

        if (RowExecutionMode == InquiryBatchExecutionMode.DbBatch && !connectionFactory.SupportsBatchExecution)
        {
            throw new InvalidOperationException(
                $"Batch calibration specifies RowExecutionMode '{InquiryBatchExecutionMode.DbBatch}', which is not supported by provider '{connectionFactory.ProviderId ?? connectionFactory.GetType().Name}'.");
        }

        if (RowExecutionMode == InquiryBatchExecutionMode.ArrayBinding
            && connectionFactory.BatchExecutionMode != InquiryBatchExecutionMode.ArrayBinding)
        {
            throw new InvalidOperationException(
                $"Batch calibration specifies RowExecutionMode '{InquiryBatchExecutionMode.ArrayBinding}', which is not supported by provider '{connectionFactory.ProviderId ?? connectionFactory.GetType().Name}'.");
        }

        Volatile.Write(ref _validatedFactory, connectionFactory);
    }

    /// <summary>Serializes this calibration to indented UTF-8 JSON.</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        WriteJson(stream);
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>Writes this calibration as indented UTF-8 JSON to <paramref name="stream"/>.</summary>
    public void WriteJson(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Validate();

        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion"u8, SchemaVersion);

        if (Provider is not null)
        {
            writer.WriteString("provider"u8, Provider);
        }

        if (CalibratedAtUtc is { } calibratedAtUtc)
        {
            writer.WriteString("calibratedAtUtc"u8, calibratedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        }

        WriteNullableInt(writer, "insertMaxBatchSize"u8, InsertMaxBatchSize);
        WriteNullableInt(writer, "updateMaxBatchSize"u8, UpdateMaxBatchSize);
        WriteNullableInt(writer, "setBasedInsertThreshold"u8, SetBasedInsertThreshold);
        WriteNullableInt(writer, "setBasedUpdateMinRows"u8, SetBasedUpdateMinRows);
        WriteNullableInt(writer, "setBasedUpdateMaxRows"u8, SetBasedUpdateMaxRows);

        if (RowExecutionMode is { } mode)
        {
            writer.WriteString("rowExecutionMode"u8, mode.ToString());
        }

        if (Measurements.Count > 0)
        {
            writer.WriteStartArray("measurements"u8);
            for (var i = 0; i < Measurements.Count; i++)
            {
                var measurement = Measurements[i];
                writer.WriteStartObject();
                writer.WriteString("operation"u8, measurement.Operation);
                writer.WriteString("strategy"u8, measurement.Strategy);
                writer.WriteNumber("columnCount"u8, measurement.ColumnCount);
                writer.WriteNumber("rowCount"u8, measurement.RowCount);
                writer.WriteNumber("medianMilliseconds"u8, Math.Round(measurement.MedianMilliseconds, 4));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        writer.Flush();
    }

    /// <summary>Validates and atomically writes this calibration to <paramref name="path"/> as UTF-8 JSON.</summary>
    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Validate();

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                WriteJson(stream);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    /// <summary>Loads and validates a calibration JSON file from <paramref name="path"/>.</summary>
    public static InquiryBatchCalibration Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        return LoadCore(stream, path);
    }

    /// <summary>Loads and validates a calibration JSON payload from <paramref name="stream"/>.</summary>
    public static InquiryBatchCalibration Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return LoadCore(stream, sourcePath: null);
    }

    /// <summary>Parses and validates a calibration JSON string.</summary>
    public static InquiryBatchCalibration ParseJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return ParseUtf8(Encoding.UTF8.GetBytes(json), sourcePath: null);
    }

    private static InquiryBatchCalibration LoadCore(Stream stream, string? sourcePath)
    {
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return ParseUtf8(memory.GetBuffer().AsSpan(0, (int)memory.Length), sourcePath);
    }

    private static InquiryBatchCalibration ParseUtf8(ReadOnlySpan<byte> utf8, string? sourcePath)
    {
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
        {
            utf8 = utf8.Slice(3);
        }

        InquiryBatchCalibration calibration;
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw CreateJsonException("Batch calibration JSON must be an object.", sourcePath);
            }

            calibration = new InquiryBatchCalibration { SchemaVersion = 0 };
            var measurements = new List<InquiryBatchCalibrationMeasurement>();

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    throw CreateJsonException("Expected property name in batch calibration JSON.", sourcePath);
                }

                if (reader.ValueTextEquals("schemaVersion"u8))
                {
                    calibration.SchemaVersion = ReadRequiredInt32(ref reader, "schemaVersion", sourcePath);
                }
                else if (reader.ValueTextEquals("provider"u8))
                {
                    calibration.Provider = ReadNullableString(ref reader, "provider", sourcePath);
                }
                else if (reader.ValueTextEquals("calibratedAtUtc"u8))
                {
                    var text = ReadNullableString(ref reader, "calibratedAtUtc", sourcePath);
                    if (text is null)
                    {
                        calibration.CalibratedAtUtc = null;
                    }
                    else if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
                    {
                        throw CreateJsonException($"Property 'calibratedAtUtc' has an invalid timestamp '{text}'.", sourcePath);
                    }
                    else
                    {
                        calibration.CalibratedAtUtc = timestamp;
                    }
                }
                else if (reader.ValueTextEquals("insertMaxBatchSize"u8))
                {
                    calibration.InsertMaxBatchSize = ReadNullableInt32(ref reader, "insertMaxBatchSize", sourcePath);
                }
                else if (reader.ValueTextEquals("updateMaxBatchSize"u8))
                {
                    calibration.UpdateMaxBatchSize = ReadNullableInt32(ref reader, "updateMaxBatchSize", sourcePath);
                }
                else if (reader.ValueTextEquals("setBasedInsertThreshold"u8))
                {
                    calibration.SetBasedInsertThreshold = ReadNullableInt32(ref reader, "setBasedInsertThreshold", sourcePath);
                }
                else if (reader.ValueTextEquals("setBasedUpdateMinRows"u8))
                {
                    calibration.SetBasedUpdateMinRows = ReadNullableInt32(ref reader, "setBasedUpdateMinRows", sourcePath);
                }
                else if (reader.ValueTextEquals("setBasedUpdateMaxRows"u8))
                {
                    calibration.SetBasedUpdateMaxRows = ReadNullableInt32(ref reader, "setBasedUpdateMaxRows", sourcePath);
                }
                else if (reader.ValueTextEquals("rowExecutionMode"u8))
                {
                    var text = ReadNullableString(ref reader, "rowExecutionMode", sourcePath);
                    calibration.RowExecutionMode = text is null ? null : ParseRowExecutionMode(text, sourcePath);
                }
                else if (reader.ValueTextEquals("measurements"u8))
                {
                    if (!reader.Read())
                    {
                        throw CreateJsonException("Unexpected end of JSON while reading property 'measurements'.", sourcePath);
                    }

                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            measurements.Add(ReadMeasurement(ref reader, sourcePath));
                        }
                    }
                    else if (reader.TokenType != JsonTokenType.Null)
                    {
                        throw CreateJsonException("Property 'measurements' must be an array or null.", sourcePath);
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        throw CreateJsonException("Unexpected end of JSON in batch calibration object.", sourcePath);
                    }

                    reader.Skip();
                }
            }

            // Utf8JsonReader throws JsonReaderException if any non-comment token follows the root object.
            _ = reader.Read();

            calibration.Measurements = measurements;
        }
        catch (JsonException ex) when (sourcePath is not null && !ex.Message.Contains(sourcePath, StringComparison.Ordinal))
        {
            throw new JsonException($"Invalid batch calibration JSON in '{sourcePath}': {ex.Message}", ex);
        }

        try
        {
            calibration.Validate();
        }
        catch (InvalidOperationException ex) when (sourcePath is not null)
        {
            throw new InvalidOperationException($"Invalid batch calibration in '{sourcePath}': {ex.Message}", ex);
        }

        return calibration;
    }

    private static InquiryBatchExecutionMode ParseRowExecutionMode(string text, string? sourcePath)
    {
        if (string.Equals(text, nameof(InquiryBatchExecutionMode.ReusedCommand), StringComparison.OrdinalIgnoreCase))
        {
            return InquiryBatchExecutionMode.ReusedCommand;
        }

        if (string.Equals(text, nameof(InquiryBatchExecutionMode.DbBatch), StringComparison.OrdinalIgnoreCase))
        {
            return InquiryBatchExecutionMode.DbBatch;
        }

        if (string.Equals(text, nameof(InquiryBatchExecutionMode.ArrayBinding), StringComparison.OrdinalIgnoreCase))
        {
            return InquiryBatchExecutionMode.ArrayBinding;
        }

        throw CreateJsonException(
            $"Property 'rowExecutionMode' has unknown value '{text}'. Expected ReusedCommand, DbBatch, or ArrayBinding.",
            sourcePath);
    }

    private static InquiryBatchCalibrationMeasurement ReadMeasurement(ref Utf8JsonReader reader, string? sourcePath)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw CreateJsonException("Batch calibration measurement entry must be an object.", sourcePath);
        }

        var operation = string.Empty;
        var strategy = string.Empty;
        var columnCount = 0;
        var rowCount = 0;
        var medianMs = 0d;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw CreateJsonException("Expected property name in batch calibration measurement object.", sourcePath);
            }

            if (reader.ValueTextEquals("operation"u8))
            {
                operation = ReadNullableString(ref reader, "measurements[].operation", sourcePath) ?? string.Empty;
            }
            else if (reader.ValueTextEquals("strategy"u8))
            {
                strategy = ReadNullableString(ref reader, "measurements[].strategy", sourcePath) ?? string.Empty;
            }
            else if (reader.ValueTextEquals("columnCount"u8))
            {
                columnCount = ReadRequiredInt32(ref reader, "measurements[].columnCount", sourcePath);
            }
            else if (reader.ValueTextEquals("rowCount"u8))
            {
                rowCount = ReadRequiredInt32(ref reader, "measurements[].rowCount", sourcePath);
            }
            else if (reader.ValueTextEquals("medianMilliseconds"u8))
            {
                medianMs = ReadRequiredDouble(ref reader, "measurements[].medianMilliseconds", sourcePath);
            }
            else
            {
                if (!reader.Read())
                {
                    throw CreateJsonException("Unexpected end of JSON in batch calibration measurement object.", sourcePath);
                }

                reader.Skip();
            }
        }

        return new InquiryBatchCalibrationMeasurement(operation, strategy, columnCount, rowCount, medianMs);
    }

    private static int ReadRequiredInt32(ref Utf8JsonReader reader, string propertyName, string? sourcePath)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var value))
        {
            throw CreateJsonException($"Property '{propertyName}' must be a 32-bit integer.", sourcePath);
        }

        return value;
    }

    private static int? ReadNullableInt32(ref Utf8JsonReader reader, string propertyName, string? sourcePath)
    {
        if (!reader.Read())
        {
            throw CreateJsonException($"Unexpected end of JSON while reading property '{propertyName}'.", sourcePath);
        }

        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var value))
        {
            throw CreateJsonException($"Property '{propertyName}' must be a 32-bit integer or null.", sourcePath);
        }

        return value;
    }

    private static double ReadRequiredDouble(ref Utf8JsonReader reader, string propertyName, string? sourcePath)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetDouble(out var value) || !double.IsFinite(value))
        {
            throw CreateJsonException($"Property '{propertyName}' must be a finite number.", sourcePath);
        }

        return value;
    }

    private static string? ReadNullableString(ref Utf8JsonReader reader, string propertyName, string? sourcePath)
    {
        if (!reader.Read())
        {
            throw CreateJsonException($"Unexpected end of JSON while reading property '{propertyName}'.", sourcePath);
        }

        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            throw CreateJsonException($"Property '{propertyName}' must be a string or null.", sourcePath);
        }

        return reader.GetString();
    }

    private static JsonException CreateJsonException(string message, string? sourcePath)
        => sourcePath is null
            ? new JsonException(message)
            : new JsonException($"Invalid batch calibration JSON in '{sourcePath}': {message}");

    private static void WriteNullableInt(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, int? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(propertyName, number);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temporary file after a failed write.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of the temporary file after a failed write.
        }
    }
}
