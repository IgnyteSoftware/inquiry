# Diagnostic repair index

Start with the first INQ diagnostic on your declaration. CS8795 often follows because a rejected
partial method has no generated implementation; adding a method body hides the cause.
The IDE help link for each active shared or provider-owned ID points to its section below.
Entries describe small failing shapes and corrections, not complete standalone projects.

## First errors in a starter project

- Missing entity mapping: [INQ008](#inq008), then [INQ001](#inq001) if the table has no key.
- Unsupported method result: [INQ005](#inq005).
- Predicate binding mismatch: [INQ019](#inq019), or [INQ006](#inq006) for the broader operation signature.
- Ambiguous or unknown dialect: [INQ014](#inq014) and [INQ043](#inq043).

With no provider package, no provider generator may run at all. Reference a released provider package
such as Ignyte.Inquiry.Sqlite. Do not wait for an INQ diagnostic from an analyzer that is not installed.

## Severity and suppression

Fix errors rather than suppressing them. When an Inquiry error rejects a store method or a whole
store, suppressing or lowering it never produces runnable generated code for that method. A rejected
method gets no generated implementation, so the build still fails with CS8795 at its declaration. The generator still emits the store constructor, so CS7036 does not
appear. This holds when every method of a store is rejected and when the store's entity is invalid
(INQ008). One case differs: when no rejected method needs a generated body, for example a method that
is not `partial` (INQ010), the store gets no generated source and the missing constructor (CS7036)
fails the build instead. Keep generated SQL hover help for inspecting valid methods; ordinary declaration repairs
should start here.

INQ039 is the only exception. It means the declaration is valid but the active dialect cannot run it.
Lowering INQ039 to warning or none project-wide opts those methods into synchronous
NotSupportedException stubs. That is a deliberate unavailable-operation policy, not a repair. It stubs
only methods that report INQ039, never a method rejected by another error.

Change severity for diagnostics from the Inquiry source generators with `<NoWarn>` or `.globalconfig`
(`is_global = true`). Generator diagnostics are reported without a syntax tree, so neither `#pragma
warning disable` nor a file section of `.editorconfig` (such as `[*.cs]`) applies to them, at any
severity. Only INQ048 and INQ120 come from analyzers, so they are the only Inquiry IDs that a pragma or
a `.editorconfig` file section can configure.

INQ048 is a SQL-injection warning. Suppress it locally only after verifying that dynamic SQL cannot
contain untrusted values or identifiers. Bind values with InquirySql.Sql or the FormattableString APIs.
DDL lints INQ061, INQ062, INQ064, INQ066, and INQ067 are disabled by default. Enable them deliberately
in a `.globalconfig` file:

```ini
is_global = true
dotnet_diagnostic.INQ061.severity = warning
```

For an accepted warning, use a narrowly scoped configuration and document the reason.
Each entry below lists the descriptor's default severity and whether it is enabled. Provider SQL limits
still apply even when a warning is suppressed. IDs INQ003, INQ013, INQ015, and INQ027 are retired and are
not reused. INQ076 belongs to the SQL Server analyzer; the other active IDs are shared.

## Worked first-error repairs

### Missing mapping

An otherwise valid ProductStore cannot use an undecorated Product. Keep the store declaration and
add the mapping to the entity:

```csharp
using Inquiry.Entities;

[InquiryTable("Products")]
public sealed class Product
{
    [InquiryKey] public int ProductID { get; set; }
    [InquiryColumn] public string ProductName { get; set; } = "";
}
```

### Unsupported procedure list

Failing declaration inside a partial InquiryStore&lt;Product&gt;:

```csharp
[InquiryStoredProcedure("GetProducts")]
public partial Task<List<Product>> GetProductsAsync(CancellationToken ct = default);
```

Corrected declaration for buffered procedure SELECT rows:

```csharp
[InquiryStoredProcedure("GetProducts")]
public partial Task<IReadOnlyList<Product>> GetProductsAsync(CancellationToken ct = default);
```

Declare IAsyncEnumerable&lt;Product&gt; instead to stream the rows. Task&lt;Product?&gt; is the supported
zero-or-one-row alternative, not a list. Task&lt;int&gt; without read-back options means provider affected
rows, not a row list or universal success value. Use the separate OUTPUT/RETURN/INOUT declarations
only for their intended channels. See [Stored procedures](features/stored-procedures.md); do not invoke
a side-effecting procedure again merely to retrieve another channel.

### Predicate mismatch

For a non-nullable integer ProductID, this fails:

```csharp
[InquirySelectAllByPredicate]
[InquiryWhere(nameof(Product.ProductID))]
public partial Task<IReadOnlyList<Product>> FindAsync(string productID, CancellationToken ct = default);
```

Change only string productID to int productID. Keep parameters in criterion order. A method parameter
name does not bind it to a property by itself.

### Dialect selection

Use one provider package for an inferred dialect. If multiple references are intentional, add this
assembly attribute in a file with no top-level statements:

```csharp
[assembly: Inquiry.InquiryDialect("Sqlite")]
```

Use a name supplied by a referenced provider, and configure the matching runtime provider. This does
not allow one generated store assembly to switch SQL dialect at runtime.

## All active IDs

## INQ001

Entity must have at least one InquiryKey property. Default: error, enabled.

Trigger: A table entity has no key.

Failing shape: [InquiryTable("Products")] class Product { public int Id { get; set; } }

Smallest correction: Mark its identifier [InquiryKey]; keep the deployed primary key consistent.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L63).

## INQ002

Entity contains duplicate mapped column names. Default: error, enabled.

Trigger: Two properties map the same physical column.

Failing shape: Id and LegacyId both map to "Id".

Smallest correction: Give the properties distinct column names, or remove the unintended mapping.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L72).

## INQ004

Store class must be partial. Default: error, enabled.

Trigger: A generated store is not partial.

Failing shape: public class ProductStore : InquiryStore&lt;Product&gt;

Smallest correction: public partial class ProductStore : InquiryStore&lt;Product&gt;

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L81).

## INQ005

Query method return type is not supported. Default: error, enabled.

Trigger: The method return shape is not supported for its operation.

Failing shape: A procedure returns Task&lt;List&lt;Product&gt;&gt;.

Smallest correction: Use Task&lt;IReadOnlyList&lt;Product&gt;&gt; or IAsyncEnumerable&lt;Product&gt; for procedure rows, or another supported procedure result channel. See the [worked procedure repair](#unsupported-procedure-list). An [InquirySelectOneByField] method must return Task&lt;Product?&gt; or a nullable projection; a list, a stream, or, in a nullable-enabled context, a non-nullable Task&lt;Product&gt; reports INQ005.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L90).

## INQ006

Query method parameter list is invalid. Default: error, enabled.

Trigger: The operation's parameters or entity capabilities do not meet its required shape.

Failing shape: A select-all method omits the trailing CancellationToken.

Smallest correction: Add CancellationToken ct = default; for keyed/mutation forms match entity/key parameters. Token upserts and unsupported token/provider combinations report [INQ113](#inq113).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L99).

## INQ007

SelectByField references an unmapped property or column. Default: error, enabled.

Trigger: A query field does not resolve to a mapped property or column.

Failing shape: [InquirySelectAllByField("CategroyID")]

Smallest correction: [InquirySelectAllByField(nameof(Product.CategoryID))]. The same applies to [InquirySelectOneByField].

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L108).

## INQ008

Store entity type is not mapped with InquiryTable. Default: error, enabled.

Trigger: The store's entity is not a valid mapped entity.

Failing shape: InquiryStore&lt;Product&gt; with an undecorated Product.

Smallest correction: Add [InquiryTable("Products")] and valid key/column mappings; repair earlier entity diagnostics first.

The generated store keeps only its constructor, so each of its partial methods also reports CS8795 until the entity is fixed.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L117).

## INQ009

Mapped entity property must have an accessible setter. Default: error, enabled.

Trigger: A mapped property cannot be assigned by generated code.

Failing shape: public string Name { get; private set; }

Smallest correction: Use a public or internal setter, or a supported init setter.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L126).

## INQ010

Query method must be a partial declaration. Default: error, enabled.

Trigger: An attributed query method is not a partial declaration.

Failing shape: [InquirySelectAll] public Task&lt;IReadOnlyList&lt;Product&gt;&gt; AllAsync(...) { ... }

Smallest correction: Use public partial Task&lt;IReadOnlyList&lt;Product&gt;&gt; AllAsync(CancellationToken ct = default); without a body.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L135).

## INQ011

Composite primary key cannot contain database-generated columns. Default: error, enabled.

Trigger: A composite key includes a database-generated component.

Failing shape: Two [InquiryKey] properties, one with IsGenerated = true.

Smallest correction: Use client-supplied components, or redesign the database key as one generated column.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L144).

## INQ012

Eager loading is not supported on a composite-key parent entity. Default: error, enabled.

Trigger: An eager-loading parent has a composite key.

Failing shape: InquirySelectAllEager on a parent with two keys.

Smallest correction: Use separate non-eager reads or a single-key parent mapping; do not silently discard a real key component.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L153).

## INQ014

Multiple Inquiry SQL dialects are referenced. Default: error, enabled.

Trigger: More than one referenced provider supplies a dialect.

Failing shape: SQLite and SQL Server provider references without an override.

Smallest correction: Keep one provider reference, or set [assembly: Inquiry.InquiryDialect("Sqlite")] deliberately and use that runtime dialect.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L162).

## INQ016

Store class cannot be nested inside another type. Default: error, enabled.

Trigger: A store is nested inside another type.

Failing shape: class Host { partial class ProductStore : InquiryStore&lt;Product&gt; { } }

Smallest correction: Move ProductStore to namespace scope.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L180).

## INQ017

Store class cannot be abstract. Default: error, enabled.

Trigger: A store is abstract and cannot be instantiated by generated registration.

Failing shape: public abstract partial class ProductStore : InquiryStore&lt;Product&gt;

Smallest correction: Remove abstract from the store; query methods remain partial.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L189).

## INQ018

InquiryWhere In operator requires a collection parameter of the column type. Default: error, enabled.

Trigger: An IN/NOT IN criterion lacks a compatible collection parameter.

Failing shape: Compare.In on integer Id with int id.

Smallest correction: Use IEnumerable&lt;int&gt; ids, or another supported collection with matching element type.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L198).

## INQ019

InquiryWhere criteria do not match the method parameters. Default: error, enabled.

Trigger: Predicate parameter arity, order, or types disagree with the criteria.

Failing shape: Integer CategoryID criterion consumes string categoryId.

Smallest correction: Use the column's compatible type in criterion order; Between consumes two parameters and IsNull none. See the [worked predicate repair](#predicate-mismatch).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L207).

## INQ020

Paged query requires an ORDER BY and matching offset/limit (or pageSize) parameters. Default: error, enabled.

Trigger: Paging lacks valid ordering or the expected parameters/result.

Failing shape: Paged = true with no OrderBy.

Smallest correction: Supply OrderBy and int offset, int limit before CancellationToken; keyset uses a nullable cursor and int pageSize.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L216).

## INQ021

ORDER BY / keyset references an unmapped property or column. Default: error, enabled.

Trigger: An ordering field is unmapped.

Failing shape: OrderBy = "Missing ASC"

Smallest correction: Use nameof(Product.ProductID) + " ASC" for a mapped property.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L225).

## INQ022

Batch mutation is not supported for optimistic-concurrency entities. Default: error, enabled.

Trigger: A batch or predicate mutation targets a concurrency-token entity.

Failing shape: InquiryUpdate with IEnumerable&lt;TokenEntity&gt;.

Smallest correction: Use a single-entity update/delete that checks its token; do not remove concurrency protection just to make the batch compile.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L234).

## INQ023

Set-based mutation requires at least one InquiryWhere criterion. Default: error, enabled.

Trigger: A set-based mutation has no predicate.

Failing shape: A partial scalar update without InquiryWhere.

Smallest correction: Add [InquiryWhere(nameof(Product.ProductID))] and its matching parameter; table-wide deletion has an explicit attribute.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L246).

## INQ024

Projection declares no mapped columns. Default: error, enabled.

Trigger: A projection has no mapped columns.

Failing shape: [InquiryProjection(typeof(Product))] class Summary with no InquiryColumn properties.

Smallest correction: Mark the intended source-matching properties [InquiryColumn].

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L309).

## INQ025

Query method result type is not the entity or a known projection. Default: error, enabled.

Trigger: A select returns neither the store entity nor a registered projection.

Failing shape: SelectAll returns `Task<IReadOnlyList<Summary>>` without projection mapping.

Smallest correction: Map Summary with [InquiryProjection(typeof(Product))] and columns, or return Product.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L318).

## INQ026

Projection targets a different entity than the store. Default: error, enabled.

Trigger: A projection targets a different entity from its store.

Failing shape: ProductStore returns a projection of Customer.

Smallest correction: Use a projection of Product or move the query to the appropriate store.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L327).

## INQ028

Entity declares more than one InquiryConcurrencyToken column. Default: error, enabled.

Trigger: An entity has multiple concurrency tokens.

Failing shape: Both Version and Stamp carry InquiryConcurrencyToken.

Smallest correction: Keep one token and remove the duplicate token annotation.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L264).

## INQ029

InquiryConcurrencyToken cannot also be the primary key. Default: error, enabled.

Trigger: A concurrency token is also a primary key.

Failing shape: [InquiryKey, InquiryConcurrencyToken] int Version.

Smallest correction: Use a separate non-key token column.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L273).

## INQ030

Database-generated key must be an integer type. Default: error, enabled.

Trigger: Identity-style generation is applied to a non-integer key.

Failing shape: [InquiryKey(IsGenerated = true)] Guid Id.

Smallest correction: Use a client Guid key, SequentialGuid, or a provider-supported database default; IsGenerated is for integer identities.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L340).

## INQ031

String key column requires a bounded Length for this dialect. Default: error, enabled.

Trigger: A string primary key exceeds the provider's bounded-key rules.

Failing shape: A SQL Server string key with no bounded Length.

Smallest correction: Declare a positive bounded Length within the provider's key limits and align the schema.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L349).

## INQ032

Indexed string column requires a bounded Length for this dialect. Default: warning, enabled.

Trigger: An indexed string maps to an unindexable unbounded type.

Failing shape: [InquiryColumn(IsIndexed = true)] string Code without Length.

Smallest correction: Set a provider-valid bounded Length so the generated index is not skipped.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L358).

## INQ033

InquirySoftDelete column type is not supported. Default: error, enabled.

Trigger: The soft-delete property has an unsupported type.

Failing shape: [InquirySoftDelete] int Deleted.

Smallest correction: Use bool, DateTime?, or DateTimeOffset? according to the schema.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L282).

## INQ034

Entity declares more than one InquirySoftDelete column. Default: error, enabled.

Trigger: Multiple soft-delete indicators are declared.

Failing shape: Both Deleted and DeletedAt carry InquirySoftDelete.

Smallest correction: Choose one soft-delete representation and remove the duplicate annotation.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L291).

## INQ035

Full-text search is not supported by the target dialect. Default: error, enabled.

Trigger: The chosen dialect does not support the full-text operation.

Failing shape: InquiryFullTextSearch under an unsupported dialect.

Smallest correction: Use a supported provider or a separately reviewed parameterized search query; changing the provider is a runtime/schema decision too.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L300).

## INQ036

InquiryEnumAsString applied to a non-enum property. Default: error, enabled.

Trigger: Enum-as-string is applied to a non-enum property.

Failing shape: [InquiryEnumAsString] string State.

Smallest correction: Remove the annotation or declare a supported enum property.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L656).

## INQ037

Converter type is invalid. Default: error, enabled.

Trigger: The converter has no single matching converter contract.

Failing shape: Converter = typeof(NoConverterContract).

Smallest correction: Implement exactly one IInquiryValueConverter&lt;TModel,TProvider&gt; for the property's non-null model type.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L566).

## INQ038

Converter provider type is not supported. Default: error, enabled.

Trigger: The converter's provider representation is unsupported.

Failing shape: A converter uses a custom class or nullable scalar as TProvider.

Smallest correction: Use a supported non-null scalar provider type; model nullability controls SQL NULL.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L575).

## INQ039

Operation is not supported by the target dialect. Default: error, enabled.

Trigger: The selected dialect cannot emit this operation.

Failing shape: A returning mutation form rejected for the active dialect, such as a set-based `[InquiryUpdate]` that returns its updated rows or value on MySQL or MariaDB. A `LockMode` the dialect cannot run: any lock on SQLite, `Share` on Oracle, `Distinct = true` with a lock on PostgreSQL or Oracle, or offset paging (`Paged = true` or an `InquiryPagedResult<T>` return) with a lock on Oracle.

Smallest correction: Use a supported mutation/result shape or explicit provider SQL. Do not obtain an identity with an unsafe MAX(id) query. For a lock, remove `Distinct` or the paging, or remove the lock. Lowering severity project-wide deliberately emits throwing stubs, not working SQL. It is the only diagnostic whose severity changes the generated code; see [Severity and suppression](#severity-and-suppression).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L668).

## INQ040

InquiryRelation references an unmapped foreign-key property. Default: error, enabled.

Trigger: A relation names an unmapped foreign-key property.

Failing shape: InquiryRelation references "MissingForeignKey".

Smallest correction: Name the actual mapped FK property on the correct side, preferably with nameof. The name must match the C# property exactly; a column name or another casing does not match, and the message names the property to use.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L679).

## INQ041

InquiryRelation child entity has a composite primary key, which is not supported. Default: error, enabled.

Trigger: An InquiryRelation target has an unsupported composite key.

Failing shape: A reference relation targets a child with two key columns.

Smallest correction: Use explicit reads or a supported relation shape; do not misrepresent the database key.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L688).

## INQ042

OrderBy term has an invalid direction token. Default: error, enabled.

Trigger: OrderBy has an invalid direction token.

Failing shape: OrderBy = "ProductID DOWN"

Smallest correction: OrderBy = "ProductID DESC"

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L712).

## INQ043

Unknown Inquiry SQL dialect. Default: error, enabled.

Trigger: An explicit dialect name is not supplied by a referenced provider.

Failing shape: [assembly: Inquiry.InquiryDialect("SQLiteTypo")]

Smallest correction: Use an available dialect name such as "Sqlite" and reference its provider package.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L171).

## INQ044

InquiryUpdate SET field is not an updatable column. Default: error, enabled.

Trigger: A set-based update targets a protected column.

Failing shape: A partial update assigns ProductID, a concurrency token, or a filter column with `PreventReassignment = true`.

Smallest correction: Update a mutable column; use token-aware single-entity updates and delete/restore APIs for their owned columns.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L884).

## INQ045

Ad-hoc DTO declares no mappable properties. Default: error, enabled.

Trigger: An ad-hoc DTO has no assignable instance properties.

Failing shape: [InquiryAdHoc] class Row with only getter-only properties.

Smallest correction: Add a public/internal setter or init property for each result column.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L724).

## INQ046

Ad-hoc DTO must be a concrete type with an accessible parameterless constructor. Default: error, enabled.

Trigger: An ad-hoc DTO cannot be constructed.

Failing shape: An abstract DTO or only a parameterized constructor.

Smallest correction: Use a concrete DTO with an accessible parameterless constructor and assignable properties.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L736).

## INQ047

SequentialGuid requires a client-supplied Guid key. Default: error, enabled.

Trigger: SequentialGuid is combined with an incompatible key type or generator.

Failing shape: [InquiryKey(SequentialGuid = true, IsGenerated = true)] Guid Id.

Smallest correction: Keep SequentialGuid on a client-supplied Guid/Guid? key without IsGenerated or UseDatabaseDefault.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L748).

## INQ048

Non-constant SQL passed to InquiryCommand. Default: warning, enabled.

Trigger: InquiryCommand receives non-constant SQL text.

Failing shape: new InquiryCommand("SELECT ... WHERE Id=" + userId).

Smallest correction: Use InquirySql.Sql($"SELECT ... WHERE Id={userId}") so values become parameters. Review trusted dynamic identifiers separately before a local suppression.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L872).

## INQ049

Auditing timestamp column is invalid. Default: error, enabled.

Trigger: An audit timestamp has an incompatible type or another ownership role.

Failing shape: [InquiryCreatedAt] string Created.

Smallest correction: Use a plain DateTime/DateTimeOffset column, nullable if appropriate, without key/default/token roles.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L760).

## INQ050

Entity declares more than one auditing timestamp of the same kind. Default: error, enabled.

Trigger: An audit timestamp kind is duplicated.

Failing shape: Two InquiryCreatedAt properties.

Smallest correction: Keep one CreatedAt and at most one ModifiedAt annotation.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L769).

## INQ051

Stored-procedure scalar output is misconfigured. Default: error, enabled.

Trigger: Stored-procedure output/return settings conflict, have a wrong result type, or are combined with a row result such as Task&lt;IReadOnlyList&lt;T&gt;&gt;.

Failing shape: OutputParameter and ReturnsValue both set.

Smallest correction: Choose one read-back channel; ReturnsValue requires Task&lt;int&gt;. Match INOUT type and return type. Rows and a read-back need separate declarations: remove the read-back to return rows.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L860).

## INQ052

View-mapped entity is read-only. Default: error, enabled.

Trigger: A write, a stored procedure or an `[InquiryQuery]` method is declared against a read-only view entity.

Failing shape: InquiryInsert on InquiryStore&lt;ViewRow&gt;.

Smallest correction: Use read-only operations for the view, or target the correctly mapped writable table.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L781).

## INQ053

Operation requires a key the entity does not declare. Default: error, enabled.

Trigger: A key-dependent operation targets a keyless view.

Failing shape: InquirySelectOneByKey on a view without InquiryKey.

Smallest correction: Use a field/predicate query, or map a real unique key if the view has one.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L847).

## INQ054

Cannot derive query fields from the method name. Default: error, enabled.

Trigger: A field-less ByField attribute cannot derive fields from the method name.

Failing shape: [InquirySelectAllByField] FindAsync(...).

Smallest correction: Supply [InquirySelectAllByField(nameof(Product.CategoryID))]; method names then remain cosmetic.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L835).

## INQ055

Auditing user column is invalid. Default: error, enabled.

Trigger: An audit user column is not a plain compatible string column.

Failing shape: [InquiryCreatedBy] int UserId.

Smallest correction: Use a string column without key/generated/default/token/soft-delete roles.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L814).

## INQ056

Entity declares more than one auditing user column of the same kind. Default: error, enabled.

Trigger: An audit-user kind is duplicated.

Failing shape: Two InquiryModifiedBy properties.

Smallest correction: Keep at most one property per audit-user kind.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L823).

## INQ057

Server-computed column is misconfigured. Default: error, enabled.

Trigger: A computed column also declares another value owner.

Failing shape: Computed plus UseDatabaseDefault or InquiryKey.

Smallest correction: Remove the conflicting role; the database expression alone owns the computed value.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L793).

## INQ058

InquiryRelation foreign key is on the wrong entity. Default: error, enabled.

Trigger: A relation's FK is declared on the wrong side.

Failing shape: A collection relation names an FK on its parent instead of child.

Smallest correction: For collections put/name the FK on the child; for reference navigation use the parent's FK.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L700).

## INQ059

InquiryGlobalFilter column is invalid. Default: error, enabled.

Trigger: A static global visibility filter has an invalid shape.

Failing shape: [InquiryGlobalFilter] int Visible.

Smallest correction: Use a non-null bool without conflicting ownership roles; tenant ContextKey rules are separate.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L896).

## INQ060

InquiryWhere JSON-path criterion is invalid. Default: error, enabled.

Trigger: A JSON predicate uses an unsupported path or column.

Failing shape: JsonPath = "$.items[0]" or a converted JSON model column.

Smallest correction: Use a plain string JSON column and a dotted identifier path such as "$.address.city".

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L909).

## INQ061

Foreign-key column has no index. Default: info, disabled.

Trigger: An FK lacks an index on a provider that does not add one.

Failing shape: A frequently joined FK has no index.

Smallest correction: Add IsIndexed = true to its column/FK mapping after checking the access pattern.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L372).

## INQ062

Decimal column relies on the default precision/scale. Default: info, disabled.

Trigger: Decimal precision and scale are implicit.

Failing shape: [InquiryColumn] decimal Amount.

Smallest correction: Declare Precision and Scale, for example Precision = 18, Scale = 2, to match the intended schema.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L504).

## INQ063

InquiryManyToMany declaration is unusable. Default: error, enabled.

Trigger: A many-to-many declaration has an invalid collection/junction shape.

Failing shape: InquiryManyToMany on a scalar navigation.

Smallest correction: Use a supported collection navigation and a valid explicit junction/FK mapping, or the supported auto-junction form.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L387).

## INQ064

Filtered column has no index. Default: info, disabled.

Trigger: A query filter column has no index.

Failing shape: A frequently filtered CategoryID has no index.

Smallest correction: Add IsIndexed = true or a suitable explicit index after checking the query workload.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L516).

## INQ065

Column Length/Precision/Scale is out of range. Default: error, enabled.

Trigger: A column facet is outside its accepted range.

Failing shape: Length = -1 or Scale greater than Precision.

Smallest correction: Remove the invalid facet or set a supported non-negative/ordered combination reported by the diagnostic.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L531).

## INQ066

Nullable column has a default value. Default: info, disabled.

Trigger: A nullable column also declares a default.

Failing shape: A nullable value with DefaultExpression.

Smallest correction: Choose nullability/default intentionally. Generated inserts send the property value, so a `null` property stores `NULL`. The default applies only when an insert omits the column, as with `UseDatabaseDefault = true` or handwritten SQL. Make the column non-nullable if it must always have a value, or remove the default if `NULL` is meaningful.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L544).

## INQ067

String column has no explicit length. Default: info, disabled.

Trigger: A string uses an implicit unbounded SQL type.

Failing shape: [InquiryColumn] string Code with no Length or SqlType.

Smallest correction: Set an appropriate bounded Length, or retain the unbounded type deliberately and suppress this optional lint.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L557).

## INQ068

Database-generated concurrency token is invalid. Default: error, enabled.

Trigger: A database-generated concurrency token has an invalid representation.

Failing shape: DatabaseGenerated = true on an int token.

Smallest correction: On SQL Server use non-null byte[] with no conflicting facets; elsewhere use a supported managed numeric token.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L918).

## INQ069

Provider cannot emit cyclic foreign keys. Default: error, enabled.

Trigger: A schema FK cycle cannot be emitted by this provider.

Failing shape: Two generated tables reference each other on a provider lacking the required deferred constraint creation.

Smallest correction: Break the cycle or manage those constraints outside generated DDL; do not remove constraints from the deployed schema without a migration decision.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L927).

## INQ070

Duplicate physical schema mapping. Default: error, enabled.

Trigger: Physical schema mappings collide.

Failing shape: Two entities map the same schema/table incompatibly.

Smallest correction: Keep one unambiguous physical mapping and fix colliding constraint names.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L936).

## INQ071

Schema primitive is invalid for the provider. Default: error, enabled.

Trigger: A schema primitive has a provider-specific validation error.

Failing shape: An index/constraint/default option rejected by the selected dialect.

Smallest correction: Use the accepted shape stated in the diagnostic's reason, or manage that provider-specific object outside generated schema.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L945).

## INQ072

Computed expression is invalid for the provider. Default: error, enabled.

Trigger: A computed expression is not supported by the provider.

Failing shape: A computed SQL expression uses an unsupported provider construct.

Smallest correction: Replace it with an expression accepted by that provider, or manage the computed object outside generated DDL.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L954).

## INQ073

Schema manifest exceeds metadata transport limit. Default: error, enabled.

Trigger: The schema manifest exceeds its metadata chunk limit.

Failing shape: More than 10000 generated manifest chunks.

Smallest correction: Split the mapped schema into separate assemblies.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L963).

## INQ074

Generated key schema facets conflict. Default: error, enabled.

Trigger: An identity key declares conflicting physical facets.

Failing shape: An IsGenerated key also supplies a default expression.

Smallest correction: Remove the conflicting facet identified in the message; identity generation owns it.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L972).

## INQ075

Schema manifest assembly metadata key is already declared. Default: error, enabled.

Trigger: User assembly metadata occupies an Inquiry-reserved transport key.

Failing shape: AssemblyMetadata uses an Inquiry schema-manifest key.

Smallest correction: Remove or rename the user metadata entry; preserve generated metadata.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L978).

## INQ076

SQL Server TVP collection mapping is invalid. Default: error, enabled.

Trigger: SQL Server cannot map a collection element to the required TVP storage.

Failing shape: A TVP element column has an unsupported physical mapping.

Smallest correction: Correct the type/facets identified in the reason or use a supported scalar collection mapping. The SQL Server resolver owns this ID.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.SqlServer.Analyzer/SqlServerTvpResolver.cs#L12).

## INQ077

Oracle computed string column requires a bounded length. Default: error, enabled.

Trigger: An Oracle computed string lacks a valid scalar bound.

Failing shape: Computed string with no Length.

Smallest correction: Set a positive Length no greater than the limit in the diagnostic.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L802).

## INQ078

Converter model type does not match the property type. Default: error, enabled.

Trigger: The converter's model type differs from the property.

Failing shape: A converter for Money is attached to an int property.

Smallest correction: Use a converter whose TModel is the property's non-null model type.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L584).

## INQ079

Converter type cannot be abstract. Default: error, enabled.

Trigger: The converter class is abstract.

Failing shape: Converter = typeof(AbstractMoneyConverter).

Smallest correction: Use a concrete converter class with the required contract and constructor.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L593).

## INQ080

Converter type must be closed. Default: error, enabled.

Trigger: The converter type is open generic.

Failing shape: Converter = typeof(Converter&lt;&gt;).

Smallest correction: Supply a closed converter type, such as a concrete MoneyConverter.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L602).

## INQ081

Converter type is inaccessible. Default: error, enabled.

Trigger: Generated code cannot access the converter type.

Failing shape: A private nested converter type.

Smallest correction: Make the converter accessible from the generated assembly code.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L611).

## INQ082

Converter type needs a public parameterless constructor. Default: error, enabled.

Trigger: The converter has no public parameterless constructor.

Failing shape: Only MoneyConverter(string setting) exists.

Smallest correction: Provide a public parameterless constructor for the stateless converter.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L620).

## INQ083

InquiryPagedResult cannot be combined with Distinct. Default: error, enabled.

Trigger: A total-count page also requests DISTINCT.

Failing shape: Distinct = true with InquiryPagedResult&lt;Summary&gt;.

Smallest correction: Remove Distinct or use a result without the paired total, such as a supported list query.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L629).

## INQ084

Typed foreign key target lacks [InquiryTable]. Default: error, enabled.

Trigger: A typed FK target lacks a table mapping.

Failing shape: InquiryForeignKey(typeof(Customer)) on an unmapped Customer.

Smallest correction: Map Customer with InquiryTable, or use a valid explicit string table/column mapping.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L638).

## INQ085

Typed foreign key target has no single [InquiryKey]. Default: error, enabled.

Trigger: A typed FK target has no single inferable key.

Failing shape: Typed FK points to a composite-key target without explicit column selection.

Smallest correction: Name the target column explicitly or use an explicit string mapping; retain the real composite key.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L647).

## INQ086

Stored-procedure collection parameter TVP binding is invalid. Default: error, enabled.

Trigger: A procedure collection parameter lacks a supported TVP binding.

Failing shape: A SQL Server procedure IEnumerable&lt;int&gt; parameter has no TvpTypeName.

Smallest correction: Apply `[InquiryParameter(TvpTypeName = "[dbo].[IntList]")]` to the collection parameter, matching a deployed type. Other providers need a supported non-TVP parameter design.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L984).

## INQ087

InquiryManyToMany junction or related type is not a mapped entity. Default: error, enabled.

Trigger: An explicit many-to-many junction or related type is not mapped.

Failing shape: The junction class lacks InquiryTable.

Smallest correction: Map both types and repair their own validation errors before repairing the relation.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L467).

## INQ088

InquiryManyToMany names a junction property that is not a mapped column. Default: error, enabled.

Trigger: A many-to-many child FK name is not a mapped junction column.

Failing shape: ChildForeignKeys names an unannotated junction property.

Smallest correction: Name a junction property carrying InquiryColumn or InquiryKey, using nameof. The name must match the C# property exactly; a column name or another casing does not match.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L479).

## INQ089

InquiryManyToMany child foreign keys do not pair with the related entity's key. Default: error, enabled.

Trigger: Junction child FKs do not pair with the related key.

Failing shape: One child FK for a two-part related key, or wrong order/types.

Smallest correction: List one distinct matching junction property per key component, in key-declaration order.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L492).

## INQ090

InquiryManyToMany cannot synthesize an auto-managed junction. Default: error, enabled.

Trigger: An auto-managed junction cannot be synthesized.

Failing shape: Auto-junction options conflict with its related/key mapping.

Smallest correction: Correct the specific reason in the message, or use an explicitly mapped junction with valid columns and keys.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L402).

## INQ091

InquiryIgnoreFilter cannot bypass the named filter. Default: error, enabled.

Trigger: A filter bypass names no eligible filter or is on an unsupported operation.

Failing shape: InquiryIgnoreFilter("Missing") on a store method.

Smallest correction: Use the exact declared filter Name on a supported non-eager read, or remove the bypass.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L456).

## INQ092

InquiryGlobalFilter Name is invalid. Default: error, enabled.

Trigger: A global-filter name is blank or duplicated.

Failing shape: Two global filters both use Name = "Tenant".

Smallest correction: Choose distinct nonblank names on the entity.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L414).

## INQ093

InquiryGlobalFilter ContextKey configuration is invalid. Default: error, enabled.

Trigger: A ContextKey filter cannot be bound for its shape or operation.

Failing shape: An eager method traverses an entity with a runtime ContextKey filter.

Smallest correction: Use non-eager reads that bind the context, or correct the named invalid option. Do not drop tenant isolation to silence the error.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L427).

## INQ094

InquiryIndex references an unmapped property. Default: error, enabled.

Trigger: An index key or Include references an unmapped property.

Failing shape: InquiryIndex("Missing").

Smallest correction: Use mapped property names, preferably nameof; check Include entries too.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L993).

## INQ095

Operation cannot honour a write-enforced InquiryGlobalFilter. Default: error, enabled.

Trigger: A write operation cannot honor an enforced filter.

Failing shape: InquiryUpsert with EnforceOnWrites = true.

Smallest correction: Use supported separate insert/update operations and preserve the enforcement policy.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L442).

## INQ096

Mutation target is invalid. Default: error, enabled.

Trigger: A mutation target is missing, conflicting, has an unsupported return mode, or an entity update has no writable columns after excluding the soft-delete marker and protected filter columns. For a set-based update that returns its changes, the trigger is also a single-row `Task<T?>` whose criteria can match more than one row, a value return on an update that sets more than one column, or a value type that does not match the updated column.

Failing shape: A parameterless InquiryDelete without InquiryWhere.

Smallest correction: For all rows use InquiryDeleteAll explicitly; otherwise provide key or predicate targeting with a supported result. For an empty update, add a writable column or remove the update method. For a returning set-based update, return `Task<IReadOnlyList<T>>`, filter on the key or a unique column, or return the entity or a projection. See [Return the changed values](features/set-based-mutations.md#return-the-changed-values).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L255).

## INQ097

InquiryWhere groups are unbalanced. Default: error, enabled.

Trigger: Predicate groups are negative, unbalanced, or misnested.

Failing shape: OpenGroups = 1 without a matching CloseGroups.

Smallest correction: Balance each group in declaration order, or use handwritten parameterized SQL when nesting is hard to read.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L999).

## INQ098

Optional InquiryWhere criterion is invalid. Default: error, enabled.

Trigger: An optional criterion is not one nullable scalar parameter.

Failing shape: Optional = true with Compare.In.

Smallest correction: Use a supported nullable scalar criterion; choose a separate query for an absent collection filter.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L1005).

## INQ099

InquirySet expression is invalid. Default: error, enabled.

Trigger: An InquirySet assignment has an invalid target/expression/binding.

Failing shape: A SET expression targets a key or references a missing bound parameter.

Smallest correction: Use a mutable mapped target and the expression/parameter shape described in the diagnostic's reason.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L1011).

## INQ100

Keyset ordering field must be non-nullable. Default: error, enabled.

Trigger: A keyset ordering column is nullable in the database.

Failing shape: InquiryKeysetPage includes a nullable non-key date column.

Smallest correction: Choose non-nullable ordering fields or use offset paging. Null cursor remains the first-page sentinel.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs#L1017).

## INQ101

Managed concurrency token representation is unsupported. Default: error, enabled.

Trigger: A managed token has an unsupported type, strategy combination, or generation setting.

Failing shape: A string token without `RotateOnUpdate = true`, or a rotating string limited to fewer than 36 characters.

Smallest correction: Use a non-nullable integral token, or opt into rotation for a non-nullable string/Guid. Remove converters and conflicting generation settings. See [concurrency](features/concurrency.md).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ102

Filter column protection requires write enforcement. Default: error, enabled.

Trigger: `PreventReassignment = true` appears without a valid global filter and `EnforceOnWrites = true`.

Failing shape: `[InquiryGlobalFilter(PreventReassignment = true)]` omits write enforcement.

Smallest correction: Enable write enforcement on a valid filter, or remove column protection. Inserts still retain caller-supplied values. See [global filters](features/global-filters.md).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ103

InquiryManyToMany auto-junction option has no effect on an explicit junction. Default: warning, enabled.

Trigger: `JunctionTable`, `JunctionSchema`, `ParentColumn`, or `ChildColumn` is set on the explicit-junction constructor. The warning points at that argument.

Failing shape: `[InquiryManyToMany(typeof(OrderProduct), "OrderId", "ProductId", JunctionTable = "legacy_links")]`.

Smallest correction: Remove the option and map the table and columns on the junction entity, or use the parameterless form to let Inquiry create the junction. See [many-to-many](features/many-to-many.md#auto-managed-junctions).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ104

Relationship key columns store values differently. Default: error, enabled.

Trigger: A relation joins a foreign key to a key whose stored representation differs: an enum stored as text against a numeric column, or two different value converters. A value converter on one side only is reported in one case, on PostgreSQL: one column stores a `uuid` and the other stores text, such as a `Guid` converted to `string` against a plain `Guid`. PostgreSQL cannot compare the two, so the query fails when it runs. This check skips a pair where either column has an explicit `SqlType`. The other providers do not report this shape.

Other one-sided converters are not errors. A typed ID converted to the plain key type, with a plain foreign key of that type, stays valid on every provider. An enum converter on one side only is warning [INQ124](#inq124).

Failing shape: A junction property with `[InquiryEnumAsString]` paired with a numeric enum key. On PostgreSQL, a `Guid` foreign key with a `Guid`-to-`string` converter that references a plain `Guid` key.

Smallest correction: Map both columns with the same value converter and enum storage. Joining across different converters is not supported. See [eager loading](features/eager-loading.md#relation-validation).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ105

InquiryManyToMany junction foreign key contradicts its declared target. Default: error, enabled.

Trigger: A junction property's `[InquiryForeignKey]` target names a different key column than the one its position pairs it with, or names the other side's table.

Failing shape: Child foreign keys listed as `CategoryId, TenantId` when `CategoryId` declares a foreign key to `Tags.CategoryId` and the related key order is `TenantId, CategoryId`.

Smallest correction: List the child foreign-key properties in the related entity's key-declaration order, or correct the `[InquiryForeignKey]` target. See [many-to-many](features/many-to-many.md#composite-key-related-entities).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ106

Result type maps two properties to the same column name. Default: error, enabled.

Trigger: Two properties of an `[InquiryAdHoc]` DTO or an `[InquiryProjection]` resolve to column names that are equal without regard to case. Handwritten SQL results map columns to properties by name, so both properties would claim one result column. Entities report the same conflict as `INQ002`.

Failing shape: `[InquiryAdHoc] class Row { public int Id { get; set; } public int ID { get; set; } }`.

Smallest correction: Rename one of the properties, or give a projection property a distinct `[InquiryColumn]` name. See [ad-hoc DTOs](features/ad-hoc-dtos.md#column-mapping).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ107

InquiryInclude names an invalid relation. Default: error, enabled.

Trigger: An `[InquiryInclude]` name is not an `[InquiryRelation]` or `[InquiryManyToMany]` property on the store's entity, the named relation's type is not an `[InquiryTable]` entity, the method names the same relation twice, or the attribute is on a method that is not `[InquirySelectAllEager]` or `[InquirySelectOneByKeyEager]`. The message names the property.

Failing shape: `[InquirySelectOneByKeyEager] [InquiryInclude(nameof(Order.CustomerID))]`, where `CustomerID` is the foreign-key column and `Customer` is the relation.

Smallest correction: Name the navigation property, such as `nameof(Order.Customer)`, once per method, and only on an eager method. Remove the attribute to load every relation. See [eager loading](features/eager-loading.md#load-only-some-relations).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ108

JSON serializer context type is invalid. Default: error, enabled.

Trigger: `[InquiryJson(Context = typeof(X))]` or `[assembly: InquiryJsonContext(typeof(X))]` names a type that is not a non-abstract, non-generic class deriving from `System.Text.Json.Serialization.JsonSerializerContext`, or that generated code cannot access. Generated code reads the context's static `Default` property, so a context without one also reports it. A `partial` context in your project passes, because the System.Text.Json generator adds `Default`. `Context = null` also reports it.

Failing shape: `[InquiryJson(Context = typeof(CustomerPreferences))]`, which names the value type instead of the context.

Smallest correction: Name a source-generated context, such as `internal partial class AppJsonContext : JsonSerializerContext`. See [JSON columns](features/json-columns.md#trimming-and-nativeaot).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ109

InquiryWhere named parameter binding is invalid. Default: error, enabled.

Trigger: A method binds its `[InquiryWhere]` criteria by name, and the binding breaks a rule. One criterion sets `Parameter` and another value criterion does not. A name is not a parameter of the method. A value parameter is not bound by any criterion, or is bound twice. `IsNull` or `IsNotNull` sets a parameter. `Between` has no `UpperParameter`, or another operator sets one. A criterion names an offset paging or cancellation parameter, or a parameter that an `[InquirySet]` expression uses. The message gives the reason.

Failing shape: `[InquiryWhere("Category", Parameter = nameof(category))] [InquiryWhere("Score")]` on `FindAsync(string category, int score, ...)`.

Smallest correction: Name a parameter on every criterion that takes a value, once each, and remove names from null checks. See [bind criteria by name](features/query-composition.md#bind-criteria-by-name).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ110

JSON column type is missing from the serializer context. Default: error, enabled.

Trigger: An `[InquiryJson]` property uses a serializer context that has no `[JsonSerializable(typeof(T))]` for the property type `T`, or that limits `T` to `JsonSourceGenerationMode.Serialization`. Inquiry needs the metadata to read the value back, and it does not fall back to reflection. For a nullable value type `S?`, `T` is `S`.

Failing shape: The context declares `[JsonSerializable(typeof(List<CustomerPreferences>))]`, but the property type is `CustomerPreferences`.

Smallest correction: Add `[JsonSerializable(typeof(CustomerPreferences))]` to the context, and keep the default or `Metadata` generation mode. See [JSON columns](features/json-columns.md#trimming-and-nativeaot).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ111

Store method signature cannot be generated. Default: error, enabled.

Trigger: An Inquiry store method is static or generic, has a `ref`, `in`, `out`, `ref readonly` or `scoped` parameter, or returns by reference. The generated implementation must repeat the declaration exactly, and Inquiry does not generate those forms. The message lists each unsupported part. The method gets no generated implementation, so CS8795 also appears at the declaration.

Failing shape: `[InquiryExists, InquiryWhere("Value", Compare.In)] public static partial Task<bool> Find(IReadOnlyList<int?> values, CancellationToken ct = default);`

Smallest correction: Declare a non-generic instance method with by-value parameters and a by-value return. A stored procedure INOUT parameter is a by-value parameter with `[InquiryParameter(IsInputOutput = true)]`, not a C# `ref` or `out` parameter. To keep an unsupported signature, remove the Inquiry attribute and implement the method yourself.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ112

Positional InquiryWhere criteria bind parameters of the same type. Default: warning, enabled.

Trigger: Two or more criteria of one method bind by position to parameters of the same type. Swapping those parameters in the declaration still compiles and swaps the filters. A `Between` criterion counts once.

Failing shape: `[InquiryWhere("Category")] [InquiryWhere("Name")]` on `FindAsync(string category, string name, ...)`.

Smallest correction: Set `Parameter = nameof(...)` on each value criterion. The SQL does not change. See [migrate a positional method](features/query-composition.md#migrate-a-positional-method).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ113

Store concurrency-token shape is not supported. Default: error, enabled.

Trigger: The store's entity has an `[InquiryConcurrencyToken]`, and the store cannot be generated with it. Either the store declares an upsert, whose conflict handling with a token is not defined, or the token is database-generated and the active dialect has no native row-version type. The upsert case is reported at each upsert method. The database-generated case is reported at the store and names its methods; [INQ068](#inq068) also marks the token property. The store keeps only its constructor, so each of its methods also reports CS8795.

Failing shape: `[InquiryUpsert] public partial Task<int> UpsertAsync(Widget widget, CancellationToken ct = default);` on a store whose `Widget` declares `[InquiryConcurrencyToken] public int Version { get; set; }`.

Smallest correction: Replace the upsert with separate insert and update methods. For a database-generated token, use an application-managed numeric token, or compile against SQL Server, which has `rowversion`.

## INQ114

Stored-procedure feature is not supported by the target dialect. Default: error, enabled.

Trigger: An `[InquiryStoredProcedure]` method targets a dialect or a procedure feature that Inquiry does not generate. Procedures are generated only for SQL Server and Oracle, so the error fires on SQLite, PostgreSQL, MySQL and MariaDB. On Oracle it also fires for `ReturnsValue = true`, for a string or `byte[]` `OutputParameter`, for a string or `byte[]` INOUT parameter without a `Length`, and for an OUTPUT or INOUT value that is not a number, string or `byte[]`. Lowering INQ039 does not turn this error into a runtime stub.

Failing shape: `[InquiryStoredProcedure("usp_Purge")]` on a store in a SQLite project, or `[InquiryStoredProcedure("P_STATUS", ReturnsValue = true)]` on Oracle.

Smallest correction: On an unsupported dialect, remove the method or run the SQL through `IInquiry`. On Oracle, declare an `OUT NUMBER` parameter and set `OutputParameter` instead of `ReturnsValue`, and give string or `byte[]` INOUT parameters `[InquiryParameter(IsInputOutput = true, Length = n)]`. See [provider support](features/stored-procedures.md#provider-support).

## INQ115

Operation does not support InquiryWhere criteria. Default: error, enabled.

Trigger: A method declares `[InquiryWhere]` criteria, directly or through an `[InquirySpecification]` attribute, on an operation that does not apply them. This includes criteria that take no value, such as `Compare.IsNull`. Only `[InquirySelectAllByPredicate]`, `[InquiryCount]`, `[InquiryExists]`, `[InquiryAggregate]`, and `[InquiryUpdate]`, `[InquiryDelete]` or `[InquiryHardDelete]` with criteria apply them. `[InquiryDeleteAll]` with criteria reports [INQ096](#inq096) instead.

Failing shape: `[InquirySelectAll] [InquiryWhere("Category", Compare.IsNull)]` on `UncategorizedAsync(CancellationToken ct)`.

Smallest correction: Change the operation to one that applies criteria, such as `[InquirySelectAllByPredicate]` for rows or `[InquiryCount]` for a count. Remove the criteria only when the method should read every row. Suppressing INQ115 does not generate the method.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ116

Typed foreign key names a property the target does not have. Default: error, enabled.

Trigger: `[InquiryForeignKey(typeof(T), "Name")]` names a property, and `T` has no property with that name, declared or inherited. The check does not depend on `GenerateDdl`, on `GenerateForeignKeys`, or on which assembly declares `T`. A name that equals a column name of `T`, but no property name, also fails.

Failing shape: `[InquiryForeignKey(typeof(Category), "CategoryId")]` when the property is `Category.CategoryID`.

Smallest correction: Name the property with `nameof(Category.CategoryID)`. To reference a table and column by their physical names, use the string form, `[InquiryForeignKey("Category", "CATEGORY_ID")]`.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ117

UseDatabaseDefault column has no default in generated DDL. Default: warning, enabled.

Trigger: A non-nullable column sets `UseDatabaseDefault = true` with no `DefaultExpression`, on an entity that generates DDL. Generated inserts omit the column, and the generated table declares it `NOT NULL` with no `DEFAULT`, so every generated insert into that table fails. Key, generated, computed and database-generated token columns are excluded, and so is a nullable column, which stores `NULL`.

Failing shape: `[InquiryColumn(UseDatabaseDefault = true)] public string Status { get; set; } = "";`

Smallest correction: Add the default, `[InquiryColumn(DefaultExpression = "'New'", UseDatabaseDefault = true)]`. If the deployed table has its own default and Inquiry does not create the table, set `GenerateDdl = false` on the entity's `[InquiryTable]`.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ118

StampModified update also assigns a stamped column. Default: error, enabled.

Trigger: A set-based `[InquiryUpdate(StampModified = true)]` method also assigns an `[InquiryModifiedAt]` or `[InquiryModifiedBy]` column, through an update parameter or an `[InquirySet]` assignment. The generated update stamps that column itself, so the method would set it twice.

Failing shape: `[InquiryUpdate(StampModified = true)] [InquiryWhere(nameof(Member.Id))]` on `SetStatusAsync(string status, DateTime tStamp, long id, CancellationToken ct)`, where `Member.TStamp` is `[InquiryModifiedAt]`.

Smallest correction: Remove the `tStamp` parameter or the `[InquirySet]` assignment. To pass the value yourself, remove `StampModified` instead.

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ119

InquiryDateTimeKind cannot apply to the column. Default: error, enabled.

Trigger: `[InquiryDateTimeKind]` is on a mapped property whose value read from the database is not a `DateTime`, such as a `string`, a `DateTimeOffset`, an `[InquiryEnumAsString]` enum or a value converter whose provider type is not `DateTime`. It also reports a kind that is not a `DateTimeKind` member, on the property or in `[assembly: InquiryDateTimeKind(...)]`. An invalid assembly value is reported at the assembly attribute, once for each `DateTime` column that uses it, and the message names the column.

Failing shape: `[InquiryColumn, InquiryDateTimeKind(DateTimeKind.Utc)] public DateTimeOffset At { get; set; }`.

Smallest correction: Remove the attribute from that property. `DateTimeOffset` already carries its offset. For a converter column, set the kind inside `FromProvider`, or use a converter whose provider type is `DateTime`. See [DateTime kind](entity-mapping.md#datetime-kind).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ120

Handwritten SQL result columns do not match the result type. Default: warning, enabled.

Trigger: Constant SQL passed to `QueryAsync<T>`, `QueryListAsync<T>` or `QuerySingleOrDefaultAsync<T>` on `IInquiry` or `IInquiryTransaction` cannot fill a property of `T`, where `T` is an `[InquiryAdHoc]` DTO, an `[InquiryProjection]`, or an `[InquiryTable]` or `[InquiryView]` entity declared in the same project. The same check applies to the SQL of an `[InquiryQuery]` store method that returns `Task<IReadOnlyList<T>>` or `Task<T?>`, and reports at the attribute. Results of handwritten SQL map to properties by column name, so the read would throw `InvalidOperationException` on the first call. The warning names `T`, the property and the column names the SQL returns. It reports a property whose column the SQL does not return, and a property that two result columns match. An entity property matches its mapped column name, not its property name.

The analyzer reads the outer `SELECT` list after any CTEs, the first branch of a `UNION`, and the `OUTPUT` list of an `INSERT`, `UPDATE` or `DELETE` on SQL Server, or the `RETURNING` list on PostgreSQL, SQLite and MariaDB. It reads interpolated and raw string literals, `InquirySql.Sql($"...")`, `new InquiryCommand(constant)`, `FormattableStringFactory.Create(constant, ...)`, and a method in the same file whose body only returns one of these. It reports nothing when it cannot know the result names: SQL text that is not constant, `SELECT *`, a stored procedure, SQL that starts with another statement, `SELECT ... INTO`, `FOR XML` or `FOR JSON`, `COLLATE`, syntax it does not parse, an ambiguous dialect, and any expression whose name depends on provider rules. On SQL Server an expression without an alias has no name. PostgreSQL names it after its function or column, so on PostgreSQL an unaliased expression never reports. MySQL, MariaDB, Oracle and SQLite name it with its text, such as `COUNT(*)`, which cannot match a property name; a literal, a parameter or a parenthesized column such as `(Id)` can, so those report nothing. When one result column's name is not known, the analyzer reports no missing columns for that SQL, and on PostgreSQL every unaliased expression has the same effect. `QueryMultipleAsync` grid reads are not checked.

Failing shape: `inquiry.QuerySingleOrDefaultAsync<CheckInCounts>($"SELECT (SELECT COUNT(*) FROM CheckIns), (SELECT COUNT(*) FROM CheckOuts)")` into a DTO with `CheckIns` and `CheckOuts`, or `SELECT [TMemberKey], [Outcome]` into a DTO whose property is `MemberKey`.

Smallest correction: Alias each expression with the name of its property's column, such as `(SELECT COUNT(*) FROM CheckIns) AS CheckIns` or `[TMemberKey] AS [MemberKey]`. Give an unaliased `OUTPUT` expression an alias the same way.

## INQ121

Upsert MatchOn is invalid. Default: error, enabled.

Trigger: An `[InquiryUpsert(MatchOn = ...)]` method that the generator cannot match on those properties. The message gives one reason:

- A name is not a mapped property of the entity, or is listed twice.
- The names contain the whole entity key. An upsert without `MatchOn` already matches on the key. A natural key may share some columns of a composite key.
- A property gets its value from the database: generated, `UseDatabaseDefault` or computed.
- A property is nullable, or is an auditing column that the upsert stamps. A `NULL` or a fresh stamp never matches an existing row.
- No unique index covers exactly the `MatchOn` properties. The index can be `[InquiryIndex(..., IsUnique = true)]`, or `[InquiryColumn(IsUnique = true)]` for one property. A unique index on more or fewer properties does not count, and neither does `[InquiryColumn(IsUnique = true)]` on a string with no bounded `Length` on SQL Server, MySQL, MariaDB or Oracle, because generated DDL cannot index it there. On a `GenerateDdl = false` table the attribute creates no DDL. It asserts that the deployed table has that unique index.
- On MySQL and MariaDB only, `ON DUPLICATE KEY UPDATE` fires on any unique key, so the upsert could update a row that a different unique key matched. INQ121 reports a key that is not `AUTO_INCREMENT`, because an assigned or database-default key can repeat an existing key, and any other unique key. A unique key that contains every match column, or the whole primary key, does not count.

Failing shape: `[InquiryUpsert(MatchOn = new[] { nameof(Pref.MemberKey), nameof(Pref.TypeCode) })]` on an entity with no unique index on `(MemberKey, TypeCode)`.

Smallest correction: Declare the index, `[InquiryIndex(nameof(MemberKey), nameof(TypeCode), IsUnique = true)]`, on the entity. See [match on a natural key](features/crud.md#match-on-a-unique-natural-key).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ122

Select Exclude names a column the read cannot omit. Default: error, enabled.

Trigger: The `Exclude` list on `[InquirySelectAll]`, `[InquirySelectOneByKey]`, `[InquirySelectAllByField]`, `[InquirySelectOneByField]` or `[InquirySelectAllByPredicate]` names a key column, the `[InquiryConcurrencyToken]` column, the `[InquirySoftDelete]` column, an `[InquiryGlobalFilter]` column, a foreign key that an `[InquiryRelation]` or `[InquiryManyToMany]` on any entity joins on, a column in the method's `OrderBy`, or a C# `required` property. It also reports a name that is not a mapped property or column, a name that matches more than one column, a name listed twice, a list that leaves a keyless view with no column, and `Exclude` on a method that returns a projection. The message names the column and the reason.

Failing shape: `[InquirySelectOneByKey(Exclude = new[] { nameof(Announcement.Id) })]`, where `Id` is the key.

Smallest correction: Remove the column from `Exclude`. To read only a few columns into a different type, declare an [`[InquiryProjection]`](features/projections.md). See [Omit expensive columns](features/select-declarations.md#omit-expensive-columns).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ123

InquiryQuery method is invalid. Default: error, enabled.

Trigger: An `[InquiryQuery]` method cannot be generated, or an `[InquiryStoredProcedure]` parameter sets an incompatible `DbType`. The SQL names a parameter that the method does not declare, or the method declares a parameter that the SQL does not use. Names match exactly, including case, and names in string literals, quoted identifiers, comments and SQL Server `DECLARE @name` local or table variables do not count. The diagnostic also reports a SQL Server `DECLARE @name` local variable that collides with a method parameter (ignoring case), two parameter names in the SQL that differ only in case, a parameter type that is not a bindable scalar, an `[InquiryParameter(DbType = …)]` that the parameter type cannot bind as (on `[InquiryQuery]` or `[InquiryStoredProcedure]`), an unsupported return type, a row type that is not an `[InquiryTable]`, `[InquiryView]`, `[InquiryProjection]` or `[InquiryAdHoc]` class of the same assembly, and `Scalar = true` on a row result. The message says which.

Failing shape: `[InquiryQuery("SELECT * FROM [Activity] WHERE [TMemberKey] = @MemberKey")] Task<IReadOnlyList<Activity>> QueryAsync(int memberKey, CancellationToken cancellationToken = default);`

Smallest correction: Make each SQL name match a parameter, here `@memberKey`, rename any SQL Server `DECLARE` variable that collides with a method parameter, and use or remove every parameter. For SQL that reads MySQL user variables or changes at run time, use `IInquiry`. See [handwritten SQL](features/handwritten-queries.md).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).

## INQ124

Relationship key has an enum value converter on one side only. Default: warning, enabled.

Trigger: A relation joins two key columns of the same enum type. One column has a value converter whose provider type is numeric, such as `IInquiryValueConverter<Grade, int>` or `IInquiryValueConverter<Grade, byte>`. The other column has no converter and is not `[InquiryEnumAsString]`, so it stores the enum's own numbers. If the converter stores other numbers for some members, the join misses the related rows of those members. The generator cannot see what the converter stores, so this is a warning and the relation is still generated. It applies to ordinary relations and to single and composite many-to-many keys.

Failing shape: A `Grade` key with `Converter = typeof(GradeCodes)`, where `GradeCodes` stores `Grade.Low` as `10`, referenced by a plain `Grade` foreign key.

Smallest correction: Put the same converter on both key columns, or remove it from both. If the converter keeps the enum's numbers, for example because it only validates the value, the join works: suppress the warning with `<NoWarn>` or with `.globalconfig` severity. A severity under a file section of `.editorconfig`, such as `[*.cs]`, does not apply to it. See [eager loading](features/eager-loading.md#relation-validation).

[Source descriptor](https://github.com/IgnyteSoftware/inquiry/blob/main/src/Inquiry.Generators.Shared/Diagnostics/InquiryDiagnosticDescriptors.cs).
