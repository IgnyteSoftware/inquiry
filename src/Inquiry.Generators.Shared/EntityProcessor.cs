using System.Collections.Immutable;
using System.Text;
using Inquiry.Generators.Abstractions;
using Inquiry.Generators.Diagnostics;
using Inquiry.Generators.Infrastructure;
using Inquiry.Generators.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Inquiry.Generators;

/// <summary>
/// Discovers <c>[InquiryTable]</c> entities and emits a materializer per entity. Discovery runs in
/// the syntax-provider transform and produces a value-equatable <see cref="EntityData"/> (carrying
/// diagnostics as data); emission consumes that data with no symbols, so the output stage caches.
/// </summary>
internal static class EntityProcessor
{
    /// <summary>Extracts the cacheable model for one <c>[InquiryTable]</c> entity symbol.</summary>
    public static EntityData Extract(INamedTypeSymbol entitySymbol, Compilation compilation, CancellationToken cancellationToken)
        => ExtractCore(entitySymbol, compilation, isView: false, cancellationToken);

    /// <summary>Extracts a <c>[InquiryView]</c> read-only, keyless-permitted entity.</summary>
    public static EntityData ExtractView(INamedTypeSymbol entitySymbol, Compilation compilation, CancellationToken cancellationToken)
        => ExtractCore(entitySymbol, compilation, isView: true, cancellationToken);

    private static EntityData ExtractCore(INamedTypeSymbol entitySymbol, Compilation compilation, bool isView, CancellationToken cancellationToken)
    {
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticData>();
        var location = entitySymbol.Locations.FirstOrDefault();

        // A view reads its name/schema from [InquiryView]; a table from [InquiryTable].
        var nameAttribute = GeneratorHelpers.GetEntityAttribute(entitySymbol, isView ? "InquiryViewAttribute" : "InquiryTableAttribute");
        var tableName = (nameAttribute is not null ? GeneratorHelpers.GetConstructorString(nameAttribute) : null) ?? entitySymbol.Name;
        var schema = nameAttribute is not null ? GeneratorHelpers.GetNamedString(nameAttribute, "Schema") : null;
        // A view is read-only with no FK DDL; for a table, GenerateForeignKeys defaults true.
        var generateForeignKeys = !isView && (nameAttribute is null ||
            GeneratorHelpers.GetNamedBool(nameAttribute, "GenerateForeignKeys", defaultValue: true));
        var generateDdl = !isView && (nameAttribute is null ||
            GeneratorHelpers.GetNamedBool(nameAttribute, "GenerateDdl", defaultValue: true));

        var columns = DiscoverColumns(entitySymbol, compilation, diagnostics);
        RemoveDuplicateColumns(columns, entitySymbol.Name, location, diagnostics);
        AllocateGlobalFilterParameterNames(columns);
        var relations = DiscoverRelations(entitySymbol, diagnostics, cancellationToken);
        var indexes = DiscoverIndexes(entitySymbol, columns, diagnostics);
        var checks = DiscoverChecks(entitySymbol);

        var keyBuilder = ImmutableArray.CreateBuilder<ColumnData>();
        ColumnData? generatedKey = null;
        ColumnData? softDeleteFirst = null;
        ColumnData? softDeleteSecond = null;
        ColumnData? createdAtFirst = null;
        ColumnData? createdAtSecond = null;
        ColumnData? modifiedAtFirst = null;
        ColumnData? modifiedAtSecond = null;
        ColumnData? createdByFirst = null;
        ColumnData? createdBySecond = null;
        ColumnData? modifiedByFirst = null;
        ColumnData? modifiedBySecond = null;
        ColumnData? concurrencyFirst = null;
        ColumnData? concurrencySecond = null;
        List<ColumnData>? keyConcurrencyTokens = null;

        foreach (var column in columns)
        {
            if (column.IsKey)
            {
                keyBuilder.Add(column);
                if (column.IsGenerated && generatedKey is null)
                {
                    generatedKey = column;
                }
            }

            if (column.SoftDelete != SoftDeleteKind.None)
            {
                if (softDeleteFirst is null)
                {
                    softDeleteFirst = column;
                }
                else if (softDeleteSecond is null)
                {
                    softDeleteSecond = column;
                }
            }

            if (column.IsCreatedAt)
            {
                if (createdAtFirst is null)
                {
                    createdAtFirst = column;
                }
                else if (createdAtSecond is null)
                {
                    createdAtSecond = column;
                }
            }

            if (column.IsModifiedAt)
            {
                if (modifiedAtFirst is null)
                {
                    modifiedAtFirst = column;
                }
                else if (modifiedAtSecond is null)
                {
                    modifiedAtSecond = column;
                }
            }

            if (column.IsCreatedBy)
            {
                if (createdByFirst is null)
                {
                    createdByFirst = column;
                }
                else if (createdBySecond is null)
                {
                    createdBySecond = column;
                }
            }

            if (column.IsModifiedBy)
            {
                if (modifiedByFirst is null)
                {
                    modifiedByFirst = column;
                }
                else if (modifiedBySecond is null)
                {
                    modifiedBySecond = column;
                }
            }

            if (column.IsConcurrencyToken)
            {
                if (concurrencyFirst is null)
                {
                    concurrencyFirst = column;
                }
                else if (concurrencySecond is null)
                {
                    concurrencySecond = column;
                }

                if (column.IsKey)
                {
                    keyConcurrencyTokens ??= new List<ColumnData>();
                    keyConcurrencyTokens.Add(column);
                }
            }
        }

        var keyColumns = keyBuilder.ToImmutable();
        var isMapped = true;

        // A view is keyless-permitted: no key is required. (A key may still be declared to enable
        // key-based selects over a view that exposes a unique id.) Tables require a key.
        if (!isView && keyColumns.Length == 0)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.EntityKeyCount, location, entitySymbol.Name));
            isMapped = false;
        }
        else if (keyColumns.Length > 1 && generatedKey is not null)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.CompositeKeyContainsGenerated, location, entitySymbol.Name, generatedKey.PropertyName));
            isMapped = false;
        }

        // at most one [InquirySoftDelete] column. Columns whose type was unsupported carry
        // SoftDeleteKind.None (already reported), so they are excluded from this count.
        if (softDeleteSecond is not null)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.MultipleSoftDeleteColumns, location, entitySymbol.Name, softDeleteSecond.PropertyName));
        }

        // at most one [InquiryCreatedAt] and one [InquiryModifiedAt] (INQ050). Columns whose
        // attribute was invalid carry cleared flags (already reported), so they don't count here.
        if (createdAtSecond is not null)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.DuplicateAuditTimestamp, location, entitySymbol.Name, createdAtSecond.PropertyName));
        }

        if (modifiedAtSecond is not null)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.DuplicateAuditTimestamp, location, entitySymbol.Name, modifiedAtSecond.PropertyName));
        }

        // at most one [InquiryCreatedBy] and one [InquiryModifiedBy] (INQ056).
        if (createdBySecond is not null)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.DuplicateAuditUser, location, entitySymbol.Name, createdBySecond.PropertyName));
        }

        if (modifiedBySecond is not null)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.DuplicateAuditUser, location, entitySymbol.Name, modifiedBySecond.PropertyName));
        }

        // at most one [InquiryConcurrencyToken] (INQ028), and it must not be the key (INQ029).
        if (concurrencySecond is not null)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.MultipleConcurrencyTokens, location, entitySymbol.Name, concurrencySecond.PropertyName));
        }

        if (keyConcurrencyTokens is not null)
        {
            foreach (var keyToken in keyConcurrencyTokens)
            {
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.ConcurrencyTokenIsKey, location, entitySymbol.Name, keyToken.PropertyName));
            }
        }

        var classMaterializerName = entitySymbol.Name + "InquiryEntityMaterializer";
        var structMaterializerName = entitySymbol.Name + "InquiryEntityStructMaterializer";
        var nameMappedMaterializerName = entitySymbol.Name + "InquiryEntityNameMappedMaterializer";

        return new EntityData(
            FullyQualifiedName: entitySymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            HintName: GeneratorHelpers.GetHintName(entitySymbol, "InquiryEntity"),
            Name: entitySymbol.Name,
            Namespace: entitySymbol.ContainingNamespace.IsGlobalNamespace ? null : entitySymbol.ContainingNamespace.ToDisplayString(),
            TableName: tableName,
            Schema: schema,
            Columns: new EquatableArray<ColumnData>(columns.ToImmutableArray()),
            Keys: new EquatableArray<ColumnData>(keyColumns),
            Relations: new EquatableArray<RelationData>(relations.ToImmutableArray()),
            ClassMaterializerName: classMaterializerName,
            StructMaterializerName: structMaterializerName,
            ClassMaterializerFullName: GeneratorHelpers.GetGeneratedTypeName(entitySymbol, classMaterializerName),
            StructMaterializerFullName: GeneratorHelpers.GetGeneratedTypeName(entitySymbol, structMaterializerName),
            IsMapped: isMapped,
            Diagnostics: new EquatableArray<DiagnosticData>(diagnostics.ToImmutable()))
        {
            NameMappedMaterializerName = nameMappedMaterializerName,
            NameMappedMaterializerFullName = GeneratorHelpers.GetGeneratedTypeName(entitySymbol, nameMappedMaterializerName),
            Location = LocationData.From(entitySymbol.Locations.FirstOrDefault()),
            Indexes = new EquatableArray<IndexData>(indexes.ToImmutableArray()),
            Checks = new EquatableArray<CheckConstraintData>(checks.ToImmutableArray()),
            SoftDeleteColumn = softDeleteFirst,
            ConcurrencyToken = concurrencyFirst,
            GenerateForeignKeys = generateForeignKeys,
            GenerateDdl = generateDdl,
            IsView = isView,
        };
    }

    public static EntityRegistration EmitMaterializer(SourceProductionContext context, EntityData entity, SqlBuilder sqlBuilder)
    {
        var entityType = entity.FullyQualifiedName;

        var source = new StringBuilder();
        source.AppendLine("// <auto-generated />");
        source.AppendLine("#nullable enable");
        GeneratorHelpers.AppendNamespaceStart(source, entity.Namespace);

        // Class materializer — registered as singleton in DI and used by ad-hoc IInquiry queries
        // that resolve the materializer at runtime. The pipeline binds it to each result set, which maps
        // the handwritten SQL's columns by name.
        MaterializerEmitter.EmitClassMaterializer(source, entity.ClassMaterializerName, entity.NameMappedMaterializerName, entityType);
        source.AppendLine();

        // Struct materializer — used by generated stores via the struct-constrained pipeline
        // overloads. The struct has no fields; generated stores pass `default(...)`. The JIT
        // produces a separate specialization per TMaterializer so the read-loop call to
        // Materialize is inlined instead of dispatched through the interface.
        source.AppendLine($"internal readonly struct {entity.StructMaterializerName} : global::Inquiry.Materialization.IInquiryEntityMaterializer<{entityType}>");
        source.AppendLine("{");
        source.AppendLine($"    public {entityType} Materialize(global::System.Data.Common.DbDataReader reader)");
        source.AppendLine("    {");
        MaterializerEmitter.EmitMaterializeBody(source, entity.Columns, entityType, sqlBuilder, indent: "        ");
        source.AppendLine("    }");
        source.AppendLine("}");
        source.AppendLine();

        // Name-mapped struct — used for handwritten SQL and stored-procedure rows, whose column order
        // the generator does not own.
        MaterializerEmitter.EmitNameMappedMaterializer(source, entity.NameMappedMaterializerName, entity.Columns, entityType, sqlBuilder);
        source.AppendLine();

        EmitColumnListConstants(source, entity, sqlBuilder);

        GeneratorHelpers.AppendNamespaceEnd(source, entity.Namespace);

        context.AddSource(entity.HintName, SourceText.From(source.ToString(), Encoding.UTF8));
        return new EntityRegistration(entityType, entity.ClassMaterializerFullName);
    }

    private static void EmitColumnListConstants(StringBuilder source, EntityData entity, SqlBuilder sqlBuilder)
    {
        var columns = entity.Columns.AsImmutableArray();
        var columnList = string.Join(", ", columns.Select(c => sqlBuilder.QuoteIdentifier(c.ColumnName)));

        source.AppendLine($"public static partial class {entity.Name}InquirySql");
        source.AppendLine("{");
        source.AppendLine($"    public const string ColumnList = \"{GeneratorHelpers.Escape(columnList)}\";");

        if (!entity.IsView)
        {
            var insertColumnList = string.Join(", ", columns
                .Where(c => !c.IsGenerated && !c.UseDatabaseDefault && !c.IsDatabaseGeneratedToken && string.IsNullOrEmpty(c.ComputedExpression))
                .Select(c => sqlBuilder.QuoteIdentifier(c.ColumnName)));
            source.AppendLine($"    public const string InsertColumnList = \"{GeneratorHelpers.Escape(insertColumnList)}\";");
        }

        source.AppendLine("}");
    }

    /// <summary>
    /// Reports INQ002 for every column name claimed by more than one property and drops all but the
    /// first claimant.
    /// </summary>
    /// <remarks>
    /// The drop is deliberately independent of the diagnostic: a consumer can downgrade or suppress
    /// INQ002 in .editorconfig, and keeping both properties would then emit an INSERT/SELECT list that
    /// repeats the identifier — SQL the provider rejects at runtime.
    /// </remarks>
    private static void RemoveDuplicateColumns(
        List<ColumnData> columns,
        string entityName,
        Location? location,
        ImmutableArray<DiagnosticData>.Builder diagnostics)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < columns.Count)
        {
            if (seen.Add(columns[i].ColumnName))
            {
                i++;
                continue;
            }

            diagnostics.Add(DiagnosticData.Create(
                InquiryDiagnosticDescriptors.DuplicateColumn, location, entityName, columns[i].ColumnName));
            columns.RemoveAt(i);
        }
    }

    /// <summary>
    /// Gives each ContextKey filter a bind name no mapped property or earlier filter uses (#288).
    /// The name lives on the column because projection SQL sees only some columns, but must render
    /// the same name the binder binds.
    /// </summary>
    private static void AllocateGlobalFilterParameterNames(List<ColumnData> columns)
    {
        var allocated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < columns.Count; i++)
        {
            if (!columns[i].IsGlobalFilter || columns[i].GlobalFilterContextKey is null)
            {
                continue;
            }

            var name = SqlBuildContext.GlobalFilterParameterName(columns, columns[i], allocated);
            allocated.Add(name);
            columns[i] = columns[i] with { GlobalFilterParameterName = name };
        }
    }

    private static List<ColumnData> DiscoverColumns(
        INamedTypeSymbol entitySymbol,
        Compilation compilation,
        ImmutableArray<DiagnosticData>.Builder diagnostics)
    {
        var columns = new List<ColumnData>();

        foreach (var property in GeneratorHelpers.GetMappableProperties(entitySymbol))
        {
            var keyAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryKeyAttribute");
            // [InquiryConcurrencyToken] derives InquiryColumnAttribute, so it is discovered as a
            // column (like [InquiryKey]). Probed after the key but before the plain column probe.
            var concurrencyTokenAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryConcurrencyTokenAttribute");
            // [InquiryCreatedAt]/[InquiryModifiedAt]/[InquiryCreatedBy]/[InquiryModifiedBy] derive
            // InquiryColumnAttribute, so they are discovered as columns (like [InquiryKey]).
            var createdAtAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryCreatedAtAttribute");
            var modifiedAtAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryModifiedAtAttribute");
            var createdByAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryCreatedByAttribute");
            var modifiedByAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryModifiedByAttribute");
            var columnAttribute = keyAttribute ?? concurrencyTokenAttribute ?? createdAtAttribute ?? modifiedAtAttribute
                ?? createdByAttribute ?? modifiedByAttribute
                ?? GeneratorHelpers.GetEntityAttribute(property, "InquiryColumnAttribute");
            var foreignKeyAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryForeignKeyAttribute");
            if (columnAttribute is null && foreignKeyAttribute is null)
            {
                continue;
            }

            var columnName = ResolveColumnName(columnAttribute, foreignKeyAttribute, property.Name);
            var typeData = TypeData.Create(property.Type, property.NullableAnnotation);
            var isGenerated = keyAttribute is not null && GeneratorHelpers.GetNamedBool(keyAttribute, "IsGenerated");
            var isSequentialGuid = keyAttribute is not null && GeneratorHelpers.GetNamedBool(keyAttribute, "SequentialGuid");
            var useDatabaseDefault =
                columnAttribute is not null && GeneratorHelpers.GetNamedBool(columnAttribute, "UseDatabaseDefault") ||
                foreignKeyAttribute is not null && GeneratorHelpers.GetNamedBool(foreignKeyAttribute, "UseDatabaseDefault");

            // SequentialGuid assigns a dialect-aware sequential GUID into the property on insert/upsert,
            // so the key must be a plain client-supplied Guid (INQ047 otherwise; flag cleared so
            // emission never produces an invalid assignment).
            if (isSequentialGuid && (!typeData.IsGuid || isGenerated || useDatabaseDefault))
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.SequentialGuidKeyInvalid,
                    property.Locations.FirstOrDefault(),
                    entitySymbol.Name,
                    property.Name));
                isSequentialGuid = false;
            }

            var softDelete = SoftDeleteKind.None;
            if (GeneratorHelpers.GetEntityAttribute(property, "InquirySoftDeleteAttribute") is not null)
            {
                softDelete = InferSoftDeleteKind(typeData);
                if (softDelete == SoftDeleteKind.None)
                {
                    diagnostics.Add(DiagnosticData.Create(
                        InquiryDiagnosticDescriptors.SoftDeleteUnsupportedType,
                        property.Locations.FirstOrDefault(),
                        entitySymbol.Name,
                        property.Name));
                }
            }

            var isConcurrencyToken = concurrencyTokenAttribute is not null;
            var isDatabaseGeneratedToken = isConcurrencyToken &&
                GeneratorHelpers.GetNamedBool(concurrencyTokenAttribute!, "DatabaseGenerated");

            // [InquiryGlobalFilter]: a non-nullable bool column whose value every SELECT filters on. It
            // cannot double as the key, a generated/db-default column, the soft-delete indicator, or a
            // concurrency token — those own the column's value (INQ059, flag cleared so emission stays valid).
            var isGlobalFilter = false;
            var globalFilterKeepWhenTrue = true;
            string? globalFilterName = null;
            string? globalFilterContextKey = null;
            var globalFilterAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryGlobalFilterAttribute");
            // EnforceOnWrites is read once for both modes and applies only when the filter itself
            // survives validation below (isGlobalFilter). It carries no validation of its own: every
            // shape a filter can legally take also composes onto a key-based write.
            var globalFilterEnforceOnWrites = globalFilterAttribute is not null &&
                GeneratorHelpers.GetNamedBool(globalFilterAttribute, "EnforceOnWrites");
            var globalFilterContextKeyRaw = globalFilterAttribute is not null
                ? GeneratorHelpers.GetNamedString(globalFilterAttribute, "ContextKey")
                : null;
            if (globalFilterAttribute is not null && globalFilterContextKeyRaw is not null)
            {
                // Runtime-parameterized mode (ContextKey): the predicate compares the column to an
                // ambient value bound at execute time, so the column is any non-nullable mapped
                // scalar — INCLUDING a key component (a tenant id in a composite key is the point) —
                // but the constant-mode KeepWhen is meaningless here and the roles other machinery
                // owns stay invalid.
                string? contextKeyError = null;
                if (string.IsNullOrWhiteSpace(globalFilterContextKeyRaw))
                {
                    contextKeyError = "the ContextKey is empty or whitespace — give it the ambient key the value is stored under (e.g. \"TenantId\")";
                }
                else if (globalFilterAttribute.NamedArguments.Any(static a => a.Key == "KeepWhen"))
                {
                    contextKeyError = "KeepWhen and ContextKey conflict — a runtime-parameterized filter compares to the ambient value, not a constant bool; remove one of the two";
                }
                else if (typeData.IsNullable)
                {
                    contextKeyError = "the column type is nullable — a parameterized filter needs a non-nullable scalar so a missing ambient value fails loudly instead of matching NULL";
                }
                else if (isGenerated || useDatabaseDefault || isConcurrencyToken || softDelete != SoftDeleteKind.None)
                {
                    contextKeyError = "the column's role is owned by other machinery (generated/database-default value, concurrency token, or soft-delete indicator)";
                }

                if (contextKeyError is not null)
                {
                    diagnostics.Add(DiagnosticData.Create(
                        InquiryDiagnosticDescriptors.GlobalFilterContextKeyInvalid,
                        property.Locations.FirstOrDefault(),
                        entitySymbol.Name,
                        property.Name,
                        contextKeyError));
                    // Structural fail-closed, mirroring the INQ092 duplicate-name treatment: INQ093
                    // is suppressible, and a suppressed error must not silently strip the tenant
                    // predicate from every read (isGlobalFilter = false would). The filter stays
                    // parameterized-active — a blank key falls back to the property name so the
                    // binder still emits and a missing ambient value still throws — so a suppressed
                    // diagnostic yields filtered-or-failing reads, never unfiltered ones.
                    isGlobalFilter = true;
                    globalFilterContextKey = string.IsNullOrWhiteSpace(globalFilterContextKeyRaw)
                        ? property.Name
                        : globalFilterContextKeyRaw;
                }
                else
                {
                    isGlobalFilter = true;
                    globalFilterContextKey = globalFilterContextKeyRaw;
                    var name = GeneratorHelpers.GetNamedString(globalFilterAttribute, "Name");
                    if (name is not null && string.IsNullOrWhiteSpace(name))
                    {
                        diagnostics.Add(DiagnosticData.Create(
                            InquiryDiagnosticDescriptors.GlobalFilterNameInvalid,
                            property.Locations.FirstOrDefault(),
                            entitySymbol.Name,
                            property.Name,
                            "the name is empty or whitespace — give the filter a non-blank name, or omit Name to keep it unnamed and non-bypassable"));
                    }
                    else
                    {
                        globalFilterName = name;
                    }
                }
            }
            else if (globalFilterAttribute is not null)
            {
                var isBool = !typeData.IsNullable && typeData.SpecialType == SpecialType.System_Boolean;
                if (!isBool || keyAttribute is not null || isGenerated || useDatabaseDefault ||
                    isConcurrencyToken || softDelete != SoftDeleteKind.None)
                {
                    diagnostics.Add(DiagnosticData.Create(
                        InquiryDiagnosticDescriptors.GlobalFilterInvalid,
                        property.Locations.FirstOrDefault(),
                        entitySymbol.Name,
                        property.Name));

                    // An invalid constant-mode filter normally clears the flag so emission stays valid
                    // (the column may not even be a bool). But when the author asked for WRITE
                    // enforcement they declared a boundary, and INQ059 is suppressible: dropping the
                    // flag would silently produce unenforced writes AND silence the INQ095 upsert
                    // guard — the author gets neither the error nor the protection. So an enforcing
                    // filter stays active, mirroring the ContextKey branch above. A predicate the
                    // column cannot satisfy fails loudly at execute time; a missing boundary does not.
                    if (globalFilterEnforceOnWrites)
                    {
                        isGlobalFilter = true;
                        globalFilterKeepWhenTrue = GeneratorHelpers.GetNamedBool(globalFilterAttribute, "KeepWhen", defaultValue: true);
                    }
                }
                else
                {
                    isGlobalFilter = true;
                    globalFilterKeepWhenTrue = GeneratorHelpers.GetNamedBool(globalFilterAttribute, "KeepWhen", defaultValue: true);
                    // Name is optional (null = deliberately unnamed and non-bypassable), but a name
                    // that was WRITTEN and can never match — blank/whitespace — is an error, not a
                    // silent downgrade to unnamed: the author expressed bypassability and got none.
                    var name = GeneratorHelpers.GetNamedString(globalFilterAttribute, "Name");
                    if (name is not null && string.IsNullOrWhiteSpace(name))
                    {
                        diagnostics.Add(DiagnosticData.Create(
                            InquiryDiagnosticDescriptors.GlobalFilterNameInvalid,
                            property.Locations.FirstOrDefault(),
                            entitySymbol.Name,
                            property.Name,
                            "the name is empty or whitespace — give the filter a non-blank name, or omit Name to keep it unnamed and non-bypassable"));
                    }
                    else
                    {
                        globalFilterName = name;
                    }
                }
            }

            // Auditing timestamps: a writable DateTime/DateTimeOffset column that no other
            // machinery owns (INQ049 otherwise; flags cleared so emission stays valid).
            var isCreatedAt = createdAtAttribute is not null;
            var isModifiedAt = modifiedAtAttribute is not null;
            if (isCreatedAt || isModifiedAt)
            {
                var isTimestampType = typeData.SpecialType == SpecialType.System_DateTime ||
                    typeData.NonNullableDisplayName == "global::System.DateTimeOffset";
                if (!isTimestampType || (isCreatedAt && isModifiedAt) || keyAttribute is not null ||
                    isGenerated || useDatabaseDefault || isConcurrencyToken ||
                    GeneratorHelpers.GetEntityAttribute(property, "InquirySoftDeleteAttribute") is not null)
                {
                    diagnostics.Add(DiagnosticData.Create(
                        InquiryDiagnosticDescriptors.AuditTimestampInvalid,
                        property.Locations.FirstOrDefault(),
                        entitySymbol.Name,
                        property.Name));
                    isCreatedAt = false;
                    isModifiedAt = false;
                }
            }

            // Auditing user columns: a writable string column no other machinery owns (INQ055
            // otherwise; flags cleared so emission stays valid).
            var isCreatedBy = createdByAttribute is not null;
            var isModifiedBy = modifiedByAttribute is not null;
            if ((isCreatedBy || isModifiedBy)
                && (typeData.SpecialType != SpecialType.System_String || (isCreatedBy && isModifiedBy) ||
                    keyAttribute is not null || isGenerated || useDatabaseDefault || isConcurrencyToken ||
                    GeneratorHelpers.GetEntityAttribute(property, "InquirySoftDeleteAttribute") is not null))
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.AuditUserInvalid,
                    property.Locations.FirstOrDefault(),
                    entitySymbol.Name,
                    property.Name));
                isCreatedBy = false;
                isModifiedBy = false;
            }

            // [InquiryEnumAsString] stores an enum column as its member name. Only valid on an
            // enum (or nullable enum) property; otherwise report INQ036 and leave the flag clear.
            var enumAsString = false;
            if (GeneratorHelpers.GetEntityAttribute(property, "InquiryEnumAsStringAttribute") is not null)
            {
                if (typeData.IsEnum)
                {
                    enumAsString = true;
                }
                else
                {
                    diagnostics.Add(DiagnosticData.Create(
                        InquiryDiagnosticDescriptors.EnumAsStringNonEnum,
                        property.Locations.FirstOrDefault(),
                        entitySymbol.Name,
                        property.Name));
                }
            }

            // DDL metadata. Named args (Length/SqlType/Precision/Scale/DefaultExpression/index flags)
            // live on InquiryColumnAttribute, which InquiryForeignKeyAttribute also inherits. When a
            // property is mapped solely by [InquiryForeignKey] (no separate [InquiryColumn]/[InquiryKey]),
            // read those named args off the FK attribute so e.g. Length is honored on the FK column.
            // ResolveColumnName still uses columnAttribute alone — the FK attribute's constructor args
            // are (table, column), not a column name. Converter is a named arg, so it is read here too.
            var metadataAttribute = columnAttribute ?? foreignKeyAttribute;
            var isKey = keyAttribute is not null;
            var sqlType = metadataAttribute is not null ? GeneratorHelpers.GetNamedString(metadataAttribute, "SqlType") : null;
            var lengthSpecified = HasNamedArgument(metadataAttribute, "Length");
            var precisionSpecified = HasNamedArgument(metadataAttribute, "Precision");
            var scaleSpecified = HasNamedArgument(metadataAttribute, "Scale");
            var isUnicodeSpecified = HasNamedArgument(metadataAttribute, "IsUnicode");
            var length = (metadataAttribute is not null ? GeneratorHelpers.GetNamedInt(metadataAttribute, "Length") : null) ?? 0;
            var precision = (metadataAttribute is not null ? GeneratorHelpers.GetNamedInt(metadataAttribute, "Precision") : null) ?? 0;
            var scale = (metadataAttribute is not null ? GeneratorHelpers.GetNamedInt(metadataAttribute, "Scale") : null) ?? 0;
            var defaultExpression = metadataAttribute is not null ? GeneratorHelpers.GetNamedString(metadataAttribute, "DefaultExpression") : null;

            // INQ065: Length/Precision/Scale are read above as raw ints with no range check. A negative
            // value, a Precision past the portable SQL maximum of 38 (also the byte ceiling for #56's Size
            // emission), or a Scale exceeding its Precision produces invalid DDL or a broken binder. Flag the
            // first offending value at the property. Unset metadata (all 0) is left alone.
            string? rangeError = null;
            if (length < 0)
            {
                rangeError = "Length (" + length + ") cannot be negative";
            }
            else if (precision < 0)
            {
                rangeError = "Precision (" + precision + ") cannot be negative";
            }
            else if (scale < 0)
            {
                rangeError = "Scale (" + scale + ") cannot be negative";
            }
            else if (precision > 38)
            {
                rangeError = "Precision (" + precision + ") exceeds the maximum of 38 (use SqlType for a wider decimal)";
            }
            else if (scale > precision && typeData.SpecialType != SpecialType.System_DateTime &&
                typeData.NonNullableDisplayName != "global::System.DateTimeOffset" && !typeData.IsTimeOnly)
            {
                rangeError = "Scale (" + scale + ") cannot exceed Precision (" + precision + ")";
            }

            if (rangeError is not null)
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ColumnMetadataOutOfRange,
                    property.Locations.FirstOrDefault(),
                    entitySymbol.Name,
                    columnName,
                    rangeError));
            }

            // A server-computed column is calculated by the database; it cannot also be a key,
            // database-generated/defaulted, an auditing column, soft-delete, or a concurrency token
            // (INQ057, expression cleared so emission stays valid).
            var computedExpression = metadataAttribute is not null ? GeneratorHelpers.GetNamedString(metadataAttribute, "Computed") : null;
            var computedExpressionLocation = GetNamedArgumentLocation(metadataAttribute, "Computed");
            var computedOverrides = property.GetAttributes()
                .Where(static attribute => attribute.AttributeClass?.ToDisplayString() == "Inquiry.Entities.InquiryComputedExpressionAttribute")
                .Select(static attribute => new ComputedExpressionOverrideData(
                    attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? string.Empty : string.Empty,
                    attribute.ConstructorArguments.Length > 1 ? attribute.ConstructorArguments[1].Value as string ?? string.Empty : string.Empty,
                    GetConstructorArgumentLocation(attribute, "providerId", 0),
                    GetConstructorArgumentLocation(attribute, "expression", 1)))
                .ToImmutableArray();
            var hasComputedMetadata = !string.IsNullOrEmpty(computedExpression);
            if (!string.IsNullOrEmpty(computedExpression) &&
                (keyAttribute is not null || isGenerated || useDatabaseDefault || isConcurrencyToken ||
                 isCreatedAt || isModifiedAt || isCreatedBy || isModifiedBy || softDelete != SoftDeleteKind.None ||
                 !string.IsNullOrEmpty(defaultExpression)))
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ComputedColumnInvalid,
                    property.Locations.FirstOrDefault(),
                    entitySymbol.Name,
                    columnName));
                computedExpression = null;
            }

            var (foreignKeySchema, foreignKeyTable, foreignKeyColumn) = ReadForeignKeyReference(
                foreignKeyAttribute, diagnostics, property.Locations.FirstOrDefault());

            // a value converter (explicit Converter=typeof(X), or [InquiryJson] → built-in JSON
            // converter) maps a non-primitive property to/from a provider primitive.
            var converter = ResolveConverter(property, metadataAttribute, typeData, entitySymbol, compilation, diagnostics);

            if (isDatabaseGeneratedToken &&
                (!typeData.IsByteArray || typeData.IsNullable || keyAttribute is not null || isGenerated || useDatabaseDefault ||
                 !string.IsNullOrEmpty(sqlType) || length != 0 || precision != 0 || scale != 0 ||
                 !string.IsNullOrEmpty(defaultExpression) || hasComputedMetadata || converter is not null))
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.DatabaseGeneratedConcurrencyTokenInvalid,
                    property.Locations.FirstOrDefault(),
                    entitySymbol.Name,
                    property.Name,
                    "Use a non-nullable byte[] and remove conflicting column metadata."));
                isDatabaseGeneratedToken = false;
                isConcurrencyToken = false;
            }

            var rotateConcurrencyToken = concurrencyTokenAttribute is not null &&
                GeneratorHelpers.GetNamedBool(concurrencyTokenAttribute, "RotateOnUpdate");
            var numericToken = typeData.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
                or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64;
            if (concurrencyTokenAttribute is not null && (rotateConcurrencyToken || !GeneratorHelpers.GetNamedBool(concurrencyTokenAttribute, "DatabaseGenerated")) &&
                (GeneratorHelpers.GetNamedBool(concurrencyTokenAttribute, "DatabaseGenerated") || typeData.IsNullable || converter is not null || isGenerated ||
                 (rotateConcurrencyToken && useDatabaseDefault) || hasComputedMetadata ||
                 (rotateConcurrencyToken && !IsRotationSqlTypeCompatible(sqlType, typeData.IsGuid)) ||
                 (rotateConcurrencyToken
                     ? !(typeData.IsGuid || typeData.SpecialType == SpecialType.System_String) || (!typeData.IsGuid && length > 0 && length < 36)
                     : !numericToken)))
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ManagedConcurrencyTokenInvalid,
                    property.Locations.FirstOrDefault(), entitySymbol.Name, property.Name));
                isConcurrencyToken = false;
                rotateConcurrencyToken = false;
                isDatabaseGeneratedToken = false;
            }

            var preventReassignment = globalFilterAttribute is not null &&
                GeneratorHelpers.GetNamedBool(globalFilterAttribute, "PreventReassignment");
            if (preventReassignment && (!isGlobalFilter || !globalFilterEnforceOnWrites))
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.FilterColumnProtectionInvalid,
                    property.Locations.FirstOrDefault(), entitySymbol.Name, property.Name));
                preventReassignment = false;
            }

            // A converter column's DDL type reflects the PROVIDER primitive it stores, not the model type.
            DbTypeClass typeClass;
            if (converter is not null)
            {
                typeClass = converter.ProviderType is not null ? MapTypeClass(converter.ProviderType) : MapSpecialType(converter.ProviderSpecialType);
            }
            else
            {
                typeClass = enumAsString ? DbTypeClass.String : MapTypeClass(typeData);
            }

            string providerClrTypeName;
            if (converter is not null)
            {
                providerClrTypeName = converter.ProviderType?.NonNullableDisplayName ?? converter.ProviderTypeDisplay;
            }
            else if (enumAsString)
            {
                providerClrTypeName = "global::System.String";
            }
            else
            {
                providerClrTypeName = typeData.IsEnum ? SpecialTypeDisplayName(typeData.EnumUnderlyingSpecialType) : typeData.NonNullableDisplayName;
            }

            columns.Add(new ColumnData
            {
                Location = LocationData.From(property.Locations.FirstOrDefault()),
                PropertyName = property.Name,
                ColumnName = columnName,
                Type = typeData,
                IsKey = isKey,
                IsGenerated = isGenerated,
                IsRequiredMember = property.IsRequired,
                IsSequentialGuid = isSequentialGuid,
                UseDatabaseDefault = useDatabaseDefault,
                SoftDelete = softDelete,
                IsGlobalFilter = isGlobalFilter,
                GlobalFilterKeepWhenTrue = globalFilterKeepWhenTrue,
                GlobalFilterName = globalFilterName,
                GlobalFilterContextKey = globalFilterContextKey,
                GlobalFilterEnforceOnWrites = isGlobalFilter && globalFilterEnforceOnWrites,
                PreventReassignment = preventReassignment,
                IsConcurrencyToken = isConcurrencyToken,
                RotateConcurrencyToken = rotateConcurrencyToken,
                IsDatabaseGeneratedToken = isDatabaseGeneratedToken,
                IsCreatedAt = isCreatedAt,
                IsModifiedAt = isModifiedAt,
                IsCreatedBy = isCreatedBy,
                IsModifiedBy = isModifiedBy,
                EnumAsString = enumAsString,
                TypeClass = typeClass,
                IsNullable = !isKey && typeData.IsNullable,
                SqlType = sqlType,
                SqlTypeLocation = GetNamedArgumentLocation(metadataAttribute, "SqlType"),
                ProviderClrTypeName = providerClrTypeName,
                ProviderValueIsNullable = converter?.ProviderType?.IsNullable == true,
                Length = length,
                IsLengthSpecified = lengthSpecified,
                LengthLocation = GetNamedArgumentLocation(metadataAttribute, "Length"),
                Precision = precision,
                IsPrecisionSpecified = precisionSpecified,
                PrecisionLocation = GetNamedArgumentLocation(metadataAttribute, "Precision"),
                Scale = scale,
                IsScaleSpecified = scaleSpecified,
                ScaleLocation = GetNamedArgumentLocation(metadataAttribute, "Scale"),
                DefaultExpression = defaultExpression,
                DefaultExpressionLocation = GetNamedArgumentLocation(metadataAttribute, "DefaultExpression"),
                UseDatabaseDefaultLocation = GetNamedArgumentLocation(metadataAttribute, "UseDatabaseDefault"),
                ComputedExpression = computedExpression,
                ComputedExpressionLocation = computedExpressionLocation,
                ComputedExpressionOverrides = new EquatableArray<ComputedExpressionOverrideData>(computedOverrides),
                ForeignKeyTable = foreignKeyTable,
                ForeignKeySchema = foreignKeySchema,
                ForeignKeyColumn = foreignKeyColumn,
                ForeignKeyConstraintName = foreignKeyAttribute is null ? null : GeneratorHelpers.GetNamedString(foreignKeyAttribute, "ConstraintName"),
                ForeignKeyOnDelete = foreignKeyAttribute is null ? 0 : GetNamedEnumValue(foreignKeyAttribute, "OnDelete"),
                ForeignKeyOnUpdate = foreignKeyAttribute is null ? 0 : GetNamedEnumValue(foreignKeyAttribute, "OnUpdate"),
                IsIndexed = metadataAttribute is not null && GeneratorHelpers.GetNamedBool(metadataAttribute, "IsIndexed"),
                IsUnicode = metadataAttribute is null || GeneratorHelpers.GetNamedBool(metadataAttribute, "IsUnicode", true),
                IsUnicodeSpecified = isUnicodeSpecified,
                IsUnicodeLocation = GetNamedArgumentLocation(metadataAttribute, "IsUnicode"),
                IsUnique = metadataAttribute is not null && GeneratorHelpers.GetNamedBool(metadataAttribute, "IsUnique"),
                IndexName = metadataAttribute is not null ? GeneratorHelpers.GetNamedString(metadataAttribute, "IndexName") : null,
                Converter = converter,
                DateTimeKind = ResolveDateTimeKind(property, typeData, enumAsString, converter, entitySymbol, diagnostics),
            });

            if (property.SetMethod is null || property.SetMethod.DeclaredAccessibility == Accessibility.Private)
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.PropertyMustHavePublicSetter,
                    property.Locations.FirstOrDefault(),
                    entitySymbol.Name,
                    property.Name));
            }
        }

        // A duplicated filter Name would make one [InquiryIgnoreFilter] silently drop MULTIPLE
        // predicates — reject at the declaration site (INQ092) rather than let the bypass become an
        // ambiguous multi-term removal. Ordinal, like the name matching itself.
        var seenFilterNames = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? duplicatedFilterNames = null;
        foreach (var column in columns)
        {
            if (!column.IsGlobalFilter || column.GlobalFilterName is null || seenFilterNames.Add(column.GlobalFilterName))
            {
                continue;
            }

            (duplicatedFilterNames ??= new HashSet<string>(StringComparer.Ordinal)).Add(column.GlobalFilterName);
            diagnostics.Add(DiagnosticData.Create(
                InquiryDiagnosticDescriptors.GlobalFilterNameInvalid,
                entitySymbol.Locations.FirstOrDefault(),
                entitySymbol.Name,
                column.PropertyName,
                $"the name \"{column.GlobalFilterName}\" is already used by another [InquiryGlobalFilter] on this entity — filter names must be unique so a bypass removes exactly one predicate"));
        }

        // Structural enforcement, not just the diagnostic: INQ092 is suppressible (.editorconfig /
        // NoWarn), and a suppressed duplicate must not leave two same-named bypassable filters — one
        // [InquiryIgnoreFilter] would drop BOTH predicates. Clearing the name on every colliding
        // column makes them unnamed (never bypassable): the filters stay composed, and a method that
        // names the duplicated filter now fails INQ091's unknown-name check, which is enforced by
        // dropping the method (CS8795) rather than by a suppressible diagnostic alone.
        if (duplicatedFilterNames is not null)
        {
            for (var i = 0; i < columns.Count; i++)
            {
                if (columns[i].GlobalFilterName is { } filterName && duplicatedFilterNames.Contains(filterName))
                {
                    columns[i] = columns[i] with { GlobalFilterName = null };
                }
            }
        }

        return columns;
    }

    private static LocationData? GetNamedArgumentLocation(AttributeData? attribute, string name)
    {
        if (attribute?.ApplicationSyntaxReference?.GetSyntax() is not AttributeSyntax syntax)
        {
            return null;
        }

        var argument = syntax.ArgumentList?.Arguments.FirstOrDefault(value => value.NameEquals?.Name.Identifier.ValueText == name);
        return LocationData.From(argument?.Expression.GetLocation());
    }

    private static LocationData? GetConstructorArgumentLocation(AttributeData attribute, string parameterName, int ordinal)
    {
        if (attribute.ApplicationSyntaxReference?.GetSyntax() is not AttributeSyntax syntax || syntax.ArgumentList is null)
        {
            return null;
        }

        var named = syntax.ArgumentList.Arguments.FirstOrDefault(argument =>
            argument.NameColon?.Name.Identifier.ValueText == parameterName);
        if (named is not null)
        {
            return LocationData.From(named.Expression.GetLocation());
        }

        if (ordinal < 0 || ordinal >= syntax.ArgumentList.Arguments.Count)
        {
            return null;
        }

        var positional = syntax.ArgumentList.Arguments[ordinal];
        return positional.NameColon is null && positional.NameEquals is null
            ? LocationData.From(positional.Expression.GetLocation())
            : null;
    }

    private static int GetNamedEnumValue(AttributeData attribute, string name)
    {
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == name && argument.Value.Value is int value)
            {
                return value;
            }
        }
        return 0;
    }

    private static ImmutableArray<IndexData>.Builder DiscoverIndexes(
        INamedTypeSymbol entity,
        IReadOnlyList<ColumnData> columns,
        ImmutableArray<DiagnosticData>.Builder diagnostics)
    {
        var result = ImmutableArray.CreateBuilder<IndexData>();
        var byProperty = columns.ToDictionary(static c => c.PropertyName, StringComparer.Ordinal);
        var ordinal = 0;
        foreach (var attribute in entity.GetAttributes().Where(static a => a.AttributeClass?.ToDisplayString() == "Inquiry.Entities.InquiryIndexAttribute"))
        {
            var attributeLocation = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation();
            var logicalKeys = ReadStringArray(attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0] : default).ToImmutableArray();
            var includeArg = attribute.NamedArguments.FirstOrDefault(static p => p.Key == "Include").Value;
            var logicalIncludes = ReadStringArray(includeArg).ToImmutableArray();

            // An unresolved key or Include used to collapse to "" and reach the DDL as a blank
            // identifier. Report it and drop the whole index (fail-closed): a partially resolved index
            // covers different columns than the author asked for, which is worse than no index.
            var unresolved = logicalKeys.Concat(logicalIncludes)
                .Where(p => !byProperty.ContainsKey(p))
                .ToImmutableArray();
            if (unresolved.Length > 0)
            {
                foreach (var name in unresolved)
                {
                    diagnostics.Add(DiagnosticData.Create(
                        InquiryDiagnosticDescriptors.IndexPropertyNotMapped, attributeLocation, entity.Name, name));
                }
                continue;
            }

            var keys = logicalKeys.Select(p => byProperty[p].ColumnName).ToImmutableArray();
            var includes = logicalIncludes.Select(p => byProperty[p].ColumnName).ToImmutableArray();
            result.Add(new IndexData(null, string.Empty, new EquatableArray<string>(keys), new EquatableArray<string>(includes),
                GeneratorHelpers.GetNamedBool(attribute, "IsUnique"), GeneratorHelpers.GetNamedString(attribute, "Name"),
                LocationData.From(attributeLocation))
            {
                LogicalKeyProperties = new EquatableArray<string>(logicalKeys),
                LogicalIncludeProperties = new EquatableArray<string>(logicalIncludes),
                Origin = IndexOrigin.TableAttribute,
                Ordinal = ordinal++,
            });
        }
        return result;
    }

    private static ImmutableArray<CheckConstraintData>.Builder DiscoverChecks(INamedTypeSymbol entity)
    {
        var result = ImmutableArray.CreateBuilder<CheckConstraintData>();
        var ordinal = 0;
        foreach (var attribute in entity.GetAttributes().Where(static a => a.AttributeClass?.ToDisplayString() == "Inquiry.Entities.InquiryCheckAttribute"))
        {
            var expression = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? string.Empty : string.Empty;
            result.Add(new CheckConstraintData(null, string.Empty, expression, GeneratorHelpers.GetNamedString(attribute, "Name"),
                LocationData.From(attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()))
            { Ordinal = ordinal++ });
        }
        return result;
    }

    private static IEnumerable<string> ReadStringArray(TypedConstant constant)
        => constant.Kind == TypedConstantKind.Array
            ? constant.Values.Select(static value => value.Value as string ?? string.Empty)
            : Enumerable.Empty<string>();

    /// <summary>
    /// Collapses a CLR type into the dialect-neutral <see cref="DbTypeClass"/> the DDL builder maps
    /// to a physical type. Enums collapse to their underlying integer class so DDL never special-cases them.
    /// </summary>
    internal static DbTypeClass MapTypeClass(TypeData type)
    {
        if (type.IsByteArray)
        {
            return DbTypeClass.ByteArray;
        }

        if (type.IsGuid)
        {
            return DbTypeClass.Guid;
        }

        if (type.IsDateOnly)
        {
            return DbTypeClass.DateOnly;
        }

        if (type.IsTimeOnly)
        {
            return DbTypeClass.TimeOnly;
        }

        if (type.NonNullableDisplayName == "global::System.DateTimeOffset")
        {
            return DbTypeClass.DateTimeOffset;
        }

        return MapSpecialType(type.IsEnum ? type.EnumUnderlyingSpecialType : type.SpecialType);
    }

    /// <summary>Maps a <see cref="SpecialType"/> to its <see cref="DbTypeClass"/> (text fallback for string/char/other).</summary>
    private static DbTypeClass MapSpecialType(SpecialType special) => special switch
    {
        SpecialType.System_Boolean => DbTypeClass.Boolean,
        SpecialType.System_Byte or SpecialType.System_SByte => DbTypeClass.Byte,
        SpecialType.System_Int16 or SpecialType.System_UInt16 => DbTypeClass.Int16,
        SpecialType.System_Int32 or SpecialType.System_UInt32 => DbTypeClass.Int32,
        SpecialType.System_Int64 or SpecialType.System_UInt64 => DbTypeClass.Int64,
        SpecialType.System_Single => DbTypeClass.Single,
        SpecialType.System_Double => DbTypeClass.Double,
        SpecialType.System_Decimal => DbTypeClass.Decimal,
        SpecialType.System_DateTime => DbTypeClass.DateTime,
        // String, Char, and anything else fall back to a text column.
        _ => DbTypeClass.String,
    };

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S6444:Not specifying a timeout for regular expressions is security-sensitive", Justification = "Anchored pattern on compile-time metadata; a timeout would fail the generator instead of reporting a diagnostic.")]
    private static bool IsRotationSqlTypeCompatible(string? sqlType, bool isGuid)
    {
        if (string.IsNullOrWhiteSpace(sqlType))
        {
            return true;
        }

        if (isGuid)
        {
            return false;
        }

        var type = sqlType!.Trim().ToUpperInvariant();
        if (type is "TEXT" or "NTEXT" or "CLOB" or "NCLOB" or "LONGTEXT" or "MEDIUMTEXT" or "TINYTEXT")
        {
            return true;
        }

        var match = global::System.Text.RegularExpressions.Regex.Match(type,
            @"^(?:N?VARCHAR2?|N?CHAR)\s*\(\s*(MAX|[0-9]+)(?:\s+(?:CHAR|BYTE))?\s*\)$");
        return match.Success && (match.Groups[1].Value == "MAX" ||
            int.TryParse(match.Groups[1].Value, out var size) && size >= 36);
    }

    private static bool HasNamedArgument(AttributeData? attribute, string name)
        => attribute?.NamedArguments.Any(pair => pair.Key == name) == true;

    internal static string SpecialTypeDisplayName(SpecialType type) => type switch
    {
        SpecialType.System_SByte => "global::System.SByte",
        SpecialType.System_Byte => "global::System.Byte",
        SpecialType.System_Int16 => "global::System.Int16",
        SpecialType.System_UInt16 => "global::System.UInt16",
        SpecialType.System_Int32 => "global::System.Int32",
        SpecialType.System_UInt32 => "global::System.UInt32",
        SpecialType.System_Int64 => "global::System.Int64",
        SpecialType.System_UInt64 => "global::System.UInt64",
        _ => "global::System.Int32",
    };

    /// <summary>
    /// Resolves the value converter for a column — an explicit <c>Converter = typeof(X)</c> (its
    /// <c>IInquiryValueConverter&lt;,&gt;</c> provider type drives the read/write primitive), or
    /// <c>[InquiryJson]</c> (the built-in <c>InquiryJsonConverter&lt;T&gt;</c> over <c>string</c>).
    /// Returns null when neither applies; reports INQ037 when an explicit converter type does not
    /// implement the converter interface.
    /// </summary>
    internal static ConverterData? ResolveConverter(
        IPropertySymbol property,
        AttributeData? columnAttribute,
        TypeData typeData,
        INamedTypeSymbol entitySymbol,
        Compilation compilation,
        ImmutableArray<DiagnosticData>.Builder diagnostics)
    {
        var converterType = columnAttribute is not null ? GeneratorHelpers.GetNamedType(columnAttribute, "Converter") : null;
        if (converterType is not null)
        {
            var converterLocation = GetNamedArgumentSourceLocation(columnAttribute, "Converter") ?? property.Locations.FirstOrDefault();
            if (converterType.IsUnboundGenericType)
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ConverterTypeOpenGeneric,
                    converterLocation,
                    converterType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                return null;
            }

            if (converterType.IsAbstract)
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ConverterTypeAbstract,
                    converterLocation,
                    converterType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                return null;
            }

            if (!compilation.IsSymbolAccessibleWithin(converterType, entitySymbol.ContainingAssembly))
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ConverterTypeInaccessible,
                    converterLocation,
                    converterType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                return null;
            }

            var converterInterface = compilation.GetTypeByMetadataName("Inquiry.Entities.IInquiryValueConverter`2");
            var implementedInterfaces = converterInterface is null
                ? ImmutableArray<INamedTypeSymbol>.Empty
                : converterType.AllInterfaces
                    .Where(iface => SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, converterInterface))
                    .ToImmutableArray();
            if (implementedInterfaces.IsEmpty)
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ConverterInvalid,
                    converterLocation,
                    entitySymbol.Name,
                    converterType.Name,
                    property.Name));
                return null;
            }

            var modelType = UnwrapNullable(property.Type);
            var matchingContracts = implementedInterfaces
                .Where(iface => SymbolEqualityComparer.Default.Equals(iface.TypeArguments[0], modelType))
                .ToImmutableArray();
            if (matchingContracts.IsEmpty)
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ConverterModelTypeMismatch,
                    converterLocation,
                    converterType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    property.Name,
                    modelType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                return null;
            }

            if (matchingContracts.Length > 1)
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ConverterInvalid,
                    converterLocation,
                    entitySymbol.Name,
                    converterType.Name,
                    property.Name));
                return null;
            }

            var converterContract = matchingContracts[0];

            if (!HasAccessibleParameterlessConstructor(converterType))
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ConverterConstructorMissing,
                    converterLocation,
                    converterType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                return null;
            }

            var providerType = converterContract.TypeArguments[1];

            var providerTypeData = TypeData.Create(providerType, providerType.NullableAnnotation);
            if (!IsSupportedConverterProviderType(providerTypeData))
            {
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.ConverterProviderTypeUnsupported,
                    converterLocation,
                    entitySymbol.Name,
                    converterType.Name,
                    property.Name,
                    providerType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                return null;
            }

            return new ConverterData(
                converterType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                modelType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                providerType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                providerType.SpecialType)
            {
                ProviderType = providerTypeData,
                RequiresInterfaceDispatch = RequiresInterfaceDispatch(converterType, converterContract),
            };
        }

        var jsonAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryJsonAttribute");
        if (jsonAttribute is not null)
        {
            // A per-property Context overrides the assembly default, including an explicit null.
            var (hasContext, contextType) = jsonAttribute.NamedArguments.Any(static argument => argument.Key == "Context")
                ? (true, GeneratorHelpers.GetNamedType(jsonAttribute, "Context"))
                : GetAssemblyJsonContext(compilation);
            if (hasContext)
            {
                var contextLocation = GetNamedArgumentSourceLocation(jsonAttribute, "Context") ?? property.Locations.FirstOrDefault();
                return ResolveJsonContextConverter(property, contextType, contextLocation, typeData, entitySymbol, compilation, diagnostics);
            }

            return new ConverterData(
                "global::Inquiry.Converters.InquiryJsonConverter<" + typeData.NonNullableDisplayName + ">",
                typeData.NonNullableDisplayName,
                "string",
                SpecialType.System_String);
        }

        return null;
    }

    /// <summary>
    /// Resolves the <c>DateTimeKind</c> that the materializer applies to a column read: the property's
    /// <c>[InquiryDateTimeKind]</c>, else the assembly default. Returns null when the read is not a
    /// <c>DateTime</c> or the kind is <c>Unspecified</c>, so existing reads emit no extra call. Reports
    /// INQ119 when the property attribute is on a column that does not read a <c>DateTime</c>, or when a
    /// kind is not a <c>DateTimeKind</c> member.
    /// </summary>
    internal static string? ResolveDateTimeKind(
        IPropertySymbol property,
        TypeData typeData,
        bool enumAsString,
        ConverterData? converter,
        INamedTypeSymbol mappedType,
        ImmutableArray<DiagnosticData>.Builder diagnostics)
    {
        // A converter column reads its provider type, and the converter receives the stamped value.
        var readsDateTime = converter is not null
            ? converter.ProviderSpecialType == SpecialType.System_DateTime
            : !enumAsString && typeData.SpecialType == SpecialType.System_DateTime;

        var propertyAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryDateTimeKindAttribute");
        AttributeData? attribute = propertyAttribute;
        if (propertyAttribute is not null)
        {
            if (!readsDateTime)
            {
                var readType = (converter is not null ? converter.ProviderTypeDisplay : typeData.NonNullableDisplayName).Replace("global::", string.Empty);
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.DateTimeKindInvalid,
                    propertyAttribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? property.Locations.FirstOrDefault(),
                    mappedType.Name,
                    property.Name,
                    "the value read from the database is '" + readType + "', not System.DateTime"));
                return null;
            }
        }
        else
        {
            if (!readsDateTime)
            {
                return null;
            }

            attribute = mappedType.ContainingAssembly.GetAttributes().FirstOrDefault(static candidate =>
                candidate.AttributeClass?.ToDisplayString() == KnownSymbols.EntityAttributeNamespace + ".InquiryDateTimeKindAttribute");
        }

        if (attribute is not { ConstructorArguments.Length: 1 } || attribute.ConstructorArguments[0].Value is not int kind)
        {
            return null;
        }

        switch (kind)
        {
            case 0:
                return null;
            case 1:
                return "Utc";
            case 2:
                return "Local";
            default:
                diagnostics.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.DateTimeKindInvalid,
                    (propertyAttribute ?? attribute).ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? property.Locations.FirstOrDefault(),
                    mappedType.Name,
                    property.Name,
                    kind.ToString(System.Globalization.CultureInfo.InvariantCulture) + " is not a System.DateTimeKind value"));
                return null;
        }
    }

    private static (bool Found, INamedTypeSymbol? ContextType) GetAssemblyJsonContext(Compilation compilation)
    {
        foreach (var attribute in compilation.Assembly.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() == KnownSymbols.EntityAttributeNamespace + ".InquiryJsonContextAttribute")
            {
                return (true, attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as INamedTypeSymbol : null);
            }
        }

        return (false, null);
    }

    /// <summary>
    /// Selects <c>InquiryJsonContextConverter&lt;TContext, T&gt;</c> for an <c>[InquiryJson]</c> property
    /// whose serializer context is set. The Inquiry generator cannot see the System.Text.Json generator's
    /// output, so it checks the context's <c>[JsonSerializable]</c> declarations instead.
    /// </summary>
    private static ConverterData? ResolveJsonContextConverter(
        IPropertySymbol property,
        INamedTypeSymbol? contextType,
        Location? contextLocation,
        TypeData typeData,
        INamedTypeSymbol entitySymbol,
        Compilation compilation,
        ImmutableArray<DiagnosticData>.Builder diagnostics)
    {
        var contextBase = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonSerializerContext");
        if (contextType is null || contextBase is null || contextType.TypeKind != TypeKind.Class ||
            contextType.IsAbstract || contextType.IsGenericType || !DerivesFrom(contextType, contextBase) ||
            !compilation.IsSymbolAccessibleWithin(contextType, entitySymbol.ContainingAssembly) ||
            !HasDefaultInstance(contextType, entitySymbol, compilation))
        {
            diagnostics.Add(DiagnosticData.Create(
                InquiryDiagnosticDescriptors.JsonContextInvalid,
                contextLocation,
                contextType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "null",
                entitySymbol.Name,
                property.Name));
            return null;
        }

        var modelType = UnwrapNullable(property.Type);
        if (!HasJsonMetadata(contextType, modelType))
        {
            diagnostics.Add(DiagnosticData.Create(
                InquiryDiagnosticDescriptors.JsonContextTypeMissing,
                property.Locations.FirstOrDefault(),
                entitySymbol.Name,
                property.Name,
                modelType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                contextType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            return null;
        }

        var contextDisplay = contextType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return new ConverterData(
            "global::Inquiry.Converters.InquiryJsonContextConverter<" + contextDisplay + ", " + typeData.NonNullableDisplayName + ">",
            typeData.NonNullableDisplayName,
            "string",
            SpecialType.System_String)
        {
            JsonContextDisplay = contextDisplay,
        };
    }

    // Generated code reads TContext.Default. The System.Text.Json generator adds it to a partial source
    // context, but this generator cannot see that output, so a partial declaration is accepted instead.
    private static bool HasDefaultInstance(INamedTypeSymbol contextType, INamedTypeSymbol entitySymbol, Compilation compilation)
        => contextType.GetMembers("Default").OfType<IPropertySymbol>().Any(property =>
               property.IsStatic && SymbolEqualityComparer.Default.Equals(property.Type, contextType) &&
               compilation.IsSymbolAccessibleWithin(property, entitySymbol.ContainingAssembly)) ||
           contextType.DeclaringSyntaxReferences.Any(static reference =>
               reference.GetSyntax() is ClassDeclarationSyntax declaration &&
               declaration.Modifiers.Any(static modifier => modifier.IsKind(SyntaxKind.PartialKeyword)));

    private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }
        }

        return false;
    }

    // Serialization-only mode (JsonSourceGenerationMode.Serialization = 2) emits no metadata that
    // deserialization can use, so reads would fail at run time.
    private static bool HasJsonMetadata(INamedTypeSymbol contextType, ITypeSymbol modelType)
    {
        const int serializationOnly = 2;
        var contextMode = 0;
        foreach (var attribute in contextType.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonSourceGenerationOptionsAttribute")
            {
                contextMode = GetNamedInt(attribute, "GenerationMode") ?? 0;
            }
        }

        foreach (var attribute in contextType.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != "System.Text.Json.Serialization.JsonSerializableAttribute" ||
                attribute.ConstructorArguments.Length != 1 ||
                attribute.ConstructorArguments[0].Value is not ITypeSymbol declared ||
                !SymbolEqualityComparer.Default.Equals(declared, modelType))
            {
                continue;
            }

            var mode = GetNamedInt(attribute, "GenerationMode") ?? 0;
            if ((mode == 0 ? contextMode : mode) != serializationOnly)
            {
                return true;
            }
        }

        return false;
    }

    private static int? GetNamedInt(AttributeData attribute, string name)
    {
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == name && argument.Value.Value is int value)
            {
                return value;
            }
        }

        return null;
    }

    private static bool IsSupportedConverterProviderType(TypeData type)
        => !type.IsNullable &&
           (type.IsByteArray || type.IsGuid || type.IsDateOnly || type.IsTimeOnly ||
            type.NonNullableDisplayName == "global::System.DateTimeOffset" ||
            type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
                or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
                or SpecialType.System_Char or SpecialType.System_String or SpecialType.System_DateTime);

    private static ITypeSymbol UnwrapNullable(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named &&
            named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            return named.TypeArguments[0];
        }

        return type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
    }

    private static bool HasAccessibleParameterlessConstructor(INamedTypeSymbol converterType)
    {
        if (converterType.TypeKind == TypeKind.Struct)
        {
            return true;
        }

        // InquiryConverterCache<TConverter> carries a new() constraint, which specifically requires
        // a public parameterless constructor even when an internal constructor is otherwise visible.
        return converterType.InstanceConstructors.Any(static ctor =>
            ctor.Parameters.IsEmpty && ctor.DeclaredAccessibility == Accessibility.Public);
    }

    private static bool RequiresInterfaceDispatch(INamedTypeSymbol converterType, INamedTypeSymbol converterContract)
        => converterContract.GetMembers()
            .OfType<IMethodSymbol>()
            .Any(member => converterType.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation &&
                !implementation.ExplicitInterfaceImplementations.IsEmpty);

    private static Location? GetNamedArgumentSourceLocation(AttributeData? attribute, string name)
    {
        if (attribute?.ApplicationSyntaxReference?.GetSyntax() is not AttributeSyntax syntax)
        {
            return null;
        }

        return syntax.ArgumentList?.Arguments
            .FirstOrDefault(value => value.NameEquals?.Name.Identifier.ValueText == name)?
            .Expression.GetLocation();
    }

    /// <summary>
    /// Extracts the referenced (schema, table, column) from an <c>[InquiryForeignKey]</c>. The 2-arg string
    /// form is <c>(referencedTable, referencedColumn)</c>; the 3-arg form is <c>(localColumn, referencedTable,
    /// referencedColumn)</c>. The 1-arg typed form is <c>(typeof(T))</c> and the 2-arg typed form is
    /// <c>(typeof(T), referencedColumn)</c>. Returns (null, null, null) when the property has no foreign-key
    /// attribute.
    /// </summary>
    private static (string?, string?, string?) ReadForeignKeyReference(
        AttributeData? foreignKeyAttribute,
        ImmutableArray<DiagnosticData>.Builder? diagnostics = null,
        Location? location = null)
    {
        if (foreignKeyAttribute is null)
        {
            return (null, null, null);
        }

        var args = foreignKeyAttribute.ConstructorArguments;
        var schema = GeneratorHelpers.GetNamedString(foreignKeyAttribute, "ReferencedSchema");

        // 3-arg string form: (localColumn, referencedTable, referencedColumn)
        if (args.Length == 3)
        {
            return (schema, args[1].Value as string, args[2].Value as string);
        }

        if (args.Length == 2)
        {
            // 2-arg typed form: (typeof(T), referencedColumn)
            if (args[0].Kind == TypedConstantKind.Type && args[0].Value is INamedTypeSymbol targetType2)
            {
                var columnOverride = args[1].Value as string;
                return ResolveTypedForeignKey(targetType2, columnOverride, schema, diagnostics, location);
            }

            // 2-arg string form: (referencedTable, referencedColumn)
            return (schema, args[0].Value as string, args[1].Value as string);
        }

        // 1-arg typed form: (typeof(T))
        if (args.Length == 1 && args[0].Kind == TypedConstantKind.Type && args[0].Value is INamedTypeSymbol targetType1)
        {
            return ResolveTypedForeignKey(targetType1, null, schema, diagnostics, location);
        }

        return (null, null, null);
    }

    private static (string?, string?, string?) ResolveTypedForeignKey(
        INamedTypeSymbol targetType,
        string? columnOverride,
        string? schema,
        ImmutableArray<DiagnosticData>.Builder? diagnostics,
        Location? location)
    {
        var tableAttribute = GeneratorHelpers.GetEntityAttribute(targetType, "InquiryTableAttribute");
        if (tableAttribute is null)
        {
            diagnostics?.Add(DiagnosticData.Create(
                InquiryDiagnosticDescriptors.TypedForeignKeyTargetMissingTable,
                location,
                targetType.Name));
            return (null, null, null);
        }

        var tableName = GeneratorHelpers.GetConstructorString(tableAttribute) ?? targetType.Name;
        schema ??= GeneratorHelpers.GetNamedString(tableAttribute, "Schema");

        if (columnOverride is not null)
        {
            // Column override is a property name on the target — resolve its mapped column name.
            var resolvedColumn = ResolveTargetColumn(targetType, columnOverride);
            if (resolvedColumn is null)
            {
                diagnostics?.Add(DiagnosticData.Create(
                    InquiryDiagnosticDescriptors.TypedForeignKeyTargetMissingProperty,
                    location,
                    targetType.Name,
                    columnOverride));
                return (null, null, null);
            }

            return (schema, tableName, resolvedColumn);
        }

        // Default: resolve the target's [InquiryKey] property.
        var keyColumn = ResolveTargetKeyColumn(targetType);
        if (keyColumn is null)
        {
            diagnostics?.Add(DiagnosticData.Create(
                InquiryDiagnosticDescriptors.TypedForeignKeyTargetMissingKey,
                location,
                targetType.Name));
            return (null, null, null);
        }

        return (schema, tableName, keyColumn);
    }

    private static string? ResolveTargetKeyColumn(INamedTypeSymbol targetType)
    {
        string? firstKey = null;
        var keyCount = 0;

        foreach (var member in GeneratorHelpers.GetMappableProperties(targetType))
        {
            var keyAttr = GeneratorHelpers.GetEntityAttribute(member, "InquiryKeyAttribute");
            if (keyAttr is not null)
            {
                keyCount++;
                if (firstKey is null)
                {
                    firstKey = ResolveMappedColumnName(member);
                }
            }
        }

        // Composite keys are ambiguous — require an explicit column override.
        return keyCount == 1 ? firstKey : null;
    }

    private static string? ResolveTargetColumn(INamedTypeSymbol targetType, string propertyName)
    {
        // nameof(Target.Property) also compiles for an inherited property. The most derived
        // declaration wins, as it does in C#. An override without an Inquiry attribute keeps the
        // base mapping, as it does in column discovery.
        for (var type = targetType; type is not null; type = type.BaseType)
        {
            if (type.GetMembers(propertyName).OfType<IPropertySymbol>().FirstOrDefault() is { } property
                && !(property.IsOverride && !GeneratorHelpers.HasEntityAttribute(property)))
            {
                return ResolveMappedColumnName(property);
            }
        }

        return null;
    }

    private static string ResolveMappedColumnName(IPropertySymbol property)
    {
        // Priority matches the canonical coalesce in DiscoverColumns: Key > Column > FK > property name.
        var keyAttr = GeneratorHelpers.GetEntityAttribute(property, "InquiryKeyAttribute");
        if (keyAttr is not null)
        {
            return GeneratorHelpers.GetConstructorString(keyAttr) ?? property.Name;
        }

        var columnAttr = GeneratorHelpers.GetEntityAttribute(property, "InquiryColumnAttribute");
        if (columnAttr is not null)
        {
            return GeneratorHelpers.GetConstructorString(columnAttr) ?? property.Name;
        }

        var fkAttr = GeneratorHelpers.GetEntityAttribute(property, "InquiryForeignKeyAttribute");
        if (fkAttr is not null)
        {
            // 3-arg form: (localColumn, refTable, refCol) — arg[0] is the local column name.
            // 2-arg and 1-arg forms default to the property name.
            if (fkAttr.ConstructorArguments.Length == 3 &&
                fkAttr.ConstructorArguments[0].Value is string explicitColumn &&
                !string.IsNullOrWhiteSpace(explicitColumn))
            {
                return explicitColumn;
            }

            return property.Name;
        }

        return property.Name;
    }

    private static List<RelationData> DiscoverRelations(
        INamedTypeSymbol entitySymbol, ImmutableArray<DiagnosticData>.Builder diagnostics, CancellationToken cancellationToken)
    {
        var relations = new List<RelationData>();

        foreach (var property in GeneratorHelpers.GetMappableProperties(entitySymbol))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // [InquiryManyToMany(typeof(Junction), parentFkProp, childFkProp)] on a collection property:
            // resolved through a junction entity rather than a foreign key on the child.
            var manyToManyAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryManyToManyAttribute");
            if (manyToManyAttribute is not null)
            {
                // The parameterless form asks Inquiry to synthesize the junction. Discriminate on the
                // constructor arity rather than on whether the named properties were set, so a fully
                // defaulted [InquiryManyToMany] is unambiguous and a half-specified explicit form still
                // reports its own error instead of silently becoming auto-managed.
                if (manyToManyAttribute.ConstructorArguments.Length == 0)
                {
                    TryGetChildEntityType(property.Type, out var autoChild, out var autoIsCollection);
                    relations.Add(new RelationData(
                        property.Name,
                        string.Empty,
                        autoChild?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty,
                        IsCollection: autoIsCollection,
                        LocationData.From(property.Locations.FirstOrDefault()))
                    {
                        IsManyToMany = true,
                        IsAutoJunction = true,
                        AutoJunctionTable = GeneratorHelpers.GetNamedString(manyToManyAttribute, "JunctionTable"),
                        AutoJunctionSchema = GeneratorHelpers.GetNamedString(manyToManyAttribute, "JunctionSchema"),
                        AutoParentColumn = GeneratorHelpers.GetNamedString(manyToManyAttribute, "ParentColumn"),
                        AutoChildColumn = GeneratorHelpers.GetNamedString(manyToManyAttribute, "ChildColumn"),
                    });
                    continue;
                }

                // The explicit form ignores the auto-junction options, as their contract states. Report
                // each one at its own argument, so a user who expected it to rename something sees why not.
                var ignoredOptions = manyToManyAttribute.NamedArguments
                    .Select(static argument => argument.Key)
                    .Where(static key => key is "JunctionTable" or "JunctionSchema" or "ParentColumn" or "ChildColumn");
                foreach (var optionName in ignoredOptions)
                {
                    diagnostics.Add(new DiagnosticData(
                        InquiryDiagnosticDescriptors.ManyToManyAutoJunctionOptionIgnored,
                        GetNamedArgumentLocation(manyToManyAttribute, optionName)
                            ?? LocationData.From(property.Locations.FirstOrDefault()),
                        new EquatableArray<string>(ImmutableArray.Create(entitySymbol.Name, property.Name, optionName))));
                }

                var childFks = GetJunctionChildForeignKeys(manyToManyAttribute);
                if (manyToManyAttribute.ConstructorArguments.Length < 3 ||
                    manyToManyAttribute.ConstructorArguments[0].Value is not INamedTypeSymbol junctionSymbol ||
                    manyToManyAttribute.ConstructorArguments[1].Value is not string parentFk ||
                    childFks.Count == 0 ||
                    !TryGetChildEntityType(property.Type, out var manyChildSymbol, out var manyIsCollection) ||
                    !manyIsCollection)
                {
                    // A non-collection M:N (or malformed args) is reported by ValidateRelations (INQ063).
                    // Still record it (with whatever child type we found) so the diagnostic has a target.
                    // This fallback record is diagnostic-only and never load-bearing: IsCollection is forced
                    // false so every emit-time check (ValidateRelations / TryValidateForEmit) treats it as
                    // invalid and drops it — no SQL or loader is ever generated from it.
                    TryGetChildEntityType(property.Type, out var fallbackChild, out _);
                    relations.Add(new RelationData(
                        property.Name,
                        string.Empty,
                        fallbackChild?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty,
                        IsCollection: false,
                        LocationData.From(property.Locations.FirstOrDefault()))
                    {
                        IsManyToMany = true,
                        JunctionEntityFullyQualifiedName = (manyToManyAttribute.ConstructorArguments.Length > 0
                            ? manyToManyAttribute.ConstructorArguments[0].Value as INamedTypeSymbol
                            : null)?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        JunctionParentForeignKeyProperty = manyToManyAttribute.ConstructorArguments.Length > 1 ? manyToManyAttribute.ConstructorArguments[1].Value as string : null,
                        JunctionChildForeignKeyProperties = childFks,
                    });
                    continue;
                }

                relations.Add(new RelationData(
                    property.Name,
                    string.Empty,
                    manyChildSymbol!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    IsCollection: true,
                    LocationData.From(property.Locations.FirstOrDefault()))
                {
                    IsManyToMany = true,
                    JunctionEntityFullyQualifiedName = junctionSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    JunctionParentForeignKeyProperty = parentFk,
                    JunctionChildForeignKeyProperties = childFks,
                });
                continue;
            }

            var relationAttribute = GeneratorHelpers.GetEntityAttribute(property, "InquiryRelationAttribute");
            if (relationAttribute is null)
            {
                continue;
            }

            var foreignKeyProperty = GeneratorHelpers.GetConstructorString(relationAttribute);
            if (string.IsNullOrEmpty(foreignKeyProperty))
            {
                continue;
            }

            // Determine child entity type. Supports List<T>, IReadOnlyList<T>, IEnumerable<T>, or T? directly.
            if (!TryGetChildEntityType(property.Type, out var childEntitySymbol, out var isCollection))
            {
                continue;
            }

            relations.Add(new RelationData(
                property.Name,
                foreignKeyProperty!,
                childEntitySymbol!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                isCollection,
                LocationData.From(property.Locations.FirstOrDefault())));
        }

        return relations;
    }

    /// <summary>
    /// Reads the junction child foreign-key names off <c>[InquiryManyToMany]</c>'s third parameter. That
    /// parameter is <c>params string[]</c>, so Roslyn always surfaces it as a single array-kind
    /// <see cref="TypedConstant"/> — expanded call form included — whose <c>Value</c> is null. Returns
    /// empty for any malformed shape; the caller turns that into the diagnostic-only relation record.
    /// </summary>
    private static EquatableArray<string> GetJunctionChildForeignKeys(AttributeData attribute)
    {
        if (attribute.ConstructorArguments.Length < 3)
        {
            return EquatableArray<string>.Empty;
        }

        var argument = attribute.ConstructorArguments[2];
        if (argument.Kind != TypedConstantKind.Array || argument.Values.IsDefaultOrEmpty)
        {
            return EquatableArray<string>.Empty;
        }

        var names = ImmutableArray.CreateBuilder<string>(argument.Values.Length);
        foreach (var value in argument.Values)
        {
            if (value.Value is not string name)
            {
                return EquatableArray<string>.Empty;
            }

            names.Add(name);
        }

        return new EquatableArray<string>(names.ToImmutable());
    }

    private static bool TryGetChildEntityType(ITypeSymbol type, out INamedTypeSymbol? childEntitySymbol, out bool isCollection)
    {
        isCollection = false;
        childEntitySymbol = null;

        // Strip nullable wrapper first
        var nonNullable = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } named
            ? named.TypeArguments[0]
            : type;

        if (nonNullable is INamedTypeSymbol namedType)
        {
            if (namedType.IsGenericType && namedType.TypeArguments.Length == 1)
            {
                var fqn = namedType.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (fqn is "global::System.Collections.Generic.List<T>"
                         or "global::System.Collections.Generic.IReadOnlyList<T>"
                         or "global::System.Collections.Generic.IList<T>"
                         or "global::System.Collections.Generic.IEnumerable<T>"
                         or "global::System.Collections.Generic.ICollection<T>")
                {
                    childEntitySymbol = namedType.TypeArguments[0] as INamedTypeSymbol;
                    isCollection = true;
                    return childEntitySymbol is not null;
                }
            }

            // Single reference
            childEntitySymbol = namedType;
            isCollection = false;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Infers the soft-delete representation from the marked property's type: a non-nullable
    /// <c>bool</c> is a flag, a nullable <c>DateTime</c>/<c>DateTimeOffset</c> is a timestamp, and
    /// anything else is unsupported (<see cref="SoftDeleteKind.None"/>, reported by the caller).
    /// </summary>
    private static SoftDeleteKind InferSoftDeleteKind(TypeData type)
    {
        if (!type.IsNullable && type.SpecialType == SpecialType.System_Boolean)
        {
            return SoftDeleteKind.BooleanFlag;
        }

        if (type.IsNullable &&
            (type.NonNullableDisplayName == "global::System.DateTime" ||
             type.NonNullableDisplayName == "global::System.DateTimeOffset"))
        {
            return SoftDeleteKind.Timestamp;
        }

        return SoftDeleteKind.None;
    }

    private static string ResolveColumnName(AttributeData? columnAttribute, AttributeData? foreignKeyAttribute, string propertyName)
    {
        if (columnAttribute is not null)
        {
            return GeneratorHelpers.GetConstructorString(columnAttribute) ?? propertyName;
        }

        // Foreign-key attribute. The 3-arg form (localColumn, referencedTable, referencedColumn)
        // supplies an explicit column name at index 0; the 2-arg form defaults to the property name.
        if (foreignKeyAttribute is { ConstructorArguments.Length: 3 } &&
            foreignKeyAttribute.ConstructorArguments[0].Value is string explicitColumn &&
            !string.IsNullOrWhiteSpace(explicitColumn))
        {
            return explicitColumn;
        }

        return propertyName;
    }

}
