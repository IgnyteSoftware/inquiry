namespace Inquiry.Batching;

/// <summary>
/// Options controlling an offline <see cref="InquiryBatchCalibrator"/> run against a target database.
/// </summary>
public sealed class InquiryBatchCalibrationOptions
{
    private IReadOnlyList<int> _columnCounts = [2, 10];
    private IReadOnlyList<int> _rowCounts = [10, 50, 100, 250];
    private int _warmupIterations = 1;
    private int _measuredIterations = 3;
    private int _maxParametersPerCommand = InquiryOptions.DefaultMaxParametersPerCommand;

    /// <summary>
    /// Gets or sets the representative scratch-table column counts (including the key column) to benchmark.
    /// Defaults to <c>[2, 10]</c>. Each count must be between <c>2</c> and <c>50</c>.
    /// </summary>
    public IReadOnlyList<int> ColumnCounts
    {
        get => _columnCounts;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Count == 0)
            {
                throw new ArgumentException("At least one column count is required.", nameof(value));
            }

            var invalid = value.Where(static count => count is < 2 or > 50).ToArray();
            if (invalid.Length > 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), invalid[0], "Column counts must be between 2 and 50.");
            }

            _columnCounts = value.Distinct().OrderBy(static count => count).ToArray();
        }
    }

    /// <summary>
    /// Gets or sets the representative batch row counts to benchmark.
    /// Defaults to <c>[10, 50, 100, 250]</c>. Each count must be between <c>2</c> and <c>1000</c>.
    /// </summary>
    public IReadOnlyList<int> RowCounts
    {
        get => _rowCounts;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Count == 0)
            {
                throw new ArgumentException("At least one row count is required.", nameof(value));
            }

            var invalid = value.Where(static count => count is < 2 or > 1000).ToArray();
            if (invalid.Length > 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), invalid[0], "Row counts must be between 2 and 1000.");
            }

            _rowCounts = value.Distinct().OrderBy(static count => count).ToArray();
        }
    }

    /// <summary>Gets or sets the number of unmeasured warmup iterations per strategy and shape. Defaults to <c>1</c>.</summary>
    public int WarmupIterations
    {
        get => _warmupIterations;
        set
        {
            if (value is < 0 or > 10)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Warmup iterations must be between 0 and 10.");
            }

            _warmupIterations = value;
        }
    }

    /// <summary>Gets or sets the number of measured iterations per strategy and shape. Defaults to <c>3</c>.</summary>
    public int MeasuredIterations
    {
        get => _measuredIterations;
        set
        {
            if (value is < 1 or > 20)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Measured iterations must be between 1 and 20.");
            }

            _measuredIterations = value;
        }
    }

    /// <summary>Gets or sets the command parameter limit respected during set-based calibration runs.</summary>
    public int MaxParametersPerCommand
    {
        get => _maxParametersPerCommand;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Maximum parameters per command must be positive.");
            }

            _maxParametersPerCommand = value;
        }
    }

    /// <summary>
    /// Gets or sets an explicit provider identifier (<c>"sqlite"</c>, <c>"sqlserver"</c>,
    /// <c>"postgresql"</c>, <c>"mysql"</c>, <c>"mariadb"</c>, or <c>"oracle"</c>) when calibrating a
    /// custom <see cref="Connections.IInquiryConnectionFactory"/> that does not declare <c>ProviderId</c>.
    /// </summary>
    public string? Provider { get; set; }
}
