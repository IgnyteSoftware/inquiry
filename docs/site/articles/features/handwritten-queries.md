# Handwritten SQL

Inquiry runs SQL that you write in two ways:

- `[InquiryQuery]` on a store method. The SQL is a constant, each `@name` binds to the method
  parameter of that name, and the build checks the binding.
- The `IInquiry` query methods with interpolated SQL. Each interpolation hole becomes a bound
  parameter, and the SQL is built at the call.

Both map result columns to properties by name, as [ad-hoc DTOs](ad-hoc-dtos.md) describe.

## Choosing one

| | `[InquiryQuery]` store method | `IInquiry` with interpolated SQL |
|---|---|---|
| SQL text | A compile-time constant. `const` fragments can be concatenated. | Built at the call. |
| Parameters | Named. An unknown or unused name is build error `INQ123`. | One per interpolation hole. |
| Call site | A typed store method. With `[InquiryGenerateInterface]` it is also on the generated store interface, so tests can replace it. | Any code that has an `IInquiry`. |
| Results | A list, one row or `null`, a scalar, or an affected-row count. | Also streaming (`QueryAsync<T>`) and multiple result sets. |

Use `[InquiryQuery]` when the SQL is fixed: reports, CTE queries and statements that the generated
operations do not express. The SQL then sits next to the other store methods and the build checks
its parameters. Use `IInquiry` when the SQL changes at run time, when you stream rows or read several
result sets, or for a one-off statement outside a store.

## Declaring a query

```csharp
using Inquiry.Entities;
using Inquiry.Stores;

[InquiryAdHoc]
public sealed class ActivitySummaryRow
{
    public int MemberKey { get; set; }
    public DateTime LastCheckIn { get; set; }
    public int Visits { get; set; }
}

public partial class ActivityStore : InquiryStore<Activity>
{
    // One CTE, shared by the page query and its count.
    private const string RecentActivity = """
        WITH recent AS (
            SELECT [TMemberKey], [CheckInDateTime]
            FROM [Activity]
            WHERE [TMemberKey] = @memberKey AND [CheckInDateTime] >= @startUtc)
        """;

    [InquiryQuery(RecentActivity + """
        SELECT [TMemberKey] AS MemberKey, MAX([CheckInDateTime]) AS LastCheckIn, COUNT(*) AS Visits
        FROM recent
        GROUP BY [TMemberKey]
        """)]
    public partial Task<IReadOnlyList<ActivitySummaryRow>> QueryAsync(
        int memberKey, DateTime startUtc, CancellationToken cancellationToken = default);

    [InquiryQuery(RecentActivity + "SELECT COUNT(*) FROM recent")]
    public partial Task<long> CountAsync(
        int memberKey, DateTime startUtc, CancellationToken cancellationToken = default);
}
```

The same query through `IInquiry` puts the values in interpolation holes:

```csharp
var rows = await inquiry.QueryListAsync<ActivitySummaryRow>($"""
    SELECT [TMemberKey] AS MemberKey, MAX([CheckInDateTime]) AS LastCheckIn, COUNT(*) AS Visits
    FROM [Activity]
    WHERE [TMemberKey] = {memberKey} AND [CheckInDateTime] >= {startUtc}
    GROUP BY [TMemberKey]
    """, cancellationToken);
```

To move a `FormattableStringFactory.Create(sql, args)` call with `{0}` placeholders to a store
method, replace each placeholder with `@name` and declare a parameter of that name.

## Parameters

- Each `@name` binds to the method parameter with exactly that name, including case. A name with
  no parameter, and a parameter that the SQL does not use, are build error `INQ123`. One parameter
  can appear more than once.
- Two parameters whose names differ only in case cannot both appear in the SQL, because providers
  match parameter names without case.
- The generator does not read names inside string literals, quoted identifiers or comments. A
  prefix right after the same prefix is not a parameter, so SQL Server `@@ROWCOUNT` and
  PostgreSQL `value::int` stay as written. An `@` or `$` right after a letter, a digit or a closing
  identifier quote is not a parameter either, so an Oracle `table@link` or `"Order Details"@link`
  stays as written. A `:` starts a parameter even right after a word, as in SQLite `SELECT:id`.
- Parameters are scalar values — numbers, strings, `bool`, `Guid`, dates and times, `byte[]` and
  enums — or collections (`IEnumerable<T>`, `IReadOnlyList<T>`, `T[]`, `List<T>`, `HashSet<T>`, …)
  of those scalar types used in `IN (@name)` or `NOT IN (@name)`.
  `[InquiryParameter(Length = …, Precision = …, Scale = …, IsUnicode = …)]` sets the parameter or
  element metadata, and `DbType` sets the [parameter type](#parameter-types-and-datetime-columns).
  Complex objects and nested collections are not supported.
- The trailing `CancellationToken` is required and is not a SQL parameter.

Write parameters with `@` on every dialect. The generated command uses the dialect's own form.

| Dialect | Accepted prefixes | Also skipped by the scan |
|---|---|---|
| SQL Server | `@` | `[bracketed]` identifiers, nested comments, `DECLARE @name` local and table variables |
| PostgreSQL | `@` | `$tag$` strings, `E'…'` strings, nested comments |
| MySQL, MariaDB | `@` | `` `backtick` `` identifiers, `#` comments, backslash escapes. `--` starts a comment only before a space. |
| Oracle | `:` and `@` | `q'[…]'` and `nq'[…]'` strings |
| SQLite | `@`, `:` and `$` | `[bracketed]` and `` `backtick` `` identifiers |

Every dialect also skips `'…'` strings, `"…"` identifiers, `--` comments and `/* … */` comments.

On SQL Server, `DECLARE @name …` introduces local scalar and table variables (including comma-separated
declarations such as `DECLARE @id int = SCHEMA_ID(@schema), @live bit = 0`) that are treated as
batch-local identifiers across the SQL, matching references without regard to case, rather than
method parameters. Expressions inside an initializer still bind any other `@name` tokens to method
parameters. Declaring a local variable whose name matches a method parameter (ignoring case) reports
`INQ123`.

On other dialects, every `@name` must be a method parameter, so SQL that reads MySQL user variables
(`@rank`) reports `INQ123`. Run such SQL through `IInquiry`.

### Parameter types and `DATETIME` columns

Each parameter binds as the type of its CLR type. A `DateTime` parameter binds as `DbType.DateTime2`,
which SQL Server sends as `datetime2`. `IInquiry` interpolated SQL sets no type, so SqlClient sends a
`DateTime` value as `datetime`. A query that moves from `IInquiry` to `[InquiryQuery]` therefore
changes its parameter type.

That matters when the SQL compares the parameter with a SQL Server `DATETIME` column. SQL Server
converts the column to `datetime2` for the comparison, which can change the query plan. The
comparison also uses `datetime2` precision: a `DATETIME` column stores `.003` as 1/300 of a second,
so an equality test against a `datetime2` value of `.003` finds no row.

Set `DbType` on the parameter to bind it as `datetime`:

```csharp
[InquiryQuery("SELECT COUNT(*) FROM [Activity] WHERE [CheckInDateTime] >= @startUtc")]
public partial Task<long> CountSinceAsync(
    [InquiryParameter(DbType = DbType.DateTime)] DateTime startUtc,
    CancellationToken cancellationToken = default);
```

Leave `DbType` unset for `DATETIME2` columns. A `datetime` parameter has a range from 1753 and
rounds to 1/300 of a second.

`DbType` takes the `System.Data.DbType` values that the parameter type converts to. Any other value
is build error `INQ123`.

| Parameter type | `DbType` values |
|---|---|
| `DateTime` | `DateTime2` (default), `DateTime`, `Date` |
| `string` | `String` (default), `AnsiString`, `StringFixedLength`, `AnsiStringFixedLength`. The value takes precedence over `IsUnicode`. |
| `char` | `StringFixedLength` (default), `AnsiStringFixedLength` |
| Any other type | Only its default |

Only SQL Server has separate `datetime` and `datetime2` parameter types. On the other providers
`DbType.DateTime` and `DbType.DateTime2` bind the same type, the one a `DateTime` parameter binds
without the setting. A provider can also bind several `DbType` values as one type, and SQLite
does not use the value.

### Collection parameters

A parameter whose type implements `IEnumerable<T>` (other than `string` and `byte[]`, which bind as
scalars) can filter an `IN` or `NOT IN` predicate when `T` is a supported scalar type:

```csharp
[InquiryQuery("""
    SELECT [TMemberKey] AS MemberKey, COUNT(*) AS Visits
    FROM [Activity]
    WHERE [TMemberKey] IN (@memberKeys)
    GROUP BY [TMemberKey]
    """)]
public partial Task<IReadOnlyList<ActivitySummaryRow>> SummaryForMembersAsync(
    IReadOnlyList<int> memberKeys,
    CancellationToken cancellationToken = default);
```

- Every reference to a collection parameter in the SQL must appear as the sole argument of
  `IN (@name)` or `NOT IN (@name)` (whitespace and comments inside the parentheses are allowed).
  Using a collection parameter anywhere else — such as `= @name` or `IN (@name, 1)` — is build error
  `INQ123`. A collection parameter can appear in more than one `IN` / `NOT IN` predicate in the same
  query.
- The generator rewrites `(@name)` to the active provider's IN-list subquery at compile time:
  - **SQL Server**: `(SELECT [Value] FROM @name)` with a generated table-valued parameter by default
    (included in `InquiryGeneratedSchema.ProviderArtifactsDdl`), or
    `(SELECT [value] FROM OPENJSON(@name) WITH ([value] <type> '$'))` when the assembly declares
    `[assembly: SqlServerInListBinding(InListBinding.Json)]` (no table type required).
  - **PostgreSQL**: `(SELECT * FROM unnest(@name))` bound as a native array parameter.
  - **SQLite**: `(SELECT value FROM json_each(@name))` (with `unhex(value)` for `byte[]` elements)
    bound as a JSON array parameter.
  - **MySQL / MariaDB**: `(SELECT jt.val FROM JSON_TABLE(@name, '$[*]' COLUMNS(val <type> PATH '$')) jt)`.
  - **Oracle**: `(SELECT jt.val FROM JSON_TABLE(:name, '$[*]' COLUMNS(val <type> PATH '$')) jt)`.
- Short integer lists on providers that enable scalar IN-list expansion (SQL Server up to 128 with
  TVP or 16 with `InListBinding.Json`, SQLite up to 4, MySQL up to 16, MariaDB up to 8 and Oracle
  up to 128) — and short string lists on SQLite (up to 4) and MariaDB (up to 8) — bind as
  power-of-two scalar parameter buckets (`IN (@ids_in0, @ids_in1)`), falling back to the collection
  transport for longer lists, lazy sequences or empty collections.
- An empty or `null` collection binds an empty table/array/JSON list, never invalid `IN ()` syntax:
  `IN (@ids)` matches no rows, and `NOT IN (@ids)` matches every row.
- `[InquiryParameter]` facets (`Length`, `Precision`, `Scale`, `IsUnicode`, `DbType`) apply to the
  element type (for example, `VARCHAR(50)` or `DATETIME` for SQL Server TVP / `OPENJSON` elements).
  Invalid facets or incompatible element types report `INQ123`.

## Return types

| Return type | Result |
|---|---|
| `Task<IReadOnlyList<T>>` | Every row. An empty result is an empty list. |
| `Task<T?>` | The only row, or `null`. More than one row throws `InvalidOperationException`. |
| `Task<int>` | The affected-row count from the provider. |
| `Task<TScalar>` | The first column of the first row, converted to `TScalar`. No row or SQL `NULL` gives `default`. `TScalar` is `byte`, `short`, `int`, `long`, `float`, `double`, `decimal`, `bool`, `string` or `DateTime`, or a nullable one. For any other single value, such as a `Guid`, an enum or an unsigned number, return a one-property `[InquiryAdHoc]` row. |

`T` is an `[InquiryTable]`, `[InquiryView]`, `[InquiryProjection]` or `[InquiryAdHoc]` class in the
same assembly as the store. Entity and projection rows match their mapped column names, such as an
`[InquiryColumn]` name. Ad-hoc rows match property names. A missing column throws before the first row is returned. When the
SQL names its result columns, the build warns about a missing or duplicate column first ([INQ120](../diagnostics.md#inq120)).

To read an `int` scalar instead of the row count, set `Scalar = true`:
`[InquiryQuery("SELECT COUNT(*) FROM [Activity]", Scalar = true)] Task<int> CountAsync(...)`.

## Transactions and policies

A query method runs in the active Inquiry transaction, such as one started by
`ExecuteInTransactionAsync`, like every generated store method.

Handwritten SQL is outside generated policy. [Global filters](global-filters.md), soft-delete
filters, tenant predicates and audit values do not apply, so write those conditions in the SQL.

A [view entity](view-entities.md) store is read-only, and handwritten SQL can write, so a query
method on it reports `INQ052`, as a stored procedure does. Declare the query on a table store, where
the SQL can still read the view.

## See also

- [Ad-hoc DTOs](ad-hoc-dtos.md) for result mapping.
- [Query composition](query-composition.md#when-sql-is-clearer) for when SQL is clearer than attributes.
- [Stored procedures](stored-procedures.md) for SQL that lives in the database.
- [Security](../security.md) for how parameters are bound.
