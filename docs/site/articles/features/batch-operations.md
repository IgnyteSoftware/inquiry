# Batch operations

`[InquiryInsert]` and `[InquiryUpdate]` select batch mode when their entity parameter is a collection. They treat that collection as one
**logical batch operation**. That does not mean every provider uses one SQL statement or one network
round trip. Inquiry selects a bounded execution shape for the provider and operation: a set-based
statement, `DbBatch`, a reused row command, or native array binding.

The same attributes select single-row mode when the parameter is one entity. `[InquiryUpdate]` with
`[InquiryWhere]` selects a predicate update and takes scalar `SET` parameters. An entity collection
cannot be combined with `[InquiryWhere]`.

## You write

```csharp
public partial class ShipperStore : InquiryStore<Shipper>
{
    [InquiryInsert]
    public partial Task<int> InsertAllAsync(IReadOnlyList<Shipper> shippers, CancellationToken ct = default);

    [InquiryUpdate]
    public partial Task<int> UpdateAllAsync(IReadOnlyList<Shipper> shippers, CancellationToken ct = default);

    [InquiryDelete]
    [InquiryWhere(nameof(Shipper.ShipperID), Compare.In)]
    public partial Task<int> DeleteByKeysAsync(IReadOnlyList<int> shipperIDs, CancellationToken ct = default);
}
```

For insert and update batches, Inquiry enumerates the input once, buffers at most one bounded chunk,
and returns the affected-row total across all physical commands. An empty collection is a zero-row
no-op and does not open a connection. A collection predicate delete is a set-based mutation, not a
batch operation; it binds the collection through the provider's `IN` transport and executes one
statement. See [Set-based mutations](set-based-mutations.md).

## Atomicity and transactions

A non-empty batch called outside an active Inquiry transaction opens one connection and an implicit
`ReadCommitted` transaction for the entire logical operation. Inquiry commits only after every chunk
succeeds. Failure or cancellation rolls that transaction back, so earlier chunks are not left committed.

Inside an ambient Inquiry transaction, the batch reuses that transaction's connection and
`DbTransaction`. It neither commits nor rolls back the caller-owned transaction and does not create a
savepoint. The outer `ExecuteInTransactionAsync` callback or `IInquiryTransaction` handle remains
responsible for the final outcome. See [Transactions](transactions.md) for the ambient Inquiry model and
its distinction from `TransactionScope`.

## Bounded chunking

Inquiry automatically splits a batch by the smallest applicable bound:

- `InquiryOptions.MaxBatchSize` (default `1000`)
- `InquiryOptions.MaxParametersPerCommand` (default `2000`) for a generated whole-chunk or adaptive
  descriptor that records a per-item parameter cost
- a generated provider or SQL-shape limit, such as SQL Server's 1,000-row `VALUES` ceiling

The configured parameter bound is not multiplied across fixed-row or array-binding descriptors. Those
paths are bounded by `MaxBatchSize` and any generated provider limit; each fixed command already has its
own legal parameter shape. For example, a SQL Server `DbBatch` may contain many one-row commands because
the parameter limit applies to each child, not to the aggregate batch. The one-item fail-fast check
applies only when a generated whole-chunk or adaptive descriptor records a per-item parameter cost and
that one item exceeds the configured command limit.

Lower the configured bounds for stricter deployments or memory budgets. Raise them only after checking
the database, driver, packet, and statement limits that apply to your schema.

An `IReadOnlyList<T>` input is sliced in place, so Inquiry does not copy it. Any other `IEnumerable<T>`
is read lazily, and Inquiry buffers only the current chunk.

### MaxBatchSize is not an input limit

`MaxBatchSize` sizes the physical commands of an entity-collection insert or update. It does not
validate the application's input: a larger collection becomes more chunks, not an error.

Collection parameters that bind as one provider parameter are not chunked at all. On SQL Server this
is every table-valued parameter (TVP) route:

| Generated signature | Example |
|---|---|
| A `Compare.In` collection parameter on a query, `[InquiryDelete]`, or other predicate method | `Task<int> DeleteByKeysAsync(IEnumerable<int> ids, CancellationToken ct = default)` |
| A stored-procedure collection parameter with `[InquiryParameter(TvpTypeName = "...")]` | `Task<int> BulkLookupAsync([InquiryParameter(TvpTypeName = "[dbo].[IntList]")] IEnumerable<int> ids, CancellationToken ct = default)` |

These methods accept any `IEnumerable<T>`, including `IReadOnlyList<T>` and arrays. The generated
method passes the declared source to the TVP binder unchanged. It does not copy the source to a list,
and it does not route it through the batch pipeline. Inquiry sends the whole collection as one TVP in
one command and ignores `MaxBatchSize` and `MaxParametersPerCommand`. The binder enumerates the source
once while SQL Server reads the rows, so Inquiry does not buffer the collection. Inquiry disposes the
enumerator exactly once on success, failure, or cancellation. See
[SQL Server notes](../providers/sqlserver.md#notes).

The size of a TVP is limited only by the server and the network, so Inquiry does not reject a large
collection on this route. If your application needs an input-size limit, check the count before you call
the method.

## Provider strategies

For entities with at least one bound insert column, the normal generated paths are:

| Provider | Collection insert | Collection update | Collection predicate delete |
|---|---|---|---|
| SQLite | Fixed single-row command with reused parameters; under `PrepareStatements.Auto`, Inquiry prefers one preparation for the batch | Reused single-row command | `json_each` |
| SQL Server | Multi-row `VALUES` below 250 rows when the statement fits; `DbBatch` of fixed one-row inserts at or above 250 | `DbBatch` of fixed one-row updates | TVP |
| PostgreSQL | One bounded multi-row `VALUES` insert per chunk | `DbBatch` of fixed one-row updates | Native array (`ANY`) |
| MySQL / MariaDB | One bounded multi-row `VALUES` insert per chunk | Set-based derived-table update for eligible chunks; fixed row commands otherwise | `JSON_TABLE` |
| Oracle | Native array binding over one fixed insert statement per chunk | Native array binding over one fixed update statement per chunk | `JSON_TABLE` |

An entity with no bound insert columns uses its provider's fixed, default-only insert once per row
instead of a multi-row or array-bound shape. SQLite reuses that command with its normal preparation
preference. SQL Server, PostgreSQL, MySQL, and MariaDB use `DbBatch` when available and otherwise reuse
the command. Oracle reuses the command because this shape has no array binder.

The SQL Server insert threshold is based on diagnostic measurements, not a universal claim about every
machine or schema. The set-based path is also subject to the configured and generated parameter limits.
If `DbBatch` is unavailable or its child commands cannot create parameters, Inquiry falls back to one
reused row command.

MySQL and MariaDB use their set-based update only when the generated key shape is safe and keys within
the chunk are unique. Other chunks use `DbBatch` when available, then the reused row-command fallback.
PostgreSQL row updates follow the same `DbBatch`-then-reuse fallback.

Oracle array binding is used for generated mutation shapes that supply an array binder. Shapes without
one, such as `DEFAULT VALUES` inserts, reuse the fixed row command. A provider error during array binding
is surfaced; Inquiry does not retry writes through a different transport after execution has started.

For the measured provider matrix, exact commands, retained reports, and diagnostic limitations behind
these choices, see the [batch mutation diagnostic matrix](../../develop/batch-mutation-diagnostic-matrix.md).

## Interceptors and fallbacks

Active command interceptors must receive a real `DbCommand` lifecycle, so Inquiry does not use
`DbBatch` or Oracle array binding for an intercepted chunk. A selected set-based command still produces
one interceptor lifecycle for that physical chunk; a selected row or Oracle path produces one lifecycle
per row. The SQLite descriptor's `Auto` prepare-once preference is not applied on this interceptor path.
Explicit preparation settings may still prepare individual physical commands.

These rules can increase the number of commands and round trips relative to the normal path. The batch
still uses one transaction and the same chunk bounds.

## Generated SQL and parameter binding

Whole-chunk SQL is assembled at run time because the row count is not known at compile time, but the
generator bakes the column list, parameter metadata, binders, and provider limits into a cached immutable
descriptor. Fixed-row and array-binding paths keep their SQL text constant across batch sizes.

For example, a set-based insert may produce:

```csharp
// INSERT INTO Shippers (CompanyName, Phone)
// VALUES (@p0_0, @p0_1), (@p1_0, @p1_1), ...
```

An `[InquiryDelete]` method with a `Compare.In` key predicate takes keys in the entity's model type,
including strongly typed IDs. Inquiry passes
each non-null key through its configured value converter exactly once, then uses the provider's generated
collection transport (for example JSON table, native array, or TVP). A null key element is not converted
and cannot match a non-null primary key.

PostgreSQL arrays and SQL Server TVPs normalize unsigned and `sbyte` elements to provider-supported
numeric partners with unchecked, bit-preserving casts. SQL Server uses `byte`/`TINYINT` for `sbyte`;
PostgreSQL uses `short[]` with values `0..255` because Npgsql reserves `byte[]` for scalar `bytea`.
Both use `short`, `int`, and `long` for `ushort`, `uint`, and `ulong`.

## Calibrating batch strategies

The shipped batch defaults (such as SQL Server's 250-row adaptive insert threshold, MySQL/MariaDB's
derived-table update selector, and `MaxBatchSize = 1000`) come from benchmark sweeps on reference
hardware. Real deployments vary in network round-trip latency, database edition, storage IOPS, and
table width, so Inquiry provides an opt-in offline calibration command (`InquiryBatchCalibrator`).

### When calibration helps

Consider calibrating when:

- Your database runs over higher network latency (for example cross-AZ or cloud-managed instances),
  where set-based commands or `DbBatch` pay off at smaller or larger chunk sizes than on localhost.
- Your hot batch writes target unusually wide or narrow tables.
- You want evidence-backed chunk bounds and execution modes committed alongside your deployment config.

Skip calibration for low-volume writes or when the shipped defaults already meet your latency budget.
Selection stays fixed at run time — Inquiry never changes strategies from production timings.

### Running calibration

Run calibration once offline against a non-production database (or a maintenance window on the target
environment with `CREATE TABLE` / `DROP TABLE` privileges). Inquiry creates a temporary scratch table
(`inquiry_cal_<id>`) for each representative column count, measures every strategy available to the
registered provider inside rolled-back transactions, and drops the scratch table in a `finally` block
(retrying on a fresh connection if the session broke):

```csharp
var calibration = await inquiry.CalibrateBatchStrategiesToFileAsync(
    outputPath: "inquiry-batch-calibration.json",
    options: new InquiryBatchCalibrationOptions
    {
        ColumnCounts = [2, 10],
        RowCounts = [10, 50, 100, 250],
    },
    cancellationToken);
```

You can also call `InquiryBatchCalibrator.CalibrateToFileAsync(connectionFactory, outputPath, options)`
directly from a one-off console command or administrative endpoint.

### Reviewing the configuration file

The output is a reviewable, versioned UTF-8 JSON file (`schemaVersion: 1`) containing both the
selected constants and the median timings that produced them:

```json
{
  "schemaVersion": 1,
  "provider": "sqlserver",
  "calibratedAtUtc": "2026-12-11T01:30:00.0000000+00:00",
  "insertMaxBatchSize": 100,
  "setBasedInsertThreshold": 101,
  "rowExecutionMode": "DbBatch",
  "measurements": [
    {
      "operation": "insert",
      "strategy": "multi-row-values",
      "columnCount": 2,
      "rowCount": 100,
      "medianMilliseconds": 1.42
    }
  ]
}
```

Review the `measurements` array before deploying: verify that `provider` matches your target engine,
that any emitted `insertMaxBatchSize` or `updateMaxBatchSize` fits your memory and transaction-log
budgets (chunk caps are emitted only when an interior sampled size beats the top of the sampled range,
and at run time they never exceed `InquiryOptions.MaxBatchSize`), and that `setBasedInsertThreshold`
or `setBasedUpdateMinRows`/`setBasedUpdateMaxRows` reflect a clear crossover rather than single-run
noise. Any constant omitted or set to `null` falls back to the shipped default.

### Applying at startup and reverting

Load the file during service registration. `UseBatchCalibrationFile` validates the JSON schema and
value bounds immediately at registration, and Inquiry validates provider and execution-mode
compatibility once against the registered connection factory when the pipeline is first created:

```csharp
services
    .AddInquiry(options => options.UseBatchCalibrationFile("inquiry-batch-calibration.json"))
    .AddInquirySqlServer(connectionString);
```

Pass `optional: true` to fall back to shipped defaults when the file is absent. To **revert** to the
shipped defaults at any time, remove the `UseBatchCalibrationFile` call (or set
`options.BatchCalibration = null` / delete the optional file) and restart the application.

`IInquiry.ExecuteBatchAsync` is also public for repeated-statement workloads. The built-in
`DefaultInquiry` routes that overload through its bounded, implicit-transaction row-command pipeline.
Passing a null item collection directly to this overload throws `ArgumentNullException`.
The interface's default implementation instead calls `ExecuteAsync` once per item for compatibility with
custom and test implementations; those implementations must provide their own batching and transaction
semantics if they need the built-in guarantees.
