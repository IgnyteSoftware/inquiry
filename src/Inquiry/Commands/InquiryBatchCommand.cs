using System.ComponentModel;
using System.Data;
using System.Data.Common;
using Inquiry.Batching;

namespace Inquiry.Commands;

/// <summary>Identifies the batch mutation kind carried by an <see cref="InquiryBatchCommand{TItem}"/>.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum InquiryBatchOperationKind
{
    /// <summary>No specific batch mutation kind was declared.</summary>
    Unspecified = 0,

    /// <summary>Entity-collection batch insert.</summary>
    Insert = 1,

    /// <summary>Entity-collection batch update.</summary>
    Update = 2,
}

/// <summary>Immutable generated-code definition for one batch mutation command.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct InquiryBatchCommand<TItem>
{
    /// <summary>Initializes a generated batch command definition.</summary>
    public InquiryBatchCommand(
        string commandText,
        Action<InquiryParameterTarget, TItem> bindItem,
        CommandType commandType = CommandType.Text,
        Action<DbCommand, IReadOnlyList<TItem>>? bindChunk = null,
        bool preferPrepareOnce = false,
        InquiryBatchOperationKind operationKind = InquiryBatchOperationKind.Unspecified)
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            throw new ArgumentException("Command text cannot be empty.", nameof(commandText));
        }

        if (!Enum.IsDefined(commandType))
        {
            throw new ArgumentOutOfRangeException(nameof(commandType), commandType, "Command type is not valid.");
        }

        if (!Enum.IsDefined(operationKind))
        {
            throw new ArgumentOutOfRangeException(nameof(operationKind), operationKind, "Batch operation kind is not valid.");
        }

        CommandText = commandText;
        BindItem = bindItem ?? throw new ArgumentNullException(nameof(bindItem));
        CommandType = commandType;
        BindChunk = bindChunk;
        CommandTextFactory = null;
        ParametersPerItem = 0;
        MaxItemsPerCommand = int.MaxValue;
        SetBasedMaxItemsPerCommand = int.MaxValue;
        UseChunk = null;
        PreferPrepareOnce = preferPrepareOnce;
        IgnoresMaxBatchSize = false;
        OperationKind = operationKind;
    }

    /// <summary>Initializes a whole-chunk generated batch command definition.</summary>
    public InquiryBatchCommand(
        Func<int, string> commandTextFactory,
        Action<DbCommand, IReadOnlyList<TItem>> bindChunk,
        int parametersPerItem,
        int maxItemsPerCommand = int.MaxValue,
        CommandType commandType = CommandType.Text,
        bool ignoresMaxBatchSize = false,
        InquiryBatchOperationKind operationKind = InquiryBatchOperationKind.Unspecified)
    {
        if (!Enum.IsDefined(commandType))
        {
            throw new ArgumentOutOfRangeException(nameof(commandType), commandType, "Command type is not valid.");
        }

        if (!Enum.IsDefined(operationKind))
        {
            throw new ArgumentOutOfRangeException(nameof(operationKind), operationKind, "Batch operation kind is not valid.");
        }

        if (parametersPerItem < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(parametersPerItem), parametersPerItem, "Parameters per item cannot be negative.");
        }

        if (maxItemsPerCommand <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItemsPerCommand), maxItemsPerCommand, "Maximum items per command must be positive.");
        }

        CommandTextFactory = commandTextFactory ?? throw new ArgumentNullException(nameof(commandTextFactory));
        BindChunk = bindChunk ?? throw new ArgumentNullException(nameof(bindChunk));
        CommandType = commandType;
        CommandText = null;
        BindItem = null;
        ParametersPerItem = parametersPerItem;
        MaxItemsPerCommand = maxItemsPerCommand;
        SetBasedMaxItemsPerCommand = maxItemsPerCommand;
        UseChunk = null;
        PreferPrepareOnce = false;
        IgnoresMaxBatchSize = ignoresMaxBatchSize;
        OperationKind = operationKind;
    }

    /// <summary>Initializes a generated command that selects a set-based chunk shape when eligible.</summary>
    public InquiryBatchCommand(
        string commandText,
        Action<InquiryParameterTarget, TItem> bindItem,
        Func<int, string> chunkCommandTextFactory,
        Action<DbCommand, IReadOnlyList<TItem>> bindChunk,
        Func<IReadOnlyList<TItem>, bool> useChunk,
        int parametersPerItem,
        int maxItemsPerCommand = int.MaxValue,
        CommandType commandType = CommandType.Text,
        int setBasedMaxItemsPerCommand = int.MaxValue,
        InquiryBatchOperationKind operationKind = InquiryBatchOperationKind.Unspecified)
        : this(chunkCommandTextFactory, bindChunk, parametersPerItem, maxItemsPerCommand, commandType, ignoresMaxBatchSize: false, operationKind: operationKind)
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            throw new ArgumentException("Command text cannot be empty.", nameof(commandText));
        }

        if (setBasedMaxItemsPerCommand <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(setBasedMaxItemsPerCommand), setBasedMaxItemsPerCommand,
                "Maximum set-based items per command must be positive.");
        }

        CommandText = commandText;
        BindItem = bindItem ?? throw new ArgumentNullException(nameof(bindItem));
        UseChunk = useChunk ?? throw new ArgumentNullException(nameof(useChunk));
        SetBasedMaxItemsPerCommand = setBasedMaxItemsPerCommand;
    }

    /// <summary>Gets the fixed-row SQL or stored-procedure name, or null for a whole-chunk-only definition.</summary>
    internal string? CommandText { get; }

    /// <summary>Gets the ADO.NET command type.</summary>
    internal CommandType CommandType { get; }

    /// <summary>Gets the binder invoked for one item.</summary>
    internal Action<InquiryParameterTarget, TItem>? BindItem { get; }

    /// <summary>Gets the optional provider array/whole-chunk binder.</summary>
    internal Action<DbCommand, IReadOnlyList<TItem>>? BindChunk { get; }

    /// <summary>Gets the optional whole-chunk SQL factory.</summary>
    internal Func<int, string>? CommandTextFactory { get; }

    /// <summary>Gets the number of generated parameters contributed by each chunk item.</summary>
    internal int ParametersPerItem { get; }

    /// <summary>Gets the generated dialect/statement row limit.</summary>
    internal int MaxItemsPerCommand { get; }

    /// <summary>Gets the generated provider limit for one set-based command.</summary>
    internal int SetBasedMaxItemsPerCommand { get; }

    /// <summary>Gets the optional per-chunk set-based eligibility selector.</summary>
    internal Func<IReadOnlyList<TItem>, bool>? UseChunk { get; }

    /// <summary>Gets whether the whole input forms one chunk, bypassing MaxBatchSize chunking.</summary>
    /// <remarks>
    /// An <see cref="IReadOnlyList{T}"/> input reaches the chunk binder as the same instance, without a
    /// copy. Any other sequence is buffered in full before binding. The current generators do not set
    /// this flag.
    /// </remarks>
    internal bool IgnoresMaxBatchSize { get; }

    /// <summary>Gets whether <see cref="PreparedStatementMode.Auto"/> may prepare the reused command once for this batch.</summary>
    internal bool PreferPrepareOnce { get; }

    /// <summary>Gets the batch mutation kind used when applying calibrated strategy overrides.</summary>
    internal InquiryBatchOperationKind OperationKind { get; }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3928:Parameter names used into ArgumentException constructors should match an existing one", Justification = "Validation is deferred; ParamName names the constructor argument the caller supplied, which callers observe.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2208:Instantiate argument exceptions correctly", Justification = "Validation is deferred; ParamName names the constructor argument the caller supplied, which callers observe.")]
    internal void Validate()
    {
        if (CommandTextFactory is null && string.IsNullOrWhiteSpace(CommandText))
        {
            throw new ArgumentException("Command text cannot be empty.", "commandText");
        }

        if (CommandTextFactory is null && BindItem is null)
        {
            throw new ArgumentNullException("bindItem");
        }

        if (CommandTextFactory is not null && BindChunk is null)
        {
            throw new ArgumentNullException("bindChunk");
        }

        if (ParametersPerItem < 0)
        {
            throw new ArgumentOutOfRangeException("parametersPerItem");
        }

        if (MaxItemsPerCommand <= 0 && CommandTextFactory is not null)
        {
            throw new ArgumentOutOfRangeException("maxItemsPerCommand");
        }

        if (SetBasedMaxItemsPerCommand <= 0 && CommandTextFactory is not null)
        {
            throw new ArgumentOutOfRangeException("setBasedMaxItemsPerCommand");
        }

        if (!Enum.IsDefined(CommandType))
        {
            throw new ArgumentOutOfRangeException("commandType", CommandType, "Command type is not valid.");
        }
    }

    internal InquiryGeneratedCommand<InquiryBatchItem<TItem>> ForItem(TItem item)
        => new(CommandText!, new InquiryBatchItem<TItem>(this, item), static (dbCommand, state) =>
            state.Command.BindItem!(new InquiryParameterTarget(dbCommand), state.Item), CommandType);

    internal InquiryGeneratedCommand<InquiryBatchChunk<TItem>> ForChunk(IReadOnlyList<TItem> chunk)
        => new(GetChunkCommandText(chunk.Count), new InquiryBatchChunk<TItem>(this, chunk), static (dbCommand, state) =>
            state.Command.BindChunk!(dbCommand, state.Chunk), CommandType);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3928:Parameter names used into ArgumentException constructors should match an existing one", Justification = "ParamName names the constructor argument whose factory returned empty text, which callers observe.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2208:Instantiate argument exceptions correctly", Justification = "ParamName names the constructor argument whose factory returned empty text, which callers observe.")]
    internal string GetChunkCommandText(int chunkCount)
    {
        var commandText = CommandTextFactory is null ? CommandText : CommandTextFactory(chunkCount);
        if (string.IsNullOrWhiteSpace(commandText))
        {
            throw new ArgumentException("The batch command text factory returned empty command text.", "commandTextFactory");
        }

        return commandText;
    }

    internal int GetEffectiveChunkSize(int maxBatchSize, int maxParametersPerCommand, InquiryBatchCalibration? calibration = null)
    {
        if (ParametersPerItem > maxParametersPerCommand)
        {
            throw new InvalidOperationException("The configured command parameter limit cannot fit one batch item.");
        }

        var configuredBatchSize = OperationKind switch
        {
            InquiryBatchOperationKind.Insert when calibration?.InsertMaxBatchSize is { } insertMax => Math.Min(maxBatchSize, insertMax),
            InquiryBatchOperationKind.Update when calibration?.UpdateMaxBatchSize is { } updateMax => Math.Min(maxBatchSize, updateMax),
            _ => maxBatchSize,
        };

        var size = IgnoresMaxBatchSize
            ? MaxItemsPerCommand
            : Math.Min(configuredBatchSize, MaxItemsPerCommand);
        if (CommandTextFactory is not null && UseChunk is null && ParametersPerItem > 0)
        {
            size = Math.Min(size, maxParametersPerCommand / ParametersPerItem);
        }

        if (size < 1)
        {
            throw new InvalidOperationException("The configured command parameter limit cannot fit one batch item.");
        }

        return size;
    }

    internal bool ShouldUseChunk(IReadOnlyList<TItem> chunk, int maxParametersPerCommand, InquiryBatchCalibration? calibration = null)
    {
        if (UseChunk is null)
        {
            return false;
        }

        if (OperationKind == InquiryBatchOperationKind.Insert && calibration?.SetBasedInsertThreshold is { } insertThreshold)
        {
            if (chunk.Count >= insertThreshold)
            {
                return false;
            }
        }
        else
        {
            if (OperationKind == InquiryBatchOperationKind.Update && calibration is not null)
            {
                if (calibration.SetBasedUpdateMaxRows is { } updateMax && (updateMax == 0 || chunk.Count > updateMax))
                {
                    return false;
                }

                if (calibration.SetBasedUpdateMinRows is { } updateMin && chunk.Count < updateMin)
                {
                    return false;
                }
            }

            if (!UseChunk(chunk))
            {
                return false;
            }
        }

        var parameterLimit = ParametersPerItem > 0
            ? maxParametersPerCommand / ParametersPerItem
            : int.MaxValue;
        return chunk.Count <= Math.Min(SetBasedMaxItemsPerCommand, parameterLimit);
    }
}

internal readonly record struct InquiryBatchItem<TItem>(InquiryBatchCommand<TItem> Command, TItem Item);
internal readonly record struct InquiryBatchChunk<TItem>(InquiryBatchCommand<TItem> Command, IReadOnlyList<TItem> Chunk);
