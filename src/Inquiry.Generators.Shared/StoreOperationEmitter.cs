using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Inquiry.Generators.Abstractions;
using Inquiry.Generators.Infrastructure;
using Inquiry.Generators.Models;
using Microsoft.CodeAnalysis;

namespace Inquiry.Generators;

/// <summary>
/// Emits the body of one generated store method from its value-equatable <see cref="StoreMethodData"/>
/// and the owning <see cref="EntityData"/>. Pure code generation — no symbols — so it runs in the
/// cached output stage. Operation mapping and validation live in <see cref="StoreProcessor"/>.
/// </summary>
internal static class StoreOperationEmitter
{
    public static void Emit(
        StringBuilder source,
        StoreMethodData method,
        IReadOnlyList<ColumnData> fieldColumns,
        ResolvedPredicatePlan? predicatePlan,
        ResolvedSelectPlan? selectPlan,
        EntityData entity,
        Dictionary<string, EntityData> relationChildEntities,
        Dictionary<string, EntityData> relationJunctionEntities,
        SqlBuilder sqlBuilder,
        string? baseSelectField = null,
        string? resultTypeOverride = null,
        string? structMatOverride = null,
        IReadOnlyDictionary<string, EntityData>? entities = null,
        IReadOnlyDictionary<string, (ProcedureTvpResolution Resolution, string FieldName)>? procedureTvpBindings = null,
        string? storeName = null,
        ResolvedQueryPlan? queryPlan = null)
    {
        // a projection-returning select overrides the materialized result type and its struct
        // materializer; all other operations use the store's entity.
        var entityType = resultTypeOverride ?? entity.FullyQualifiedName;
        var structMat = structMatOverride ?? entity.StructMaterializerFullName;
        var cancellation = method.Parameters[method.Parameters.Count - 1].Identifier;
        var firstParameter = method.Parameters.Count > 1 ? method.Parameters[0].Identifier : "entity";
        var parameters = GetParameterDeclaration(method.Parameters);
        // Non-null when this method's SQL composes runtime-parameterized filters; every READ binder
        // below must call it or the command executes with a missing @__gf_* parameter.
        var filterBinder = GlobalFilterBinderName(entity, method);
        // The write counterpart: non-null only when the entity has EnforceOnWrites ContextKey filters,
        // whose terms the key-based write consts compose. The two sets differ, so a write binder must
        // never be handed `filterBinder` (it would bind parameters the write SQL does not reference).
        var writeFilterBinder = GlobalFilterBinderName(entity, method, GlobalFilterSite.Write);

        // SelectAllByField with a plan (ordered and/or offset-paged) and SelectAll that is offset-paged
        // route through a dedicated emitter (own SQL const + filter/offset/limit binder). Ordered-only
        // SelectAll has no parameters to bind, so it falls through to the shared SelectAll case below
        // (which references selectPlan.SqlFieldName).
        if (selectPlan is not null &&
            method.Operation is (StoreOperation.SelectAll or StoreOperation.SelectAllByField) &&
            (selectPlan.Pagination == Pagination.Offset || method.Operation == StoreOperation.SelectAllByField))
        {
            AppendHeader(source, method, parameters, isAsync: method.ReturnsPagedResult);
            EmitOffsetPaged(source, sqlBuilder, method, fieldColumns, selectPlan, entityType, structMat, cancellation, filterBinder);
            source.AppendLine("    }");
            return;
        }

        switch (method.Operation)
        {
            case StoreOperation.KeysetPage:
                AppendHeader(source, method, parameters, isAsync: true);
                EmitKeysetPage(source, sqlBuilder, method, selectPlan!, entityType, structMat, cancellation, filterBinder);
                source.AppendLine("    }");
                break;

            case StoreOperation.SelectAll:
                AppendHeader(source, method, parameters, isAsync: false);
                source.AppendLine(method.ReturnsList
                    ? $"        return Inquiry.QueryListAsync<{entityType}, byte, {structMat}>("
                    : $"        return Inquiry.QueryAsync<{entityType}, byte, {structMat}>(");
                source.AppendLine($"            {EmptyGeneratedCommand(selectPlan is not null ? selectPlan.SqlFieldName : baseSelectField ?? "_sqlSelectAll", filterBinder)},");
                source.AppendLine("            default,");
                source.AppendLine($"            {cancellation});");
                source.AppendLine("    }");
                break;

            case StoreOperation.SelectAllEager:
                EmitSelectAllEager(source, sqlBuilder, method, entityType, cancellation, entity, relationChildEntities, relationJunctionEntities, baseSelectField ?? "_sqlSelectAll");
                break;

            case StoreOperation.SelectOneByKey:
                AppendHeader(source, method, parameters, isAsync: false);
                EmitFastQuerySingleByKeys(source, sqlBuilder, entityType, structMat, baseSelectField ?? "_sqlSelectByKey", entity.Keys, method.Parameters, cancellation, indent: "        ", filterBinder: filterBinder, isAwait: false);
                source.AppendLine("    }");
                break;

            case StoreOperation.SelectOneByKeyEager:
                EmitSelectOneByKeyEager(source, sqlBuilder, method, parameters, entityType, cancellation, entity, relationChildEntities, baseSelectField ?? "_sqlSelectByKey");
                break;

            case StoreOperation.SelectAllByField:
                AppendHeader(source, method, parameters, isAsync: false);
                // Buffered and streaming both use the immutable generated-command path.
                EmitFastQueryByFields(source, sqlBuilder, method.Parameters, fieldColumns, entityType, structMat, cancellation, indent: "        ", sqlField: baseSelectField, returnsList: method.ReturnsList, filterBinder: filterBinder);
                source.AppendLine("    }");
                break;

            case StoreOperation.SelectOneByField:
                AppendHeader(source, method, parameters, isAsync: true);
                EmitSelectOneByField(source, sqlBuilder, method, fieldColumns[0], entityType, structMat, cancellation, baseSelectField!, storeName, filterBinder);
                source.AppendLine("    }");
                break;

            case StoreOperation.SelectAllByPredicate:
                AppendHeader(source, method, parameters, isAsync: method.ReturnsPagedResult);
                EmitSelectAllByPredicate(source, sqlBuilder, method, predicatePlan!, selectPlan, entityType, structMat, cancellation, filterBinder);
                source.AppendLine("    }");
                break;

            case StoreOperation.Insert:
                AppendHeader(source, method, parameters, isAsync: false);
                EmitSequentialGuidAssignment(source, entity, firstParameter, indent: "        ", sqlBuilder);
                EmitAuditAssignments(source, entity, firstParameter, isInsert: true, indent: "        ", EmitAuditClock(source, method, entity, isInsert: true));
                if (method.ReturnsEntity)
                {
                    EmitFastQuerySingleFromEntity(source, sqlBuilder, "_sqlInsertReturning", entity, firstParameter, entityType, structMat, cancellation, indent: "        ", includeKey: false, isAwait: false);
                }
                else
                {
                    EmitFastExecuteFromEntity(source, sqlBuilder, "_sqlInsert", entity, firstParameter, entityType, cancellation, indent: "        ", includeKey: false, returnRowsAffectedAsBool: false);
                }
                source.AppendLine("    }");
                break;

            case StoreOperation.Update:
                AppendHeader(source, method, parameters, isAsync: true);
                EmitModifiedAuditAssignment(source, entity, firstParameter, indent: "        ", EmitAuditClock(source, method, entity, isInsert: false));
                if (entity.ConcurrencyToken is { RotateConcurrencyToken: true })
                {
                    EmitRotatingUpdate(source, sqlBuilder, method, entity, firstParameter, entityType, structMat, cancellation, writeFilterBinder);
                }
                else if (method.ReturnsEntity)
                {
                    EmitFastQuerySingleFromEntity(source, sqlBuilder, "_sqlUpdateReturning", entity, firstParameter, entityType, structMat, cancellation, indent: "        ", includeKey: true, isAwait: true, emitConcurrencyGuard: true, forUpdate: true, filterBinder: writeFilterBinder);
                }
                else
                {
                    EmitFastExecuteFromEntity(source, sqlBuilder, "_sqlUpdate", entity, firstParameter, entityType, cancellation, indent: "        ", includeKey: true, returnRowsAffectedAsBool: true, forUpdate: true, filterBinder: writeFilterBinder);
                }
                source.AppendLine("    }");
                break;

            case StoreOperation.Upsert:
                AppendHeader(source, method, parameters, isAsync: false);
                // An unset SequentialGuid key gets a fresh sequential GUID before the upsert,
                // making it an insert of a new row — same "default key generation" semantics as Insert.
                EmitSequentialGuidAssignment(source, entity, firstParameter, indent: "        ", sqlBuilder);
                // CreatedAt only lands via the insert branch (the conflict-branch SET excludes it),
                // so the unset-stamp is correct for both outcomes; ModifiedAt is set on both.
                EmitAuditAssignments(source, entity, firstParameter, isInsert: true, indent: "        ", EmitAuditClock(source, method, entity, isInsert: true));
                if (method.UpsertMatchOn.Count > 0)
                {
                    // The match columns find the row, so a null key needs no insert-only path. A key the
                    // database supplies is not in the INSERT, so it is not bound.
                    var matchOnColumns = SelectMutationColumns(entity, includeKey: true)
                        .Where(static c => !(c.IsKey && (c.IsGenerated || c.UseDatabaseDefault)))
                        .ToArray();
                    if (method.ReturnsEntity)
                    {
                        EmitFastQuerySingleFromEntity(source, sqlBuilder, MatchOnUpsertField(method), entity, firstParameter, entityType, structMat, cancellation, indent: "        ", includeKey: true, isAwait: false, columnsOverride: matchOnColumns);
                    }
                    else
                    {
                        EmitFastExecuteFromEntity(source, sqlBuilder, MatchOnUpsertField(method), entity, firstParameter, entityType, cancellation, indent: "        ", includeKey: true, returnRowsAffectedAsBool: false, columnsOverride: matchOnColumns);
                    }
                }
                else if (method.ReturnsEntity)
                {
                    if (ShouldUseInsertWhenKeyIsNull(entity))
                    {
                        source.AppendLine($"        if ({firstParameter}.{entity.Keys[0].PropertyName} is null)");
                        source.AppendLine("        {");
                        EmitFastQuerySingleFromEntity(source, sqlBuilder, "_sqlInsertReturning", entity, firstParameter, entityType, structMat, cancellation, indent: "            ", includeKey: false, isAwait: false);
                        source.AppendLine("        }");
                        source.AppendLine();
                    }

                    EmitFastQuerySingleFromEntity(source, sqlBuilder, "_sqlUpsertReturning", entity, firstParameter, entityType, structMat, cancellation, indent: "        ", includeKey: true, isAwait: false);
                }
                else
                {
                    if (ShouldUseInsertWhenKeyIsNull(entity))
                    {
                        source.AppendLine($"        if ({firstParameter}.{entity.Keys[0].PropertyName} is null)");
                        source.AppendLine("        {");
                        EmitFastExecuteFromEntity(source, sqlBuilder, "_sqlInsert", entity, firstParameter, entityType, cancellation, indent: "            ", includeKey: false, returnRowsAffectedAsBool: false);
                        source.AppendLine("        }");
                        source.AppendLine();
                    }

                    EmitFastExecuteFromEntity(source, sqlBuilder, "_sqlUpsert", entity, firstParameter, entityType, cancellation, indent: "        ", includeKey: true, returnRowsAffectedAsBool: false);
                }
                source.AppendLine("    }");
                break;

            case StoreOperation.DeleteOneByKey:
                {
                    if (entity.SoftDeleteColumn is not null && !method.HardDelete &&
                        entity.ConcurrencyToken is { RotateConcurrencyToken: true })
                    {
                        AppendHeader(source, method, parameters, isAsync: true);
                        EmitRotatingUpdate(source, sqlBuilder, method, entity, firstParameter, entityType, structMat, cancellation, writeFilterBinder, softDelete: true);
                        source.AppendLine("    }");
                        break;
                    }

                    if (method.ReturnsEntity)
                    {
                        var returningField = entity.SoftDeleteColumn is not null && !method.HardDelete
                            ? "_sqlSoftDeleteReturning"
                            : "_sqlDeleteReturning";
                        AppendHeader(source, method, parameters, isAsync: true);
                        if (entity.ConcurrencyToken is not null)
                        {
                            var deleteColumns = new List<ColumnData>(entity.Keys.AsImmutableArray()) { entity.ConcurrencyToken };
                            source.AppendLine($"        var _result = await Inquiry.QueryGeneratedSingleOrDefaultAsync<{entityType}, {entityType}, {structMat}>(");
                            source.AppendLine($"            new global::Inquiry.Commands.InquiryGeneratedCommand<{entityType}>(");
                            source.AppendLine($"                {returningField},");
                            source.AppendLine($"                {firstParameter},");
                            AppendBinderLambda(source, sqlBuilder, "_e", deleteColumns, i => $"_e.{deleteColumns[i].PropertyName}", "                ", emitSizePrecision: true, trailingComma: false, filterBinder: writeFilterBinder);
                            source.AppendLine("            ),");
                            source.AppendLine("            default,");
                            source.AppendLine($"            {cancellation}).ConfigureAwait(false);");
                            source.AppendLine("        if (_result is null && Inquiry.ThrowOnConcurrencyConflict) throw new global::Inquiry.InquiryConcurrencyException();");
                            source.AppendLine("        return _result;");
                        }
                        else
                        {
                            EmitFastQuerySingleByKeys(source, sqlBuilder, entityType, structMat, returningField, entity.Keys, method.Parameters, cancellation, indent: "        ", filterBinder: writeFilterBinder);
                        }
                        source.AppendLine("    }");
                        break;
                    }

                    // the shared _sqlDeleteByKey is the soft UPDATE for a soft-delete entity (or the literal
                    // DELETE otherwise). A HardDelete method on a soft-delete entity uses the separate literal
                    // const. Either way it is a rows-affected ExecuteAsync, so binder/return are unchanged.
                    var deleteField = method.HardDelete && entity.SoftDeleteColumn is not null
                        ? "_sqlHardDeleteByKey"
                        : "_sqlDeleteByKey";
                    AppendHeader(source, method, parameters, isAsync: true);
                    if (entity.ConcurrencyToken is not null)
                    {
                        // a concurrency-checked DELETE takes the entity and binds the key + token (the
                        // DELETE WHERE references both); a 0-row result is a conflict and throws when the
                        // runtime option is set.
                        var deleteColumns = new List<ColumnData>(entity.Keys.AsImmutableArray()) { entity.ConcurrencyToken };
                        source.AppendLine("        var _rows = await Inquiry.ExecuteAsync(");
                        source.AppendLine($"            new global::Inquiry.Commands.InquiryGeneratedCommand<{entityType}>(");
                        source.AppendLine($"                {deleteField},");
                        source.AppendLine($"                {firstParameter},");
                        AppendBinderLambda(source, sqlBuilder, "_e", deleteColumns, i => $"_e.{deleteColumns[i].PropertyName}", "                ", emitSizePrecision: true, trailingComma: false, filterBinder: writeFilterBinder);
                        source.AppendLine("            ),");
                        source.AppendLine($"            {cancellation}).ConfigureAwait(false);");
                        AppendConcurrencyConflictGuard(source, "        ");
                        source.AppendLine("        return _rows > 0;");
                    }
                    else
                    {
                        EmitFastExecuteFromKeys(source, sqlBuilder, deleteField, entity.Keys, method.Parameters, cancellation, indent: "        ", filterBinder: writeFilterBinder);
                    }
                    source.AppendLine("    }");
                    break;
                }

            case StoreOperation.RestoreOneByKey:
                AppendHeader(source, method, parameters, isAsync: true);
                EmitFastExecuteFromKeys(source, sqlBuilder, "_sqlRestoreByKey", entity.Keys, method.Parameters, cancellation, indent: "        ", filterBinder: writeFilterBinder, rotatedToken: entity.ConcurrencyToken is { RotateConcurrencyToken: true } rt ? rt with { PropertyName = SqlBuildContext.RotatedTokenParameterName(entity.Columns.AsImmutableArray(), rt) } : null);
                source.AppendLine("    }");
                break;

            case StoreOperation.DeleteAll:
                {
                    AppendHeader(source, method, parameters, isAsync: false);
                    source.AppendLine($"        return Inquiry.ExecuteAsync({EmptyGeneratedCommand("_sqlDeleteAll_" + method.MemberName, writeFilterBinder)}, {cancellation});");
                    source.AppendLine("    }");
                    break;
                }

            case StoreOperation.Count:
                {
                    // COUNT(*) returns a scalar long via the runtime scalar path, and the Task is returned
                    // directly (no async state machine). Criteria or a named-filter bypass give the method
                    // its own const; StoreProcessor emits it under the same conditions.
                    var countField = method.IgnoredFilterNames.Count > 0 || method.Predicates.Count > 0 ? "_sqlCountFor_" + method.MemberName : "_sqlCount";
                    AppendHeader(source, method, parameters, isAsync: false);
                    if (predicatePlan is null || predicatePlan.Bindings.Count == 0)
                    {
                        source.AppendLine($"        return Inquiry.ExecuteScalarAsync<long, byte>({EmptyGeneratedCommand(countField, filterBinder)}, {cancellation});");
                    }
                    else
                    {
                        EmitPredicateBoundCommand(source, sqlBuilder, method, predicatePlan, countField, filterBinder);
                        var countState = new GeneratedCommandState(method.Parameters, includeMaxParameters: predicatePlan.Bindings.Any(binding => binding.IsCollection));
                        source.AppendLine($"        return Inquiry.ExecuteScalarAsync<long, {countState.Type}>(_cmd, {cancellation});");
                    }
                    source.AppendLine("    }");
                    break;
                }

            case StoreOperation.Exists:
                // EXISTS returns a 1/0 scalar the runtime coerces to bool; criteria (if any) bind through
                // the generated command's static binder.
                AppendHeader(source, method, parameters, isAsync: false);
                EmitExists(source, sqlBuilder, method, predicatePlan!, cancellation, filterBinder);
                source.AppendLine("    }");
                break;

            case StoreOperation.Aggregate:
                {
                    // SUM/AVG/MIN/MAX returns the method's declared scalar type via the scalar path.
                    // A DateTime result from a column with a declared kind gets that kind, like a row read.
                    var aggregateKind = AggregateDateTimeKind(entity, method);
                    AppendHeader(source, method, parameters, isAsync: aggregateKind is not null);
                    string call;
                    if (predicatePlan!.Bindings.Count == 0)
                    {
                        call = $"Inquiry.ExecuteScalarAsync<{method.ScalarResultType}, byte>({EmptyGeneratedCommand("_sqlAgg_" + method.MemberName, filterBinder)}, {cancellation})";
                    }
                    else
                    {
                        EmitPredicateBoundCommand(source, sqlBuilder, method, predicatePlan, "_sqlAgg_" + method.MemberName, filterBinder);
                        var aggregateState = new GeneratedCommandState(method.Parameters, includeMaxParameters: predicatePlan.Bindings.Any(binding => binding.IsCollection));
                        call = $"Inquiry.ExecuteScalarAsync<{method.ScalarResultType}, {aggregateState.Type}>(_cmd, {cancellation})";
                    }

                    if (aggregateKind is null)
                    {
                        source.AppendLine($"        return {call};");
                    }
                    else
                    {
                        var value = UnusedParameterName(method, "_value");
                        var set = UnusedParameterName(method, "_set");
                        source.AppendLine($"        var {value} = await {call}.ConfigureAwait(false);");
                        source.AppendLine(method.ScalarResultType!.EndsWith("?", StringComparison.Ordinal)
                            ? $"        return {value} is {{ }} {set} ? global::System.DateTime.SpecifyKind({set}, global::System.DateTimeKind.{aggregateKind}) : null;"
                            : $"        return global::System.DateTime.SpecifyKind({value}, global::System.DateTimeKind.{aggregateKind});");
                    }

                    source.AppendLine("    }");
                    break;
                }

            case StoreOperation.SelectTopByOrder:
                // Top-1-by-order: parameterless single-row select with ORDER BY + LIMIT 1.
                AppendHeader(source, method, parameters, isAsync: false);
                source.AppendLine($"        return Inquiry.QueryGeneratedSingleOrDefaultAsync<{entityType}, byte, {structMat}>(");
                source.AppendLine($"            {EmptyGeneratedCommand("_sqlTop_" + method.MemberName, filterBinder)},");
                source.AppendLine("            default,");
                source.AppendLine($"            {cancellation});");
                source.AppendLine("    }");
                break;

            case StoreOperation.GroupCount:
                {
                    var groupColumn = entity.Columns.AsImmutableArray().First(column =>
                        string.Equals(column.PropertyName, method.GroupCountColumn, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(column.ColumnName, method.GroupCountColumn, StringComparison.OrdinalIgnoreCase));
                    var keyType = method.GroupCountKeyTypeFqn!;
                    var gcType = $"global::Inquiry.GroupCount<{keyType}>";
                    var matName = "_GroupCountMat_" + method.MemberName;
                    AppendHeader(source, method, parameters, isAsync: false);
                    source.AppendLine($"        return Inquiry.QueryListAsync<{gcType}, byte, {matName}>(");
                    source.AppendLine($"            {EmptyGeneratedCommand("_sqlGroupCount_" + method.MemberName, filterBinder)},");
                    source.AppendLine("            default,");
                    source.AppendLine($"            {cancellation});");
                    source.AppendLine("    }");
                    // Emit the inline struct materializer for this GroupCount method.
                    source.AppendLine();
                    source.AppendLine($"    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                    source.AppendLine($"    internal readonly struct {matName} : global::Inquiry.Materialization.IInquiryEntityMaterializer<{gcType}>");
                    source.AppendLine("    {");
                    source.AppendLine($"        public {gcType} Materialize(global::System.Data.Common.DbDataReader reader)");
                    var keyRead = MaterializerEmitter.ReadExpression(groupColumn.Type, 0, sqlBuilder, groupColumn.EnumAsString, groupColumn.Converter, dateTimeKind: groupColumn.DateTimeKind);
                    var countType = new TypeData(
                        "global::System.Int64", "global::System.Int64", SpecialType.System_Int64,
                        SpecialType.None, false, true, false, false);
                    var countRead = MaterializerEmitter.ReadExpression(countType, 1, sqlBuilder, role: ReaderResultRole.Count);
                    source.AppendLine($"            => new {gcType}({keyRead}, {countRead});");
                    source.AppendLine("    }");
                    break;
                }

            case StoreOperation.FullTextSearch:
                {
                    // one string search-term parameter bound to @searchTerm; the SQL is the dialect's
                    // full-text predicate over the searched columns.
                    var searchArg = method.Parameters[0].Identifier;
                    AppendHeader(source, method, parameters, isAsync: false);
                    var ftsQueryMethod = method.ReturnsList ? "QueryListAsync" : "QueryAsync";
                    source.AppendLine($"        return Inquiry.{ftsQueryMethod}<{entityType}, string, {structMat}>(");
                    source.AppendLine("            new global::Inquiry.Commands.InquiryGeneratedCommand<string>(");
                    source.AppendLine($"                _sqlFts_{method.MemberName},");
                    source.AppendLine($"                {searchArg},");
                    source.AppendLine("                static (_cmd, _arg) =>");
                    source.AppendLine("                {");
                    source.AppendLine("                    var _p = _cmd.CreateParameter();");
                    source.AppendLine($"                    _p.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName("searchTerm"))}\";");
                    source.AppendLine("                    _p.DbType = global::System.Data.DbType.String;");
                    source.AppendLine("                    _p.Value = (object?)_arg ?? global::System.DBNull.Value;");
                    source.AppendLine("                    _cmd.Parameters.Add(_p);");
                    if (filterBinder is not null)
                    {
                        source.AppendLine($"                    {filterBinder}(_cmd);");
                    }

                    source.AppendLine("                }),");
                    source.AppendLine("            default,");
                    source.AppendLine($"            {cancellation});");
                    source.AppendLine("    }");
                    break;
                }

            case StoreOperation.BulkInsert when sqlBuilder.SupportsBulkCopy:
                EmitBulkInsert(source, method, parameters, entity, entityType, cancellation, sqlBuilder);
                break;

            // No native bulk-copy API on this dialect — compile down to the batch-insert body.
            // The method's Task<long> return accepts the body's int expressions (implicit widening).
            case StoreOperation.BulkInsert:
            case StoreOperation.InsertAll:
                {
                    // The cached descriptor owns provider SQL and binding while the runtime streams bounded,
                    // atomic chunks from the original enumerable.
                    var itemsExpression = NonNullBatchItemsExpression(method.Parameters[0]);
                    var batchDescriptor = BatchDescriptorReference(method, entity, isInsert: true);
                    if (method.Operation == StoreOperation.BulkInsert)
                    {
                        AppendHeader(source, method, parameters, isAsync: true);
                        if (method.Parameters.Count == 3)
                        {
                            source.AppendLine($"        if ({method.Parameters[1].Identifier} is not null) throw new global::System.InvalidOperationException(\"Native bulk-insert options are not supported by this provider's batch-SQL fallback.\");");
                        }
                        source.AppendLine($"        return await Inquiry.ExecuteBatchAsync({batchDescriptor}, {itemsExpression}, {cancellation}).ConfigureAwait(false);");
                    }
                    else
                    {
                        AppendHeader(source, method, parameters, isAsync: false);
                        source.AppendLine($"        return Inquiry.ExecuteBatchAsync({batchDescriptor}, {itemsExpression}, {cancellation});");
                    }
                    source.AppendLine("    }");
                    break;
                }

            case StoreOperation.UpdateAll:
                {
                    // The runtime selects the descriptor's fixed-row, array-bound, or eligible set-based path.
                    var itemsExpression = NonNullBatchItemsExpression(method.Parameters[0]);
                    var batchDescriptor = BatchDescriptorReference(method, entity, isInsert: false);
                    AppendHeader(source, method, parameters, isAsync: false);
                    source.AppendLine($"        return Inquiry.ExecuteBatchAsync({batchDescriptor}, {itemsExpression}, {cancellation});");
                    source.AppendLine("    }");
                    break;
                }

            case StoreOperation.UpdateByPredicate:
                AppendHeader(source, method, parameters, isAsync: method.PredicateUpdateReturn == PredicateUpdateReturn.Scalar);
                // Set-based UPDATE composes the active-row predicate, so its SQL carries the
                // parameterized filter term and the binder must fill it.
                EmitMutationByPredicate(source, sqlBuilder, method, fieldColumns, predicatePlan!, "_sqlUpdateWhere_" + method.MemberName, cancellation, filterBinder,
                    entityType, structMat);
                source.AppendLine("    }");
                break;

            case StoreOperation.DeleteByPredicate:
                AppendHeader(source, method, parameters, isAsync: false);
                // The SOFT form composes the full active-row predicate (it is an UPDATE); the hard form
                // drops the activeness terms but still carries the write-enforced ones, so it binds the
                // narrower write set.
                EmitMutationByPredicate(source, sqlBuilder, method, Array.Empty<ColumnData>(), predicatePlan!, "_sqlDeleteWhere_" + method.MemberName, cancellation,
                    entity.SoftDeleteColumn is not null && !method.HardDelete ? filterBinder : writeFilterBinder);
                source.AppendLine("    }");
                break;

            case StoreOperation.StoredProcedure:
                // The procedure body owns its result columns, so rows map by column name, not ordinal.
                EmitStoredProcedure(source, sqlBuilder, method, parameters, entityType, entity.NameMappedMaterializerFullName, cancellation, entities, procedureTvpBindings);
                break;

            case StoreOperation.Query:
                EmitHandwrittenQuery(source, sqlBuilder, method, parameters, cancellation, baseSelectField ?? "_sqlQuery_" + method.MemberName, queryPlan);
                break;
        }
    }

    /// <summary>
    /// Emits an <c>[InquiryQuery]</c> body. Each method parameter binds as a column of its own type,
    /// so enums, unsigned values and provider date types bind as they do in generated predicates.
    /// Collection parameters reuse the dialect's IN-list transport and optional short scalar expansion.
    /// </summary>
    private static void EmitHandwrittenQuery(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        StoreMethodData method,
        string parameters,
        string cancellation,
        string sqlField,
        ResolvedQueryPlan? queryPlan)
    {
        var hasScalarList = queryPlan?.HasScalarInList == true;
        var state = new GeneratedCommandState(method.Parameters, includeMaxParameters: hasScalarList);
        var call = method.QueryReturn switch
        {
            QueryReturnKind.List => $"QueryListAsync<{method.QueryResultTypeFqn}, {state.Type}, {method.QueryMaterializerFqn}>",
            QueryReturnKind.SingleOrDefault => $"QuerySingleOrDefaultAsync<{method.QueryResultTypeFqn}, {state.Type}, {method.QueryMaterializerFqn}>",
            QueryReturnKind.RowCount => "ExecuteAsync",
            _ => $"ExecuteScalarAsync<{method.ScalarResultType}, {state.Type}>",
        };

        // Developer parameter names are free, so the body declares no locals and the binder reads the
        // generated state, never a developer name. "this." keeps a parameter named Inquiry from hiding the store's.
        AppendHeader(source, method, parameters, isAsync: false);
        source.AppendLine($"        return this.Inquiry.{call}(");
        source.AppendLine($"            new global::Inquiry.Commands.InquiryGeneratedCommand<{state.Type}>(");
        source.AppendLine($"                {sqlField},");
        source.AppendLine($"                {state.Value},");
        source.AppendLine($"                static (global::System.Data.Common.DbCommand _c, {state.Type} _args) =>");
        source.AppendLine("                {");
        for (var i = 0; i < method.Parameters.Count - 1; i++)
        {
            var parameter = method.Parameters[i];
            if (queryPlan is not null && queryPlan.CollectionBindings.TryGetValue(i, out var collectionBinding))
            {
                var scalarList = QueryScalarListFields(method, collectionBinding);
                var reservedAfter = (method.Parameters.Count - 2) - i;
                source.AppendLine(CollectionBindingExpression(
                    sqlBuilder,
                    collectionBinding.Column,
                    collectionBinding.SqlParameterName,
                    state.Reference(i),
                    isNegatedCollection: false,
                    collectionBinding.ElementIsNullable,
                    collectionBinding.CollectionResolution,
                    GeneratedCommandState.MaxParametersReference,
                    scalarList,
                    reservedAfter,
                    usesProviderType: true,
                    indent: "                    ",
                    declaredDbType: parameter.DeclaredDbType));
                continue;
            }

            var column = new ColumnData
            {
                PropertyName = parameter.Name,
                ColumnName = parameter.Name,
                Type = parameter.ValueType!,
                Length = parameter.DeclaredLength,
                Precision = parameter.DeclaredPrecision,
                Scale = parameter.DeclaredScale,
                IsUnicode = parameter.DeclaredDbType is { } declared
                    ? !declared.StartsWith("Ansi", StringComparison.Ordinal)
                    : parameter.DeclaredIsUnicode,
            };
            source.AppendLine($"                    var _p{i} = _c.CreateParameter();");
            source.AppendLine($"                    _p{i}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(parameter.Name))}\";");
            AppendColumnParameterMetadata(source, column, sqlBuilder, $"_p{i}", "                    ", predicate: true, declaredDbType: parameter.DeclaredDbType);
            source.AppendLine($"                    _p{i}.Value = {BuildParameterValueExpression(column, state.Reference(i), sqlBuilder, parameter.IsNullable)};");
            source.AppendLine($"                    _c.Parameters.Add(_p{i});");
        }

        source.AppendLine("                }),");
        if (method.QueryReturn is QueryReturnKind.List or QueryReturnKind.SingleOrDefault)
        {
            source.AppendLine("            default,");
        }

        source.AppendLine($"            {cancellation});");
        source.AppendLine("    }");
    }

    private static void EmitRotatingUpdate(
        StringBuilder source, SqlBuilder sqlBuilder, StoreMethodData method, EntityData entity,
        string entityParameter, string entityType, string structMat, string cancellation, string? filterBinder, bool softDelete = false)
    {
        var token = entity.ConcurrencyToken!;
        var columns = softDelete
            ? entity.Keys.AsImmutableArray().Concat(new[] { token }).ToList()
            : SelectMutationColumns(entity, includeKey: true, forUpdate: true).ToList();
        columns.Add(token with { PropertyName = SqlBuildContext.RotatedTokenParameterName(entity.Columns.AsImmutableArray(), token) });
        var stateType = $"({entityType} Entity, {token.Type.DisplayName} Stamp)";
        var newStamp = token.Type.IsGuid ? "global::System.Guid.NewGuid()" : "global::System.Guid.NewGuid().ToString(\"D\")";
        source.AppendLine($"        var _newStamp = {newStamp};");
        source.AppendLine(method.ReturnsEntity
            ? $"        var _result = await Inquiry.QueryGeneratedSingleOrDefaultAsync<{entityType}, {stateType}, {structMat}>("
            : "        var _rows = await Inquiry.ExecuteAsync(");
        source.AppendLine($"            new global::Inquiry.Commands.InquiryGeneratedCommand<{stateType}>(");
        string sqlField;
        if (softDelete)
        {
            sqlField = method.ReturnsEntity ? "_sqlSoftDeleteReturning" : "_sqlDeleteByKey";
        }
        else
        {
            sqlField = method.ReturnsEntity ? "_sqlUpdateReturning" : "_sqlUpdate";
        }

        source.AppendLine($"                {sqlField},");
        source.AppendLine($"                ({entityParameter}, _newStamp),");
        AppendBinderLambda(source, sqlBuilder, "_state", columns,
            i => i == columns.Count - 1 ? "_state.Stamp" : $"_state.Entity.{columns[i].PropertyName}",
            "                ", trailingComma: false, filterBinder: filterBinder, predicateColumnCount: softDelete ? columns.Count - 1 : 0);
        source.AppendLine("            ),");
        if (method.ReturnsEntity)
        {
            source.AppendLine("            default,");
        }

        source.AppendLine($"            {cancellation}).ConfigureAwait(false);");
        if (method.ReturnsEntity)
        {
            source.AppendLine("        if (_result is null && Inquiry.ThrowOnConcurrencyConflict) throw new global::Inquiry.InquiryConcurrencyException();");
            source.AppendLine("        return _result;");
        }
        else
        {
            AppendConcurrencyConflictGuard(source, "        ");
            source.AppendLine("        return _rows > 0;");
        }
    }

    // ---- Private emit helpers ----

    private static void EmitFastExecuteFromEntity(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        string sqlField,
        EntityData entity,
        string entityParameter,
        string entityType,
        string cancellation,
        string indent,
        bool includeKey,
        bool returnRowsAffectedAsBool,
        bool forUpdate = false,
        string? filterBinder = null,
        ColumnData[]? columnsOverride = null)
    {
        var columns = columnsOverride ?? SelectMutationColumns(entity, includeKey, forUpdate);

        // a bool-returning mutation on a token entity captures the row count so a 0-row conflict can
        // (when the runtime option is set) throw instead of silently returning false.
        if (returnRowsAffectedAsBool && entity.ConcurrencyToken is not null)
        {
            source.AppendLine($"{indent}var _rows = await Inquiry.ExecuteAsync(");
            source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{entityType}>(");
            source.AppendLine($"{indent}        {sqlField},");
            source.AppendLine($"{indent}        {entityParameter},");
            AppendBinderLambda(source, sqlBuilder, "_e", columns, i => $"_e.{columns[i].PropertyName}", indent + "        ", trailingComma: false, filterBinder: filterBinder);
            source.AppendLine($"{indent}    ),");
            source.AppendLine($"{indent}    {cancellation}).ConfigureAwait(false);");
            AppendConcurrencyConflictGuard(source, indent);
            source.AppendLine($"{indent}return _rows > 0;");
            return;
        }

        var awaitPrefix = returnRowsAffectedAsBool ? "await " : string.Empty;
        var returnSuffix = returnRowsAffectedAsBool ? ".ConfigureAwait(false) > 0" : string.Empty;

        source.AppendLine($"{indent}return {awaitPrefix}Inquiry.ExecuteAsync(");
        source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{entityType}>(");
        source.AppendLine($"{indent}        {sqlField},");
        source.AppendLine($"{indent}        {entityParameter},");
        AppendBinderLambda(source, sqlBuilder, "_e", columns, i => $"_e.{columns[i].PropertyName}", indent + "        ", trailingComma: false, filterBinder: filterBinder);
        source.AppendLine($"{indent}    ),");
        source.AppendLine($"{indent}    {cancellation}){returnSuffix};");
    }

    /// <summary>
    /// Emits the optimistic-concurrency conflict guard for a captured <c>_rows</c> count — a 0-row
    /// mutation on a token entity throws <c>global::Inquiry.InquiryConcurrencyException</c> only
    /// when the runtime option is enabled (gated at the call site so non-token entities are unaffected).
    /// </summary>
    private static void AppendConcurrencyConflictGuard(StringBuilder source, string indent)
        => source.AppendLine($"{indent}if (_rows == 0 && Inquiry.ThrowOnConcurrencyConflict) throw new global::Inquiry.InquiryConcurrencyException();");

    /// <summary>
    /// Builds the C# expression assigned to <c>DbParameter.Value</c>. Non-enum columns use a simple
    /// null-coalesce; enum columns coerce to the underlying integer type so providers that reject
    /// unmapped enums (e.g. Npgsql) see the same primitive value the reflection binder would.
    /// </summary>
    /// <summary>
    /// The DbType expression to assign on a bound parameter, or null when none applies: a converter
    /// column uses its provider type, an enum-as-string column binds a string, otherwise
    /// the column's own mapping.
    /// </summary>
    private static string? ResolveDbType(ColumnData column, SqlBuilder sqlBuilder)
    {
        if (column.Converter is { } converter)
        {
            return converter.ProviderType is { } providerType
                ? sqlBuilder.MapDbTypeExpression(providerType, column.IsUnicode)
                : sqlBuilder.MapDbTypeExpressionForSpecialType(converter.ProviderSpecialType, column.IsUnicode);
        }

        if (column.EnumAsString)
        {
            return column.IsUnicode
                ? "global::System.Data.DbType.String"
                : "global::System.Data.DbType.AnsiString";
        }

        return sqlBuilder.MapDbTypeExpression(column.Type, column.IsUnicode);
    }

    /// <summary>
    /// Emits <c>Size</c> (variable-length string) or <c>Precision</c>+<c>Scale</c> (decimal) on a
    /// <b>predicate</b> parameter (a WHERE/comparison value), but only on dialects whose plan cache keys on
    /// parameter metadata (<see cref="SqlBuilder.EmitsParameterSizePrecision"/>) and only when the column
    /// declares the value via <c>[InquiryColumn(Length/Precision/Scale)]</c>. A declared size keeps the
    /// emitted <c>sp_executesql</c> signature stable across value lengths so high-cardinality string/decimal
    /// predicates don't flood the plan cache.
    /// <para>
    /// Deliberately NOT called on value-write parameters (INSERT/UPDATE binders): <c>Size</c> on a write
    /// parameter makes SqlClient silently truncate an over-length value client-side, turning a loud server
    /// truncation error into silent data loss. Undeclared-length columns keep provider inference (no invented
    /// default). IN/NOT IN list elements are not covered here — they would need the size threaded through the
    /// <c>InquiryInExpansion</c> runtime helper.
    /// </para>
    /// </summary>
    private static void AppendSizePrecision(StringBuilder source, ColumnData column, SqlBuilder sqlBuilder, string paramVar, string indent)
    {
        if (!sqlBuilder.EmitsParameterSizePrecision)
        {
            return;
        }

        if (IsStringParameter(column))
        {
            // nvarchar tops out at 4000 chars, varchar at 8000; a declared length beyond that maps to a MAX
            // column whose width isn't fixed, so leave it to inference rather than pinning a wrong Size.
            // Length is never validated to a range upstream, so this guard also keeps Size sane.
            var maxSize = column.IsUnicode ? 4000 : 8000;
            if (column.Length > 0 && column.Length <= maxSize)
            {
                source.AppendLine($"{indent}{paramVar}.Size = {column.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)};");
            }
        }
        else if (IsDecimalParameter(column)
            && column.Precision is > 0 and <= 38
            && column.Scale >= 0 && column.Scale <= column.Precision)
        {
            // DbParameter.Precision/Scale are byte; Precision/Scale are not range-validated upstream, so the
            // guard above (SQL Server's max decimal precision is 38) keeps the emitted literals in byte range
            // and the scale within the precision.
            source.AppendLine($"{indent}{paramVar}.Precision = {column.Precision.ToString(System.Globalization.CultureInfo.InvariantCulture)};");
            source.AppendLine($"{indent}{paramVar}.Scale = {column.Scale.ToString(System.Globalization.CultureInfo.InvariantCulture)};");
        }
    }

    /// <summary>Emits provider type metadata shared by every column-backed parameter.</summary>
    private static void AppendColumnParameterMetadata(
        StringBuilder source,
        ColumnData column,
        SqlBuilder sqlBuilder,
        string paramVar,
        string indent,
        bool predicate,
        bool usesProviderType = true,
        string? declaredDbType = null)
    {
        var dbType = declaredDbType is null ? ResolveDbType(column, sqlBuilder) : sqlBuilder.MapDeclaredDbTypeExpression(declaredDbType);
        if (dbType is not null)
        {
            source.AppendLine($"{indent}{paramVar}.DbType = {dbType};");
        }

        if (usesProviderType && sqlBuilder.BuildProviderParameterMetadata(paramVar, column) is { } providerMetadata)
        {
            source.AppendLine($"{indent}{providerMetadata}");
        }

        if (predicate)
        {
            AppendSizePrecision(source, column, sqlBuilder, paramVar, indent);
        }
    }

    /// <summary>
    /// Returns the <c>Inquiry.Parameters.InquiryParameter</c> constructor-argument suffix
    /// (e.g. <c>, size: 64</c> or <c>, precision: 18, scale: 2</c>) carrying a <b>predicate</b> key
    /// parameter's declared <c>Size</c>/<c>Precision</c>/<c>Scale</c>. Used by the eager-load key binders,
    /// which build their parameters inline in an array initializer (no <c>_p</c> variable to set after
    /// construction, so <see cref="AppendSizePrecision"/>'s statement form does not apply). Gating is
    /// identical to <see cref="AppendSizePrecision"/>: SQL Server only, declared only, range-gated. Returns
    /// <see cref="string.Empty"/> when nothing should be emitted.
    /// </summary>
    private static string BuildSizePrecisionArgs(ColumnData column, SqlBuilder sqlBuilder)
    {
        if (!sqlBuilder.EmitsParameterSizePrecision)
        {
            return string.Empty;
        }

        if (IsStringParameter(column))
        {
            var maxSize = column.IsUnicode ? 4000 : 8000;
            if (column.Length > 0 && column.Length <= maxSize)
            {
                return $", size: {column.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            }
        }
        else if (IsDecimalParameter(column)
            && column.Precision is > 0 and <= 38
            && column.Scale >= 0 && column.Scale <= column.Precision)
        {
            var precision = column.Precision.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var scale = column.Scale.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return $", precision: {precision}, scale: {scale}";
        }

        return string.Empty;
    }

    // The parameter's effective provider type is what the plan-cache signature is built from: a converter
    // binds its provider primitive, enum-as-string binds a string, and everything else binds its CLR type.
    private static bool IsStringParameter(ColumnData column)
        => column.Converter is { } converter
            ? converter.ProviderSpecialType == SpecialType.System_String
            : column.EnumAsString || column.Type.SpecialType == SpecialType.System_String;

    private static bool IsDecimalParameter(ColumnData column)
        => column.Converter is { } converter
            ? converter.ProviderSpecialType == SpecialType.System_Decimal
            : !column.Type.IsEnum && column.Type.SpecialType == SpecialType.System_Decimal;

    private static string BuildParameterValueExpression(ColumnData column, string accessor, SqlBuilder sqlBuilder, bool? sourceIsNullable = null)
    {
        var isNullable = sourceIsNullable ?? column.Type.IsNullable;
        // a converter column binds ToProvider(value); a null nullable model → NULL (converter not called).
        if (column.Converter is { } converter)
        {
            // converters are stateless; bind through the shared cached instance instead of allocating one per bind.
            var toProvider = ConverterInvocationEmitter.ToProvider(converter, NonNullableValueExpression(column.Type, accessor, sourceIsNullable));
            // An unsigned/sbyte provider type is bound via its same-width storage partner (DbTypeMapper maps
            // the provider DbType to that signed/byte type): SqlClient rejects DbType.UInt*/SByte and would
            // overflow on a checked Convert past the signed max, so reinterpret the bit pattern with unchecked().
            var bridged = BridgeProviderValue(sqlBuilder, converter.ProviderType, converter.ProviderSpecialType, converter.ProviderTypeDisplay, toProvider);
            var providerValue = ReinterpretUnsignedProviderValue(converter.ProviderSpecialType, bridged);
            return isNullable
                ? $"{accessor} is null ? global::System.DBNull.Value : (object){providerValue}"
                : $"(object){providerValue}";
        }

        // enum-as-string binds the enum's member name (a string). A null nullable-enum → NULL.
        if (column.EnumAsString)
        {
            return isNullable
                ? $"{accessor}.HasValue ? (object){accessor}.Value.ToString() : global::System.DBNull.Value"
                : $"(object){accessor}.ToString()";
        }

        if (!column.Type.IsEnum)
        {
            // Unsigned/sbyte plain columns are reinterpreted to the same-width signed type.
            // DbType.SByte/UInt16/UInt32/UInt64 are rejected by SqlClient; storing via the signed
            // partner is lossless (same bit pattern) and the materializer reverses the cast on read.
            var reinterpretedValue = column.Type.SpecialType switch
            {
                SpecialType.System_SByte => isNullable
                    ? $"{accessor}.HasValue ? (object)unchecked((byte){accessor}.Value) : global::System.DBNull.Value"
                    : $"(object)unchecked((byte){accessor})",
                SpecialType.System_UInt16 => isNullable
                    ? $"{accessor}.HasValue ? (object)unchecked((short){accessor}.Value) : global::System.DBNull.Value"
                    : $"(object)unchecked((short){accessor})",
                SpecialType.System_UInt32 => isNullable
                    ? $"{accessor}.HasValue ? (object)unchecked((int){accessor}.Value) : global::System.DBNull.Value"
                    : $"(object)unchecked((int){accessor})",
                SpecialType.System_UInt64 => isNullable
                    ? $"{accessor}.HasValue ? (object)unchecked((long){accessor}.Value) : global::System.DBNull.Value"
                    : $"(object)unchecked((long){accessor})",
                _ => null,
            };
            if (reinterpretedValue is not null)
            {
                return reinterpretedValue;
            }

            var nonNullable = NonNullableValueExpression(column.Type, accessor, sourceIsNullable);
            var bridged = BridgeProviderValue(sqlBuilder, column.Type, column.Type.SpecialType, column.Type.NonNullableDisplayName, nonNullable);
            if (bridged == nonNullable)
            {
                return $"(object?){accessor} ?? global::System.DBNull.Value";
            }

            return isNullable
                ? $"{accessor}.HasValue ? (object){bridged} : global::System.DBNull.Value"
                : $"(object){bridged}";
        }

        // Enum columns: cast to the underlying integer type. Unsigned/sbyte underlyings are bound
        // via their signed same-width partner (matching DbTypeMapper) using unchecked() so out-of-range
        // values (e.g. SampleEnumUInt32.AboveIntMax) are preserved as bit patterns rather than throwing.
        var underlying = column.Type.EnumUnderlyingSpecialType switch
        {
            SpecialType.System_Byte => ("byte", false),
            SpecialType.System_SByte => ("byte", true),   // reinterpret: sbyte ↔ byte
            SpecialType.System_Int16 => ("short", false),
            SpecialType.System_UInt16 => ("short", true),   // reinterpret: ushort ↔ short
            SpecialType.System_Int32 => ("int", false),
            SpecialType.System_UInt32 => ("int", true),   // reinterpret: uint ↔ int
            SpecialType.System_Int64 => ("long", false),
            SpecialType.System_UInt64 => ("long", true),   // reinterpret: ulong ↔ long
            _ => ("int", false),
        };
        var (typeName, needsUnchecked) = underlying;
        var castExpr = needsUnchecked ? $"unchecked(({typeName}){accessor})" : $"({typeName}){accessor}";
        var castExprValue = needsUnchecked ? $"unchecked(({typeName}){accessor}.Value)" : $"({typeName}){accessor}.Value";
        return isNullable
            ? $"{accessor}.HasValue ? (object){castExprValue} : global::System.DBNull.Value"
            : $"(object){castExpr}";
    }

    /// <summary>
    /// Returns the value expression for a DateOnly or TimeOnly procedure input when the dialect binds it
    /// as another CLR type (Oracle: DateTime and TimeSpan), or null when the value binds as it is.
    /// </summary>
    private static string? BridgeProcedureValue(SqlBuilder sqlBuilder, ParameterData parameter)
    {
        var isDateOnly = parameter.DbTypeExpression == "global::System.Data.DbType.Date";
        var isTimeOnly = parameter.DbTypeExpression == "global::System.Data.DbType.Time";
        if (!isDateOnly && !isTimeOnly)
        {
            return null;
        }

        var accessor = parameter.IsNullable ? parameter.Identifier + ".Value" : parameter.Identifier;
        var bridged = sqlBuilder.BuildParameterValueExpression(new ParameterValueExpressionContext(
            accessor,
            parameter.NonNullableComparisonDisplay,
            SpecialType.None,
            ProviderIsDateOnly: isDateOnly,
            ProviderIsTimeOnly: isTimeOnly));
        if (bridged == accessor)
        {
            return null;
        }

        return parameter.IsNullable
            ? $"{parameter.Identifier}.HasValue ? (object){bridged} : global::System.DBNull.Value"
            : $"(object){bridged}";
    }

    private static string BridgeProviderValue(SqlBuilder sqlBuilder, TypeData? providerType, SpecialType specialType, string providerTypeName, string valueExpression)
        => sqlBuilder.BuildParameterValueExpression(new ParameterValueExpressionContext(
            valueExpression,
            providerTypeName,
            specialType,
            ProviderIsDateOnly: providerType?.IsDateOnly == true,
            ProviderIsTimeOnly: providerType?.IsTimeOnly == true,
            ProviderIsDateTimeOffset: providerType?.NonNullableDisplayName == "global::System.DateTimeOffset"));

    private static string BulkFieldTypeExpression(ColumnData column, SqlBuilder sqlBuilder)
        => $"typeof({BulkFieldTypeName(column, sqlBuilder)})";

    private static string BulkFieldTypeName(ColumnData column, SqlBuilder sqlBuilder)
    {
        TypeData? providerType;
        SpecialType providerSpecialType;
        string providerTypeName;

        if (column.Converter is { } converter)
        {
            providerType = converter.ProviderType;
            providerSpecialType = converter.ProviderSpecialType;
            providerTypeName = converter.ProviderType?.NonNullableDisplayName ?? converter.ProviderTypeDisplay;
        }
        else if (column.EnumAsString)
        {
            return "global::System.String";
        }
        else if (column.Type.IsEnum)
        {
            providerType = null;
            providerSpecialType = column.Type.EnumUnderlyingSpecialType;
            providerTypeName = SpecialTypeName(providerSpecialType);
        }
        else
        {
            providerType = column.Type;
            providerSpecialType = column.Type.SpecialType;
            providerTypeName = column.Type.NonNullableDisplayName;
        }

        // BuildParameterValueExpression reinterprets these unsupported unsigned ADO primitives
        // after any provider bridge, so metadata must describe the signed storage partner too.
        var reinterpretedType = providerSpecialType switch
        {
            SpecialType.System_SByte => "global::System.Byte",
            SpecialType.System_UInt16 => "global::System.Int16",
            SpecialType.System_UInt32 => "global::System.Int32",
            SpecialType.System_UInt64 => "global::System.Int64",
            _ => null,
        };
        if (reinterpretedType is not null)
        {
            return reinterpretedType;
        }

        var context = new ParameterValueExpressionContext(
            "_value",
            providerTypeName,
            providerSpecialType,
            ProviderIsDateOnly: providerType?.IsDateOnly == true,
            ProviderIsTimeOnly: providerType?.IsTimeOnly == true,
            ProviderIsDateTimeOffset: providerType?.NonNullableDisplayName == "global::System.DateTimeOffset");
        return sqlBuilder.BuildParameterValueTypeName(context);
    }

    private static string BuildBulkTypedValueExpression(ColumnData column, string accessor, SqlBuilder sqlBuilder)
    {
        if (column.Converter is { } converter)
        {
            var toProvider = ConverterInvocationEmitter.ToProvider(converter, NonNullableValueExpression(column.Type, accessor));
            var bridged = BridgeProviderValue(sqlBuilder, converter.ProviderType, converter.ProviderSpecialType, converter.ProviderTypeDisplay, toProvider);
            return ReinterpretUnsignedProviderValue(converter.ProviderSpecialType, bridged);
        }

        if (column.EnumAsString)
        {
            return NonNullableValueExpression(column.Type, accessor) + ".ToString()";
        }

        if (!column.Type.IsEnum)
        {
            var value = NonNullableValueExpression(column.Type, accessor);
            var bridged = BridgeProviderValue(sqlBuilder, column.Type, column.Type.SpecialType, column.Type.NonNullableDisplayName, value);
            return ReinterpretUnsignedProviderValue(column.Type.SpecialType, bridged);
        }

        var typeName = column.Type.EnumUnderlyingSpecialType switch
        {
            SpecialType.System_Byte => "byte",
            SpecialType.System_SByte => "byte",
            SpecialType.System_Int16 => "short",
            SpecialType.System_UInt16 => "short",
            SpecialType.System_Int32 => "int",
            SpecialType.System_UInt32 => "int",
            SpecialType.System_Int64 => "long",
            SpecialType.System_UInt64 => "long",
            _ => "int",
        };
        var enumValue = NonNullableValueExpression(column.Type, accessor);
        return column.Type.EnumUnderlyingSpecialType is SpecialType.System_SByte
            or SpecialType.System_UInt16
            or SpecialType.System_UInt32
            or SpecialType.System_UInt64
            ? $"unchecked(({typeName}){enumValue})"
            : $"({typeName}){enumValue}";
    }

    /// <summary>
    /// Reinterprets an unsigned/sbyte converter provider value to the same-width storage type the
    /// provider accepts (sbyte→byte, ushort→short, uint→int, ulong→long) via <c>unchecked()</c>,
    /// matching <see cref="Infrastructure.DbTypeMapper"/>. Returns the expression unchanged for
    /// signed and non-integer provider types.
    /// </summary>
    private static string ReinterpretUnsignedProviderValue(SpecialType providerSpecialType, string valueExpression)
        => providerSpecialType switch
        {
            SpecialType.System_SByte => $"unchecked((byte)({valueExpression}))",
            SpecialType.System_UInt16 => $"unchecked((short)({valueExpression}))",
            SpecialType.System_UInt32 => $"unchecked((int)({valueExpression}))",
            SpecialType.System_UInt64 => $"unchecked((long)({valueExpression}))",
            _ => valueExpression,
        };

    private static void EmitFastExecuteFromKeys(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        string sqlField,
        EquatableArray<ColumnData> keyColumns,
        EquatableArray<ParameterData> methodParameters,
        string cancellation,
        string indent,
        bool emitConcurrencyGuard = false,
        string? filterBinder = null,
        ColumnData? rotatedToken = null)
    {
        if (rotatedToken is not null)
        {
            var columns = keyColumns.AsImmutableArray().Concat(new[] { rotatedToken }).ToArray();
            var newStamp = rotatedToken.Type.IsGuid ? "global::System.Guid.NewGuid()" : "global::System.Guid.NewGuid().ToString(\"D\")";
            var arguments = Take(methodParameters, keyColumns.Count).Select(p => p.Identifier).Concat(new[] { newStamp });
            var types = Take(methodParameters, keyColumns.Count).Select(p => p.TypeDisplay).Concat(new[] { rotatedToken.Type.DisplayName });
            var stateType = "(" + string.Join(", ", types) + ")";
            source.AppendLine($"{indent}return await Inquiry.ExecuteAsync(");
            source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{stateType}>(");
            source.AppendLine($"{indent}        {sqlField},");
            source.AppendLine($"{indent}        ({string.Join(", ", arguments)}),");
            AppendBinderLambda(source, sqlBuilder, "_state", columns, i => $"_state.Item{i + 1}", indent + "        ", trailingComma: false, filterBinder: filterBinder, predicateColumnCount: keyColumns.Count);
            source.AppendLine($"{indent}    ),");
            source.AppendLine($"{indent}    {cancellation}).ConfigureAwait(false) > 0;");
            return;
        }

        // when the entity has a concurrency token, capture the row count and gate a conflict throw on
        // the runtime option; otherwise emit the original inline `… > 0` tail (byte-identical to before).
        var capture = emitConcurrencyGuard ? "var _rows = await Inquiry.ExecuteAsync(" : "return await Inquiry.ExecuteAsync(";
        var tail = emitConcurrencyGuard ? ").ConfigureAwait(false);" : ").ConfigureAwait(false) > 0;";

        if (keyColumns.Count == 1)
        {
            var keyParamName = methodParameters[0].Identifier;
            source.AppendLine($"{indent}{capture}");
            source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{methodParameters[0].TypeDisplay}>(");
            source.AppendLine($"{indent}        {sqlField},");
            source.AppendLine($"{indent}        {keyParamName},");
            AppendBinderLambda(source, sqlBuilder, "_key", keyColumns.AsImmutableArray(), _ => "_key", indent + "        ", emitSizePrecision: true, trailingComma: false, filterBinder: filterBinder);
            source.AppendLine($"{indent}    ),");
            source.AppendLine($"{indent}    {cancellation}{tail}");
        }
        else
        {
            var tupleArgs = string.Join(", ", Take(methodParameters, keyColumns.Count).Select(p => p.Identifier));
            var tupleType = "(" + string.Join(", ", Take(methodParameters, keyColumns.Count).Select(p => p.TypeDisplay)) + ")";
            source.AppendLine($"{indent}{capture}");
            source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{tupleType}>(");
            source.AppendLine($"{indent}        {sqlField},");
            source.AppendLine($"{indent}        ({tupleArgs}),");
            AppendBinderLambda(source, sqlBuilder, "_keys", keyColumns.AsImmutableArray(), i => $"_keys.Item{i + 1}", indent + "        ", emitSizePrecision: true, trailingComma: false, filterBinder: filterBinder);
            source.AppendLine($"{indent}    ),");
            source.AppendLine($"{indent}    {cancellation}{tail}");
        }

        if (emitConcurrencyGuard)
        {
            AppendConcurrencyConflictGuard(source, indent);
            source.AppendLine($"{indent}return _rows > 0;");
        }
    }

    /// <summary>
    /// Emits a <c>static (_cmd, &lt;lambdaParam&gt;) =&gt; { … }</c> binder that writes one
    /// <c>DbParameter</c> per column straight into the <c>DbCommand</c>. <paramref name="accessor"/>
    /// yields the value expression for column <c>i</c>. <paramref name="emitSizePrecision"/> is set only
    /// when the bound columns are <b>predicate</b> values (key/field lookups, deletes) — never write
    /// values (insert/update/upsert) — because <c>Size</c> on a write parameter silently truncates an
    /// over-length value (see <see cref="AppendSizePrecision"/>). It defaults to <see langword="false"/>
    /// so a new caller that forgets to classify itself fails safe (no truncation, just no optimization).
    /// Mixed binders use <paramref name="predicateColumnCount"/> for leading keys and keep write values unsized.
    /// </summary>
    private static void AppendBinderLambda(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        string lambdaParam,
        IReadOnlyList<ColumnData> columns,
        Func<int, string> accessor,
        string indent,
        bool emitSizePrecision = false,
        bool trailingComma = true,
        string? filterBinder = null,
        int predicateColumnCount = 0)
    {
        source.AppendLine($"{indent}static (_cmd, {lambdaParam}) =>");
        source.AppendLine($"{indent}{{");
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            source.AppendLine($"{indent}    var _p{i} = _cmd.CreateParameter();");
            source.AppendLine($"{indent}    _p{i}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(column.PropertyName))}\";");
            AppendColumnParameterMetadata(source, column, sqlBuilder, $"_p{i}", indent + "    ", emitSizePrecision || i < predicateColumnCount);
            source.AppendLine($"{indent}    _p{i}.Value = {BuildParameterValueExpression(column, accessor(i), sqlBuilder)};");
            source.AppendLine($"{indent}    _cmd.Parameters.Add(_p{i});");
        }
        if (filterBinder is not null)
        {
            source.AppendLine($"{indent}    {filterBinder}(_cmd);");
        }
        source.AppendLine($"{indent}}}{(trailingComma ? "," : string.Empty)}");
    }

    private static void AppendSingleParameterGeneratedCommand(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        string sqlField,
        string stateType,
        string stateValue,
        string parameterName,
        ColumnData column,
        string indent)
    {
        source.AppendLine($"{indent}new global::Inquiry.Commands.InquiryGeneratedCommand<{stateType}>(");
        source.AppendLine($"{indent}    {sqlField},");
        source.AppendLine($"{indent}    {stateValue},");
        source.AppendLine($"{indent}    static (global::System.Data.Common.DbCommand _cmd, {stateType} _arg) =>");
        source.AppendLine($"{indent}    {{");
        source.AppendLine($"{indent}        var _p = _cmd.CreateParameter();");
        source.AppendLine($"{indent}        _p.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(parameterName))}\";");
        AppendColumnParameterMetadata(source, column, sqlBuilder, "_p", indent + "        ", predicate: true);
        source.AppendLine($"{indent}        _p.Value = {BuildParameterValueExpression(column, "_arg", sqlBuilder)};");
        source.AppendLine($"{indent}        _cmd.Parameters.Add(_p);");
        source.AppendLine($"{indent}    }}),");
    }

    private static void EmitFastQuerySingleByKeys(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        string entityType,
        string structMat,
        string sqlField,
        EquatableArray<ColumnData> keyColumns,
        EquatableArray<ParameterData> methodParameters,
        string cancellation,
        string indent,
        string? filterBinder = null,
        bool isAwait = true)
    {
        var prefix = isAwait ? "return await " : "return ";
        var suffix = isAwait ? ").ConfigureAwait(false);" : ");";
        if (keyColumns.Count == 1)
        {
            var keyParam = methodParameters[0];
            source.AppendLine($"{indent}{prefix}Inquiry.QueryGeneratedSingleOrDefaultAsync<{entityType}, {keyParam.TypeDisplay}, {structMat}>(");
            source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{keyParam.TypeDisplay}>(");
            source.AppendLine($"{indent}        {sqlField},");
            source.AppendLine($"{indent}        {keyParam.Identifier},");
            AppendBinderLambda(source, sqlBuilder, "_key", keyColumns.AsImmutableArray(), _ => "_key", indent + "        ", emitSizePrecision: true, trailingComma: false, filterBinder: filterBinder);
            source.AppendLine($"{indent}    ),");
            source.AppendLine($"{indent}    default,");
            source.AppendLine($"{indent}    {cancellation}{suffix}");
            return;
        }

        var tupleArgs = string.Join(", ", Take(methodParameters, keyColumns.Count).Select(p => p.Identifier));
        var tupleType = "(" + string.Join(", ", Take(methodParameters, keyColumns.Count).Select(p => p.TypeDisplay)) + ")";
        source.AppendLine($"{indent}{prefix}Inquiry.QueryGeneratedSingleOrDefaultAsync<{entityType}, {tupleType}, {structMat}>(");
        source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{tupleType}>(");
        source.AppendLine($"{indent}        {sqlField},");
        source.AppendLine($"{indent}        ({tupleArgs}),");
        AppendBinderLambda(source, sqlBuilder, "_keys", keyColumns.AsImmutableArray(), i => $"_keys.Item{i + 1}", indent + "        ", emitSizePrecision: true, trailingComma: false, filterBinder: filterBinder);
        source.AppendLine($"{indent}    ),");
        source.AppendLine($"{indent}    default,");
        source.AppendLine($"{indent}    {cancellation}{suffix}");
    }

    private static void EmitFastQueryByFields(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        EquatableArray<ParameterData> methodParameters,
        IReadOnlyList<ColumnData> fieldColumns,
        string entityType,
        string structMat,
        string cancellation,
        string indent,
        string? sqlField = null,
        bool returnsList = true,
        string? filterBinder = null)
    {
        sqlField ??= "_sqlSelectBy_" + BuildFieldSuffix(fieldColumns);
        var queryMethod = returnsList ? "QueryListAsync" : "QueryAsync";
        if (fieldColumns.Count == 1)
        {
            var fieldParam = methodParameters[0];
            source.AppendLine($"{indent}return Inquiry.{queryMethod}<{entityType}, {fieldParam.TypeDisplay}, {structMat}>(");
            source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{fieldParam.TypeDisplay}>(");
            source.AppendLine($"{indent}        {sqlField},");
            source.AppendLine($"{indent}        {fieldParam.Identifier},");
            AppendBinderLambda(source, sqlBuilder, "_arg", fieldColumns, _ => "_arg", indent + "        ", emitSizePrecision: true, trailingComma: false, filterBinder: filterBinder);
            source.AppendLine($"{indent}    ),");
            source.AppendLine($"{indent}    default,");
            source.AppendLine($"{indent}    {cancellation});");
            return;
        }

        var tupleArgs = string.Join(", ", Take(methodParameters, fieldColumns.Count).Select(p => p.Identifier));
        var tupleType = "(" + string.Join(", ", Take(methodParameters, fieldColumns.Count).Select(p => p.TypeDisplay)) + ")";
        source.AppendLine($"{indent}return Inquiry.{queryMethod}<{entityType}, {tupleType}, {structMat}>(");
        source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{tupleType}>(");
        source.AppendLine($"{indent}        {sqlField},");
        source.AppendLine($"{indent}        ({tupleArgs}),");
        AppendBinderLambda(source, sqlBuilder, "_args", fieldColumns, i => $"_args.Item{i + 1}", indent + "        ", emitSizePrecision: true, trailingComma: false, filterBinder: filterBinder);
        source.AppendLine($"{indent}    ),");
        source.AppendLine($"{indent}    default,");
        source.AppendLine($"{indent}    {cancellation});");
    }

    /// <summary>
    /// Emits a <c>SelectOneByField</c> body. The SQL reads at most two rows; a second row throws with
    /// the store method and field in the message.
    /// </summary>
    private static void EmitSelectOneByField(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        StoreMethodData method,
        ColumnData fieldColumn,
        string entityType,
        string structMat,
        string cancellation,
        string sqlField,
        string? storeName,
        string? filterBinder)
    {
        var fieldParam = method.Parameters[0];
        var qualifiedName = storeName is null ? method.Name : storeName + "." + method.Name;
        var message = $"Store method '{qualifiedName}' expects at most one row with a matching '{fieldColumn.PropertyName}', but more than one row matched.";
        var rows = LocalName(method, "_rows");
        source.AppendLine($"        var {rows} = await Inquiry.QueryListAsync<{entityType}, {fieldParam.TypeDisplay}, {structMat}>(");
        source.AppendLine($"            new global::Inquiry.Commands.InquiryGeneratedCommand<{fieldParam.TypeDisplay}>(");
        source.AppendLine($"                {sqlField},");
        source.AppendLine($"                {fieldParam.Identifier},");
        AppendBinderLambda(source, sqlBuilder, "_arg", new[] { fieldColumn }, _ => "_arg", "                ", emitSizePrecision: true, trailingComma: false, filterBinder: filterBinder);
        source.AppendLine("            ),");
        source.AppendLine("            default,");
        source.AppendLine($"            {cancellation},");
        source.AppendLine("            capacityHint: 2).ConfigureAwait(false);");
        source.AppendLine($"        if ({rows}.Count > 1) throw new global::System.InvalidOperationException({GeneratorHelpers.Literal(message)});");
        source.AppendLine($"        return {rows}.Count == 0 ? null : {rows}[0];");
    }

    /// <summary>
    /// Emits a <c>SelectAllByPredicate</c> body. Predicate methods route through an immutable generated
    /// command with a static binder, covering both scalar binding and the IN command-text rewrite (the binder runs after the
    /// pipeline assigns the command text, which is what lets <c>global::Inquiry.Parameters.InquiryInExpansion</c>
    /// expand the sentinel). Buffered methods use the list overload; streaming ones use QueryAsync.
    /// </summary>
    private static void EmitSelectAllByPredicate(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        StoreMethodData method,
        ResolvedPredicatePlan plan,
        ResolvedSelectPlan? selectPlan,
        string entityType,
        string structMat,
        string cancellation,
        string? filterBinder = null)
    {
        var paged = selectPlan?.Pagination == Pagination.Offset;
        var sqlField = selectPlan?.SqlFieldName ?? "_sqlPredicate_" + method.MemberName;
        if (paged)
        {
            var offsetArg = method.Parameters[method.Parameters.Count - 3].Identifier;
            var limitArg = method.Parameters[method.Parameters.Count - 2].Identifier;
            source.AppendLine($"        if ({offsetArg} < 0) throw new global::System.ArgumentOutOfRangeException(nameof({offsetArg}), {offsetArg}, \"Pagination offset must be >= 0.\");");
            source.AppendLine($"        if ({limitArg} <= 0) throw new global::System.ArgumentOutOfRangeException(nameof({limitArg}), {limitArg}, \"Pagination limit must be > 0.\");");
        }

        if (method.ReturnsPagedResult)
        {
            AppendGridCommandText(source, sqlBuilder, new List<string> { sqlField, "_sqlCount_" + method.MemberName });
            sqlField = "_sql";
        }

        EmitPredicateBoundCommand(source, sqlBuilder, method, plan, sqlField, filterBinder, includePaging: paged);
        var state = new GeneratedCommandState(method.Parameters, includeMaxParameters: plan.Bindings.Any(binding => binding.IsCollection));

        var capacity = paged ? $", capacityHint: {method.Parameters[method.Parameters.Count - 2].Identifier}" : string.Empty;
        if (method.ReturnsPagedResult)
        {
            AppendPagedResultGridReads(source, state, entityType, structMat, cancellation);
        }
        else if (method.ReturnsList)
        {
            source.AppendLine($"        return Inquiry.QueryListAsync<{entityType}, {state.Type}, {structMat}>(_cmd, default, {cancellation}{capacity});");
        }
        else
        {
            source.AppendLine($"        return Inquiry.QueryAsync<{entityType}, {state.Type}, {structMat}>(_cmd, default, {cancellation});");
        }
    }

    /// <summary>
    /// Emits an existence test body ([InquiryExists]): the EXISTS scalar query, returned as a
    /// <c>Task&lt;bool&gt;</c> through the runtime scalar path (1/0 → bool). With no criteria there are no
    /// parameters to bind, so the command uses a no-op binder; otherwise the
    /// predicate binder runs after the pipeline assigns the command text (as for predicate selects).
    /// </summary>
    private static void EmitExists(StringBuilder source, SqlBuilder sqlBuilder, StoreMethodData method, ResolvedPredicatePlan plan, string cancellation, string? filterBinder = null)
    {
        var sqlField = "_sqlExists_" + method.MemberName;
        if (plan.Bindings.Count == 0)
        {
            source.AppendLine($"        return Inquiry.ExecuteScalarAsync<bool, byte>({EmptyGeneratedCommand(sqlField, filterBinder)}, {cancellation});");
            return;
        }

        EmitPredicateBoundCommand(source, sqlBuilder, method, plan, sqlField, filterBinder);
        source.AppendLine($"        return Inquiry.ExecuteScalarAsync<bool, {new GeneratedCommandState(method.Parameters, includeMaxParameters: plan.Bindings.Any(binding => binding.IsCollection)).Type}>(_cmd, {cancellation});");
    }

    /// <summary>
    /// Emits the immutable generated command shared by predicate selects and existence tests. Its static
    /// binder runs after the pipeline assigns the
    /// command text, so <c>InquiryInExpansion</c> can rewrite an IN/NOT IN sentinel.
    /// </summary>
    private static void EmitPredicateBoundCommand(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        StoreMethodData method,
        ResolvedPredicatePlan plan,
        string sqlField,
        string? filterBinder = null,
        bool includePaging = false)
    {
        var state = new GeneratedCommandState(method.Parameters, includeMaxParameters: plan.Bindings.Any(binding => binding.IsCollection));
        source.AppendLine($"        var _cmd = new global::Inquiry.Commands.InquiryGeneratedCommand<{state.Type}>(");
        source.AppendLine($"            {sqlField},");
        source.AppendLine($"            {state.Value},");
        source.AppendLine($"            static (global::System.Data.Common.DbCommand _c, {state.Type} _args) =>");
        source.AppendLine("            {");
        AppendGeneratedStateAliases(source, method.Parameters, state, "                ");
        // Filter parameters are bound BEFORE the predicate bindings so an IN/NOT IN sentinel
        // expansion below sees them in command.Parameters.Count — ExpandCore budgets its element
        // count (and bucket padding) against the command's existing total, so a filter parameter
        // added after expansion would sit outside that budget and could push a maximally-packed
        // list one past the configured cap.
        if (filterBinder is not null)
        {
            source.AppendLine($"                {filterBinder}(_c);");
        }
        for (var i = 0; i < plan.Bindings.Count; i++)
        {
            var binding = plan.Bindings[i];
            var arg = method.Parameters[binding.MethodParameterIndex].Identifier;
            if (binding.IsCollection)
            {
                source.AppendLine(CollectionBindingExpression(
                    sqlBuilder,
                    binding.Column,
                    binding.SqlParameterName,
                    arg,
                    binding.IsNegatedCollection,
                    binding.ElementIsNullable,
                    binding.CollectionResolution,
                    GeneratedCommandState.MaxParametersReference,
                    ScalarListFields(method, binding, i),
                    ParametersBoundAfter(plan, i, includePaging ? 2 : 0),
                    binding.UsesProviderType));
            }
            else
            {
                source.AppendLine($"                var _p{i} = _c.CreateParameter();");
                source.AppendLine($"                _p{i}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterNameFromSql(binding.SqlParameterName))}\";");
                AppendColumnParameterMetadata(source, binding.Column, sqlBuilder, $"_p{i}", "                ", predicate: true, binding.UsesProviderType);
                source.AppendLine($"                _p{i}.Value = {BuildParameterValueExpression(binding.Column, arg, sqlBuilder, method.Parameters[binding.MethodParameterIndex].IsNullable)};");
                source.AppendLine($"                _c.Parameters.Add(_p{i});");
            }
        }
        if (includePaging)
        {
            var pi = plan.Bindings.Count;
            AppendScalarIntParameter(source, sqlBuilder, ref pi, plan.OffsetParameterName!, method.Parameters[method.Parameters.Count - 3].Identifier);
            AppendScalarIntParameter(source, sqlBuilder, ref pi, plan.LimitParameterName!, method.Parameters[method.Parameters.Count - 2].Identifier);
        }
        source.AppendLine("            });");
    }

    /// <summary>
    /// Emits a set-based predicate mutation body ([InquiryUpdate]/[InquiryDelete]),
    /// following the <see cref="EmitSelectAllByPredicate"/> immutable generated-command pattern
    /// (the binder runs after the pipeline assigns the command text, which lets
    /// <c>InquiryInExpansion</c> rewrite an IN sentinel). Binds the SET parameters first — with
    /// DbType stamping and converter/enum-aware value expressions, matching the single-row update
    /// binder — then the predicate bindings, and returns the rows-affected count via ExecuteAsync.
    /// For a delete, <paramref name="setColumns"/> is empty.
    /// </summary>
    private static void EmitMutationByPredicate(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        StoreMethodData method,
        IReadOnlyList<ColumnData> setColumns,
        ResolvedPredicatePlan plan,
        string sqlField,
        string cancellation,
        string? filterBinder = null,
        string? rowType = null,
        string? rowMaterializer = null)
    {
        var state = new GeneratedCommandState(
            method.Parameters,
            includeMaxParameters: plan.Bindings.Any(binding => binding.IsCollection),
            includeNow: plan.StampBindings.Any(static stamp => stamp.Column.IsModifiedAt));
        source.AppendLine($"        var _cmd = new global::Inquiry.Commands.InquiryGeneratedCommand<{state.Type}>(");
        source.AppendLine($"            {sqlField},");
        source.AppendLine($"            {state.Value},");
        source.AppendLine($"            static (global::System.Data.Common.DbCommand _c, {state.Type} _args) =>");
        source.AppendLine("            {");
        var pi = 0;
        if (plan.SetAssignments.Count > 0)
        {
            foreach (var binding in plan.SetBindings)
            {
                var arg = state.Reference(binding.MethodParameterIndex);
                source.AppendLine($"                var _p{pi} = _c.CreateParameter();");
                source.AppendLine($"                _p{pi}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterNameFromSql(binding.SqlParameterName))}\";");
                AppendColumnParameterMetadata(source, binding.Column, sqlBuilder, $"_p{pi}", "                ", predicate: false, binding.UsesProviderType);
                source.AppendLine($"                _p{pi}.Value = {BuildParameterValueExpression(binding.Column, arg, sqlBuilder, method.Parameters[binding.MethodParameterIndex].IsNullable)};");
                source.AppendLine($"                _c.Parameters.Add(_p{pi});");
                pi++;
            }
        }
        else
        {
            for (var i = 0; i < setColumns.Count; i++)
            {
                var column = setColumns[i];
                var arg = state.Reference(plan.SetParameterIndexes[i]);
                source.AppendLine($"                var _p{pi} = _c.CreateParameter();");
                source.AppendLine($"                _p{pi}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(column.PropertyName))}\";");
                AppendColumnParameterMetadata(source, column, sqlBuilder, $"_p{pi}", "                ", predicate: false);
                source.AppendLine($"                _p{pi}.Value = {BuildParameterValueExpression(column, arg, sqlBuilder)};");
                source.AppendLine($"                _c.Parameters.Add(_p{pi});");
                pi++;
            }
        }

        foreach (var stamp in plan.StampBindings)
        {
            // A timestamp stamp is never null. A user stamp is null when no ambient user is set.
            var stampNullable = stamp.Column.IsModifiedBy && stamp.Column.Type.IsNullable;
            source.AppendLine($"                var _s{pi} = {AuditStampValue(stamp.Column, state.NowReference)};");
            source.AppendLine($"                var _p{pi} = _c.CreateParameter();");
            source.AppendLine($"                _p{pi}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(stamp.SqlParameterName))}\";");
            AppendColumnParameterMetadata(source, stamp.Column, sqlBuilder, $"_p{pi}", "                ", predicate: false);
            source.AppendLine($"                _p{pi}.Value = {BuildParameterValueExpression(stamp.Column, $"_s{pi}", sqlBuilder, stampNullable)};");
            source.AppendLine($"                _c.Parameters.Add(_p{pi});");
            pi++;
        }

        // Filter parameters precede the predicate bindings for the same reason as the predicate-select
        // binder: an IN/NOT IN expansion budgets against the parameters already on the command.
        if (filterBinder is not null)
        {
            source.AppendLine($"                {filterBinder}(_c);");
        }

        // Predicate bindings carry absolute method-parameter indexes (offset past the SET values for
        // an update), so this loop is identical to the predicate-select binder.
        for (var bi = 0; bi < plan.Bindings.Count; bi++)
        {
            var binding = plan.Bindings[bi];
            var arg = state.Reference(binding.MethodParameterIndex);
            if (binding.IsCollection)
            {
                source.AppendLine(CollectionBindingExpression(
                    sqlBuilder,
                    binding.Column,
                    binding.SqlParameterName,
                    arg,
                    binding.IsNegatedCollection,
                    binding.ElementIsNullable,
                    binding.CollectionResolution,
                    GeneratedCommandState.MaxParametersReference,
                    ScalarListFields(method, binding, bi),
                    ParametersBoundAfter(plan, bi, 0),
                    binding.UsesProviderType));
            }
            else
            {
                source.AppendLine($"                var _p{pi} = _c.CreateParameter();");
                source.AppendLine($"                _p{pi}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterNameFromSql(binding.SqlParameterName))}\";");
                AppendColumnParameterMetadata(source, binding.Column, sqlBuilder, $"_p{pi}", "                ", predicate: true, binding.UsesProviderType);
                source.AppendLine($"                _p{pi}.Value = {BuildParameterValueExpression(binding.Column, arg, sqlBuilder, method.Parameters[binding.MethodParameterIndex].IsNullable)};");
                source.AppendLine($"                _c.Parameters.Add(_p{pi});");
                pi++;
            }
        }

        source.AppendLine("            });");
        // The single form checks for a second row. IsUnique is only a declaration, so a schema
        // without the unique index must fail loudly, not hide the other updated rows.
        var query = method.ReturnsList
            ? $"Inquiry.QueryListAsync<{rowType}, {state.Type}, {rowMaterializer}>(_cmd, default, {cancellation})"
            : $"Inquiry.QuerySingleOrDefaultAsync<{rowType}, {state.Type}, {rowMaterializer}>(_cmd, default, {cancellation})";
        switch (method.PredicateUpdateReturn)
        {
            case PredicateUpdateReturn.Rows:
                source.AppendLine($"        return {query};");
                break;

            // The row is a box that holds the SET column, read as the entity materializer reads it,
            // so converters and provider types behave as they do on the entity's own reads.
            case PredicateUpdateReturn.Scalar when method.ReturnsList:
                var rows = LocalName(method, "_rows");
                var values = LocalName(method, "_values");
                var index = LocalName(method, "_i");
                source.AppendLine($"        var {rows} = await {query}.ConfigureAwait(false);");
                source.AppendLine($"        var {values} = new global::System.Collections.Generic.List<{method.ScalarResultType}>({rows}.Count);");
                source.AppendLine($"        for (var {index} = 0; {index} < {rows}.Count; {index}++)");
                source.AppendLine("        {");
                // StrongBox<T>.Value is [MaybeNull], which warns for a column that is not nullable.
                // A nullable column keeps its warning when the method returns a non-nullable list.
                source.AppendLine($"            {values}.Add({rows}[{index}].Value{(setColumns[0].Type.IsNullable ? string.Empty : "!")});");
                source.AppendLine("        }");
                source.AppendLine($"        return {values};");
                break;

            case PredicateUpdateReturn.Scalar:
                var row = LocalName(method, "_row");
                source.AppendLine($"        var {row} = await {query}.ConfigureAwait(false);");
                source.AppendLine($"        return {row}?.Value;");
                break;

            default:
                source.AppendLine($"        return Inquiry.ExecuteAsync(_cmd, {cancellation});");
                break;
        }
    }

    // A method parameter can use a generated local's name, so the local takes trailing underscores until it is free.
    private static string LocalName(StoreMethodData method, string name)
    {
        var suffix = 0;
        while (method.Parameters.AsImmutableArray().Any(parameter => parameter.Name == name + new string('_', suffix)))
        {
            suffix++;
        }

        return name + new string('_', suffix);
    }

    /// <summary>
    /// Emits an ordered and/or offset-paged buffered select. Binds the field/filter parameters (for
    /// SelectAllByField) and, when offset-paged, the offset and limit int parameters under the names in
    /// <paramref name="plan"/>, through an immutable generated command and static binder.
    /// </summary>
    private static void EmitOffsetPaged(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        StoreMethodData method,
        IReadOnlyList<ColumnData> fieldColumns,
        ResolvedSelectPlan plan,
        string entityType,
        string structMat,
        string cancellation,
        string? filterBinder = null)
    {
        var paged = plan.Pagination == Pagination.Offset;
        var state = new GeneratedCommandState(method.Parameters);

        // Audit P2 #12: guard offset/limit at the call site before they reach the SQL. Negative offsets
        // / non-positive limits previously fell through to the provider (provider-specific error or
        // silent empty result). nameof() in the throw preserves the caller-visible argument name.
        if (paged)
        {
            var offsetArg = method.Parameters[fieldColumns.Count].Identifier;
            var limitArg = method.Parameters[fieldColumns.Count + 1].Identifier;
            source.AppendLine($"        if ({offsetArg} < 0) throw new global::System.ArgumentOutOfRangeException(nameof({offsetArg}), {offsetArg}, \"Pagination offset must be >= 0.\");");
            source.AppendLine($"        if ({limitArg} <= 0) throw new global::System.ArgumentOutOfRangeException(nameof({limitArg}), {limitArg}, \"Pagination limit must be > 0.\");");
        }

        var sqlField = plan.SqlFieldName;
        if (method.ReturnsPagedResult)
        {
            AppendGridCommandText(source, sqlBuilder, new List<string> { sqlField, "_sqlCount_" + method.MemberName });
            sqlField = "_sql";
        }

        source.AppendLine($"        var _cmd = new global::Inquiry.Commands.InquiryGeneratedCommand<{state.Type}>(");
        source.AppendLine($"            {sqlField},");
        source.AppendLine($"            {state.Value},");
        source.AppendLine($"            static (global::System.Data.Common.DbCommand _c, {state.Type} _args) =>");
        source.AppendLine("            {");

        AppendGeneratedStateAliases(source, method.Parameters, state, "                ");

        var pi = 0;
        for (var i = 0; i < fieldColumns.Count; i++)
        {
            var arg = method.Parameters[i].Identifier;
            source.AppendLine($"                var _p{pi} = _c.CreateParameter();");
            source.AppendLine($"                _p{pi}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(fieldColumns[i].PropertyName))}\";");
            AppendColumnParameterMetadata(source, fieldColumns[i], sqlBuilder, $"_p{pi}", "                ", predicate: true);
            source.AppendLine($"                _p{pi}.Value = {BuildParameterValueExpression(fieldColumns[i], arg, sqlBuilder)};");
            source.AppendLine($"                _c.Parameters.Add(_p{pi});");
            pi++;
        }

        var pagedCapacityArg = string.Empty;
        if (paged)
        {
            var offsetArg = method.Parameters[fieldColumns.Count].Identifier;
            var limitArg = method.Parameters[fieldColumns.Count + 1].Identifier;
            AppendScalarIntParameter(source, sqlBuilder, ref pi, plan.OffsetParameterName!, offsetArg);
            AppendScalarIntParameter(source, sqlBuilder, ref pi, plan.LimitParameterName!, limitArg);
            // The limit is the exact maximum row count, so pre-size the result list (#61).
            pagedCapacityArg = $", capacityHint: {method.Parameters[fieldColumns.Count + 1].Identifier}";
        }

        if (filterBinder is not null)
        {
            source.AppendLine($"                {filterBinder}(_c);");
        }

        source.AppendLine("            });");

        if (method.ReturnsPagedResult)
        {
            AppendPagedResultGridReads(source, state, entityType, structMat, cancellation);
        }
        else if (method.ReturnsList)
        {
            source.AppendLine($"        return Inquiry.QueryListAsync<{entityType}, {state.Type}, {structMat}>(_cmd, default, {cancellation}{pagedCapacityArg});");
        }
        else
        {
            // An ordered by-field select can stream. Offset paging always returns a list.
            source.AppendLine($"        return Inquiry.QueryAsync<{entityType}, {state.Type}, {structMat}>(_cmd, default, {cancellation});");
        }
    }

    // A paged result sends the page SELECT and the COUNT as one multi-result command (#403), so both
    // statements use one connection and one round trip. The page is read first, then the total.
    private static void AppendPagedResultGridReads(StringBuilder source, GeneratedCommandState state, string entityType, string structMat, string cancellation)
    {
        source.AppendLine($"        await using var _grid = await Inquiry.QueryMultipleAsync<{state.Type}>(_cmd, {cancellation}).ConfigureAwait(false);");
        source.AppendLine($"        var _items = await _grid.ReadListAsync<{entityType}, {structMat}>(default, {cancellation}).ConfigureAwait(false);");
        source.AppendLine($"        var _total = await _grid.ReadScalarAsync<long>({cancellation}).ConfigureAwait(false);");
        source.AppendLine($"        return new global::Inquiry.Paging.InquiryPagedResult<{entityType}>(_items, _total);");
    }

    /// <summary>
    /// Emits a keyset-paged select returning <c>InquiryPage&lt;TEntity, TCursor&gt;</c>. Binds the cursor
    /// (or its tuple elements) and <c>pageSize + 1</c> to the per-method SQL const, materializes the
    /// over-fetched list, trims to the page size, derives <c>NextCursor</c> from the last item's key, and
    /// reports <c>HasMore</c>.
    /// </summary>
    private static void EmitKeysetPage(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        StoreMethodData method,
        ResolvedSelectPlan plan,
        string entityType,
        string structMat,
        string cancellation,
        string? filterBinder = null)
    {
        var cursorParam = method.Parameters[0].Identifier;
        var pageSizeParam = method.Parameters[1].Identifier;
        var cursorType = method.Parameters[0].TypeDisplay;
        var single = plan.KeysetColumns.Count == 1;
        var state = new GeneratedCommandState(method.Parameters);

        // Audit P2 #12: guard pageSize. Non-positive pageSize wastes a round trip (or returns an
        // empty page after fetching one extra row). pageSize == int.MaxValue overflows the
        // `pageSize + 1` over-fetch arithmetic below.
        source.AppendLine($"        if ({pageSizeParam} <= 0) throw new global::System.ArgumentOutOfRangeException(nameof({pageSizeParam}), {pageSizeParam}, \"Page size must be > 0.\");");
        source.AppendLine($"        if ({pageSizeParam} == int.MaxValue) throw new global::System.ArgumentOutOfRangeException(nameof({pageSizeParam}), {pageSizeParam}, \"Page size must be less than int.MaxValue.\");");

        // A null cursor runs the predicate-free first-page query; a non-null cursor runs the seek query
        // (plain sargable `key > @cursor` -> index seek) and binds the cursor. Splitting the two -- rather
        // than one non-sargable (@cursor IS NULL OR ...) form -- is what keeps keyset paging O(pageSize):
        // the disjunction defeats the index seek and forces a full table scan (O(table size)).
        source.AppendLine($"        var _first = {cursorParam} is null;");
        source.AppendLine($"        var _cmd = new global::Inquiry.Commands.InquiryGeneratedCommand<{state.Type}>(");
        source.AppendLine($"            _first ? {plan.SqlFieldName}_first : {plan.SqlFieldName},");
        source.AppendLine($"            {state.Value},");
        source.AppendLine($"            static (global::System.Data.Common.DbCommand _c, {state.Type} _args) =>");
        source.AppendLine("            {");
        AppendGeneratedStateAliases(source, method.Parameters, state, "                ");
        source.AppendLine($"                var _first = {cursorParam} is null;");

        var pi = 0;
        if (plan.KeysetColumns.Count > 0)
        {
            // The @__cursor parameters appear only in the seek query, so bind them only on that path
            // (binding a parameter the first-page SQL never references errors on strict providers).
            source.AppendLine("                if (!_first)");
            source.AppendLine("                {");
            for (var i = 0; i < plan.KeysetColumns.Count; i++)
            {
                // On the seek path the cursor is non-null; for a multi-column cursor read its tuple element.
                var singleReference = single && !plan.KeysetColumns[i].Type.IsValueType;
                string rawCursorValue;
                if (singleReference)
                {
                    rawCursorValue = $"{cursorParam}!";
                }
                else
                {
                    rawCursorValue = single ? $"{cursorParam}.Value" : $"{cursorParam}.Value.Item{i + 1}";
                }

                var bridgedCursorValue = BridgeProviderValue(
                    sqlBuilder,
                    plan.KeysetColumns[i].Type,
                    plan.KeysetColumns[i].Type.SpecialType,
                    plan.KeysetColumns[i].Type.NonNullableDisplayName,
                    rawCursorValue);
                var needsProviderTransform = plan.KeysetColumns[i].Converter is not null || bridgedCursorValue != rawCursorValue;
                string valueExpr;
                if (needsProviderTransform)
                {
                    var hasCursorValue = singleReference ? $"{cursorParam} is not null" : $"{cursorParam}.HasValue";
                    valueExpr = $"{hasCursorValue} ? {BuildParameterValueExpression(plan.KeysetColumns[i], rawCursorValue, sqlBuilder)} : global::System.DBNull.Value";
                }
                else
                {
                    valueExpr = single
                        ? $"(object?){cursorParam} ?? global::System.DBNull.Value"
                        : $"{cursorParam}.HasValue ? (object){cursorParam}.Value.Item{i + 1} : global::System.DBNull.Value";
                }

                source.AppendLine($"                    var _p{pi} = _c.CreateParameter();");
                source.AppendLine($"                    _p{pi}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName("__cursor" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)))}\";");
                AppendColumnParameterMetadata(source, plan.KeysetColumns[i], sqlBuilder, $"_p{pi}", "                    ", predicate: true);
                source.AppendLine($"                    _p{pi}.Value = {valueExpr};");
                source.AppendLine($"                    _c.Parameters.Add(_p{pi});");
                pi++;
            }
            source.AppendLine("                }");
        }

        AppendScalarIntParameter(source, sqlBuilder, ref pi, "__pageSize", pageSizeParam + " + 1");

        if (filterBinder is not null)
        {
            source.AppendLine($"                {filterBinder}(_c);");
        }

        source.AppendLine("            });");
        // Over-fetch pageSize + 1 to detect a next page; pre-size the list to that exact count (#61).
        source.AppendLine($"        var _rows = await Inquiry.QueryListAsync<{entityType}, {state.Type}, {structMat}>(_cmd, default, {cancellation}, capacityHint: {pageSizeParam} + 1).ConfigureAwait(false);");
        source.AppendLine($"        var _hasMore = _rows.Count > {pageSizeParam};");
        // Trim the sentinel over-fetch row in place (no second list, no per-item copy).
        source.AppendLine($"        if (_hasMore) ((global::System.Collections.Generic.List<{entityType}>)_rows).RemoveAt(_rows.Count - 1);");
        source.AppendLine("        var _items = _rows;");

        // NextCursor from the last returned item's key column(s); null on an empty page.
        var nonNullableCursor = StripNullable(cursorType);
        if (single)
        {
            var keyAccess = "_items[_items.Count - 1]." + plan.KeysetColumns[0].PropertyName;
            source.AppendLine($"        {cursorType} _next = _items.Count > 0 ? ({cursorType})({keyAccess}) : default;");
        }
        else
        {
            var tupleElems = string.Join(", ", plan.KeysetColumns.Select(c =>
            {
                var access = "_last." + c.PropertyName;
                if (!c.Type.IsNullable)
                {
                    return access;
                }

                // A returned row's key is never null in practice, but the compiler can't prove it; coerce
                // value types with GetValueOrDefault and reference types with the null-forgiving operator.
                return c.Type.IsValueType ? access + ".GetValueOrDefault()" : access + "!";
            }));
            source.AppendLine("        var _last = _items.Count > 0 ? _items[_items.Count - 1] : null;");
            source.AppendLine($"        {cursorType} _next = _last is not null ? ({nonNullableCursor})({tupleElems}) : default;");
        }

        source.AppendLine($"        return new global::Inquiry.Paging.InquiryPage<{entityType}, {nonNullableCursor}>(_items, _next, _hasMore);");
    }

    private static void AppendScalarIntParameter(StringBuilder source, SqlBuilder sqlBuilder, ref int pi, string logicalName, string valueExpr)
    {
        source.AppendLine($"                var _p{pi} = _c.CreateParameter();");
        source.AppendLine($"                _p{pi}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(logicalName))}\";");
        source.AppendLine($"                _p{pi}.DbType = global::System.Data.DbType.Int32;");
        source.AppendLine($"                _p{pi}.Value = {valueExpr};");
        source.AppendLine($"                _c.Parameters.Add(_p{pi});");
        pi++;
    }

    /// <summary>Strips a trailing nullable annotation/<c>Nullable&lt;&gt;</c> marker from a cursor type display.</summary>
    private static string StripNullable(string typeDisplay)
        => typeDisplay.EndsWith("?", StringComparison.Ordinal) ? typeDisplay.Substring(0, typeDisplay.Length - 1) : typeDisplay;

    private static void EmitFastQuerySingleFromEntity(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        string sqlField,
        EntityData entity,
        string entityParameter,
        string entityType,
        string structMat,
        string cancellation,
        string indent,
        bool includeKey,
        bool isAwait,
        bool emitConcurrencyGuard = false,
        bool forUpdate = false,
        string? filterBinder = null,
        ColumnData[]? columnsOverride = null)
    {
        var columns = columnsOverride ?? SelectMutationColumns(entity, includeKey, forUpdate);

        // A returning update on a token entity captures the nullable result. This lets the runtime
        // distinguish a stale token from a deleted row and throw when the option is set.
        if (emitConcurrencyGuard && entity.ConcurrencyToken is not null)
        {
            source.AppendLine($"{indent}var _result = await Inquiry.QueryGeneratedSingleOrDefaultAsync<{entityType}, {entityType}, {structMat}>(");
            source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{entityType}>(");
            source.AppendLine($"{indent}        {sqlField},");
            source.AppendLine($"{indent}        {entityParameter},");
            AppendBinderLambda(source, sqlBuilder, "_e", columns, i => $"_e.{columns[i].PropertyName}", indent + "        ", trailingComma: false, filterBinder: filterBinder);
            source.AppendLine($"{indent}    ),");
            source.AppendLine($"{indent}    default,");
            source.AppendLine($"{indent}    {cancellation}).ConfigureAwait(false);");
            source.AppendLine($"{indent}if (_result is null && Inquiry.ThrowOnConcurrencyConflict) throw new global::Inquiry.InquiryConcurrencyException();");
            source.AppendLine($"{indent}return _result;");
            return;
        }

        var awaitPrefix = isAwait ? "await " : string.Empty;
        var returnSuffix = isAwait ? ".ConfigureAwait(false)" : string.Empty;

        source.AppendLine($"{indent}return {awaitPrefix}Inquiry.QueryGeneratedSingleOrDefaultAsync<{entityType}, {entityType}, {structMat}>(");
        source.AppendLine($"{indent}    new global::Inquiry.Commands.InquiryGeneratedCommand<{entityType}>(");
        source.AppendLine($"{indent}        {sqlField},");
        source.AppendLine($"{indent}        {entityParameter},");
        AppendBinderLambda(source, sqlBuilder, "_e", columns, i => $"_e.{columns[i].PropertyName}", indent + "        ", trailingComma: false, filterBinder: filterBinder);
        source.AppendLine($"{indent}    ),");
        source.AppendLine($"{indent}    default,");
        source.AppendLine($"{indent}    {cancellation}){returnSuffix};");
    }

    private static void EmitStoredProcedure(StringBuilder source, SqlBuilder sqlBuilder, StoreMethodData method, string parameters, string entityType, string structMat, string cancellation, IReadOnlyDictionary<string, EntityData>? entities = null, IReadOnlyDictionary<string, (ProcedureTvpResolution Resolution, string FieldName)>? procedureTvpBindings = null)
    {
        var procParams = Take(method.Parameters, method.Parameters.Count - 1).ToArray();
        var isAsyncEnum = method.ProcedureReturn == ProcedureReturnKind.AsyncEnumerableOfEntity;
        var isMultiResult = method.ProcedureReturn == ProcedureReturnKind.TaskOfMultipleResultSets;
        var isAsync = !isAsyncEnum;
        var hasScalarOutput = method.ProcedureReturn == ProcedureReturnKind.TaskOfOutputScalar;
        var state = new GeneratedCommandState(method.Parameters);

        var returnsRows = method.ProcedureReturn is ProcedureReturnKind.AsyncEnumerableOfEntity
            or ProcedureReturnKind.TaskOfEntity or ProcedureReturnKind.TaskOfEntityList or ProcedureReturnKind.TaskOfMultipleResultSets;
        var resultSetCount = isMultiResult ? method.ProcedureResultSetTypeFqns.Count : 1;
        var refCursorCall = returnsRows
            ? sqlBuilder.BuildProcedureReaderCall(method.ProcedureName!, procParams.Select(static p => p.Name).ToList(), resultSetCount)
            : null;

        AppendHeader(source, method, parameters, isAsync: isAsync);

        var commandText = refCursorCall ?? method.ProcedureName!;
        source.AppendLine($"        var _cmd = new global::Inquiry.Commands.InquiryGeneratedCommand<{state.Type}>(");
        source.AppendLine($"            \"{GeneratorHelpers.Escape(commandText)}\",");
        source.AppendLine($"            {state.Value},");
        source.AppendLine($"            static (global::System.Data.Common.DbCommand _c, {state.Type} _args) =>");
        source.AppendLine("            {");
        AppendGeneratedStateAliases(source, method.Parameters, state, "                ");
        for (var i = 0; i < procParams.Length; i++)
        {
            var p = procParams[i];
            if (p.ElementComparisonDisplay is not null && procedureTvpBindings is not null &&
                procedureTvpBindings.TryGetValue(p.Name, out var tvpBinding))
            {
                var tvpParamName = refCursorCall is not null
                    ? sqlBuilder.RuntimeParameterName(p.Name)
                    : sqlBuilder.StoredProcedureParameterName(p.Name);
                source.AppendLine($"                {tvpBinding.Resolution.BinderFqn}.Bind(_c, \"{GeneratorHelpers.Escape(tvpParamName)}\", {p.Identifier}, \"{GeneratorHelpers.Escape(p.TvpTypeName!)}\", {tvpBinding.FieldName});");
                continue;
            }
            source.AppendLine($"                var _p{i} = _c.CreateParameter();");
            var paramName = refCursorCall is not null
                ? sqlBuilder.RuntimeParameterName(p.Name)
                : sqlBuilder.StoredProcedureParameterName(p.Name);
            source.AppendLine($"                _p{i}.ParameterName = \"{GeneratorHelpers.Escape(paramName)}\";");
            // Use the dialect's DbType, as entity binders do. ODP.NET rejects the portable choices
            // for Guid and DateTime.
            var dbTypeExpression = p.DeclaredDbType is { } declared
                ? sqlBuilder.MapDeclaredDbTypeExpression(declared)
                : sqlBuilder.MapPortableDbTypeExpression(p.DbTypeExpression);
            if (dbTypeExpression is not null)
            {
                source.AppendLine($"                _p{i}.DbType = {dbTypeExpression};");
            }
            if (p.DeclaredLength > 0 && (p.IsStringType || p.IsBinaryType) && !p.IsInputOutput)
            {
                source.AppendLine($"                _p{i}.Size = {p.DeclaredLength.ToString(CultureInfo.InvariantCulture)};");
            }
            else if (p.DeclaredPrecision is > 0 and <= 38 && p.IsDecimalType && !p.IsInputOutput)
            {
                source.AppendLine($"                _p{i}.Precision = {p.DeclaredPrecision.ToString(CultureInfo.InvariantCulture)};");
                if (p.DeclaredScale > 0 && p.DeclaredScale <= p.DeclaredPrecision)
                {
                    source.AppendLine($"                _p{i}.Scale = {p.DeclaredScale.ToString(CultureInfo.InvariantCulture)};");
                }
            }
            if (p.IsInputOutput)
            {
                source.AppendLine($"                _p{i}.Direction = global::System.Data.ParameterDirection.InputOutput;");
                if (p.IsStringType || p.IsBinaryType)
                {
                    var size = p.DeclaredLength > 0 ? p.DeclaredLength.ToString(CultureInfo.InvariantCulture) : "-1";
                    source.AppendLine($"                _p{i}.Size = {size};");
                }
                else if (p.IsDecimalType)
                {
                    var precision = p.DeclaredPrecision is > 0 and <= 38 ? p.DeclaredPrecision : 38;
                    var scale = p.DeclaredScale > 0 && p.DeclaredScale <= precision ? p.DeclaredScale : 10;
                    source.AppendLine($"                _p{i}.Precision = {precision.ToString(CultureInfo.InvariantCulture)};");
                    source.AppendLine($"                _p{i}.Scale = {scale.ToString(CultureInfo.InvariantCulture)};");
                }
            }
            var valueExpr = p.ProcedureValueExpression
                ?? BridgeProcedureValue(sqlBuilder, p)
                ?? $"(object?){p.Identifier} ?? global::System.DBNull.Value";
            source.AppendLine($"                _p{i}.Value = {valueExpr};");
            source.AppendLine($"                _c.Parameters.Add(_p{i});");
        }

        if (hasScalarOutput && method.ProcedureInOutParameterName is null)
        {
            var index = procParams.Length;
            source.AppendLine($"                var _p{index} = _c.CreateParameter();");
            source.AppendLine($"                _p{index}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.StoredProcedureParameterName(method.ProcedureReadBackName!))}\";");
            source.AppendLine($"                _p{index}.Value = {(method.ProcedureReturnsValue ? "0" : "global::System.DBNull.Value")};");
            source.AppendLine($"                _p{index}.Direction = global::System.Data.ParameterDirection.{(method.ProcedureReturnsValue ? "ReturnValue" : "Output")};");
            if (!method.ProcedureReturnsValue && method.ProcedureOutputDbType is not null)
            {
                source.AppendLine($"                _p{index}.DbType = {method.ProcedureOutputDbType};");
            }
            if (!method.ProcedureReturnsValue &&
                (method.ProcedureOutputIsString || method.ProcedureOutputDbType == "global::System.Data.DbType.Binary"))
            {
                source.AppendLine($"                _p{index}.Size = -1;");
            }
            else if (!method.ProcedureReturnsValue && method.ProcedureOutputIsDecimal)
            {
                source.AppendLine($"                _p{index}.Precision = (byte)38;");
                source.AppendLine($"                _p{index}.Scale = (byte)10;");
            }
            source.AppendLine($"                _c.Parameters.Add(_p{index});");
        }
        source.AppendLine("            },");
        var commandTypeExpr = refCursorCall is not null
            ? "global::System.Data.CommandType.Text"
            : "global::System.Data.CommandType.StoredProcedure";
        source.AppendLine($"            {commandTypeExpr});");

        if (isMultiResult)
        {
            EmitMultiResultSetReturn(source, method, state, cancellation, entities!);
        }
        else
        {
            switch (method.ProcedureReturn)
            {
                case ProcedureReturnKind.AsyncEnumerableOfEntity:
                    source.AppendLine($"        return Inquiry.QueryAsync<{entityType}, {state.Type}, {structMat}>(_cmd, default, {cancellation});");
                    break;
                case ProcedureReturnKind.TaskOfEntity:
                    source.AppendLine($"        return await Inquiry.QuerySingleOrDefaultAsync<{entityType}, {state.Type}, {structMat}>(_cmd, default, {cancellation}).ConfigureAwait(false);");
                    break;
                case ProcedureReturnKind.TaskOfEntityList:
                    source.AppendLine($"        return await Inquiry.QueryListAsync<{entityType}, {state.Type}, {structMat}>(_cmd, default, {cancellation}).ConfigureAwait(false);");
                    break;
                case ProcedureReturnKind.TaskOfInt:
                    source.AppendLine($"        return await Inquiry.ExecuteAsync(_cmd, {cancellation}).ConfigureAwait(false);");
                    break;
                case ProcedureReturnKind.TaskOfOutputScalar:
                    source.AppendLine($"        return await Inquiry.ExecuteProcedureScalarAsync<{method.ScalarResultType}, {state.Type}>(_cmd, \"{GeneratorHelpers.Escape(sqlBuilder.StoredProcedureParameterName(method.ProcedureReadBackName!))}\", {cancellation}).ConfigureAwait(false);");
                    break;
            }
        }

        source.AppendLine("    }");
    }

    private static void EmitMultiResultSetReturn(StringBuilder source, StoreMethodData method, GeneratedCommandState state, string cancellation, IReadOnlyDictionary<string, EntityData> entities)
    {
        var fqns = method.ProcedureResultSetTypeFqns.AsImmutableArray();
        source.AppendLine($"        await using var _grid = await Inquiry.QueryMultipleAsync<{state.Type}>(_cmd, {cancellation}).ConfigureAwait(false);");
        for (var i = 0; i < fqns.Length; i++)
        {
            var fqn = fqns[i];
            var nameMappedMat = entities[fqn].NameMappedMaterializerFullName;
            source.AppendLine($"        var _r{i} = await _grid.ReadListAsync<{fqn}, {nameMappedMat}>(default, {cancellation}).ConfigureAwait(false);");
        }
        var tupleElements = string.Join(", ", Enumerable.Range(0, fqns.Length).Select(static i => $"_r{i}"));
        source.AppendLine($"        return ({tupleElements});");
    }

    /// <summary>
    /// Returns the suffix used in the generated SQL field name for a SelectByField operation
    /// (e.g. "CustomerID_EmployeeID" for a two-column filter). Single-column filters use the
    /// column's property name directly.
    /// </summary>
    public static string BuildFieldSuffix(IReadOnlyList<ColumnData> columns)
    {
        if (columns.Count == 1)
        {
            return columns[0].PropertyName;
        }

        return string.Join("_", columns.Select(c => c.PropertyName));
    }

    /// <summary>
    /// Eight-byte hex SHA-256 of <c>Name(parameterTypes)</c>: a stable, identifier-safe discriminator
    /// for overloads that share a name.
    /// </summary>
    public static string SignatureHash(StoreMethodData method)
    {
        var signature = method.Name + "(" + string.Join(",", method.Parameters.AsImmutableArray().Select(static parameter => parameter.TypeDisplay)) + ")";
        byte[] hash;
        using (var sha = SHA256.Create())
        {
            hash = sha.ComputeHash(Encoding.UTF8.GetBytes(signature));
        }

        var suffix = new StringBuilder(16);
        for (var i = 0; i < 8; i++)
        {
            suffix.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return suffix.ToString();
    }

    private static string BuildBatchDescriptorFieldName(StoreMethodData method)
        => "_batch_" + method.Name + "_" + SignatureHash(method);

    private static string NonNullBatchItemsExpression(ParameterData parameter)
    {
        var elementType = parameter.ElementComparisonDisplay
            ?? throw new InvalidOperationException("A batch collection parameter must expose its element type.");
        return $"((global::System.Collections.Generic.IEnumerable<{elementType}>?){parameter.Identifier}) ?? global::System.Array.Empty<{elementType}>()";
    }

    /// <summary>
    /// Emits the cached whole-chunk descriptor for one multi-row insert operation. The runtime owns
    /// list slicing, bounded buffering, single enumeration, and transaction coordination; generated
    /// code owns only cardinality-specific SQL and one exact-once chunk binder.
    /// </summary>
    public static void EmitInsertAllSupport(
        StringBuilder source,
        StoreMethodData method,
        EntityData entity,
        SqlBuilder sqlBuilder)
    {
        var insertable = SelectMutationColumns(entity, includeKey: false);
        var declaration = BatchDescriptorDeclaration(method, entity, isInsert: true);
        var binder = BatchBinderModifier(entity, isInsert: true);

        if (insertable.Length == 0)
        {
            source.AppendLine(declaration);
            source.AppendLine("        _sqlInsert,");
            source.AppendLine($"        {binder}(_, _it) =>");
            source.AppendLine("        {");
            EmitSequentialGuidAssignment(source, entity, "_it", indent: "            ", sqlBuilder);
            EmitAuditAssignments(source, entity, "_it", isInsert: true, indent: "            ", "_now");
            if (sqlBuilder.BatchInsertStrategy == BatchInsertStrategy.Row)
            {
                source.AppendLine("        },");
                source.AppendLine("        global::System.Data.CommandType.Text,");
                source.AppendLine("        bindChunk: null,");
                source.AppendLine("        operationKind: global::Inquiry.Commands.InquiryBatchOperationKind.Insert,");
                source.AppendLine("        preferPrepareOnce: true);");
            }
            else
            {
                source.AppendLine("        },");
                source.AppendLine("        operationKind: global::Inquiry.Commands.InquiryBatchOperationKind.Insert);");
            }
            source.AppendLine();
            return;
        }

        var parametersPerItem = Math.Max(insertable.Length, 1);
        var hardParameterRows = sqlBuilder.HardMaxParametersPerCommand / parametersPerItem;
        var setBasedMaxItemsPerCommand = Math.Min(sqlBuilder.BatchInsertMaxRowsPerCommand, hardParameterRows);
        var maxItemsPerCommand = sqlBuilder.BatchInsertStrategy == BatchInsertStrategy.Adaptive
            ? sqlBuilder.BatchInsertMaxRowsPerCommand
            : setBasedMaxItemsPerCommand;

        if (sqlBuilder.UsesArrayBindingForBatchMutations)
        {
            source.AppendLine(declaration);
            source.AppendLine("        _sqlInsert,");
            EmitInsertRowBinder(source, entity, insertable, sqlBuilder, closingSuffix: ",");
            source.AppendLine($"        bindChunk: {binder}(_cmd, _items) =>");
            source.AppendLine("        {");
            EmitEntityArrayChunkBinder(source, entity, insertable, sqlBuilder, isInsert: true, indent: "            ");
            source.AppendLine("        },");
            source.AppendLine("        operationKind: global::Inquiry.Commands.InquiryBatchOperationKind.Insert);");
            source.AppendLine();
            return;
        }

        if (sqlBuilder.BatchInsertStrategy == BatchInsertStrategy.Row)
        {
            source.AppendLine(declaration);
            source.AppendLine("        _sqlInsert,");
            EmitInsertRowBinder(source, entity, insertable, sqlBuilder, closingSuffix: ",");
            source.AppendLine("        global::System.Data.CommandType.Text,");
            source.AppendLine("        bindChunk: null,");
            source.AppendLine("        operationKind: global::Inquiry.Commands.InquiryBatchOperationKind.Insert,");
            source.AppendLine("        preferPrepareOnce: true);");
            source.AppendLine();
            return;
        }

        source.AppendLine(declaration);
        if (sqlBuilder.BatchInsertStrategy == BatchInsertStrategy.Adaptive)
        {
            source.AppendLine("        _sqlInsert,");
            EmitInsertRowBinder(source, entity, insertable, sqlBuilder, closingSuffix: ",");
        }
        source.AppendLine("        static _count =>");
        source.AppendLine("        {");
        var estimatedInsertRowLength = sqlBuilder.BatchInsertRowClose.Length + sqlBuilder.BatchInsertRowSeparator.Length +
            insertable.Length * 24;
        source.AppendLine($"            var _sql = new global::System.Text.StringBuilder(_sqlInsertAllPrefix, _sqlInsertAllPrefix.Length + (_count * (_sqlInsertAllRowOpen.Length + {estimatedInsertRowLength})));");
        source.AppendLine("            for (var _r = 0; _r < _count; _r++)");
        source.AppendLine("            {");
        source.AppendLine($"                if (_r > 0) _sql.Append(\"{GeneratorHelpers.Escape(sqlBuilder.BatchInsertRowSeparator)}\");");
        source.AppendLine("                _sql.Append(_sqlInsertAllRowOpen);");
        for (var i = 0; i < insertable.Length; i++)
        {
            var segment = i == 0 ? sqlBuilder.BatchInsertSqlParameterPrefix : ", " + sqlBuilder.BatchInsertSqlParameterPrefix;
            source.AppendLine($"                _sql.Append(\"{GeneratorHelpers.Escape(segment)}\").Append(_r).Append(\"_{i}\");");
        }
        source.AppendLine($"                _sql.Append(\"{GeneratorHelpers.Escape(sqlBuilder.BatchInsertRowClose)}\");");
        source.AppendLine("            }");
        if (sqlBuilder.BatchInsertFooter.Length > 0)
        {
            source.AppendLine($"            _sql.Append(\"{GeneratorHelpers.Escape(sqlBuilder.BatchInsertFooter)}\");");
        }
        source.AppendLine("            return _sql.ToString();");
        source.AppendLine("        },");
        source.AppendLine($"        {binder}(_cmd, _items) =>");
        source.AppendLine("        {");
        source.AppendLine("            for (var _r = 0; _r < _items.Count; _r++)");
        source.AppendLine("            {");
        source.AppendLine("                var _it = _items[_r];");
        EmitSequentialGuidAssignment(source, entity, "_it", indent: "                ", sqlBuilder);
        EmitAuditAssignments(source, entity, "_it", isInsert: true, indent: "                ", "_now");
        for (var i = 0; i < insertable.Length; i++)
        {
            var column = insertable[i];
            source.AppendLine("                {");
            source.AppendLine("                    var _p = _cmd.CreateParameter();");
            source.AppendLine($"                    _p.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.BatchInsertRuntimeParameterPrefix)}\" + _r + \"_{i}\";");
            AppendColumnParameterMetadata(source, column, sqlBuilder, "_p", "                    ", predicate: false);
            source.AppendLine($"                    _p.Value = {BuildParameterValueExpression(column, "_it." + column.PropertyName, sqlBuilder)};");
            source.AppendLine("                    _cmd.Parameters.Add(_p);");
            source.AppendLine("                }");
        }
        source.AppendLine("            }");
        source.AppendLine("        },");
        if (sqlBuilder.BatchInsertStrategy == BatchInsertStrategy.Adaptive)
        {
            source.AppendLine($"        static _items => _items.Count < {sqlBuilder.BatchInsertAdaptiveThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture)},");
        }
        source.AppendLine($"        parametersPerItem: {parametersPerItem.ToString(System.Globalization.CultureInfo.InvariantCulture)},");
        if (sqlBuilder.BatchInsertStrategy == BatchInsertStrategy.Adaptive)
        {
            source.AppendLine($"        maxItemsPerCommand: {maxItemsPerCommand.ToString(System.Globalization.CultureInfo.InvariantCulture)},");
            source.AppendLine("        commandType: global::System.Data.CommandType.Text,");
            source.AppendLine("        operationKind: global::Inquiry.Commands.InquiryBatchOperationKind.Insert,");
            source.AppendLine($"        setBasedMaxItemsPerCommand: {setBasedMaxItemsPerCommand.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
        }
        else
        {
            source.AppendLine("        operationKind: global::Inquiry.Commands.InquiryBatchOperationKind.Insert,");
            source.AppendLine($"        maxItemsPerCommand: {maxItemsPerCommand.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
        }
        source.AppendLine();
    }

    private static void EmitInsertRowBinder(
        StringBuilder source,
        EntityData entity,
        IReadOnlyList<ColumnData> columns,
        SqlBuilder sqlBuilder,
        string closingSuffix)
    {
        source.AppendLine($"        {BatchBinderModifier(entity, isInsert: true)}(_t, _it) =>");
        source.AppendLine("        {");
        EmitSequentialGuidAssignment(source, entity, "_it", indent: "            ", sqlBuilder);
        EmitAuditAssignments(source, entity, "_it", isInsert: true, indent: "            ", "_now");
        EmitTargetRowParameters(source, columns, sqlBuilder, "_it", indent: "            ");
        source.AppendLine("        }" + closingSuffix);
    }

    private static void EmitTargetRowParameters(
        StringBuilder source,
        IReadOnlyList<ColumnData> columns,
        SqlBuilder sqlBuilder,
        string itemExpression,
        string indent)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            source.AppendLine($"{indent}var _p{i} = _t.CreateParameter();");
            source.AppendLine($"{indent}_p{i}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(column.PropertyName))}\";");
            AppendColumnParameterMetadata(source, column, sqlBuilder, $"_p{i}", indent, predicate: false);
            source.AppendLine($"{indent}_p{i}.Value = {BuildParameterValueExpression(column, itemExpression + "." + column.PropertyName, sqlBuilder)};");
            source.AppendLine($"{indent}_t.AddParameter(_p{i});");
        }
    }

    private static void EmitEntityArrayChunkBinder(
        StringBuilder source,
        EntityData entity,
        ColumnData[] columns,
        SqlBuilder sqlBuilder,
        bool isInsert,
        string indent)
    {
        source.AppendLine($"{indent}{sqlBuilder.BuildArrayBindCountAssignment("_cmd", "_items.Count")}");
        for (var i = 0; i < columns.Length; i++)
        {
            source.AppendLine($"{indent}var _values{i} = new object?[_items.Count];");
            if (sqlBuilder.BuildArrayBindSizeExpression($"_values{i}[_i]", $"_value{i}", columns[i]) is not null)
            {
                source.AppendLine($"{indent}var _sizes{i} = new int[_items.Count];");
            }
        }
        source.AppendLine($"{indent}for (var _i = 0; _i < _items.Count; _i++)");
        source.AppendLine($"{indent}{{");
        source.AppendLine($"{indent}    var _it = _items[_i];");
        if (isInsert)
        {
            EmitSequentialGuidAssignment(source, entity, "_it", indent + "    ", sqlBuilder);
        }
        EmitAuditAssignments(source, entity, "_it", isInsert, indent + "    ", "_now");
        for (var i = 0; i < columns.Length; i++)
        {
            var column = columns[i];
            source.AppendLine($"{indent}    _values{i}[_i] = {BuildParameterValueExpression(column, "_it." + column.PropertyName, sqlBuilder)};");
            if (sqlBuilder.BuildArrayBindSizeExpression($"_values{i}[_i]", $"_value{i}", column) is { } sizeExpression)
            {
                source.AppendLine($"{indent}    _sizes{i}[_i] = {sizeExpression};");
            }
        }
        source.AppendLine($"{indent}}}");

        for (var i = 0; i < columns.Length; i++)
        {
            var column = columns[i];
            source.AppendLine($"{indent}var _p{i} = _cmd.CreateParameter();");
            source.AppendLine($"{indent}_p{i}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(column.PropertyName))}\";");
            AppendColumnParameterMetadata(source, column, sqlBuilder, $"_p{i}", indent, predicate: false);
            if (sqlBuilder.BuildArrayBindParameterMetadata($"_p{i}", column) is { } providerMetadata)
            {
                source.AppendLine($"{indent}{providerMetadata}");
            }
            source.AppendLine($"{indent}_p{i}.Value = _values{i};");
            if (sqlBuilder.BuildArrayBindSizeExpression($"_values{i}[_i]", $"_value{i}", column) is not null)
            {
                source.AppendLine($"{indent}{sqlBuilder.BuildArrayBindSizeAssignment($"_p{i}", $"_sizes{i}")}");
            }
            source.AppendLine($"{indent}_cmd.Parameters.Add(_p{i});");
        }
    }

    /// <summary>
    /// Emits the cached immutable descriptor used by one generated UpdateAll method. Audit values and
    /// converted provider values are produced in the row binder so they are evaluated exactly once when
    /// the runtime admits that item to its bounded chunk.
    /// </summary>
    public static void EmitUpdateAllDescriptor(
        StringBuilder source,
        StoreMethodData method,
        EntityData entity,
        SqlBuilder sqlBuilder,
        IReadOnlyList<string> writeEnforcedTerms)
    {
        var writeFilterBinder = GlobalFilterBinderName(entity, method, GlobalFilterSite.Write);
        // Parameterized enforced filters cost one bound parameter PER COMMAND (not per item), which the
        // chunk-size budget has to leave room for. Constant-mode terms are literals and cost nothing.
        var writeFilterParameters = ActiveParameterizedFilters(entity, method, GlobalFilterSite.Write).Count;
        var updateColumns = SelectMutationColumns(entity, includeKey: true, forUpdate: true);
        var setColumns = updateColumns.Where(static column => !column.IsKey).ToArray();
        var useSetBasedChunk = sqlBuilder.SupportsSetBasedBatchUpdate &&
            setColumns.Length > 0 &&
            entity.Keys.AsImmutableArray().All(IsSafeSetBasedUpdateKey);
        var binder = BatchBinderModifier(entity, isInsert: false);
        source.AppendLine(BatchDescriptorDeclaration(method, entity, isInsert: false));
        source.AppendLine("        _sqlUpdate,");
        source.AppendLine($"        {binder}(_t, _it) =>");
        source.AppendLine("        {");
        EmitAuditAssignments(source, entity, "_it", isInsert: false, indent: "            ", "_now");
        for (var i = 0; i < updateColumns.Length; i++)
        {
            var column = updateColumns[i];
            source.AppendLine($"            var _p{i} = _t.CreateParameter();");
            source.AppendLine($"            _p{i}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(column.PropertyName))}\";");
            AppendColumnParameterMetadata(source, column, sqlBuilder, $"_p{i}", "            ", predicate: false);
            source.AppendLine($"            _p{i}.Value = {BuildParameterValueExpression(column, "_it." + column.PropertyName, sqlBuilder)};");
            source.AppendLine($"            _t.AddParameter(_p{i});");
        }

        if (writeFilterBinder is not null)
        {
            source.AppendLine($"            {writeFilterBinder}(_t);");
        }

        if (sqlBuilder.UsesArrayBindingForBatchMutations)
        {
            source.AppendLine("        },");
            source.AppendLine($"        bindChunk: {binder}(_cmd, _items) =>");
            source.AppendLine("        {");
            EmitEntityArrayChunkBinder(source, entity, updateColumns, sqlBuilder, isInsert: false, indent: "            ");
            if (writeFilterBinder is not null)
            {
                source.AppendLine($"            {writeFilterBinder}(_cmd, _items.Count);");
            }
            source.AppendLine("        },");
            source.AppendLine("        operationKind: global::Inquiry.Commands.InquiryBatchOperationKind.Update);");
        }
        else if (useSetBasedChunk)
        {
            EmitSetBasedUpdateChunk(source, entity, updateColumns, setColumns, sqlBuilder, writeEnforcedTerms, writeFilterBinder, writeFilterParameters);
        }
        else
        {
            source.AppendLine("        },");
            source.AppendLine("        operationKind: global::Inquiry.Commands.InquiryBatchOperationKind.Update);");
        }
        source.AppendLine();
    }

    private static void EmitSetBasedUpdateChunk(
        StringBuilder source,
        EntityData entity,
        ColumnData[] updateColumns,
        IReadOnlyList<ColumnData> setColumns,
        SqlBuilder sqlBuilder,
        IReadOnlyList<string> writeEnforcedTerms,
        string? writeFilterBinder,
        int writeFilterParameters)
    {
        var header = sqlBuilder.BuildSetBasedBatchUpdateHeader(entity.Schema, entity.TableName);
        var footer = sqlBuilder.BuildSetBasedBatchUpdateFooter(
            entity.Schema,
            entity.TableName,
            entity.Keys.AsImmutableArray(),
            setColumns,
            writeEnforcedTerms);
        var parametersPerItem = updateColumns.Length;
        // The enforced filter parameters are bound once for the whole chunk, so they come off the top of
        // the command's parameter budget before it is divided into items. Without this an entity whose
        // column count divides the ceiling exactly (65535 / 3) would bind one parameter too many.
        var maxItemsPerCommand = (sqlBuilder.HardMaxParametersPerCommand - writeFilterParameters) / parametersPerItem;

        source.AppendLine("        },");
        source.AppendLine("        static _count =>");
        source.AppendLine("        {");
        var estimatedUpdateRowLength = 18 + updateColumns.Length * 24;
        source.AppendLine($"            var _sql = new global::System.Text.StringBuilder(\"{GeneratorHelpers.Escape(header)}\", {header.Length + footer.Length} + (_count * {estimatedUpdateRowLength}));");
        source.AppendLine("            for (var _r = 0; _r < _count; _r++)");
        source.AppendLine("            {");
        source.AppendLine("                _sql.Append(_r == 0 ? \"SELECT \" : \" UNION ALL SELECT \");");
        for (var i = 0; i < updateColumns.Length; i++)
        {
            var column = updateColumns[i];
            if (i > 0)
            {
                source.AppendLine("                _sql.Append(\", \");");
            }
            source.AppendLine($"                _sql.Append(\"@_u\").Append(_r).Append(\"_{i}\");");
            source.AppendLine($"                if (_r == 0) _sql.Append(\" AS {GeneratorHelpers.Escape(sqlBuilder.QuoteIdentifier(column.ColumnName))}\");");
        }
        source.AppendLine("            }");
        source.AppendLine($"            return _sql.Append(\"{GeneratorHelpers.Escape(footer)}\").ToString();");
        source.AppendLine("        },");
        source.AppendLine($"        {BatchBinderModifier(entity, isInsert: false)}(_cmd, _items) =>");
        source.AppendLine("        {");
        source.AppendLine("            for (var _r = 0; _r < _items.Count; _r++)");
        source.AppendLine("            {");
        source.AppendLine("                var _it = _items[_r];");
        EmitAuditAssignments(source, entity, "_it", isInsert: false, indent: "                ", "_now");
        for (var i = 0; i < updateColumns.Length; i++)
        {
            var column = updateColumns[i];
            source.AppendLine("                {");
            source.AppendLine("                    var _p = _cmd.CreateParameter();");
            source.AppendLine($"                    _p.ParameterName = \"@_u\" + _r + \"_{i}\";");
            AppendColumnParameterMetadata(source, column, sqlBuilder, "_p", "                    ", predicate: false);
            source.AppendLine($"                    _p.Value = {BuildParameterValueExpression(column, "_it." + column.PropertyName, sqlBuilder)};");
            source.AppendLine("                    _cmd.Parameters.Add(_p);");
            source.AppendLine("                }");
        }
        source.AppendLine("            }");
        // Bound once per command, not per row: the chunk statement references @__gf_* a single time in
        // its join WHERE, however many value rows the derived table carries.
        if (writeFilterBinder is not null)
        {
            source.AppendLine($"            {writeFilterBinder}(_cmd);");
        }
        source.AppendLine("        },");
        EmitSetBasedUpdateSelector(source, entity.Keys.AsImmutableArray());
        source.AppendLine($"        parametersPerItem: {parametersPerItem.ToString(System.Globalization.CultureInfo.InvariantCulture)},");
        source.AppendLine("        operationKind: global::Inquiry.Commands.InquiryBatchOperationKind.Update,");
        source.AppendLine($"        maxItemsPerCommand: {maxItemsPerCommand.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
    }

    private static void EmitSetBasedUpdateSelector(StringBuilder source, IReadOnlyList<ColumnData> keys)
    {
        var keyType = keys.Count == 1
            ? keys[0].Type.DisplayName
            : "(" + string.Join(", ", keys.Select(static key => key.Type.DisplayName)) + ")";
        var keyValue = keys.Count == 1
            ? "_items[_i]." + keys[0].PropertyName
            : "(" + string.Join(", ", keys.Select(static key => "_items[_i]." + key.PropertyName)) + ")";

        source.AppendLine("        static _items =>");
        source.AppendLine("        {");
        source.AppendLine("            if (_items.Count < 2) return false;");
        source.AppendLine($"            var _keys = new global::System.Collections.Generic.HashSet<{keyType}>(_items.Count);");
        source.AppendLine("            for (var _i = 0; _i < _items.Count; _i++)");
        source.AppendLine("            {");
        source.AppendLine($"                if (!_keys.Add({keyValue})) return false;");
        source.AppendLine("            }");
        source.AppendLine("            return true;");
        source.AppendLine("        },");
    }

    private static bool IsSafeSetBasedUpdateKey(ColumnData key)
        => !key.IsNullable &&
           key.Converter is null &&
           !key.EnumAsString &&
           key.TypeClass is DbTypeClass.Boolean or DbTypeClass.Byte or DbTypeClass.Int16 or
               DbTypeClass.Int32 or DbTypeClass.Int64 or DbTypeClass.Decimal or DbTypeClass.Guid;

    /// <summary>
    /// The type to declare a local holding one raw reader read. <see cref="TypeData.DisplayName"/> carries
    /// the <c>?</c> for a nullable value type but not for a nullable reference type, and the read
    /// expression for one is <c>reader.IsDBNull(i) ? null : …</c> — so declaring it by DisplayName alone
    /// assigns a maybe-null value to a non-nullable local, which is CS8600 inside <c>#nullable enable</c>
    /// generated code and a build break for a consumer using TreatWarningsAsErrors.
    /// </summary>
    private static string NullableLocalType(TypeData type)
        => type.IsNullable ? type.NonNullableDisplayName + "?" : type.DisplayName;

    private static string NonNullableValueExpression(TypeData type, string accessor, bool? sourceIsNullable = null)
    {
        if (!(sourceIsNullable ?? type.IsNullable))
        {
            return accessor;
        }

        return type.IsValueType ? $"{accessor}.Value" : $"{accessor}!";
    }

    /// <summary>Static field names that hold one IN binding's scalar element names and bucket criteria.</summary>
    private sealed record ScalarInListFields(ScalarInListPlan Plan, string NamesField, string BucketsField);

    private static ScalarInListFields? ScalarListFields(StoreMethodData method, PredicateBinding binding, int bindingIndex)
    {
        if (binding.ScalarList is not { } plan)
        {
            return null;
        }

        var suffix = method.MemberName + "_" + bindingIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new ScalarInListFields(plan, "_inNames_" + suffix, "_inBuckets_" + suffix);
    }

    private static ScalarInListFields? QueryScalarListFields(StoreMethodData method, QueryCollectionBinding binding)
    {
        if (binding.ScalarList is not { } plan)
        {
            return null;
        }

        var suffix = method.MemberName + "_" + binding.MethodParameterIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new ScalarInListFields(plan, "_inNames_" + suffix, "_inBuckets_" + suffix);
    }

    internal static void AppendQueryScalarInListFields(StringBuilder source, StoreMethodData method, ResolvedQueryPlan? plan)
    {
        if (plan is null)
        {
            return;
        }

        foreach (var binding in plan.CollectionBindings.Values.OrderBy(static b => b.MethodParameterIndex))
        {
            if (QueryScalarListFields(method, binding) is not { } fields)
            {
                continue;
            }

            source.AppendLine($"    private static readonly string[] {fields.NamesField} = {{ {string.Join(", ", fields.Plan.ElementRuntimeNames.Select(static name => "\"" + GeneratorHelpers.Escape(name) + "\""))} }};");
            source.AppendLine($"    private static readonly string[] {fields.BucketsField} = {{ {string.Join(", ", fields.Plan.BucketFragments.Select(static sql => "\"" + GeneratorHelpers.Escape(sql) + "\""))} }};");
            source.AppendLine();
        }
    }

    /// <summary>
    /// Emits the static arrays that a short positive IN list binds from, once per binding, so the generated
    /// binder allocates no names or SQL text per call.
    /// </summary>
    internal static void AppendScalarInListFields(StringBuilder source, StoreMethodData method, ResolvedPredicatePlan? plan)
    {
        if (plan is null)
        {
            return;
        }

        for (var i = 0; i < plan.Bindings.Count; i++)
        {
            if (ScalarListFields(method, plan.Bindings[i], i) is not { } fields)
            {
                continue;
            }

            source.AppendLine($"    private static readonly string[] {fields.NamesField} = {{ {string.Join(", ", fields.Plan.ElementRuntimeNames.Select(static name => "\"" + GeneratorHelpers.Escape(name) + "\""))} }};");
            source.AppendLine($"    private static readonly string[] {fields.BucketsField} = {{ {string.Join(", ", fields.Plan.BucketFragments.Select(static sql => "\"" + GeneratorHelpers.Escape(sql) + "\""))} }};");
            source.AppendLine();
        }
    }

    // Parameters the binder adds after binding `index`. A later collection needs at least its one transport parameter.
    private static int ParametersBoundAfter(ResolvedPredicatePlan plan, int index, int trailing)
        => plan.Bindings.Count - index - 1 + trailing;

    /// <summary>
    /// Emits runtime binding for a column-backed collection used by IN/NOT IN predicates.
    /// A NOT IN collection always uses the sentinel <c>ExpandNotIn</c> (so an empty collection is
    /// dialect-uniform); a plain IN uses the dialect's array bind (when supported) or the
    /// sentinel <c>Expand</c>.
    /// <para>
    /// When the column has a value transform (enum-as-string or a value converter) the raw collection
    /// is projected through that transform before being passed to the runtime helper, mirroring what
    /// <see cref="BuildParameterValueExpression"/> does for scalar predicates.
    /// </para>
    /// </summary>
    private static string CollectionBindingExpression(
        SqlBuilder sqlBuilder,
        ColumnData column,
        string sqlParameterName,
        string arg,
        bool isNegatedCollection,
        bool elementIsNullable,
        CollectionParameterResolution? resolution,
        string maxParametersExpression = "Inquiry.MaxParametersPerCommand",
        ScalarInListFields? scalarList = null,
        int reservedAfter = 0,
        bool usesProviderType = true,
        string indent = "                ",
        string? declaredDbType = null)
    {
        var name = GeneratorHelpers.Escape(sqlParameterName);
        var projected = ProjectedCollectionExpression(sqlBuilder, column, arg, elementIsNullable, isNegatedCollection);
        // Stamp the same DbType the scalar binder resolves for this column so an IN element binds with
        // the right type (e.g. DateTime2 on SQL Server, not legacy datetime). The array path leaves it
        // to the provider, which infers the element type from the typed native array.
        var dbType = declaredDbType is null ? ResolveDbType(column, sqlBuilder) : sqlBuilder.MapDeclaredDbTypeExpression(declaredDbType);
        var dbTypeArg = dbType is null ? string.Empty : $", dbType: {dbType}";
        // Carry the declared Size/Precision/Scale of the IN column onto each element parameter so the
        // sp_executesql signature stays stable across value lengths (SQL Server only — same gating as the
        // scalar predicate path; #56/#102). The Expand/ExpandNotIn overload that takes these requires a
        // dbType, but a declared string/decimal column always resolves a non-null DbType (String/AnsiString/
        // Decimal), so dbTypeArg is non-empty whenever sizePrecisionArgs is — the call always type-checks.
        var sizePrecisionArgs = BuildSizePrecisionArgs(column, sqlBuilder);
        if (isNegatedCollection)
        {
            return $"{indent}global::Inquiry.Parameters.InquiryInExpansion.ExpandNotIn(_c, \"{name}\", {projected}, {maxParametersExpression}{dbTypeArg}{sizePrecisionArgs});";
        }

        if (sqlBuilder.UseArrayInParameters)
        {
            if (resolution is null || !resolution.IsValid)
            {
                throw new InvalidOperationException("Collection transport must be resolved once before method emission.");
            }

            var transport = sqlBuilder.BuildCollectionParameterBinding(
                new CollectionParameterBindingContext(resolution, "_c", name, projected));
            if (scalarList is null)
            {
                return indent + transport;
            }

            // Short lists bind like the scalar criterion `col = @p`, so they reuse its value and metadata emitters.
            var metadata = new StringBuilder();
            AppendColumnParameterMetadata(metadata, column, sqlBuilder, "_p", string.Empty, predicate: true, usesProviderType, declaredDbType);
            var configure = metadata.ToString().Replace(Environment.NewLine, " ").Trim();
            // A reference-type converter model may still hold null elements; the transport projection guards them too.
            var convert = BuildParameterValueExpression(column, "_e", sqlBuilder,
                elementIsNullable || (column.Converter is not null && !column.Type.IsValueType));
            var budget = reservedAfter > 0
                ? maxParametersExpression + " - " + reservedAfter.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : maxParametersExpression;
            var tryBind = $"{indent}if (!global::Inquiry.Parameters.InquiryInExpansion.TryBindScalarList(_c, {arg}, {budget}, \"{GeneratorHelpers.Escape(scalarList.Plan.CollectionFragment)}\", {scalarList.BucketsField}, {scalarList.NamesField}, static _e => {convert}, static _p => {{ {configure} }}))";
            return tryBind + Environment.NewLine
                + indent + "{" + Environment.NewLine
                + indent + "    " + transport + Environment.NewLine
                + indent + "}";
        }

        return $"{indent}global::Inquiry.Parameters.InquiryInExpansion.Expand(_c, \"{name}\", {projected}, {maxParametersExpression}{dbTypeArg}{sizePrecisionArgs});";
    }

    /// <summary>
    /// Returns the collection expression to pass to the runtime IN/NOT IN helper. When the column
    /// stores a transformed representation (converter or enum-as-string) the raw enumerable is wrapped
    /// in an <c>Enumerable.Select</c> projection so every element reaches the helper in provider form —
    /// converter first, mirroring the scalar binder and materializer. The projection preserves the two
    /// null-handling guarantees of the scalar path: a null collection flows through unprojected (the
    /// helpers treat null as empty, but <c>Enumerable.Select(null, …)</c> would throw), and a
    /// nullable value/reference converter model binds <c>null</c> rather than calling
    /// <c>ToProvider</c> for that element.
    /// </summary>
    private static string ProjectedCollectionExpression(
        SqlBuilder sqlBuilder,
        ColumnData column,
        string arg,
        bool elementIsNullable,
        bool bindsEachElement)
    {
        var nullableModelElement = elementIsNullable
            || (column.Converter is not null && !column.Type.IsValueType);
        var value = nullableModelElement && column.Type.IsValueType ? "_e.Value" : "_e";
        string providerValue;
        string providerTypeName;
        Microsoft.CodeAnalysis.SpecialType providerSpecialType;
        string? nullableResultType = null;
        var requiresProjection = false;

        if (column.Converter is { } converter)
        {
            providerValue = ConverterInvocationEmitter.ToProvider(converter, value);
            providerTypeName = converter.ProviderType?.NonNullableDisplayName ?? converter.ProviderTypeDisplay;
            providerSpecialType = converter.ProviderSpecialType;
            nullableResultType = converter.ProviderType?.IsValueType == true
                ? converter.ProviderType.NonNullableDisplayName + "?"
                : converter.ProviderTypeDisplay + "?";
            requiresProjection = true;
        }
        else if (column.EnumAsString)
        {
            providerValue = $"{value}.ToString()";
            providerTypeName = "global::System.String";
            providerSpecialType = Microsoft.CodeAnalysis.SpecialType.System_String;
            requiresProjection = true;
        }
        else
        {
            providerSpecialType = column.Type.IsEnum ? column.Type.EnumUnderlyingSpecialType : column.Type.SpecialType;
            providerTypeName = column.Type.IsEnum ? SpecialTypeName(providerSpecialType) : column.Type.NonNullableDisplayName;
            providerValue = column.Type.IsEnum ? $"({providerTypeName}){value}" : value;
            requiresProjection = column.Type.IsEnum;
        }

        var storage = sqlBuilder.BuildCollectionElementExpression(new CollectionElementExpressionContext(
            providerValue, providerTypeName, providerSpecialType, bindsEachElement));
        requiresProjection |= storage.IsTransformed;
        if (!requiresProjection)
        {
            return arg;
        }

        if (storage.IsTransformed)
        {
            nullableResultType = storage.StorageTypeName + "?";
        }

        string selector;
        if (!nullableModelElement)
        {
            selector = $"static _e => {storage.ValueExpression}";
        }
        else
        {
            selector = column.Type.IsValueType
                ? $"static _e => _e.HasValue ? ({nullableResultType ?? storage.StorageTypeName + "?"}){storage.ValueExpression} : null"
                : $"static _e => _e is null ? ({nullableResultType ?? storage.StorageTypeName + "?"})null : {storage.ValueExpression}";
        }
        return NullGuardedSelect(arg, selector);
    }

    private static string SpecialTypeName(Microsoft.CodeAnalysis.SpecialType type) => type switch
    {
        Microsoft.CodeAnalysis.SpecialType.System_SByte => "global::System.SByte",
        Microsoft.CodeAnalysis.SpecialType.System_Byte => "global::System.Byte",
        Microsoft.CodeAnalysis.SpecialType.System_Int16 => "global::System.Int16",
        Microsoft.CodeAnalysis.SpecialType.System_UInt16 => "global::System.UInt16",
        Microsoft.CodeAnalysis.SpecialType.System_Int32 => "global::System.Int32",
        Microsoft.CodeAnalysis.SpecialType.System_UInt32 => "global::System.UInt32",
        Microsoft.CodeAnalysis.SpecialType.System_Int64 => "global::System.Int64",
        Microsoft.CodeAnalysis.SpecialType.System_UInt64 => "global::System.UInt64",
        _ => "global::System.Int32",
    };

    /// <summary>
    /// Wraps <paramref name="arg"/> in <c>Enumerable.Select(arg, selector)</c> behind a null guard so a
    /// null collection still reaches the runtime helper (which treats it as empty) instead of throwing.
    /// </summary>
    private static string NullGuardedSelect(string arg, string selector)
        => $"{arg} is null ? null : global::System.Linq.Enumerable.Select({arg}, {selector})";

    /// <summary>
    /// <c>ConfigureAwait</c> for an <c>await foreach</c> source, spelled as a static call.
    /// Generated stores emit no <c>using</c> directives — every type is <c>global::</c>-qualified — so
    /// the <c>IAsyncEnumerable&lt;T&gt;.ConfigureAwait</c> EXTENSION method cannot bind by name and
    /// <c>source.ConfigureAwait(false)</c> fails to compile. Task-returning awaits are unaffected
    /// (there <c>ConfigureAwait</c> is an instance method).
    /// </summary>
    private const string ConfigureAwaitEnumerable =
        "global::System.Threading.Tasks.TaskAsyncEnumerableExtensions.ConfigureAwait";

    private static void EmitSelectOneByKeyEager(StringBuilder source, SqlBuilder sqlBuilder, StoreMethodData method, string parameters, string entityType, string cancellation, EntityData entity, Dictionary<string, EntityData> relationChildEntities, string parentSelectField)
    {
        // Single-round-trip (grid) path — every emittable relation is expressed with the input key alone:
        // collection and many-to-many children filter by the parent key directly; reference (belongs-to)
        // children use a scalar subquery (SELECT parentFK FROM parent WHERE parentPK = @key) so the
        // value is resolved server-side without materializing the parent first. The grid path requires a
        // dialect that can return multiple result sets from one command — a ;-separated batch on most
        // dialects, Oracle's DBMS_SQL.RETURN_RESULT PL/SQL wrapper via the MultiResultBatch* hooks.
        // Relations that actually emit a child fetch (a relation with no resolved child entity is skipped),
        // matching EmitSelectAllEager. An unresolvable relation must not demote its resolvable siblings to
        // the separate path: the separate path skips it too, so the fallback would cost a round trip per
        // sibling and still not load it.
        var emittedRelations = new List<RelationData>();
        foreach (var relation in entity.Relations)
        {
            if (relationChildEntities.ContainsKey(relation.PropertyName))
            {
                emittedRelations.Add(relation);
            }
        }

        if (sqlBuilder.SupportsMultiResultBatch && emittedRelations.Count > 0)
        {
            EmitSelectOneByKeyEagerGrid(source, sqlBuilder, method, parameters, entityType, cancellation, entity, relationChildEntities, emittedRelations, parentSelectField);
        }
        else
        {
            EmitSelectOneByKeyEagerSeparate(source, sqlBuilder, method, parameters, entityType, cancellation, entity, relationChildEntities, parentSelectField);
        }
    }

    // Appends the combined multi-result command text: each SELECT const joined through the dialect's
    // MultiResultBatch hooks — "" / ";" / "" on the ;-batching dialects (unchanged shape), Oracle's
    // DBMS_SQL.RETURN_RESULT PL/SQL wrapper otherwise. The hooks are emitted as string literals between
    // the const fields, so csc folds the whole expression at compile time.
    private static void AppendGridCommandText(StringBuilder source, SqlBuilder sqlBuilder, List<string> sqlFields)
    {
        source.Append("        var _sql = ");
        if (sqlBuilder.MultiResultBatchPrefix.Length > 0)
        {
            source.Append($"\"{GeneratorHelpers.Escape(sqlBuilder.MultiResultBatchPrefix)}\" + ");
        }

        for (var i = 0; i < sqlFields.Count; i++)
        {
            if (i > 0)
            {
                source.Append($" + \"{GeneratorHelpers.Escape(sqlBuilder.MultiResultBatchSeparator)}\" + ");
            }

            source.Append(sqlFields[i]);
        }

        if (sqlBuilder.MultiResultBatchSuffix.Length > 0)
        {
            source.Append($" + \"{GeneratorHelpers.Escape(sqlBuilder.MultiResultBatchSuffix)}\"");
        }

        source.AppendLine(";");
    }

    // Single round trip: one command with the parent SELECT + each key-filterable child SELECT, read in
    // order through an InquiryGridReader. Matches what Dapper (QueryMultiple), DLG (multi-result proc), and
    // a hand-written two-result-set ADO command do.
    private static void EmitSelectOneByKeyEagerGrid(StringBuilder source, SqlBuilder sqlBuilder, StoreMethodData method, string parameters, string entityType, string cancellation, EntityData entity, Dictionary<string, EntityData> relationChildEntities, List<RelationData> emittedRelations, string parentSelectField)
    {
        var keyParamName = method.Parameters[0].Identifier;
        var parentStructMat = entity.StructMaterializerFullName;
        var keyDbType = ResolveDbType(entity.Keys[0], sqlBuilder);
        var parentKeyProp = entity.Keys[0].PropertyName;
        AppendHeader(source, method, parameters, isAsync: true);

        // Combined command text: parent SELECT + each child SELECT, joined via the dialect's batch hooks.
        // Collection and M:N relations use the by-FK const; reference (belongs-to) relations use the
        // _ByKey subquery const so the FK value is resolved server-side in the same round trip.
        var sqlFields = new List<string> { parentSelectField };
        var referenceSuffix = method.IncludeDeleted && entity.SoftDeleteColumn is not null
            ? "_ByKey_IncludeDeleted"
            : "_ByKey";
        foreach (var relation in emittedRelations)
        {
            var suffix = relation.IsCollection || relation.IsManyToMany ? "" : referenceSuffix;
            sqlFields.Add($"_sql_{relation.PropertyName}{suffix}");
        }
        AppendGridCommandText(source, sqlBuilder, sqlFields);

        // Deduped parameters, all bound to the input key value. Non-M:N collection children filter by
        // their own FK param; M:N and reference children use the parent-key param (already first).
        var paramNames = new List<string> { parentKeyProp };
        foreach (var relation in emittedRelations)
        {
            if (relation.IsCollection && !relation.IsManyToMany)
            {
                // The child SELECT names its parameter after this column's property, so bind the same name.
                var paramName = FindColumn(relationChildEntities[relation.PropertyName], relation.ForeignKeyProperty)!.PropertyName;
                if (!paramNames.Contains(paramName))
                {
                    paramNames.Add(paramName);
                }
            }
        }

        source.AppendLine("        await using var _grid = await Inquiry.QueryMultipleAsync(");
        source.AppendLine($"            new global::Inquiry.Commands.InquiryGeneratedCommand<{method.Parameters[0].TypeDisplay}>(");
        source.AppendLine("                _sql,");
        source.AppendLine($"                {keyParamName},");
        source.AppendLine($"                static (global::System.Data.Common.DbCommand _c, {method.Parameters[0].TypeDisplay} _key) =>");
        source.AppendLine("                {");
        for (var i = 0; i < paramNames.Count; i++)
        {
            var keyValue = BuildParameterValueExpression(entity.Keys[0], "_key", sqlBuilder);
            source.AppendLine($"                    var _p{i} = _c.CreateParameter();");
            source.AppendLine($"                    _p{i}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(paramNames[i]))}\";");
            if (keyDbType is not null)
            {
                source.AppendLine($"                    _p{i}.DbType = {keyDbType};");
            }

            AppendSizePrecision(source, entity.Keys[0], sqlBuilder, $"_p{i}", "                    ");
            source.AppendLine($"                    _p{i}.Value = {keyValue};");
            source.AppendLine($"                    _c.Parameters.Add(_p{i});");
        }
        source.AppendLine("                }),");
        source.AppendLine($"            {cancellation}).ConfigureAwait(false);");
        source.AppendLine($"        var _entity = await _grid.ReadGeneratedSingleOrDefaultAsync<{entityType}, {parentStructMat}>(default, {cancellation}).ConfigureAwait(false);");
        source.AppendLine("        if (_entity is not null)");
        source.AppendLine("        {");
        foreach (var relation in emittedRelations)
        {
            var childEntity = relationChildEntities[relation.PropertyName];
            if (relation.IsCollection || relation.IsManyToMany)
            {
                source.AppendLine($"            _entity.{relation.PropertyName} = await _grid.ReadListAsync<{childEntity.FullyQualifiedName}, {childEntity.StructMaterializerFullName}>(default, {cancellation}).ConfigureAwait(false);");
            }
            else
            {
                source.AppendLine($"            _entity.{relation.PropertyName} = await _grid.ReadGeneratedSingleOrDefaultAsync<{childEntity.FullyQualifiedName}, {childEntity.StructMaterializerFullName}>(default, {cancellation}).ConfigureAwait(false);");
            }
        }
        source.AppendLine("        }");
        source.AppendLine("        return _entity;");
        source.AppendLine("    }");
    }

    private static void EmitSelectOneByKeyEagerSeparate(StringBuilder source, SqlBuilder sqlBuilder, StoreMethodData method, string parameters, string entityType, string cancellation, EntityData entity, Dictionary<string, EntityData> relationChildEntities, string parentSelectField)
    {
        // Eager-on-composite is rejected in validation, so entity.Keys.Count == 1 here.
        var keyParamName = method.Parameters[0].Identifier;
        // Bind the key/FK predicate parameters with their resolved DbType (e.g. AnsiString for a
        // non-unicode varchar key) so the eager-load lookups SEEK the varchar index instead of scanning —
        // mirroring the main (non-eager) param path. Without this the params default to inferred nvarchar.
        var parentStructMat = entity.StructMaterializerFullName;
        AppendHeader(source, method, parameters, isAsync: true);
        source.AppendLine($"        var _entity = await Inquiry.QueryGeneratedSingleOrDefaultAsync<{entityType}, {method.Parameters[0].TypeDisplay}, {parentStructMat}>(");
        AppendSingleParameterGeneratedCommand(source, sqlBuilder, parentSelectField, method.Parameters[0].TypeDisplay, keyParamName, entity.Keys[0].PropertyName, entity.Keys[0], "            ");
        source.AppendLine("            default,");
        source.AppendLine($"            {cancellation}).ConfigureAwait(false);");
        source.AppendLine("        if (_entity is not null)");
        source.AppendLine("        {");
        foreach (var relation in entity.Relations)
        {
            if (!relationChildEntities.TryGetValue(relation.PropertyName, out var childEntity))
            {
                continue;
            }

            var childType = childEntity.FullyQualifiedName;
            var childStructMat = childEntity.StructMaterializerFullName;
            var fieldName = $"_sql_{relation.PropertyName}";
            if (relation.IsManyToMany)
            {
                // The JOIN const filters by this entity's key (bound as the parent key parameter).
                source.AppendLine($"            var _{relation.PropertyName}_list = new global::System.Collections.Generic.List<{childType}>();");
                source.AppendLine($"            await foreach (var _child in {ConfigureAwaitEnumerable}(Inquiry.QueryAsync<{childType}, {method.Parameters[0].TypeDisplay}, {childStructMat}>(");
                AppendSingleParameterGeneratedCommand(source, sqlBuilder, fieldName, method.Parameters[0].TypeDisplay, "_entity." + entity.Keys[0].PropertyName, entity.Keys[0].PropertyName, entity.Keys[0], "                ");
                source.AppendLine("                default,");
                source.AppendLine($"                {cancellation}), false))");
                source.AppendLine($"                _{relation.PropertyName}_list.Add(_child);");
                source.AppendLine($"            _entity.{relation.PropertyName} = _{relation.PropertyName}_list;");
                continue;
            }

            if (relation.IsCollection)
            {
                source.AppendLine($"            var _{relation.PropertyName}_list = new global::System.Collections.Generic.List<{childType}>();");
                source.AppendLine($"            await foreach (var _child in {ConfigureAwaitEnumerable}(Inquiry.QueryAsync<{childType}, {method.Parameters[0].TypeDisplay}, {childStructMat}>(");
                AppendSingleParameterGeneratedCommand(source, sqlBuilder, fieldName, method.Parameters[0].TypeDisplay, "_entity." + entity.Keys[0].PropertyName, FindColumn(childEntity, relation.ForeignKeyProperty)!.PropertyName, entity.Keys[0], "                ");
                source.AppendLine("                default,");
                source.AppendLine($"                {cancellation}), false))");
                source.AppendLine($"                _{relation.PropertyName}_list.Add(_child);");
                source.AppendLine($"            _entity.{relation.PropertyName} = _{relation.PropertyName}_list;");
            }
            else
            {
                var parentKeyPropertyName = childEntity.Keys[0].PropertyName;
                var parentFkColumn = FindColumn(entity, relation.ForeignKeyProperty)!;
                source.AppendLine($"            _entity.{relation.PropertyName} = await Inquiry.QueryGeneratedSingleOrDefaultAsync<{childType}, {parentFkColumn.Type.DisplayName}, {childStructMat}>(");
                AppendSingleParameterGeneratedCommand(source, sqlBuilder, fieldName, parentFkColumn.Type.DisplayName, "_entity." + relation.ForeignKeyProperty, parentKeyPropertyName, childEntity.Keys[0], "                ");
                source.AppendLine("                default,");
                source.AppendLine($"                {cancellation}).ConfigureAwait(false);");
            }
        }
        source.AppendLine("        }");
        source.AppendLine("        return _entity;");
        source.AppendLine("    }");
    }

    private static void EmitSelectAllEager(StringBuilder source, SqlBuilder sqlBuilder, StoreMethodData method, string entityType, string cancellation, EntityData entity, Dictionary<string, EntityData> relationChildEntities, Dictionary<string, EntityData> relationJunctionEntities, string parentSelectField)
    {
        // A buffered Task<IReadOnlyList<T>> method runs the same reads, collects the stitched parents and
        // returns them. The grid is disposed before the task completes, so no reader outlives the call.
        var buffered = method.ReturnsList;
        var parametersWithAttr = GetParameterDeclaration(method.Parameters, enumeratorCancellation: !buffered);
        var parentStructMat = entity.StructMaterializerFullName;
        AppendHeader(source, method, parametersWithAttr, isAsync: true);

        // Relations that actually emit a child fetch (a relation with no resolved child entity is skipped).
        var emittedRelations = new List<RelationData>();
        foreach (var relation in entity.Relations)
        {
            if (relationChildEntities.ContainsKey(relation.PropertyName))
            {
                emittedRelations.Add(relation);
            }
        }

        // Single-round-trip (grid) path: one multi-result command — the parent SELECT plus each relation's
        // child (and junction) SELECT — read in order through an InquiryGridReader, instead of one round trip
        // per relation (#70). Requires a dialect that returns multiple result sets from one command: a
        // ;-separated batch on most dialects, Oracle's DBMS_SQL.RETURN_RESULT PL/SQL wrapper via the
        // MultiResultBatch* hooks.
        var useGrid = sqlBuilder.SupportsMultiResultBatch && emittedRelations.Count > 0;
        var relationSqlSuffix = method.IncludeDeleted && entity.SoftDeleteColumn is not null
            ? "_IncludeDeleted"
            : string.Empty;

        // On the grid path, child result sets stream through ReadForEachAsync so no intermediate
        // list is allocated — rows go directly into grouping dictionaries. The lambda uses
        // return instead of continue to skip a row.
        var skipRow = useGrid ? "return" : "continue";

        void AppendChildLoopOpen(string loopVar, string rowType, string rowStructMat, string sqlField)
        {
            if (useGrid)
            {
                source.AppendLine($"        await _grid.ReadForEachAsync<{rowType}, {rowStructMat}>(default, {loopVar} =>");
                source.AppendLine("        {");
            }
            else
            {
                source.AppendLine($"        await foreach (var {loopVar} in {ConfigureAwaitEnumerable}(Inquiry.QueryAsync<{rowType}, byte, {rowStructMat}>({EmptyGeneratedCommand(sqlField)}, default, {cancellation}), false))");
                source.AppendLine("        {");
            }
        }

        void AppendChildLoopClose()
        {
            if (useGrid)
            {
                source.AppendLine($"        }}, {cancellation}).ConfigureAwait(false);");
            }
            else
            {
                source.AppendLine("        }");
            }
        }

        // Dictionary capacity. On the non-grid path the parent list is materialized first, so its count is
        // available; on the grid path parents have not been read yet (they are the LAST result set). Two of
        // the four hints were dimensionally wrong anyway — _childByKey_ is keyed by the child's key and
        // _parents_ by the referenced entity's key, neither of which is bounded by the parent count — so
        // dropping them there costs a few amortized rehashes and removes two over-allocations.
        var dictCapacity = useGrid ? string.Empty : "_entities.Count";

        bool PreserveOffset(TypeData type)
            => sqlBuilder.PreserveKeyOffset && type.NonNullableDisplayName == "global::System.DateTimeOffset";

        string DictionaryKeyType(TypeData type)
        {
            if (PreserveOffset(type))
            {
                return "(long, global::System.TimeSpan)";
            }

            return type.IsByteArray ? "string" : type.NonNullableDisplayName;
        }

        string DictionaryKeyValue(TypeData type, string value)
        {
            if (PreserveOffset(type))
            {
                return $"({value}.Ticks, {value}.Offset)";
            }

            return type.IsByteArray ? $"global::System.Convert.ToBase64String({value})" : value;
        }

        void AppendChildGrouping()
        {
            foreach (var relation in emittedRelations)
            {
                var childEntity = relationChildEntities[relation.PropertyName];
                var childType = childEntity.FullyQualifiedName;
                var fieldName = $"_sql_{relation.PropertyName}";
                var childStructMat = childEntity.StructMaterializerFullName;
                if (relation.IsManyToMany)
                {
                    // Load participating children indexed by key, then load participating junction rows and group the children
                    // under each parent key — a two-query in-memory assembly (no N+1) reusing both materializers.
                    var junctionEntity = relationJunctionEntities[relation.PropertyName];
                    var junctionType = junctionEntity.FullyQualifiedName;
                    var junctionStructMat = junctionEntity.StructMaterializerFullName;
                    var childKeys = childEntity.Keys;
                    var jParentFk = FindColumn(junctionEntity, relation.JunctionParentForeignKeyProperty!)!;
                    var jChildFks = new ColumnData[relation.JunctionChildForeignKeyProperties.Count];
                    for (var i = 0; i < jChildFks.Length; i++)
                    {
                        jChildFks[i] = FindColumn(junctionEntity, relation.JunctionChildForeignKeyProperties[i])!;
                    }

                    var parentKeyType = DictionaryKeyType(entity.Keys[0].Type);

                    // A composite child key indexes by a C# value tuple, which brings structural equality
                    // and hashing with it — no IEqualityComparer needed. Arity 1 stays scalar: ValueTuple<T>
                    // is not a tuple type in C#, so "(T)" would just be T anyway, and keeping the scalar
                    // shape leaves every existing generated store unchanged.
                    var childKeyType = childKeys.Count == 1
                        ? DictionaryKeyType(childKeys[0].Type)
                        : "(" + string.Join(", ", childKeys.AsImmutableArray().Select(k => DictionaryKeyType(k.Type))) + ")";

                    source.AppendLine($"        var _childByKey_{relation.PropertyName} = new global::System.Collections.Generic.Dictionary<{childKeyType}, {childType}>({dictCapacity});");
                    AppendChildLoopOpen("_c", childType, childStructMat, $"{fieldName}_All{relationSqlSuffix}");

                    // Every tuple component must be non-nullable, so each nullable one is skipped before
                    // the tuple is built — a null key column cannot match a junction row anyway.
                    var childKeyParts = new string[childKeys.Count];
                    for (var i = 0; i < childKeys.Count; i++)
                    {
                        var key = childKeys[i];
                        if (key.Type.IsNullable)
                        {
                            source.AppendLine($"            if (_c.{key.PropertyName} is null) {skipRow};");
                        }

                        childKeyParts[i] = DictionaryKeyValue(key.Type, NonNullableValueExpression(key.Type, $"_c.{key.PropertyName}"));
                    }

                    var childKeyExpression = childKeys.Count == 1
                        ? childKeyParts[0]
                        : "(" + string.Join(", ", childKeyParts) + ")";
                    source.AppendLine($"            _childByKey_{relation.PropertyName}[{childKeyExpression}] = _c;");
                    AppendChildLoopClose();

                    source.AppendLine($"        var _grouped_{relation.PropertyName} = new global::System.Collections.Generic.Dictionary<{parentKeyType}, global::System.Collections.Generic.List<{childType}>>({dictCapacity});");

                    var projectParent = useGrid && sqlBuilder.ProjectRelationKey(entity.Keys[0], jParentFk);
                    var projectChild = false;
                    if (useGrid)
                    {
                        for (var i = 0; i < childKeys.Count; i++)
                        {
                            if (sqlBuilder.ProjectRelationKey(childKeys[i], jChildFks[i]))
                            {
                                projectChild = true;
                                break;
                            }
                        }
                    }

                    var jParentReadCol = projectParent ? entity.Keys[0] : jParentFk;
                    var jChildReadCols = new ColumnData[jChildFks.Length];
                    for (var i = 0; i < jChildFks.Length; i++)
                    {
                        jChildReadCols[i] = projectChild ? childKeys[i] : jChildFks[i];
                    }

                    // How the junction's foreign keys are reached differs by path, but everything below is
                    // shared.
                    string jParentAccess;
                    var jChildAccess = new string[jChildFks.Length];
                    if (useGrid)
                    {
                        // The junction result set is projected to exactly (parent key/FK, child key/FK…), so read
                        // those ordinals off the reader — a junction row carries nothing else worth
                        // materializing. All are hoisted into locals before any use: the grid reads with
                        // SequentialAccess, which forbids revisiting a column, and the grouping below
                        // touches the parent key up to three times. The lambda parameter must be named
                        // `reader` — MaterializerEmitter.ReadExpression hard-codes that receiver.
                        source.AppendLine("        await _grid.ReadRowsAsync(reader =>");
                        source.AppendLine("        {");
                        source.AppendLine($"            {NullableLocalType(jParentReadCol.Type)} _jParentKey = {MaterializerEmitter.ReadExpression(jParentReadCol.Type, 0, sqlBuilder, jParentReadCol.EnumAsString, jParentReadCol.Converter, dateTimeKind: jParentReadCol.DateTimeKind)};");
                        for (var i = 0; i < jChildReadCols.Length; i++)
                        {
                            var fk = jChildReadCols[i];
                            // Unsuffixed for the single-column case, so a single-key association's
                            // generated store is unchanged by composite support landing.
                            var local = jChildReadCols.Length == 1 ? "_jChildKey" : $"_jChildKey{i}";
                            source.AppendLine($"            {NullableLocalType(fk.Type)} {local} = {MaterializerEmitter.ReadExpression(fk.Type, i + 1, sqlBuilder, fk.EnumAsString, fk.Converter, dateTimeKind: fk.DateTimeKind)};");
                            jChildAccess[i] = local;
                        }

                        jParentAccess = "_jParentKey";
                    }
                    else
                    {
                        // Multi-round-trip fallback: no grid, so the junction row still comes through its
                        // entity materializer and the SELECT still carries every column.
                        AppendChildLoopOpen("_j", junctionType, junctionStructMat, $"{fieldName}_Junction{relationSqlSuffix}");
                        jParentAccess = $"_j.{jParentFk.PropertyName}";
                        for (var i = 0; i < jChildFks.Length; i++)
                        {
                            jChildAccess[i] = $"_j.{jChildFks[i].PropertyName}";
                        }
                    }

                    var jChildKeyParts = new string[jChildReadCols.Length];
                    for (var i = 0; i < jChildReadCols.Length; i++)
                    {
                        if (jChildReadCols[i].Type.IsNullable)
                        {
                            source.AppendLine($"            if ({jChildAccess[i]} is null) {skipRow};");
                        }

                        jChildKeyParts[i] = DictionaryKeyValue(childKeys[i].Type, NonNullableValueExpression(jChildReadCols[i].Type, jChildAccess[i]));
                    }

                    if (jParentReadCol.Type.IsNullable)
                    {
                        source.AppendLine($"            if ({jParentAccess} is null) {skipRow};");
                    }

                    var jChildKeyExpression = jChildKeyParts.Length == 1
                        ? jChildKeyParts[0]
                        : "(" + string.Join(", ", jChildKeyParts) + ")";
                    var jParentKeyExpression = DictionaryKeyValue(entity.Keys[0].Type, NonNullableValueExpression(jParentReadCol.Type, jParentAccess));
                    source.AppendLine($"            if (!_childByKey_{relation.PropertyName}.TryGetValue({jChildKeyExpression}, out var _child)) {skipRow};");
                    source.AppendLine($"            if (!_grouped_{relation.PropertyName}.TryGetValue({jParentKeyExpression}, out var _grp))");
                    source.AppendLine("            {");
                    source.AppendLine($"                _grp = new global::System.Collections.Generic.List<{childType}>();");
                    source.AppendLine($"                _grouped_{relation.PropertyName}[{jParentKeyExpression}] = _grp;");
                    source.AppendLine("            }");
                    source.AppendLine("            _grp.Add(_child);");
                    AppendChildLoopClose();
                    continue;
                }

                if (relation.IsCollection)
                {
                    var childFkColumn = FindColumn(childEntity, relation.ForeignKeyProperty);
                    var projectKey = useGrid && childFkColumn is not null && sqlBuilder.ProjectRelationKey(entity.Keys[0], childFkColumn);
                    var keyColumn = projectKey ? entity.Keys[0] : childFkColumn;
                    var childFkNullable = childFkColumn?.Type.IsNullable ?? false;
                    var fkKeyType = keyColumn is null ? "object" : DictionaryKeyType(keyColumn.Type);

                    source.AppendLine($"        var _grouped_{relation.PropertyName} = new global::System.Collections.Generic.Dictionary<{fkKeyType}, global::System.Collections.Generic.List<{childType}>>({dictCapacity});");
                    AppendRelationLoop("_c", projectKey);
                    if (projectKey)
                    {
                        var readExpr = MaterializerEmitter.ReadExpression(entity.Keys[0].Type, childEntity.Columns.Count, sqlBuilder, entity.Keys[0].EnumAsString, entity.Keys[0].Converter, dateTimeKind: entity.Keys[0].DateTimeKind);
                        if (entity.Keys[0].Type.IsNullable)
                        {
                            source.AppendLine($"            var _fkRaw = {readExpr};");
                            source.AppendLine($"            if (_fkRaw is null) {skipRow};");
                            source.AppendLine($"            var _fkVal = {DictionaryKeyValue(entity.Keys[0].Type, NonNullableValueExpression(entity.Keys[0].Type, "_fkRaw"))};");
                        }
                        else
                        {
                            source.AppendLine($"            var _fkVal = {DictionaryKeyValue(entity.Keys[0].Type, readExpr)};");
                        }
                    }
                    else if (childFkNullable)
                    {
                        source.AppendLine($"            if (_c.{relation.ForeignKeyProperty} is null) {skipRow};");
                        source.AppendLine($"            var _fkVal = {DictionaryKeyValue(childFkColumn!.Type, NonNullableValueExpression(childFkColumn.Type, $"_c.{relation.ForeignKeyProperty}"))};");
                    }
                    else
                    {
                        var fkValue = $"_c.{relation.ForeignKeyProperty}";
                        source.AppendLine($"            var _fkVal = {(childFkColumn is null ? fkValue : DictionaryKeyValue(childFkColumn.Type, fkValue))};");
                    }
                    source.AppendLine($"            if (!_grouped_{relation.PropertyName}.TryGetValue(_fkVal, out var _grp))");
                    source.AppendLine("            {");
                    source.AppendLine($"                _grp = new global::System.Collections.Generic.List<{childType}>();");
                    source.AppendLine($"                _grouped_{relation.PropertyName}[_fkVal] = _grp;");
                    source.AppendLine("            }");
                    source.AppendLine("            _grp.Add(_c);");
                    AppendChildLoopClose();
                }
                else
                {
                    var parentFkColumn = FindColumn(entity, relation.ForeignKeyProperty);
                    var projectKey = useGrid && parentFkColumn is not null && sqlBuilder.ProjectRelationKey(parentFkColumn, childEntity.Keys[0]);
                    var keyColumn = projectKey ? parentFkColumn! : childEntity.Keys[0];
                    var relatedKeyProperty = childEntity.Keys[0].PropertyName;
                    var childKeyNullable = childEntity.Keys[0].Type.IsNullable;
                    var parentKeyType = DictionaryKeyType(keyColumn.Type);

                    source.AppendLine($"        var _parents_{relation.PropertyName} = new global::System.Collections.Generic.Dictionary<{parentKeyType}, {childType}>({dictCapacity});");
                    AppendRelationLoop("_p", projectKey);
                    if (childKeyNullable)
                    {
                        source.AppendLine($"            if (_p.{relatedKeyProperty} is null) {skipRow};");
                    }
                    if (projectKey)
                    {
                        var readExpr = MaterializerEmitter.ReadExpression(parentFkColumn!.Type, childEntity.Columns.Count, sqlBuilder, parentFkColumn.EnumAsString, parentFkColumn.Converter, dateTimeKind: parentFkColumn.DateTimeKind);
                        if (parentFkColumn.Type.IsNullable)
                        {
                            source.AppendLine($"            var _relKey = {readExpr};");
                            source.AppendLine($"            if (_relKey is null) {skipRow};");
                            source.AppendLine($"            _parents_{relation.PropertyName}[{DictionaryKeyValue(parentFkColumn.Type, NonNullableValueExpression(parentFkColumn.Type, "_relKey"))}] = _p;");
                        }
                        else
                        {
                            source.AppendLine($"            _parents_{relation.PropertyName}[{DictionaryKeyValue(parentFkColumn.Type, readExpr)}] = _p;");
                        }
                    }
                    else
                    {
                        var key = DictionaryKeyValue(childEntity.Keys[0].Type, NonNullableValueExpression(childEntity.Keys[0].Type, $"_p.{relatedKeyProperty}"));
                        source.AppendLine($"            _parents_{relation.PropertyName}[{key}] = _p;");
                    }
                    AppendChildLoopClose();
                }

                void AppendRelationLoop(string variable, bool projectKey)
                {
                    if (projectKey)
                    {
                        source.AppendLine("        await _grid.ReadRowsAsync(reader =>");
                        source.AppendLine("        {");
                        source.AppendLine($"            var {variable} = default({childStructMat}).Materialize(reader);");
                    }
                    else
                    {
                        AppendChildLoopOpen(variable, childType, childStructMat, $"{fieldName}_All{relationSqlSuffix}");
                    }
                }
            }
        }

        // Assigns each relation property on a single materialized parent. Driven from emittedRelations —
        // the same list AppendChildGrouping walks — so a relation can never be stitched without having
        // been grouped (which would reference an undeclared local).
        void AppendStitch()
        {
            foreach (var relation in emittedRelations)
            {
                var childEntity = relationChildEntities[relation.PropertyName];
                var childType = childEntity.FullyQualifiedName;
                if (relation.IsCollection)
                {
                    // A many-to-many or projected collection group is keyed by this entity's key; a
                    // non-projected collection group by the child's foreign key, which the lookup value
                    // may convert to implicitly.
                    var childFkCol = relation.IsManyToMany ? null : FindColumn(childEntity, relation.ForeignKeyProperty);
                    var projectKey = useGrid && childFkCol is not null && sqlBuilder.ProjectRelationKey(entity.Keys[0], childFkCol);
                    var groupKeyType = (relation.IsManyToMany || projectKey ? null : childFkCol?.Type)
                        ?? entity.Keys[0].Type;
                    if (entity.Keys[0].Type.IsNullable)
                    {
                        source.AppendLine($"            _entity.{relation.PropertyName} = _entity.{entity.Keys[0].PropertyName} is null");
                        source.AppendLine($"                ? new global::System.Collections.Generic.List<{childType}>()");
                        source.AppendLine($"                : (_grouped_{relation.PropertyName}.TryGetValue({DictionaryKeyValue(groupKeyType, NonNullableValueExpression(entity.Keys[0].Type, $"_entity.{entity.Keys[0].PropertyName}"))}, out var _rel_{relation.PropertyName}) ? _rel_{relation.PropertyName} : new global::System.Collections.Generic.List<{childType}>());");
                    }
                    else
                    {
                        source.AppendLine($"            _entity.{relation.PropertyName} = _grouped_{relation.PropertyName}.TryGetValue({DictionaryKeyValue(groupKeyType, $"_entity.{entity.Keys[0].PropertyName}")}, out var _rel_{relation.PropertyName}) ? _rel_{relation.PropertyName} : new global::System.Collections.Generic.List<{childType}>();");
                    }
                }
                else
                {
                    var parentFkColumn = FindColumn(entity, relation.ForeignKeyProperty);
                    var projectKey = useGrid && parentFkColumn is not null && sqlBuilder.ProjectRelationKey(parentFkColumn, childEntity.Keys[0]);
                    var lookupKeyType = projectKey ? parentFkColumn!.Type : childEntity.Keys[0].Type;
                    var parentFkNullable = parentFkColumn?.Type.IsNullable ?? false;
                    if (parentFkNullable)
                    {
                        source.AppendLine($"            _entity.{relation.PropertyName} = _entity.{relation.ForeignKeyProperty} is null");
                        source.AppendLine($"                ? null");
                        source.AppendLine($"                : (_parents_{relation.PropertyName}.TryGetValue({DictionaryKeyValue(lookupKeyType, NonNullableValueExpression(parentFkColumn!.Type, $"_entity.{relation.ForeignKeyProperty}"))}, out var _rel_{relation.PropertyName}) ? _rel_{relation.PropertyName} : null);");
                    }
                    else
                    {
                        source.AppendLine($"            _entity.{relation.PropertyName} = _parents_{relation.PropertyName}.TryGetValue({DictionaryKeyValue(lookupKeyType, $"_entity.{relation.ForeignKeyProperty}")}, out var _rel_{relation.PropertyName}) ? _rel_{relation.PropertyName} : null;");
                    }
                }
            }
        }

        if (useGrid)
        {
            // Result sets are ordered CHILDREN FIRST, PARENT LAST (#70). Every child SELECT filters through
            // a parent-key subquery, so none of them depends on the parent result set having been read —
            // which means the grouping dictionaries can be fully built before the first parent row arrives,
            // and parents can then stream straight out of the reader, stitched and yielded one at a time.
            // Nothing buffers the parent set.
            //
            // Ordering invariant: sqlFields and AppendChildGrouping both walk emittedRelations in the same
            // order, and a many-to-many relation contributes its _All set immediately before its _Junction
            // set in both. Break that correspondence and the reads silently consume the wrong result set.
            //
            // Read-consistency note: statements in one batch are not atomic outside a snapshot or
            // repeatable-read transaction. With children first, a parent inserted mid-batch is returned
            // with an empty collection (previously it was omitted entirely). Neither ordering ever
            // guaranteed consistency; see the [InquirySelectAllEager] docs.
            var sqlFields = new List<string>();
            foreach (var relation in emittedRelations)
            {
                sqlFields.Add($"_sql_{relation.PropertyName}_All{relationSqlSuffix}");
                if (relation.IsManyToMany)
                {
                    sqlFields.Add($"_sql_{relation.PropertyName}_Junction{relationSqlSuffix}");
                }
            }
            sqlFields.Add(parentSelectField);

            // The combined command is parameterless: the child _All / _Junction selects use subquery
            // filters (no @-parameters), so there is nothing to bind.
            AppendGridCommandText(source, sqlBuilder, sqlFields);
            source.AppendLine("        await using var _grid = await Inquiry.QueryMultipleAsync(");
            source.AppendLine($"            {EmptyGeneratedCommand("_sql")},");
            source.AppendLine($"            {cancellation}).ConfigureAwait(false);");

            AppendChildGrouping();
            source.AppendLine();

            // ReadStreamAsync returns IAsyncEnumerable<T>, so ConfigureAwait is the extension method and
            // must be called as a static — generated stores emit no usings.
            if (buffered)
            {
                source.AppendLine($"        var _result = new global::System.Collections.Generic.List<{entityType}>();");
            }

            source.AppendLine($"        await foreach (var _entity in {ConfigureAwaitEnumerable}(_grid.ReadStreamAsync<{entityType}, {parentStructMat}>(default, {cancellation}), false))");
            source.AppendLine("        {");
            AppendStitch();
            source.AppendLine(buffered ? "            _result.Add(_entity);" : "            yield return _entity;");
            source.AppendLine("        }");
            if (buffered)
            {
                source.AppendLine("        return _result;");
            }
        }
        else
        {
            // Separate-query fallback: the parent set must be materialized up front so the child queries
            // can be skipped entirely when there are none.
            source.AppendLine($"        var _entities = new global::System.Collections.Generic.List<{entityType}>();");
            source.AppendLine($"        await foreach (var _e in {ConfigureAwaitEnumerable}(Inquiry.QueryAsync<{entityType}, byte, {parentStructMat}>({EmptyGeneratedCommand(parentSelectField)}, default, {cancellation}), false))");
            source.AppendLine("            _entities.Add(_e);");
            source.AppendLine("        if (_entities.Count == 0)");
            source.AppendLine(buffered ? "            return _entities;" : "            yield break;");
            source.AppendLine();

            AppendChildGrouping();
            source.AppendLine();

            source.AppendLine("        foreach (var _entity in _entities)");
            source.AppendLine("        {");
            AppendStitch();
            if (!buffered)
            {
                source.AppendLine("            yield return _entity;");
            }

            source.AppendLine("        }");
            if (buffered)
            {
                source.AppendLine("        return _entities;");
            }
        }
        source.AppendLine("    }");
    }

    /// <summary>
    /// Emits a throwing-stub body for a method whose operation the active dialect cannot emit (e.g.
    /// Oracle INSERT…RETURNING). The partial declaration is still satisfied so the rest of the store
    /// compiles; calling the method throws <see cref="System.NotSupportedException"/>. Paired with the
    /// INQ039 diagnostic reported by <c>StoreProcessor</c>.
    /// </summary>
    public static void EmitUnsupportedStub(StringBuilder source, StoreMethodData method, string reason)
    {
        method = method with { UnsupportedReason = reason };
        var parameters = GetParameterDeclaration(method.Parameters);
        AppendHeader(source, method, parameters, isAsync: false);
        source.AppendLine($"        throw new global::System.NotSupportedException({GeneratorHelpers.Literal(reason)});");
        source.AppendLine("    }");
    }

    // Generated locals share the method scope with its parameters, so add underscores until no parameter uses the name.
    private static string UnusedParameterName(StoreMethodData method, string name)
    {
        var underscores = 0;
        while (method.Parameters.AsImmutableArray().Any(parameter => string.Equals(parameter.Name, new string('_', underscores) + name, StringComparison.Ordinal)))
        {
            underscores++;
        }

        return new string('_', underscores) + name;
    }

    private static string? AggregateDateTimeKind(EntityData entity, StoreMethodData method)
    {
        if (method.ScalarResultType is not ("global::System.DateTime" or "global::System.DateTime?"))
        {
            return null;
        }

        return entity.Columns.AsImmutableArray().FirstOrDefault(column =>
            string.Equals(column.PropertyName, method.AggregateColumn, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(column.ColumnName, method.AggregateColumn, StringComparison.OrdinalIgnoreCase))?.DateTimeKind;
    }

    private static void AppendHeader(StringBuilder source, StoreMethodData method, string parameters, bool isAsync)
    {
        AppendDocumentation(source, method);
        var asyncModifier = isAsync ? "async " : string.Empty;
        source.AppendLine($"    public {asyncModifier}partial {method.ReturnTypeDisplay} {method.Name}({parameters})");
        source.AppendLine("    {");
    }

    internal static void AppendDocumentation(StringBuilder source, StoreMethodData method)
    {
        XElement member;
        var encodedCommands = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            member = method.DocumentationXml is null
                ? new XElement("member")
                : XElement.Parse(method.DocumentationXml, LoadOptions.PreserveWhitespace);
            if (member.Name.LocalName != "member")
            {
                member = new XElement("member", member);
            }
        }
        catch
        {
            member = new XElement("member");
        }

        AppendContractDocumentation(member, method);

        if (method.GeneratedCommands.Count > 0)
        {
            var remarks = member.Elements("remarks").LastOrDefault();
            if (remarks is null)
            {
                remarks = new XElement("remarks");
                member.Add(remarks);
            }

            var commandIndex = 0;
            foreach (var command in method.GeneratedCommands.AsImmutableArray())
            {
                var marker = $"__INQUIRY_GENERATED_COMMAND_{commandIndex++}__";
                encodedCommands[marker] = EncodeGeneratedCommand(command.CommandText);
                remarks.Add(
                    new XElement("para", $"Generated {command.Label}:"),
                    new XElement("code", marker));
            }
        }

        foreach (var node in member.Nodes().Where(static node => node is not XText text || !string.IsNullOrWhiteSpace(text.Value)))
        {
            var documentation = node.ToString();
            foreach (var command in encodedCommands)
            {
                documentation = documentation.Replace(command.Key, command.Value);
            }

            foreach (var line in documentation.Replace("\r\n", "\n").Split('\n'))
            {
                source.Append("    /// ").AppendLine(line);
            }
        }
    }

    private static void AppendContractDocumentation(XElement member, StoreMethodData method)
    {
        if (method.UnsupportedReason is not null)
        {
            member.Elements("summary").Remove();
            member.Elements("returns").Remove();
            member.Add(new XElement("summary", "This operation is unsupported by the selected provider."));
            member.Add(new XElement("returns", "No result: invocation throws synchronously before returning a task or stream."));
            member.Add(new XElement("exception", new XAttribute("cref", "System.NotSupportedException"), DocumentationText(method.UnsupportedReason)));
            return;
        }

        var entityWrite = method.Operation is StoreOperation.Insert or StoreOperation.Update or StoreOperation.Upsert;
        var stream = method.ReturnTypeDisplay.Contains("IAsyncEnumerable<");
        var result = method.Operation switch
        {
            StoreOperation.UpdateByPredicate when method.PredicateUpdateReturn != PredicateUpdateReturn.RowCount => method.ReturnsList
                ? "One entry per updated row, read as it is after the update, in no particular order. Empty when no row matches."
                : "The updated row or value, read as it is after the update, or null when no row matches.",
            StoreOperation.Insert or StoreOperation.Upsert => method.ReturnsEntity
                ? "A newly materialized result entity, or null when the operation returns no row. Use the returned key and database values; the input is not refreshed."
                : "The provider's affected-row count, not a generated key. Database-generated values are not copied into the input.",
            StoreOperation.Update or StoreOperation.DeleteOneByKey or StoreOperation.RestoreOneByKey => method.ReturnsEntity
                ? "The returned row, or null when no row matches. Use the returned entity and token for subsequent writes; the input is not refreshed."
                : "True when a row is affected; false when no row matches. The input is not refreshed with a new concurrency token.",
            StoreOperation.InsertAll or StoreOperation.UpdateAll or StoreOperation.DeleteAll or StoreOperation.UpdateByPredicate or StoreOperation.DeleteByPredicate
                => "The total affected-row count, not generated keys or refreshed entities.",
            StoreOperation.BulkInsert => "The number of rows reported by the bulk operation, not generated keys.",
            StoreOperation.SelectOneByKey or StoreOperation.SelectOneByKeyEager or StoreOperation.SelectTopByOrder
                => "The matching entity, or null when no row matches.",
            StoreOperation.SelectOneByField
                => "The matching result, or null when no row matches. More than one matching row throws InvalidOperationException.",
            StoreOperation.Exists => "Whether a matching row exists.",
            StoreOperation.Count => "The number of matching rows, converted to the declared scalar type.",
            StoreOperation.Aggregate => "The aggregate converted to the declared type; SQL NULL becomes default(T).",
            StoreOperation.StoredProcedure => method.ProcedureReturn switch
            {
                ProcedureReturnKind.TaskOfOutputScalar => method.ProcedureReturnsValue
                    ? "The procedure's integer RETURN status, not affected rows or a SELECT result."
                    : "The selected OUTPUT or INOUT value, converted to the declared type; SQL NULL becomes default(T).",
                ProcedureReturnKind.TaskOfInt => "The provider's affected-row count, which may be -1; not RETURN status, OUTPUT, or a SELECT result.",
                ProcedureReturnKind.TaskOfEntity => "The sole result entity, or null when empty. Multiple rows are rejected.",
                ProcedureReturnKind.TaskOfEntityList => "Buffered procedure result rows; an empty result becomes an empty list.",
                ProcedureReturnKind.TaskOfMultipleResultSets => "Buffered result sets in tuple order; an empty set becomes an empty list.",
                _ => "A deferred stream of procedure result rows.",
            },
            StoreOperation.Query => method.QueryReturn switch
            {
                QueryReturnKind.List => "Buffered result rows, mapped to properties by column name; an empty result becomes an empty list.",
                QueryReturnKind.SingleOrDefault => "The sole result row, mapped to properties by column name, or null when empty. Multiple rows are rejected.",
                QueryReturnKind.RowCount => "The provider's affected-row count, which may be -1 for a statement that reports none.",
                _ => "The first column of the first row, converted to the declared type; no row or SQL NULL becomes default(T).",
            },
            _ => stream ? "A deferred stream of matching rows." : "Buffered matching results, including page metadata when declared.",
        };
        if (!member.Elements("summary").Any())
        {
            member.Add(new XElement("summary", $"Executes the generated {method.Operation} operation."));
        }

        if (!member.Elements("returns").Any())
        {
            member.Add(new XElement("returns", result));
        }

        foreach (var parameter in method.Parameters.AsImmutableArray())
        {
            if (member.Elements("param").Any(element => (string?)element.Attribute("name") == parameter.Name))
            {
                continue;
            }

            string help;
            if (parameter.IsCancellationToken)
            {
                help = "Requests cancellation; cancellation does not prove that a write was rolled back.";
            }
            else if (entityWrite)
            {
                help = "The input entity. Configured client-generated keys and audit values may be assigned before execution; database values and tokens are not copied back.";
            }
            else
            {
                help = method.Operation switch
                {
                    StoreOperation.StoredProcedure => "The bound procedure input. An INOUT replacement is returned as the task result, not assigned to this argument.",
                    StoreOperation.Query => "The value bound to the SQL parameter of the same name.",
                    _ => "The declared key, filter, paging, batch, or option input used by this operation.",
                };
            }

            member.Add(new XElement("param", new XAttribute("name", parameter.Name), help));
        }
        var remarks = new XElement("remarks",
            new XElement("para", result),
            new XElement("para", stream
                ? "Database execution and materialization can fail during enumeration after earlier rows have been yielded. Dispose the enumerator within its service scope; disposal can also fail."
                : "Validation may throw at invocation; database execution, conversion, and cleanup errors can fault the returned task. A write may have executed before a later failure."));
        if (entityWrite || method.Operation is StoreOperation.InsertAll or StoreOperation.UpdateAll or StoreOperation.BulkInsert)
        {
            remarks.Add(new XElement("para", "Configured SequentialGuid keys are assigned when unset on insert/upsert paths, and applicable audit assignments mutate inputs before execution. Failures do not undo these in-memory assignments. Database-generated identities and concurrency tokens are not copied into inputs."));
        }

        member.Add(remarks);
        AddException("System.OperationCanceledException", "Cancellation is observed; provider timeouts may instead retain their provider exception type.");
        AddException("System.Data.Common.DbException", "The provider reports a database failure; its specific exception type and error details are preserved.");
        AddException("System.AggregateException", "Execution and cleanup both fail, or multiple cleanup operations fail. Inspect the inner exceptions.");
        if (method.Operation == StoreOperation.StoredProcedure && method.ProcedureReturn == ProcedureReturnKind.TaskOfEntity)
        {
            AddException("System.InvalidOperationException", "The procedure returns more than one row.");
        }

        if (method.Operation == StoreOperation.Query && method.QueryReturn is QueryReturnKind.List or QueryReturnKind.SingleOrDefault)
        {
            AddException("System.InvalidOperationException", method.QueryReturn == QueryReturnKind.SingleOrDefault
                ? "The query returns more than one row, or a result column cannot be mapped to the row type."
                : "A result column cannot be mapped to the row type.");
        }

        if (method.HasConcurrencyToken && method.Operation is (StoreOperation.Update or StoreOperation.DeleteOneByKey))
        {
            AddException("Inquiry.InquiryConcurrencyException", "A concurrency-token mutation matches no row and ThrowOnConcurrencyConflict is enabled.");
        }

        void AddException(string type, string text)
        {
            if (!member.Elements("exception").Any(element => (string?)element.Attribute("cref") == type))
            {
                member.Add(new XElement("exception", new XAttribute("cref", type), text));
            }
        }
    }

    private static string EncodeGeneratedCommand(string commandText)
    {
        // Numeric entities display as the original SQL in IntelliSense without duplicating executable
        // parameter and quoted-identifier tokens in source-based generator checks.
        return new XText(DocumentationText(commandText)).ToString()
            .Replace("@", "&#64;")
            .Replace("`", "&#96;");
    }

    // XML rejects some characters, and U+0085, U+2028 and U+2029 end a /// comment line.
    // Show those characters as C# escapes and keep all other text as written.
    private static string DocumentationText(string text)
    {
        StringBuilder? result = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var paired = char.IsHighSurrogate(c)
                ? i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])
                : char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(text[i - 1]);
            if (!paired && (c is '\u0085' or '\u2028' or '\u2029' || !System.Xml.XmlConvert.IsXmlChar(c)))
            {
                result ??= new StringBuilder(text, 0, i, text.Length + 16);
                result.Append(GeneratorHelpers.Escape(c.ToString()));
            }
            else
            {
                result?.Append(c);
            }
        }

        return result?.ToString() ?? text;
    }

    /// <summary>The per-method SQL const of an <c>[InquiryUpsert(MatchOn = ...)]</c> method.</summary>
    internal static string MatchOnUpsertField(StoreMethodData method)
        => (method.ReturnsEntity ? "_sqlUpsertReturning_" : "_sqlUpsert_") + method.MemberName;

    private static bool ShouldUseInsertWhenKeyIsNull(EntityData entity)
        => entity.Keys[0].Type.IsNullable && (entity.Keys[0].IsGenerated || entity.Keys[0].UseDatabaseDefault);

    private static bool HasSequentialGuidKey(EntityData entity)
    {
        foreach (var key in entity.Keys.AsImmutableArray())
        {
            if (key.IsSequentialGuid)
            {
                return true;
            }
        }

        return false;
    }

    private static string SequentialGuidUnsetCheck(ColumnData key, string access)
        => key.Type.IsNullable
            ? $"{access} is null || {access} == global::System.Guid.Empty"
            : $"{access} == global::System.Guid.Empty";

    /// <summary>
    /// Emits the unset-key check + dialect-aware sequential GUID assignment for a single entity
    /// parameter (null/empty for Guid?). The factory call is dialect-specific via
    /// <see cref="SqlBuilder.SequentialGuidFactoryExpression"/>.
    /// Every [InquiryKey(SequentialGuid = true)] key is assigned (a composite key may flag more
    /// than one part). The assignment mutates the caller's entity so the generated key is
    /// observable after the call. INQ047 validation already cleared the flag for anything that
    /// is not a plain client-supplied Guid key.
    /// </summary>
    private static void EmitSequentialGuidAssignment(StringBuilder source, EntityData entity, string parameter, string indent, SqlBuilder sqlBuilder)
    {
        foreach (var key in entity.Keys.AsImmutableArray())
        {
            if (!key.IsSequentialGuid)
            {
                continue;
            }

            var access = $"{parameter}.{key.PropertyName}";
            source.AppendLine($"{indent}if ({SequentialGuidUnsetCheck(key, access)})");
            source.AppendLine($"{indent}{{");
            source.AppendLine($"{indent}    {access} = {sqlBuilder.SequentialGuidFactoryExpression};");
            source.AppendLine($"{indent}}}");
            source.AppendLine();
        }
    }

    /// <summary>
    /// Emits a bulk-copy-dialect <c>[InquiryBulkInsert]</c> method: a static
    /// <c>InquiryBulkInsertDefinition&lt;T&gt;</c> field (raw table/columns + an ordinal accessor
    /// reusing the binder's converter/enum-aware value expressions) and a body that streams the
    /// rows through <c>IInquiry.BulkInsertAsync</c>. Sequential-GUID keys and auditing timestamps
    /// are stamped per row by a local iterator as the stream is enumerated, so the semantics match
    /// the batch-insert path without buffering the collection.
    /// </summary>
    private static void EmitBulkInsert(
        StringBuilder source,
        StoreMethodData method,
        string parameters,
        EntityData entity,
        string entityType,
        string cancellation,
        SqlBuilder sqlBuilder)
    {
        var insertable = SelectMutationColumns(entity, includeKey: false);
        var itemsExpression = NonNullBatchItemsExpression(method.Parameters[0]);
        var definitionField = $"_bulkDef_{method.MemberName}";
        var optionsExpression = method.Parameters.Count == 3 ? method.Parameters[1].Identifier : "null";

        var dbTypeExprs = insertable.Select(c => ResolveDbType(c, sqlBuilder)).ToArray();
        var hasColumnTypes = dbTypeExprs.All(e => e is not null);
        var fieldTypeExprs = insertable.Select(c => BulkFieldTypeExpression(c, sqlBuilder)).ToArray();
        var fieldTypeNames = insertable.Select(c => BulkFieldTypeName(c, sqlBuilder)).ToArray();

        source.AppendLine($"    private static readonly global::Inquiry.BulkCopy.InquiryBulkInsertDefinition<{entityType}> {definitionField} = new(");
        source.AppendLine($"        {GeneratorHelpers.Literal(entity.Schema)},");
        source.AppendLine($"        {GeneratorHelpers.Literal(entity.TableName)},");
        source.AppendLine($"        new[] {{ {string.Join(", ", insertable.Select(c => GeneratorHelpers.Literal(c.ColumnName)))} }},");
        source.AppendLine("        static (_e, _i) => _i switch");
        source.AppendLine("        {");
        for (var i = 0; i < insertable.Length; i++)
        {
            source.AppendLine($"            {i} => {BuildParameterValueExpression(insertable[i], "_e." + insertable[i].PropertyName, sqlBuilder)},");
        }

        source.AppendLine("            _ => throw new global::System.ArgumentOutOfRangeException(nameof(_i)),");
        if (hasColumnTypes)
        {
            source.AppendLine($"        }},");
            source.AppendLine($"        new global::System.Data.DbType[] {{ {string.Join(", ", dbTypeExprs)} }},");
        }
        else
        {
            source.AppendLine("        null,");
        }
        source.AppendLine($"        new global::System.Type[] {{ {string.Join(", ", fieldTypeExprs)} }},");
        source.AppendLine($"        new global::Inquiry.BulkCopy.IInquiryBulkColumnAccessor<{entityType}>[]");
        source.AppendLine("        {");
        for (var i = 0; i < insertable.Length; i++)
        {
            var column = insertable[i];
            var accessor = "_e." + column.PropertyName;
            var typedValue = BuildBulkTypedValueExpression(column, accessor, sqlBuilder);
            var nullPredicate = string.Empty;
            if (column.Type.IsNullable)
            {
                nullPredicate = column.Type.IsValueType ? $", static _e => !{accessor}.HasValue" : $", static _e => {accessor} is null";
            }

            source.AppendLine($"            new global::Inquiry.BulkCopy.InquiryBulkColumnAccessor<{entityType}, {fieldTypeNames[i]}>(static _e => {typedValue}{nullPredicate}),");
        }
        if (insertable.Any(static c => !string.IsNullOrEmpty(c.SqlType)))
        {
            source.AppendLine("        },");
            source.AppendLine($"        new string?[] {{ {string.Join(", ", insertable.Select(c => GeneratorHelpers.Literal(string.IsNullOrEmpty(c.SqlType) ? null : c.SqlType)))} }});");
        }
        else
        {
            source.AppendLine("        });");
        }
        source.AppendLine();

        var hasStamps = HasSequentialGuidKey(entity);
        if (!hasStamps)
        {
            hasStamps = entity.Columns.AsImmutableArray().Any(column => IsCreatedAudit(column) || IsModifiedAudit(column));
        }

        AppendHeader(source, method, parameters, isAsync: false);
        if (hasStamps)
        {
            // The clock is read here, not in the iterator, so every row gets the same instant.
            var stampsTime = StampsTime(entity, isInsert: true);
            source.AppendLine($"        return Inquiry.BulkInsertAsync({definitionField}, _Stamped({itemsExpression}{(stampsTime ? ", Inquiry.TimeProvider.GetUtcNow()" : string.Empty)}), {optionsExpression}, {cancellation});");
            source.AppendLine();
            source.AppendLine($"        static global::System.Collections.Generic.IEnumerable<{entityType}> _Stamped(global::System.Collections.Generic.IEnumerable<{entityType}> _source{(stampsTime ? ", global::System.DateTimeOffset _now" : string.Empty)})");
            source.AppendLine("        {");
            source.AppendLine("            foreach (var _e in _source)");
            source.AppendLine("            {");
            EmitSequentialGuidAssignment(source, entity, "_e", indent: "                ", sqlBuilder);
            EmitAuditAssignments(source, entity, "_e", isInsert: true, indent: "                ", "_now");
            source.AppendLine("                yield return _e;");
            source.AppendLine("            }");
            source.AppendLine("        }");
        }
        else
        {
            source.AppendLine($"        return Inquiry.BulkInsertAsync({definitionField}, {itemsExpression}, {optionsExpression}, {cancellation});");
        }

        source.AppendLine("    }");
    }

    /// <summary>
    /// The stamp value for an auditing column: the operation's instant for a timestamp, the ambient user
    /// otherwise. <paramref name="now"/> names the <c>DateTimeOffset</c> that the operation read once
    /// from <c>Inquiry.TimeProvider</c>.
    /// </summary>
    private static string AuditStampValue(ColumnData column, string now)
    {
        if (column.IsCreatedBy || column.IsModifiedBy)
        {
            // CurrentUser is string?; null-forgive when assigning into a non-nullable string column
            // so generated code stays warning-clean for warnings-as-errors consumers.
            return column.Type.IsNullable
                ? "global::Inquiry.InquiryAuditContext.CurrentUser"
                : "global::Inquiry.InquiryAuditContext.CurrentUser!";
        }

        return column.Type.NonNullableDisplayName == "global::System.DateTimeOffset"
            ? now
            : now + ".UtcDateTime";
    }

    /// <summary>Whether an insert or update of <paramref name="entity"/> stamps a timestamp column.</summary>
    private static bool StampsTime(EntityData entity, bool isInsert)
        => entity.Columns.AsImmutableArray().Any(column => column.IsModifiedAt || (isInsert && column.IsCreatedAt));

    /// <summary>
    /// Emits the local that holds the instant of a single-entity operation, and returns its name.
    /// All stamps of the operation read this local, so they are equal.
    /// </summary>
    private static string EmitAuditClock(StringBuilder source, StoreMethodData method, EntityData entity, bool isInsert)
    {
        var now = LocalName(method, "_now");
        if (StampsTime(entity, isInsert))
        {
            source.AppendLine($"        var {now} = Inquiry.TimeProvider.GetUtcNow();");
        }

        return now;
    }

    // A batch descriptor that stamps time is built for each call, with the call's instant as "_now".
    // Its binders capture "_now", so they are not static. Other descriptors stay cached fields.
    private static string BatchDescriptorDeclaration(StoreMethodData method, EntityData entity, bool isInsert)
        => StampsTime(entity, isInsert)
            ? $"    private static global::Inquiry.Commands.InquiryBatchCommand<{entity.FullyQualifiedName}> {BuildBatchDescriptorFieldName(method)}(global::System.DateTimeOffset _now) => new("
            : $"    private static readonly global::Inquiry.Commands.InquiryBatchCommand<{entity.FullyQualifiedName}> {BuildBatchDescriptorFieldName(method)} = new(";

    private static string BatchBinderModifier(EntityData entity, bool isInsert)
        => StampsTime(entity, isInsert) ? string.Empty : "static ";

    private static string BatchDescriptorReference(StoreMethodData method, EntityData entity, bool isInsert)
        => StampsTime(entity, isInsert)
            ? BuildBatchDescriptorFieldName(method) + "(Inquiry.TimeProvider.GetUtcNow())"
            : BuildBatchDescriptorFieldName(method);

    /// <summary>The "unset" check for a created-* auditing column: null/empty for a string, default/null for a timestamp.</summary>
    private static string AuditUnsetCheck(ColumnData column, string access)
    {
        if (column.IsCreatedBy)
        {
            return $"global::System.String.IsNullOrEmpty({access})";
        }

        return column.Type.IsNullable ? $"{access} is null" : $"{access} == default";
    }

    private static bool IsCreatedAudit(ColumnData column) => column.IsCreatedAt || column.IsCreatedBy;
    private static bool IsModifiedAudit(ColumnData column) => column.IsModifiedAt || column.IsModifiedBy;

    /// <summary>
    /// Emits the auditing stamps for a single entity parameter, before binding. Insert/upsert: a
    /// created-* column (<c>[InquiryCreatedAt]</c>/<c>[InquiryCreatedBy]</c>) is stamped only when
    /// unset (an existing row keeps its stored value because the update SET excludes it), and a
    /// modified-* column is stamped unconditionally. Update: modified-* only (see
    /// <see cref="EmitModifiedAuditAssignment"/>). The stamps mutate the caller's entity, so the
    /// written values are observable after the call.
    /// </summary>
    private static void EmitAuditAssignments(StringBuilder source, EntityData entity, string parameter, bool isInsert, string indent, string now)
    {
        foreach (var column in entity.Columns.AsImmutableArray())
        {
            var access = $"{parameter}.{column.PropertyName}";
            if (IsCreatedAudit(column) && isInsert)
            {
                source.AppendLine($"{indent}if ({AuditUnsetCheck(column, access)})");
                source.AppendLine($"{indent}{{");
                source.AppendLine($"{indent}    {access} = {AuditStampValue(column, now)};");
                source.AppendLine($"{indent}}}");
                source.AppendLine();
            }
            else if (IsModifiedAudit(column))
            {
                source.AppendLine($"{indent}{access} = {AuditStampValue(column, now)};");
                source.AppendLine();
            }
        }
    }

    /// <summary>Update-path stamp: modified-* auditing columns only (created-* are immutable).</summary>
    private static void EmitModifiedAuditAssignment(StringBuilder source, EntityData entity, string parameter, string indent, string now)
        => EmitAuditAssignments(source, entity, parameter, isInsert: false, indent, now);

    private static string GetParameterDeclaration(EquatableArray<ParameterData> parameters, bool enumeratorCancellation = false)
    {
        // Defaults live on the user's partial declaration; the generator's implementation half
        // must not repeat them or CS1066 fires.
        var parts = new List<string>(parameters.Count);
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            var isCt = i == parameters.Count - 1 && parameter.IsCancellationToken;
            var prefix = enumeratorCancellation && isCt
                ? "[global::System.Runtime.CompilerServices.EnumeratorCancellation] "
                : string.Empty;
            parts.Add($"{prefix}{parameter.TypeDisplay} {parameter.Identifier}");
        }

        return string.Join(", ", parts);
    }

    /// <summary>
    /// Parameter declaration for a generated <c>I{StoreName}</c> interface signature. Unlike
    /// <see cref="GetParameterDeclaration"/> (the implementation half, where repeating a default fires
    /// CS1066), the interface carries each parameter's rendered default value so optional arguments
    /// survive calls through the interface.
    /// </summary>
    public static string GetInterfaceParameterDeclaration(EquatableArray<ParameterData> parameters)
    {
        var parts = new List<string>(parameters.Count);
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            var suffix = parameter.DefaultValueLiteral is null ? string.Empty : " = " + parameter.DefaultValueLiteral;
            parts.Add($"{parameter.TypeDisplay} {parameter.Identifier}{suffix}");
        }

        return string.Join(", ", parts);
    }

    private static ColumnData[] SelectMutationColumns(EntityData entity, bool includeKey, bool forUpdate = false)
        => entity.Columns.AsImmutableArray()
            // a database-managed token (rowversion) is supplied by the database, so it is never bound
            // for INSERT (includeKey == false). For UPDATE (includeKey == true) it stays bound — the
            // WHERE composes @token from its original value, the SET never touches it.
            // forUpdate additionally drops created-* auditing columns ([InquiryCreatedAt]/
            // [InquiryCreatedBy]): the UPDATE SET excludes them (creation metadata is immutable), so
            // binding them would leave unreferenced parameters. Upserts pass forUpdate: false — their
            // insert branch references the parameter.
            // A server-computed column is never bound for INSERT or UPDATE (the database computes it).
            .Where(c => (includeKey ? c.IsKey || !c.IsGenerated : !c.IsGenerated && !c.UseDatabaseDefault && !c.IsDatabaseGeneratedToken)
                && !(forUpdate && (c.IsCreatedAudit || c.SoftDelete != SoftDeleteKind.None || (!c.IsKey && c.PreventReassignment)))
                && string.IsNullOrEmpty(c.ComputedExpression))
            .ToArray();

    private static ColumnData? FindColumn(EntityData entity, string propertyName)
        => StoreProcessor.FindRelationColumn(entity, propertyName);

    private static IEnumerable<ParameterData> Take(EquatableArray<ParameterData> parameters, int count)
    {
        for (var i = 0; i < count; i++)
        {
            yield return parameters[i];
        }
    }

    private sealed class GeneratedCommandState
    {
        private readonly int _count;
        private readonly bool _includeMaxParameters;
        private readonly bool _includeNow;

        public GeneratedCommandState(EquatableArray<ParameterData> parameters, bool includeMaxParameters = false, bool includeNow = false)
        {
            _includeMaxParameters = includeMaxParameters;
            _includeNow = includeNow;
            _count = parameters.Count > 0 && parameters[parameters.Count - 1].IsCancellationToken
                ? parameters.Count - 1
                : parameters.Count;

            if (_count == 0 && !includeMaxParameters)
            {
                // The instant alone is the whole state, because a tuple needs two elements.
                Type = includeNow ? "global::System.DateTimeOffset" : "byte";
                Value = includeNow ? "Inquiry.TimeProvider.GetUtcNow()" : "default";
            }
            else if (_count == 1 && !includeMaxParameters && !includeNow)
            {
                Type = parameters[0].TypeDisplay;
                Value = parameters[0].Identifier;
            }
            else
            {
                var types = Take(parameters, _count).Select((p, i) => p.TypeDisplay + " Arg" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
                var values = Take(parameters, _count).Select((p, i) => "Arg" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ": " + p.Identifier).ToList();
                if (includeMaxParameters)
                {
                    types.Add("int MaxParameters");
                    values.Add("MaxParameters: this.Inquiry.MaxParametersPerCommand");
                }
                if (includeNow)
                {
                    types.Add("global::System.DateTimeOffset Now");
                    values.Add("Now: Inquiry.TimeProvider.GetUtcNow()");
                }
                Type = "(" + string.Join(", ", types) + ")";
                Value = "(" + string.Join(", ", values) + ")";
            }
        }

        public string Type { get; }

        public string Value { get; }

        public string Reference(int parameterIndex)
            => _count == 1 && !_includeMaxParameters && !_includeNow
                ? "_args"
                : "_args.Arg" + parameterIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>The instant of the operation. It is valid only when the state includes it.</summary>
        public string NowReference => _count == 0 && !_includeMaxParameters ? "_args" : "_args.Now";

        public const string MaxParametersReference = "_args.MaxParameters";
    }

    private static string EmptyGeneratedCommand(string sqlField, bool storedProcedure = false)
        => "new global::Inquiry.Commands.InquiryGeneratedCommand<byte>(" + sqlField
            + ", default, static (_, _) => { }"
            + (storedProcedure ? ", global::System.Data.CommandType.StoredProcedure" : string.Empty)
            + ")";

    /// <summary>
    /// The parameterless-command variant for SQL whose active-row predicate carries runtime
    /// parameterized filters: the binder is no longer a no-op — it must bind the ambient
    /// <c>@__gf_*</c> parameters or the command fails with a missing parameter.
    /// </summary>
    private static string EmptyGeneratedCommand(string sqlField, string? filterBinder)
        => filterBinder is null
            ? EmptyGeneratedCommand(sqlField)
            : "new global::Inquiry.Commands.InquiryGeneratedCommand<byte>(" + sqlField
                + ", default, static (_cmd, _) => { " + filterBinder + "(_cmd); })";

    /// <summary>
    /// Which generated statement a filter binder is being derived for. Reads compose the full
    /// active-row predicate; writes compose only the <c>EnforceOnWrites</c> subset, so the two sites
    /// select different parameter sets from the same entity.
    /// </summary>
    internal enum GlobalFilterSite
    {
        Read,
        Write,
    }

    /// <summary>
    /// The runtime-parameterized filter columns whose predicate terms end up in the SQL a method's
    /// context composes: the entity's ContextKey filters minus the ones the method bypasses by name.
    /// Mirrors the term selection in SqlBuildContext — the emitter and the const builder must agree
    /// or the command binds a parameter its SQL does not carry (or misses one it does).
    /// </summary>
    internal static IReadOnlyList<ColumnData> ActiveParameterizedFilters(
        EntityData entity,
        StoreMethodData method,
        GlobalFilterSite site = GlobalFilterSite.Read)
    {
        List<ColumnData>? active = null;
        foreach (var column in entity.Columns)
        {
            if (!column.IsGlobalFilter || column.GlobalFilterContextKey is null)
            {
                continue;
            }

            if (site == GlobalFilterSite.Write)
            {
                // Write SQL composes SqlBuildContext.WriteEnforcedPredicate, which is the opted-in
                // subset of the FULL filter set — [InquiryIgnoreFilter] is read-only (INQ091), so the
                // method's bypass names are deliberately not consulted here.
                if (column.GlobalFilterEnforceOnWrites)
                {
                    (active ??= new List<ColumnData>()).Add(column);
                }

                continue;
            }

            if (column.GlobalFilterName is not null && Contains(method.IgnoredFilterNames, column.GlobalFilterName))
            {
                continue;
            }

            (active ??= new List<ColumnData>()).Add(column);
        }

        return (IReadOnlyList<ColumnData>?)active ?? System.Array.Empty<ColumnData>();

        static bool Contains(EquatableArray<string> names, string name)
        {
            for (var i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The generated static helper a method's binders call to bind its ambient filter parameters, or
    /// null when the method's SQL carries none. The full entity set shares one helper; a method that
    /// bypassed a parameterized named filter gets its own reduced helper, suffixed with the method
    /// name. StoreProcessor emits the helper bodies from the same two inputs.
    /// </summary>
    internal static string? GlobalFilterBinderName(
        EntityData entity,
        StoreMethodData method,
        GlobalFilterSite site = GlobalFilterSite.Read)
    {
        var active = ActiveParameterizedFilters(entity, method, site);
        if (active.Count == 0)
        {
            return null;
        }

        // The write set is entity-global (no per-method narrowing), so it needs no set suffix and one
        // helper name serves every write in the store.
        if (site == GlobalFilterSite.Write)
        {
            return "__BindGlobalFiltersWrite";
        }

        var full = 0;
        foreach (var column in entity.Columns)
        {
            if (column.IsGlobalFilter && column.GlobalFilterContextKey is not null)
            {
                full++;
            }
        }

        if (active.Count == full)
        {
            return "__BindGlobalFilters";
        }

        // Reduced-set name derived from the SET CONTENT, not the method name: overloads share a
        // method name, and StoreProcessor dedupes helper emission by name — a name that encodes the
        // set makes "same name" imply "same body", so two methods with different bypass sets can
        // never silently share one helper. Length-prefixed segments keep the encoding injective even
        // when property names themselves contain underscores; digits and underscores are valid
        // identifier characters, so the result is always a legal C# method name.
        var suffix = new StringBuilder("__BindGlobalFilters");
        foreach (var propertyName in active.Select(column => column.PropertyName))
        {
            suffix.Append('_').Append(propertyName.Length).Append('_').Append(propertyName);
        }

        return suffix.ToString();
    }

    /// <summary>
    /// Whether this method's generated SQL composes <c>SqlBuildContext.WriteEnforcedPredicate</c> — the
    /// key-based and predicate write shapes. StoreProcessor uses it to decide whether the write
    /// binder helper is reachable; the emit switch above must stay in step with it.
    /// </summary>
    internal static bool ComposesWriteEnforcedFilters(StoreMethodData method, EntityData entity)
        => method.Operation switch
        {
            StoreOperation.Update or StoreOperation.UpdateAll or StoreOperation.DeleteOneByKey
                or StoreOperation.RestoreOneByKey or StoreOperation.DeleteAll => true,
            // The soft form composes the full read predicate instead; only the hard DELETE relies on
            // the write-enforced terms to stay inside the boundary.
            StoreOperation.DeleteByPredicate => entity.SoftDeleteColumn is null || method.HardDelete,
            _ => false,
        };

    /// <summary>
    /// Emits the body of a <c>__BindGlobalFilters*</c> helper: one ambient parameter per active
    /// filter, value read from InquiryFilterContext at execute time (missing scope throws before the
    /// command runs) and routed through the same converter/DbType machinery as a declared parameter.
    /// </summary>
    internal static void AppendGlobalFilterBinderHelper(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        string helperName,
        IReadOnlyList<ColumnData> filters,
        GlobalFilterSite site = GlobalFilterSite.Read)
    {
        AppendGlobalFilterBinderOverload(
            source, sqlBuilder, helperName, filters,
            parameterDeclaration: "global::System.Data.Common.DbCommand _cmd",
            addStatement: i => $"_cmd.Parameters.Add(_fp{i});");

        if (site != GlobalFilterSite.Write)
        {
            return;
        }

        // Batch row binders bind through InquiryParameterTarget (DbCommand or DbBatchCommand), so the
        // write helper needs the same body against that surface. The trailing constant parameter is
        // shape-stable across items, which is all InquiryParameterReuseState requires.
        AppendGlobalFilterBinderOverload(
            source, sqlBuilder, helperName, filters,
            parameterDeclaration: "global::Inquiry.Commands.InquiryParameterTarget _cmd",
            addStatement: i => $"_cmd.AddParameter(_fp{i});");

        if (sqlBuilder.UsesArrayBindingForBatchMutations)
        {
            AppendGlobalFilterArrayBinderOverload(source, sqlBuilder, helperName, filters);
        }
    }

    private static void AppendGlobalFilterBinderOverload(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        string helperName,
        IReadOnlyList<ColumnData> filters,
        string parameterDeclaration,
        Func<int, string> addStatement)
    {
        source.AppendLine();
        source.AppendLine($"    private static void {helperName}({parameterDeclaration})");
        source.AppendLine("    {");
        for (var i = 0; i < filters.Count; i++)
        {
            var column = filters[i];
            source.AppendLine($"        var _fp{i} = _cmd.CreateParameter();");
            source.AppendLine($"        _fp{i}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(column.GlobalFilterParameterName!))}\";");
            AppendColumnParameterMetadata(source, column, sqlBuilder, $"_fp{i}", "        ", predicate: true);
            source.AppendLine($"        _fp{i}.Value = {BuildParameterValueExpression(column, AmbientFilterValue(column), sqlBuilder)};");
            source.AppendLine($"        {addStatement(i)}");
        }

        source.AppendLine("    }");
    }

    /// <summary>
    /// The array-binding form of the write filter binder. A dialect that executes a batch mutation via
    /// provider array binding sets <c>ArrayBindCount = N</c>, which requires EVERY bound parameter to
    /// be an N-element array — a scalar filter parameter would fail at execute time. The ambient value
    /// is read once and repeated across the array, since one command covers one chunk under one scope.
    /// </summary>
    private static void AppendGlobalFilterArrayBinderOverload(
        StringBuilder source,
        SqlBuilder sqlBuilder,
        string helperName,
        IReadOnlyList<ColumnData> filters)
    {
        source.AppendLine();
        source.AppendLine($"    private static void {helperName}(global::System.Data.Common.DbCommand _cmd, int _count)");
        source.AppendLine("    {");
        for (var i = 0; i < filters.Count; i++)
        {
            var column = filters[i];
            var sizeExpression = sqlBuilder.BuildArrayBindSizeExpression($"_fv{i}[_i]", $"_fs{i}v", column);
            source.AppendLine($"        var _fv{i} = new object?[_count];");
            source.AppendLine($"        var _fval{i} = {BuildParameterValueExpression(column, AmbientFilterValue(column), sqlBuilder)};");
            if (sizeExpression is not null)
            {
                source.AppendLine($"        var _fs{i} = new int[_count];");
            }
            source.AppendLine("        for (var _i = 0; _i < _count; _i++)");
            source.AppendLine("        {");
            source.AppendLine($"            _fv{i}[_i] = _fval{i};");
            if (sizeExpression is not null)
            {
                source.AppendLine($"            _fs{i}[_i] = {sizeExpression};");
            }
            source.AppendLine("        }");
            source.AppendLine($"        var _fp{i} = _cmd.CreateParameter();");
            source.AppendLine($"        _fp{i}.ParameterName = \"{GeneratorHelpers.Escape(sqlBuilder.RuntimeParameterName(column.GlobalFilterParameterName!))}\";");
            AppendColumnParameterMetadata(source, column, sqlBuilder, $"_fp{i}", "        ", predicate: true);
            if (sqlBuilder.BuildArrayBindParameterMetadata($"_fp{i}", column) is { } providerMetadata)
            {
                source.AppendLine($"        {providerMetadata}");
            }
            source.AppendLine($"        _fp{i}.Value = _fv{i};");
            if (sizeExpression is not null)
            {
                source.AppendLine($"        {sqlBuilder.BuildArrayBindSizeAssignment($"_fp{i}", $"_fs{i}")}");
            }
            source.AppendLine($"        _cmd.Parameters.Add(_fp{i});");
        }

        source.AppendLine("    }");
    }

    /// <summary>The ambient-scope read for one parameterized filter; missing scope throws before execute.</summary>
    private static string AmbientFilterValue(ColumnData column)
        => $"global::Inquiry.InquiryFilterContext.GetRequired<{column.Type.DisplayName}>(\"{GeneratorHelpers.Escape(column.GlobalFilterContextKey!)}\")";

    private static void AppendGeneratedStateAliases(
        StringBuilder source,
        EquatableArray<ParameterData> parameters,
        GeneratedCommandState state,
        string indent)
    {
        var count = parameters.Count > 0 && parameters[parameters.Count - 1].IsCancellationToken
            ? parameters.Count - 1
            : parameters.Count;
        for (var i = 0; i < count; i++)
        {
            source.AppendLine($"{indent}var {parameters[i].Identifier} = {state.Reference(i)};");
        }
    }
}
