using Inquiry.Batching;

namespace Inquiry;

/// <summary>
/// Runtime configuration for Inquiry, supplied via the
/// <see cref="DependencyInjection.InquiryServiceCollectionExtensions.AddInquiry(Microsoft.Extensions.DependencyInjection.IServiceCollection, System.Action{InquiryOptions})"/>
/// overload.
/// </summary>
public sealed class InquiryOptions
{
    /// <summary>
    /// Default maximum number of parameters Inquiry will bind into a single generated command.
    /// </summary>
    public const int DefaultMaxParametersPerCommand = 2000;

    /// <summary>Default maximum number of items retained and executed in one batch chunk.</summary>
    public const int DefaultMaxBatchSize = 1000;

    private TimeSpan? _defaultCommandTimeout;
    private int _maxBatchSize = DefaultMaxBatchSize;
    private int _maxParametersPerCommand = DefaultMaxParametersPerCommand;
    private InquiryBatchCalibration? _batchCalibration;

    /// <summary>
    /// Gets or sets the command timeout applied to every command Inquiry executes, unless an
    /// <see cref="Commands.InquiryCommand"/> carries its own explicit timeout. Defaults to
    /// <see langword="null"/>, leaving the ADO.NET provider's default (typically 30 seconds) in
    /// effect. Sub-second values round up to one second (<see cref="System.Data.Common.DbCommand.CommandTimeout"/>
    /// has whole-second granularity).
    /// </summary>
    public TimeSpan? DefaultCommandTimeout
    {
        get => _defaultCommandTimeout;
        set
        {
            if (value is { } timeout && (timeout <= TimeSpan.Zero || timeout.TotalSeconds > int.MaxValue))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Default command timeout must be positive and at most int.MaxValue seconds.");
            }

            _defaultCommandTimeout = value;
        }
    }

    /// <summary>
    /// Gets or sets whether generated commands are prepared before execution. Defaults to
    /// <see cref="PreparedStatementMode.Auto"/>.
    /// </summary>
    public PreparedStatementMode PrepareStatements { get; set; } = PreparedStatementMode.Auto;

    /// <summary>
    /// Gets or sets whether a 0-row UPDATE/DELETE on an optimistic-concurrency token entity
    /// throws <see cref="InquiryConcurrencyException"/> instead of returning <see langword="false"/>
    /// (or a <see langword="null"/> entity result). Defaults to <see langword="false"/>,
    /// preserving the backward-compatible "not found" contract.
    /// </summary>
    public bool ThrowOnConcurrencyConflict { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of parameters Inquiry will bind into one generated command.
    /// This bounds <c>Compare.In</c>, batch insert, and batch update expansion before a
    /// provider-specific parameter cap is hit. Defaults to <see cref="DefaultMaxParametersPerCommand"/>.
    /// </summary>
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
    /// Gets or sets the maximum number of items Inquiry retains and executes in one batch chunk.
    /// Defaults to <see cref="DefaultMaxBatchSize"/>.
    /// </summary>
    /// <remarks>
    /// This is a transport sizing bound for entity-collection insert and update batches. It is not an
    /// application input-size limit: Inquiry splits a larger collection into more chunks and never
    /// rejects it. Collection parameters that bind as one provider parameter, such as SQL Server
    /// table-valued parameters for <c>Compare.In</c> and stored-procedure <c>TvpTypeName</c>
    /// parameters, send the whole collection in one command and ignore this value. Validate input
    /// size in application code when a limit is required.
    /// </remarks>
    public int MaxBatchSize
    {
        get => _maxBatchSize;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Maximum batch size must be positive.");
            }

            _maxBatchSize = value;
        }
    }

    /// <summary>
    /// Gets or sets offline-calibrated batch strategy constants produced by
    /// <see cref="InquiryBatchCalibrator"/>. When <see langword="null"/>, Inquiry's shipped
    /// provider defaults apply unchanged.
    /// </summary>
    public InquiryBatchCalibration? BatchCalibration
    {
        get => _batchCalibration;
        set
        {
            value?.Validate();
            _batchCalibration = value;
        }
    }

    /// <summary>
    /// Loads and validates a reviewable JSON batch calibration file from <paramref name="path"/>
    /// and applies it to <see cref="BatchCalibration"/>. When <paramref name="optional"/> is
    /// <see langword="true"/> and the file does not exist, the shipped provider defaults remain active.
    /// </summary>
    public InquiryOptions UseBatchCalibrationFile(string path, bool optional = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (optional && !File.Exists(path))
        {
            return this;
        }

        BatchCalibration = InquiryBatchCalibration.Load(path);
        return this;
    }
}
