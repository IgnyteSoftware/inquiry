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
/// Discovers generated stores and emits the concrete derived store class per user store.
/// Discovery (symbol-dependent: operation mapping, return-type and partial validation) runs in the
/// syntax-provider transform and produces a value-equatable <see cref="StoreData"/>. Linking to the
/// entity, parameter/field validation, and emission run in the combined output stage, which is where
/// the entity model is available — so a changed entity correctly re-emits its stores.
/// </summary>
internal static class StoreProcessor
{
    // ---- Discovery (transform) -----------------------------------------------------------

    /// <summary>Extracts the cacheable model for one candidate store symbol, or null if the class is
    /// not an <c>InquiryStore&lt;T&gt;</c>.</summary>
    public static StoreData? Extract(INamedTypeSymbol storeSymbol, CancellationToken cancellationToken)
    {
        if (!GeneratorHelpers.TryGetStoreEntityType(storeSymbol, out var entityType))
        {
            return null;
        }

        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticData>();
        var location = storeSymbol.Locations.FirstOrDefault();

        // Store-level gates, short-circuited in the same order as before so a single representative
        // diagnostic is reported per malformed store.
        var emittable = true;
        if (!IsPartial(storeSymbol))
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoreMustBePartial, location, storeSymbol.Name));
            emittable = false;
        }
        else if (storeSymbol.ContainingType is not null)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoreCannotBeNested, location, storeSymbol.Name, storeSymbol.ContainingType.ToDisplayString()));
            emittable = false;
        }
        else if (storeSymbol.IsAbstract)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoreCannotBeAbstract, location, storeSymbol.Name));
            emittable = false;
        }

        var methods = ImmutableArray.CreateBuilder<StoreMethodData>();
        var hasMethodNeedingBody = false;
        if (emittable)
        {
            foreach (var method in storeSymbol.GetMembers().OfType<IMethodSymbol>().Where(static m => m.MethodKind == MethodKind.Ordinary))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var operation = GetOperation(method, out var operationAttribute);
                if (operation == StoreOperation.None)
                {
                    continue;
                }

                // A non-void partial definition without a body always fails with CS8795, so a generated
                // constructor next to it cannot make the build succeed. A store with no such method gets no
                // constructor when its methods are rejected, so CS7036 keeps the build failing.
                hasMethodNeedingBody |= method.IsPartialDefinition && method.PartialImplementationPart is null && !method.ReturnsVoid;

                var model = ExtractMethod(method, operation, operationAttribute!, entityType, diagnostics);
                if (model is not null)
                {
                    methods.Add(model);
                }
            }
        }

        // Overloads share a Name. Generated member names and the per-method lookup maps key off
        // MemberName so a key lookup can never pick up a sibling overload's SELECT-all const (#287).
        if (methods.Count > 1)
        {
            HashSet<string>? overloadedNames = null;
            var takenNames = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < methods.Count; i++)
            {
                var name = methods[i].Name;
                if (!takenNames.Add(name))
                {
                    overloadedNames ??= new HashSet<string>(StringComparer.Ordinal);
                    overloadedNames.Add(name);
                }
            }

            if (overloadedNames is not null)
            {
                for (var i = 0; i < methods.Count; i++)
                {
                    if (overloadedNames.Contains(methods[i].Name))
                    {
                        var memberNameBuilder = new StringBuilder(methods[i].Name).Append('_').Append(StoreOperationEmitter.SignatureHash(methods[i]));
                        var memberName = memberNameBuilder.ToString();
                        // A declared method may literally carry the hashed form of a sibling's name; probe
                        // until the member name is free of every declared name and every name assigned so far.
                        while (!takenNames.Add(memberName))
                        {
                            memberName = memberNameBuilder.Append('_').ToString();
                        }

                        methods[i] = methods[i] with { MemberName = memberName };
                    }
                }
            }
        }

        return new StoreData(
            Name: storeSymbol.Name,
            HintName: GeneratorHelpers.GetHintName(storeSymbol, "InquiryStore"),
            Namespace: storeSymbol.ContainingNamespace.IsGlobalNamespace ? null : storeSymbol.ContainingNamespace.ToDisplayString(),
            FullyQualifiedName: storeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            EntityFullyQualifiedName: entityType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            IsEmittable: emittable,
            GenerateInterface: HasGenerateInterfaceAttribute(storeSymbol),
            Methods: new EquatableArray<StoreMethodData>(methods.ToImmutable()),
            Location: LocationData.From(location),
            Diagnostics: new EquatableArray<DiagnosticData>(diagnostics.ToImmutable()),
            HasMethodNeedingBody: hasMethodNeedingBody);
    }

    /// <summary>
    /// Names the parts of a store method signature the generator cannot reproduce in its implementing
    /// declaration, or returns null when it can reproduce all of them.
    /// </summary>
    private static string? DescribeUnsupportedSignature(IMethodSymbol method)
    {
        var reasons = new List<string>();
        if (method.IsStatic)
        {
            reasons.Add("the method is static");
        }

        if (method.IsGenericMethod)
        {
            reasons.Add("the method is generic");
        }

        foreach (var parameter in method.Parameters)
        {
            var modifier = parameter.RefKind switch
            {
                RefKind.Ref => "ref",
                RefKind.Out => "out",
                RefKind.In => "in",
                RefKind.RefReadOnlyParameter => "ref readonly",
                _ => null,
            };

            // An out parameter is implicitly scoped, so only a by-value parameter reports 'scoped'.
            if (modifier is null && parameter.ScopedKind != ScopedKind.None)
            {
                modifier = "scoped";
            }

            if (modifier is not null)
            {
                reasons.Add($"parameter '{parameter.Name}' is '{modifier}'");
            }
        }

        if (method.ReturnsByRef || method.ReturnsByRefReadonly)
        {
            reasons.Add("the method returns by reference");
        }

        return reasons.Count == 0 ? null : string.Join("; ", reasons);
    }

    private static StoreMethodData? ExtractMethod(
        IMethodSymbol method,
        StoreOperation operation,
        AttributeData attribute,
        ITypeSymbol entityType,
        ImmutableArray<DiagnosticData>.Builder diagnostics)
    {
        var location = method.Locations.FirstOrDefault();

        operation = InferMutationMode(method, operation, entityType, location, diagnostics);
        if (operation == StoreOperation.None)
        {
            return null;
        }

        if (!method.IsPartialDefinition)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.MethodMustBePartial, location, method.Name));
            return null;
        }

        if (DescribeUnsupportedSignature(method) is { } unsupportedSignature)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoreMethodSignatureNotSupported, location, method.Name, unsupportedSignature));
            return null;
        }

        if (operation == StoreOperation.DeleteAll && HasWhereCriteria(method))
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.MutationTargetInvalid, location, method.Name,
                "[InquiryDeleteAll] cannot be combined with [InquiryWhere]. Use [InquiryDelete] for a predicate delete."));
            return null;
        }

        if (!AppliesWhereCriteria(operation) && HasWhereCriteria(method))
        {
            var attributeName = attribute.AttributeClass!.Name;
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.WhereCriteriaNotSupported, location, method.Name,
                attributeName.EndsWith("Attribute", StringComparison.Ordinal) ? attributeName.Substring(0, attributeName.Length - "Attribute".Length) : attributeName));
            return null;
        }

        if (operation == StoreOperation.DeleteOneByKey &&
            (method.Parameters.Length == 0 ||
                method.Parameters.Length == 1 && GeneratorHelpers.IsCancellationToken(method.Parameters[0].Type)))
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.MutationTargetInvalid, location, method.Name,
                "[InquiryDelete] requires key parameters or at least one [InquiryWhere]. Use [InquiryDeleteAll] to delete every row."));
            return null;
        }

        var returnsEntity = operation is StoreOperation.Insert or StoreOperation.Update or StoreOperation.Upsert or StoreOperation.DeleteOneByKey &&
            GeneratorHelpers.IsGenericType(method.ReturnType, "System.Threading.Tasks.Task<TResult>", entityType);

        var hasInOutParam = operation == StoreOperation.StoredProcedure && HasInputOutputParameter(method);
        if (!HasSupportedReturnType(operation, method.ReturnType, entityType, returnsEntity, attribute, hasInOutParam))
        {
            if (operation is StoreOperation.InsertAll or StoreOperation.UpdateAll)
            {
                var attributeName = operation == StoreOperation.InsertAll ? "InquiryInsert" : "InquiryUpdate";
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.MutationTargetInvalid, location, method.Name,
                    $"[{attributeName}] with an entity collection reads as a batch operation, which must return Task<int>. Pass one entity instead to use the single-row mode."));
                return null;
            }

            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.UnsupportedReturnType, location, method.Name, method.ReturnType.ToDisplayString()));
            return null;
        }

        var fieldNames = ImmutableArray<string>.Empty;
        if (operation == StoreOperation.SelectOneByField)
        {
            // The constructor rejects a blank name only at run time, so check it here too.
            var field = GeneratorHelpers.GetConstructorString(attribute);
            if (string.IsNullOrWhiteSpace(field))
            {
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.UnknownField, location, method.Name, "<none>"));
                return null;
            }

            fieldNames = ImmutableArray.Create(field!);
        }
        else if (operation is StoreOperation.SelectAllByField or StoreOperation.FullTextSearch)
        {
            var names = GeneratorHelpers.GetConstructorStringArray(attribute);
            if (names is null || names.Length == 0)
            {
                // A field-less [InquirySelectAllByField] derives its filter columns from the method
                // name (Spring Data convention); full-text search still requires explicit fields.
                var derived = operation == StoreOperation.SelectAllByField ? DeriveFieldNamesFromMethodName(method.Name) : null;
                if (derived is null || derived.Length == 0)
                {
                    diagnostics.Add(DiagnosticData.Create(
                        operation == StoreOperation.SelectAllByField
                            ? InquiryDiagnosticDescriptors.DerivedQueryNameInvalid
                            : InquiryDiagnosticDescriptors.UnknownField,
                        location, method.Name, "<none>"));
                    return null;
                }

                fieldNames = derived.ToImmutableArray();
            }
            else
            {
                fieldNames = names.ToImmutableArray();
            }
        }

        var predicates = ImmutableArray<PredicateData>.Empty;
        if (AppliesWhereCriteria(operation))
        {
            predicates = ReadWherePredicates(method);
            // [InquiryExists] is valid with no criteria (tests whether the table has any row at all).
            // The other predicate operations require at least one criterion.
            if (predicates.Length == 0 && operation is not StoreOperation.Exists and not StoreOperation.Aggregate and not StoreOperation.Count)
            {
                // A predicate select with no criteria is a parameter mismatch (INQ019); a set-based
                // mutation with no criteria would touch every row, so it gets its own diagnostic (INQ023).
                diagnostics.Add(DiagnosticData.Create(
                    operation == StoreOperation.SelectAllByPredicate
                        ? InquiryDiagnosticDescriptors.PredicateParameterMismatch
                        : InquiryDiagnosticDescriptors.PredicateMutationRequiresWhere,
                    location, method.Name));
                return null;
            }
        }

        var setExpressions = operation == StoreOperation.UpdateByPredicate
            ? ReadSetExpressions(method)
            : ImmutableArray<SetExpressionData>.Empty;

        string? procedureName = null;
        if (operation == StoreOperation.StoredProcedure)
        {
            procedureName = GeneratorHelpers.GetConstructorString(attribute);
            if (string.IsNullOrEmpty(procedureName))
            {
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.UnsupportedReturnType, location, method.Name, "StoredProcedure requires a non-empty procedure name"));
                return null;
            }
        }

        string? topByOrderColumn = null;
        var topByOrderDescending = false;
        if (operation == StoreOperation.SelectTopByOrder)
        {
            topByOrderColumn = GeneratorHelpers.GetConstructorString(attribute);
            topByOrderDescending = GeneratorHelpers.GetNamedBool(attribute, "Descending");
        }

        string? groupCountColumn = null;
        string? groupCountKeyTypeFqn = null;
        if (operation == StoreOperation.GroupCount)
        {
            groupCountColumn = GeneratorHelpers.GetConstructorString(attribute);
            if (TryGetSelectElementType(method.ReturnType, out var gcElement, out _) && IsGroupCountElement(gcElement))
            {
                groupCountKeyTypeFqn = gcElement.TypeArguments[0].ToDisplayString(KnownSymbols.FullyQualifiedNullableFormat);
            }
        }

        string? aggregateFunction = null;
        string? aggregateColumn = null;
        string? scalarResultType = null;
        if (operation == StoreOperation.Aggregate)
        {
            var fnValue = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value : null;
            aggregateFunction = (fnValue is int fnInt ? fnInt : 0) switch
            {
                1 => "AVG",
                2 => "MIN",
                3 => "MAX",
                _ => "SUM",
            };
            aggregateColumn = attribute.ConstructorArguments.Length > 1 ? attribute.ConstructorArguments[1].Value as string : null;
            scalarResultType = method.ReturnType is INamedTypeSymbol { TypeArguments.Length: 1 } aggTask
                ? aggTask.TypeArguments[0].ToDisplayString(KnownSymbols.FullyQualifiedNullableFormat)
                : null;
        }

        // SelectAll uses the shape (buffered IReadOnlyList vs streaming) and records its element
        // type for projection resolution at emit; other select ops stay entity-typed.
        string? resultElementTypeFqn = null;
        bool returnsList;
        var returnsPagedResult = false;
        if (operation is StoreOperation.SelectAll or StoreOperation.SelectAllByField or StoreOperation.SelectAllByPredicate)
        {
            if (IsTaskOfInquiryPagedResult(method.ReturnType, out var pagedElement))
            {
                returnsList = true;
                returnsPagedResult = true;
                resultElementTypeFqn = pagedElement!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            }
            else
            {
                returnsList = TryGetSelectElementType(method.ReturnType, out var selectElement, out var isList) && isList;
                if (selectElement is not null)
                {
                    resultElementTypeFqn = selectElement.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                }
            }
        }
        else if (operation == StoreOperation.SelectOneByField)
        {
            returnsList = false;
            TryGetSingleRowElementType(method.ReturnType, out var singleElement);
            resultElementTypeFqn = singleElement.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }
        else
        {
            returnsList = operation is StoreOperation.SelectAllByPredicate or StoreOperation.FullTextSearch or StoreOperation.SelectAllEager &&
                IsTaskOfReadOnlyList(method.ReturnType, entityType);
        }

        var predicateUpdateReturn = PredicateUpdateReturn.RowCount;
        string? scalarResultComparisonType = null;
        var scalarResultIsNullableValueType = false;
        if (operation == StoreOperation.UpdateByPredicate &&
            TryGetPredicateUpdateReturn(method.ReturnType, entityType, out predicateUpdateReturn, out var updateElement, out var updateReturnsList))
        {
            returnsList = updateReturnsList;
            if (predicateUpdateReturn == PredicateUpdateReturn.Rows)
            {
                resultElementTypeFqn = updateElement.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            }
            else
            {
                var valueType = TypeData.Create(updateElement, updateElement.NullableAnnotation);
                scalarResultType = updateElement.ToDisplayString(KnownSymbols.FullyQualifiedNullableFormat);
                scalarResultComparisonType = valueType.NonNullableDisplayName;
                scalarResultIsNullableValueType = valueType.IsValueType && valueType.IsNullable;
            }
        }
        var procedureReturn = ProcedureReturnKind.None;
        string? procReadBackName = null;
        var procReturnsValue = false;
        string? procOutputDbType = null;
        var procOutputIsString = false;
        var procOutputIsDecimal = false;
        var procResultSetTypeFqns = ImmutableArray<string>.Empty;
        // Any Task<IReadOnlyList<T>> is a row list here, whatever T is. Otherwise a scalar read-back
        // would accept the list as its scalar type.
        var procReturnsRowList = operation == StoreOperation.StoredProcedure &&
            method.ReturnType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } procTask &&
            procTask.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Threading.Tasks.Task<TResult>" &&
            procTask.TypeArguments[0] is INamedTypeSymbol { IsGenericType: true } procList &&
            procList.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Collections.Generic.IReadOnlyList<T>";
        if (operation == StoreOperation.StoredProcedure)
        {
            if (HasScalarProcedureOutput(attribute))
            {
                if (TryGetProcedureResultSetElements(method.ReturnType, out _))
                {
                    diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoredProcedureScalarOutputInvalid, location, method.Name,
                        "OutputParameter/ReturnsValue cannot be combined with a multi-result-set return type."));
                    return null;
                }

                if (procReturnsRowList)
                {
                    diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoredProcedureScalarOutputInvalid, location, method.Name,
                        "OutputParameter/ReturnsValue cannot be combined with a Task<IReadOnlyList<T>> row result. Remove OutputParameter and ReturnsValue to return the rows, or declare Task<TScalar> to return the scalar."));
                    return null;
                }

                // The return shape was already validated as Task<TScalar> by HasSupportedReturnType.
                var scalarSymbol = ((INamedTypeSymbol)method.ReturnType).TypeArguments[0];
                scalarResultType = scalarSymbol.ToDisplayString(KnownSymbols.FullyQualifiedNullableFormat);

                var outputParam = GeneratorHelpers.GetNamedString(attribute, "OutputParameter");
                var returnsValueArg = GeneratorHelpers.GetNamedBool(attribute, "ReturnsValue");
                if (!string.IsNullOrEmpty(outputParam) && returnsValueArg)
                {
                    diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoredProcedureScalarOutputInvalid, location, method.Name,
                        "OutputParameter and ReturnsValue cannot both be set."));
                    return null;
                }

                if (returnsValueArg)
                {
                    if (scalarSymbol.SpecialType != SpecialType.System_Int32)
                    {
                        diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoredProcedureScalarOutputInvalid, location, method.Name,
                            "a RETURN value is an integer, so the method must be declared Task<int>."));
                        return null;
                    }

                    procReturnsValue = true;
                    procReadBackName = "@__inquiry_return";
                }
                else
                {
                    procReadBackName = NormalizeParameterName(outputParam!);
                    var scalarType = TypeData.Create(scalarSymbol, scalarSymbol.NullableAnnotation);
                    procOutputDbType = DbTypeMapper.TryGetDbTypeExpression(scalarType);
                    procOutputIsString = scalarType.SpecialType == SpecialType.System_String;
                    procOutputIsDecimal = scalarType.SpecialType == SpecialType.System_Decimal;
                }

                procedureReturn = ProcedureReturnKind.TaskOfOutputScalar;
            }
            else if (TryGetProcedureResultSetElements(method.ReturnType, out var resultSetElements))
            {
                procedureReturn = ProcedureReturnKind.TaskOfMultipleResultSets;
                procResultSetTypeFqns = resultSetElements.Select(static s => s.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).ToImmutableArray();
            }
            else
            {
                procedureReturn = ClassifyProcedureReturn(method.ReturnType, entityType);
            }
        }

        // ORDER BY / pagination. Parsed here; order fields are resolved against the entity columns
        // (and validated) in the combined emit stage, mirroring SelectAllByField field resolution.
        var orderBy = ImmutableArray<OrderItem>.Empty;
        var pagination = Pagination.None;
        var keysetFields = ImmutableArray<string>.Empty;
        var keysetDescending = false;

        if (operation is StoreOperation.SelectAll or StoreOperation.SelectAllByField or StoreOperation.SelectAllByPredicate)
        {
            orderBy = ParseOrderBy(GeneratorHelpers.GetNamedString(attribute, "OrderBy"), method.Name, location, diagnostics);
            if (GeneratorHelpers.GetNamedBool(attribute, "Paged") || returnsPagedResult)
            {
                pagination = Pagination.Offset;
            }
        }
        else if (operation == StoreOperation.KeysetPage)
        {
            var names = GeneratorHelpers.GetConstructorStringArray(attribute);
            if (names is null || names.Length == 0)
            {
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.UnknownOrderField, location, method.Name, "<none>"));
                return null;
            }

            keysetFields = names.ToImmutableArray();
            // Direction is an enum named arg; its underlying int is 0 = Forward, 1 = Backward.
            keysetDescending = GeneratorHelpers.GetNamedInt(attribute, "Direction") == 1;
            pagination = Pagination.Keyset;
            orderBy = keysetFields.Select(f => new OrderItem(f, keysetDescending)).ToImmutableArray();
        }

        var parameters = method.Parameters.Select(ToParameterData).ToImmutableArray();

        string? querySql = null;
        var queryReturn = QueryReturnKind.None;
        string? queryResultTypeFqn = null;
        string? queryMaterializerFqn = null;
        if (operation == StoreOperation.Query)
        {
            querySql = GeneratorHelpers.GetConstructorString(attribute);
            string? queryError;
            if (string.IsNullOrWhiteSpace(querySql))
            {
                queryError = "the SQL is empty.";
            }
            else
            {
                queryError = ClassifyQueryReturn(method, attribute, out queryReturn, out queryResultTypeFqn, out queryMaterializerFqn, out scalarResultType)
                    ?? FindUnbindableQueryParameter(parameters);
            }

            if (queryError is not null)
            {
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.QueryInvalid, location, method.Name, "[InquiryQuery]", queryError));
                return null;
            }
        }

        if (operation == StoreOperation.StoredProcedure && FindInvalidDeclaredDbType(parameters) is { } procedureDbTypeError)
        {
            diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.QueryInvalid, location, method.Name, "[InquiryStoredProcedure]", procedureDbTypeError));
            return null;
        }

        string? procInOutParameterName = null;
        if (operation == StoreOperation.StoredProcedure && hasInOutParam)
        {
            var inOutParams = parameters.Where(static p => p.IsInputOutput && !p.IsCancellationToken).ToArray();
            if (inOutParams.Length > 1)
            {
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoredProcedureScalarOutputInvalid, location, method.Name,
                    "at most one parameter may be marked IsInputOutput."));
                return null;
            }

            if (procedureReturn is ProcedureReturnKind.TaskOfOutputScalar or ProcedureReturnKind.TaskOfMultipleResultSets)
            {
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoredProcedureScalarOutputInvalid, location, method.Name,
                    "IsInputOutput cannot be combined with OutputParameter, ReturnsValue, or a multi-result-set return type."));
                return null;
            }

            if (procReturnsRowList)
            {
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoredProcedureScalarOutputInvalid, location, method.Name,
                    "IsInputOutput cannot be combined with a Task<IReadOnlyList<T>> row result. Remove IsInputOutput to return the rows, or declare Task<T> with the INOUT parameter's type to return its value."));
                return null;
            }

            var inOut = inOutParams[0];

            var scalarSymbol = ((INamedTypeSymbol)method.ReturnType).TypeArguments[0];
            var returnTypeFqn = scalarSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (returnTypeFqn != inOut.ComparisonDisplay)
            {
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.StoredProcedureScalarOutputInvalid, location, method.Name,
                    "the INOUT parameter type must match the Task<T> return type argument."));
                return null;
            }

            procInOutParameterName = inOut.Name;
            procReadBackName = NormalizeParameterName(inOut.Name);
            procedureReturn = ProcedureReturnKind.TaskOfOutputScalar;
            scalarResultType = scalarSymbol.ToDisplayString(KnownSymbols.FullyQualifiedNullableFormat);
        }

        // IncludeDeleted opts a SELECT out of the soft-delete filter; HardDelete keeps a literal
        // DELETE on a soft-delete entity. Both are read regardless of operation (no-ops where the named
        // argument is absent) — routing decides where they matter.
        var includeDeleted = operation is StoreOperation.SelectAll or StoreOperation.SelectAllEager
            or StoreOperation.SelectOneByKey or StoreOperation.SelectOneByKeyEager
            or StoreOperation.SelectAllByField or StoreOperation.SelectAllByPredicate
            or StoreOperation.SelectTopByOrder or StoreOperation.GroupCount
            or StoreOperation.SelectOneByField &&
            GeneratorHelpers.GetNamedBool(attribute, "IncludeDeleted");
        var distinct = operation is StoreOperation.SelectAll or StoreOperation.SelectAllByField
            or StoreOperation.SelectAllByPredicate &&
            GeneratorHelpers.GetNamedBool(attribute, "Distinct");
        var hardDelete = attribute.AttributeClass?.Name is "InquiryHardDeleteAttribute" or "InquiryHardDeleteAllAttribute";
        var stampModified = operation == StoreOperation.UpdateByPredicate &&
            GeneratorHelpers.GetNamedBool(attribute, "StampModified");
        var lockMode = operation is StoreOperation.SelectAll or StoreOperation.SelectOneByKey
            or StoreOperation.SelectAllByField or StoreOperation.SelectAllByPredicate
            or StoreOperation.SelectOneByField
            ? GeneratorHelpers.GetNamedInt(attribute, "LockMode") ?? 0
            : 0;
        var upsertMatchOn = operation == StoreOperation.Upsert
            ? ReadUpsertMatchOn(attribute)
            : ImmutableArray<string>.Empty;
        var excludedColumnNames = operation is StoreOperation.SelectAll or StoreOperation.SelectOneByKey
            or StoreOperation.SelectAllByField or StoreOperation.SelectAllByPredicate
            or StoreOperation.SelectOneByField
            ? GeneratorHelpers.GetNamedStringArray(attribute, "Exclude").Select(static name => name ?? string.Empty).ToImmutableArray()
            : ImmutableArray<string>.Empty;

        return new StoreMethodData(
            Name: method.Name,
            Operation: operation,
            ReturnTypeDisplay: method.ReturnType.ToDisplayString(KnownSymbols.FullyQualifiedNullableFormat),
            Parameters: new EquatableArray<ParameterData>(parameters),
            FieldNames: new EquatableArray<string>(fieldNames),
            Predicates: new EquatableArray<PredicateData>(predicates),
            SetExpressions: new EquatableArray<SetExpressionData>(setExpressions),
            ProcedureName: procedureName,
            ReturnsEntity: returnsEntity,
            ReturnsList: returnsList,
            ProcedureReturn: procedureReturn,
            Location: LocationData.From(location))
        {
            DocumentationXml = ExtractDocumentationXml(method),
            OrderBy = new EquatableArray<OrderItem>(orderBy),
            Pagination = pagination,
            KeysetFields = new EquatableArray<string>(keysetFields),
            KeysetDescending = keysetDescending,
            IncludeDeleted = includeDeleted,
            IgnoredFilterNames = new EquatableArray<string>(ReadIgnoredFilterNames(method)),
            IncludedRelations = new EquatableArray<string>(ReadIncludedRelations(method)),
            Distinct = distinct,
            HardDelete = hardDelete,
            StampModified = stampModified,
            LockMode = lockMode,
            UpsertMatchOn = new EquatableArray<string>(upsertMatchOn),
            ExcludedColumnNames = new EquatableArray<string>(excludedColumnNames),
            TopByOrderColumn = topByOrderColumn,
            TopByOrderDescending = topByOrderDescending,
            GroupCountColumn = groupCountColumn,
            GroupCountKeyTypeFqn = groupCountKeyTypeFqn,
            AggregateFunction = aggregateFunction,
            AggregateColumn = aggregateColumn,
            ScalarResultType = scalarResultType,
            PredicateUpdateReturn = predicateUpdateReturn,
            ScalarResultComparisonType = scalarResultComparisonType,
            ScalarResultIsNullableValueType = scalarResultIsNullableValueType,
            ReturnsPagedResult = returnsPagedResult,
            ResultElementTypeFqn = resultElementTypeFqn,
            ProcedureReadBackName = procReadBackName,
            ProcedureReturnsValue = procReturnsValue,
            ProcedureOutputDbType = procOutputDbType,
            ProcedureOutputIsString = procOutputIsString,
            ProcedureOutputIsDecimal = procOutputIsDecimal,
            ProcedureInOutParameterName = procInOutParameterName,
            ProcedureResultSetTypeFqns = new EquatableArray<string>(procResultSetTypeFqns),
            QuerySql = querySql,
            QueryReturn = queryReturn,
            QueryResultTypeFqn = queryResultTypeFqn,
            QueryMaterializerFqn = queryMaterializerFqn,
        };
    }

    /// <summary>
    /// Decides the shape of an <c>[InquiryQuery]</c> method from its return type. Returns the INQ123
    /// reason when the shape is not supported, or null.
    /// </summary>
    private static string? ClassifyQueryReturn(
        IMethodSymbol method,
        AttributeData attribute,
        out QueryReturnKind kind,
        out string? resultTypeFqn,
        out string? materializerFqn,
        out string? scalarType)
    {
        kind = QueryReturnKind.None;
        resultTypeFqn = null;
        materializerFqn = null;
        scalarType = null;

        const string supported = "Return Task<IReadOnlyList<T>>, Task<T?>, Task<int> for the affected-row count, or Task<TScalar>, where T is an [InquiryTable], [InquiryView], [InquiryProjection] or [InquiryAdHoc] type of this assembly.";
        if (!IsTaskOfSingleTypeArgument(method.ReturnType))
        {
            return $"the return type '{method.ReturnType.ToDisplayString()}' is not supported. {supported}";
        }

        var scalar = GeneratorHelpers.GetNamedBool(attribute, "Scalar");
        var result = ((INamedTypeSymbol)method.ReturnType).TypeArguments[0];
        if (result is INamedTypeSymbol { IsGenericType: true } list &&
            list.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Collections.Generic.IReadOnlyList<T>")
        {
            var element = list.TypeArguments[0];
            materializerFqn = GetQueryMaterializer(element, method);
            if (materializerFqn is null)
            {
                return $"the row type '{element.ToDisplayString()}' is not an [InquiryTable], [InquiryView], [InquiryProjection] or [InquiryAdHoc] class of this assembly, so no generated materializer can map its columns.";
            }

            kind = QueryReturnKind.List;
            resultTypeFqn = element.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }
        else if (GetQueryMaterializer(result, method) is { } rowMaterializer)
        {
            // No row is a null result, so a non-nullable declaration would not match the generated call.
            if (result.NullableAnnotation == NullableAnnotation.NotAnnotated)
            {
                return $"a single-row method returns null when there is no row. Declare Task<{result.Name}?>.";
            }

            materializerFqn = rowMaterializer;
            kind = QueryReturnKind.SingleOrDefault;
            resultTypeFqn = result.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }
        else if (result.SpecialType == SpecialType.System_Int32 && !scalar)
        {
            kind = QueryReturnKind.RowCount;
            return null;
        }
        else if (IsConvertibleQueryScalar(TypeData.Create(result, result.NullableAnnotation)))
        {
            kind = QueryReturnKind.Scalar;
            scalarType = result.ToDisplayString(KnownSymbols.FullyQualifiedNullableFormat);
            return null;
        }
        else
        {
            return $"the result type '{result.ToDisplayString()}' is neither a mapped row type nor a scalar Inquiry converts on every provider (byte, short, int, long, float, double, decimal, bool, string or DateTime). {supported} To read another single value, return a one-property [InquiryAdHoc] row.";
        }

        return scalar ? "Scalar = true cannot be combined with a row result. Remove Scalar, or return Task<TScalar>." : null;
    }

    // Scalar results go through ScalarConvert, which relies on Convert.ChangeType. Guid, DateOnly,
    // TimeOnly, DateTimeOffset and byte[] arrive as text or another type on some providers. Unsigned
    // values are stored as their signed partner, and Oracle returns enums as decimal, so neither
    // converts back. Row materializers handle all of these.
    private static bool IsConvertibleQueryScalar(TypeData type)
        => !type.IsByteArray && !type.IsGuid && !type.IsDateOnly && !type.IsTimeOnly && !type.IsEnum
            && type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64
                or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
                or SpecialType.System_String or SpecialType.System_DateTime;

    /// <summary>
    /// The materializer for an <c>[InquiryQuery]</c> row type: the name-mapped struct that the entity,
    /// projection and ad-hoc processors generate next to the type. Null for any other type.
    /// </summary>
    private static string? GetQueryMaterializer(ITypeSymbol type, IMethodSymbol method)
    {
        // The materializers are internal, so only a type of the store's own assembly has one.
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class } named ||
            !SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, method.ContainingAssembly))
        {
            return null;
        }

        foreach (var attributeClass in named.GetAttributes().Select(static attribute => attribute.AttributeClass))
        {
            if (attributeClass?.ContainingNamespace?.ToDisplayString() != KnownSymbols.EntityAttributeNamespace)
            {
                continue;
            }

            // These names must match EntityProcessor, ProjectionProcessor and AdHocProcessor.
            var suffix = attributeClass.Name switch
            {
                "InquiryTableAttribute" or "InquiryViewAttribute" => "InquiryEntityNameMappedMaterializer",
                "InquiryProjectionAttribute" => "InquiryProjectionNameMappedMaterializer",
                "InquiryAdHocAttribute" => "InquiryAdHocStructMaterializer",
                _ => null,
            };
            if (suffix is not null)
            {
                return GeneratorHelpers.GetGeneratedTypeName(named, named.Name + suffix);
            }
        }

        return null;
    }

    /// <summary>Returns the INQ123 reason when an <c>[InquiryQuery]</c> parameter cannot be bound, or null.</summary>
    private static string? FindUnbindableQueryParameter(ImmutableArray<ParameterData> parameters)
    {
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if (parameter.IsCancellationToken)
            {
                if (i != parameters.Length - 1)
                {
                    return $"parameter '{parameter.Name}' is a CancellationToken before the last parameter. Declare one CancellationToken, last.";
                }

                continue;
            }

            if (parameter.IsInputOutput || parameter.TvpTypeName is not null)
            {
                return $"parameter '{parameter.Name}' sets IsInputOutput or TvpTypeName, which apply only to [InquiryStoredProcedure].";
            }

            if (parameter.IsCollection)
            {
                var elementType = parameter.ElementType!;
                if (DbTypeMapper.TryGetDbTypeExpression(elementType, parameter.DeclaredIsUnicode) is null)
                {
                    return $"parameter '{parameter.Name}' has element type '{elementType.DisplayName}', which is not a scalar type Inquiry can bind. Use a collection of scalar values, or use IInquiry for dynamic SQL.";
                }

                if (FindInvalidDeclaredDbType(parameter, allowCollection: true) is { } collectionDbTypeError)
                {
                    return collectionDbTypeError;
                }

                if (FindInvalidCollectionFacets(parameter, elementType) is { } facetError)
                {
                    return facetError;
                }

                continue;
            }

            if (parameter.DbTypeExpression is null)
            {
                return $"parameter '{parameter.Name}' has type '{parameter.TypeDisplay}', which is not a scalar type Inquiry can bind. Complex types are not supported; use IInquiry for dynamic SQL.";
            }

            if (FindInvalidDeclaredDbType(parameter) is { } dbTypeError)
            {
                return dbTypeError;
            }
        }

        return null;
    }

    private static string? FindInvalidCollectionFacets(ParameterData parameter, TypeData elementType)
    {
        if (parameter.DeclaredLength < 0)
        {
            return $"parameter '{parameter.Name}' has invalid Length {parameter.DeclaredLength}. Length must be non-negative.";
        }

        var typeClass = EntityProcessor.MapTypeClass(elementType);
        if (typeClass == DbTypeClass.Decimal)
        {
            if (parameter.DeclaredPrecisionSpecified && parameter.DeclaredPrecision is < 1 or > 38)
            {
                return $"parameter '{parameter.Name}' has invalid Precision {parameter.DeclaredPrecision}. Decimal precision must be 1..38.";
            }

            if (!parameter.DeclaredPrecisionSpecified && parameter.DeclaredScaleSpecified)
            {
                return $"parameter '{parameter.Name}' sets Scale without Precision. Decimal Scale requires an explicit Precision.";
            }

            if (parameter.DeclaredPrecisionSpecified && (parameter.DeclaredScale < 0 || parameter.DeclaredScale > parameter.DeclaredPrecision))
            {
                return $"parameter '{parameter.Name}' has invalid Scale {parameter.DeclaredScale}. Decimal scale must be 0..{parameter.DeclaredPrecision}.";
            }
        }
        else if (typeClass is DbTypeClass.DateTime or DbTypeClass.DateTimeOffset or DbTypeClass.TimeOnly)
        {
            if (parameter.DeclaredDbType is "DateTime" or "Date" && parameter.DeclaredScaleSpecified)
            {
                return $"parameter '{parameter.Name}' sets Scale with DbType.{parameter.DeclaredDbType}, which does not take a scale.";
            }

            if (parameter.DeclaredScaleSpecified && parameter.DeclaredScale is < 0 or > 7)
            {
                return $"parameter '{parameter.Name}' has invalid Scale {parameter.DeclaredScale}. Temporal scale must be 0..7.";
            }
        }

        return null;
    }

    private static string? FindInvalidDeclaredDbType(ImmutableArray<ParameterData> parameters)
    {
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if (!parameter.IsCancellationToken && FindInvalidDeclaredDbType(parameter) is { } error)
            {
                return error;
            }
        }

        return null;
    }

    private static string? FindInvalidDeclaredDbType(ParameterData parameter, bool allowCollection = false)
    {
        if (parameter.DeclaredDbType is not { } declaredDbType)
        {
            return null;
        }

        if (allowCollection && parameter.IsCollection)
        {
            return parameter.ElementType is null || !DbTypeMapper.CanBindAs(parameter.ElementType, declaredDbType)
                ? $"parameter '{parameter.Name}' has element type '{parameter.ElementType?.DisplayName ?? parameter.TypeDisplay}', which cannot bind as DbType.{declaredDbType}. Remove DbType, or set one that the element type converts to."
                : null;
        }

        return parameter.ValueType is null || !DbTypeMapper.CanBindAs(parameter.ValueType, declaredDbType)
            ? $"parameter '{parameter.Name}' has type '{parameter.TypeDisplay}', which cannot bind as DbType.{declaredDbType}. Remove DbType, or set one that the parameter type converts to."
            : null;
    }

    private static StoreOperation InferMutationMode(
        IMethodSymbol method,
        StoreOperation operation,
        ITypeSymbol entityType,
        Location? location,
        ImmutableArray<DiagnosticData>.Builder diagnostics)
    {
        if (operation is not StoreOperation.Insert and not StoreOperation.Update and not StoreOperation.UpdateByPredicate)
        {
            return operation;
        }

        var targetParameters = method.Parameters
            .Where(static parameter => !GeneratorHelpers.IsCancellationToken(parameter.Type))
            .ToArray();
        var hasEntity = targetParameters.Any(parameter =>
            SymbolEqualityComparer.Default.Equals(parameter.Type, entityType));
        var hasEntityCollection = targetParameters.Any(parameter =>
            SymbolEqualityComparer.Default.Equals(GetEnumerableElementSymbol(parameter.Type), entityType));

        if (operation == StoreOperation.UpdateByPredicate && (hasEntity || hasEntityCollection))
        {
            var writtenShape = hasEntityCollection ? "an entity collection" : "an entity parameter";
            diagnostics.Add(DiagnosticData.Create(
                InquiryDiagnosticDescriptors.MutationTargetInvalid,
                location,
                method.Name,
                $"[InquiryUpdate] with [InquiryWhere] and {writtenShape} reads as a predicate update, but predicate updates require scalar SET parameters. Remove [InquiryWhere] to update each entity by its key."));
            return StoreOperation.None;
        }

        if (hasEntityCollection)
        {
            return operation == StoreOperation.Insert ? StoreOperation.InsertAll : StoreOperation.UpdateAll;
        }

        return operation;
    }

    private static string? ExtractDocumentationXml(IMethodSymbol method)
    {
        var documentationXml = method.GetDocumentationCommentXml();
        if (!string.IsNullOrWhiteSpace(documentationXml))
        {
            return documentationXml;
        }

        var syntax = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax;
        if (syntax is null)
        {
            return null;
        }

        var text = syntax.SyntaxTree.GetText();
        var lineIndex = text.Lines.GetLineFromPosition(syntax.SpanStart).LineNumber - 1;
        while (lineIndex >= 0 && string.IsNullOrWhiteSpace(text.Lines[lineIndex].ToString()))
        {
            lineIndex--;
        }

        var lines = new List<string>();
        if (lineIndex >= 0 && text.Lines[lineIndex].ToString().TrimStart().StartsWith("///", StringComparison.Ordinal))
        {
            while (lineIndex >= 0)
            {
                var line = text.Lines[lineIndex].ToString().TrimStart();
                if (!line.StartsWith("///", StringComparison.Ordinal))
                {
                    break;
                }

                lines.Add(line);
                lineIndex--;
            }
            lines.Reverse();
        }
        else if (lineIndex >= 0 && text.Lines[lineIndex].ToString().TrimEnd().EndsWith("*/", StringComparison.Ordinal))
        {
            var foundDocumentationStart = false;
            while (lineIndex >= 0)
            {
                var line = text.Lines[lineIndex].ToString().TrimStart();
                lines.Add(line);
                lineIndex--;
                if (line.StartsWith("/**", StringComparison.Ordinal))
                {
                    foundDocumentationStart = true;
                    break;
                }
            }
            if (!foundDocumentationStart)
            {
                lines.Clear();
            }
            lines.Reverse();
        }

        if (lines.Count == 0)
        {
            return null;
        }

        var content = new StringBuilder();
        var singleLine = lines[0].StartsWith("///", StringComparison.Ordinal);
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimStart();
            if (singleLine)
            {
                if (!line.StartsWith("///", StringComparison.Ordinal))
                {
                    continue;
                }
                line = line.Substring(3);
            }
            else
            {
                if (line.StartsWith("/**", StringComparison.Ordinal))
                {
                    line = line.Substring(3);
                }
                if (line.EndsWith("*/", StringComparison.Ordinal))
                {
                    line = line.Substring(0, line.Length - 2);
                }
                line = line.TrimStart();
                if (line.StartsWith("*", StringComparison.Ordinal))
                {
                    line = line.Substring(1);
                }
            }

            if (line.StartsWith(" ", StringComparison.Ordinal))
            {
                line = line.Substring(1);
            }
            content.AppendLine(line);
        }

        return "<member>" + content + "</member>";
    }

    /// <summary>Prefixes a parameter name with <c>@</c> when it carries no provider sigil already.</summary>
    private static string NormalizeParameterName(string name)
        => name.Length > 0 && name[0] is '@' or ':' or '$' or '?' ? name : "@" + name;

    /// <summary>
    /// Derives the filter-field names from a method name following the <c>…By&lt;Field&gt;[And&lt;Field&gt;…]</c>
    /// convention (Spring Data style): strips a trailing <c>Async</c>, takes the segment after the
    /// first PascalCase <c>By</c>, and splits it on <c>And</c> word boundaries. Returns null when the
    /// name has no such <c>By&lt;Field&gt;</c> segment. Each segment is resolved against the entity's
    /// columns by the normal field-resolution path (an unknown one is INQ007).
    /// </summary>
    private static string[]? DeriveFieldNamesFromMethodName(string methodName)
    {
        var name = methodName;
        if (name.EndsWith("Async", System.StringComparison.Ordinal))
        {
            name = name.Substring(0, name.Length - "Async".Length);
        }

        // The delimiter is the first PascalCase "By" (capital B, 'y', then an uppercase field char),
        // so a lowercase "by" inside a word (e.g. "Rugby") never matches.
        var byIndex = -1;
        for (var i = 0; i + 2 < name.Length; i++)
        {
            if (name[i] == 'B' && name[i + 1] == 'y' && char.IsUpper(name[i + 2]))
            {
                byIndex = i;
                break;
            }
        }

        if (byIndex < 0)
        {
            return null;
        }

        var fieldsPart = name.Substring(byIndex + 2);
        if (fieldsPart.Length == 0)
        {
            return null;
        }

        // Split on a PascalCase "And" boundary — capital "And" followed by an uppercase letter and
        // preceded by a lowercase letter or digit — so "CountryAndCity" splits but "Brand" (lowercase
        // 'and') and "AndrewId" (leading "And") stay whole.
        var segments = new List<string>();
        var start = 0;
        var position = 1;
        while (position + 3 < fieldsPart.Length)
        {
            if (fieldsPart[position] == 'A' && fieldsPart[position + 1] == 'n' && fieldsPart[position + 2] == 'd'
                && char.IsUpper(fieldsPart[position + 3])
                && (char.IsLower(fieldsPart[position - 1]) || char.IsDigit(fieldsPart[position - 1])))
            {
                segments.Add(fieldsPart.Substring(start, position - start));
                start = position + 3;
                position = start; // resume scanning after the consumed "And"
            }

            position++;
        }

        segments.Add(fieldsPart.Substring(start));
        return segments.ToArray();
    }

    private static ParameterData ToParameterData(IParameterSymbol parameter)
    {
        var paramAttr = parameter.GetAttributes().FirstOrDefault(
            static a => a.AttributeClass?.Name == "InquiryParameterAttribute"
                && a.AttributeClass.ContainingNamespace?.ToDisplayString() == KnownSymbols.StoreAttributeNamespace);

        var isUnicodeSpecified = paramAttr?.NamedArguments.Any(static a => a.Key == "IsUnicode") == true;
        var isUnicode = paramAttr is null
            || GeneratorHelpers.GetNamedBool(paramAttr, "IsUnicode", defaultValue: true);
        var declaredDbType = paramAttr is not null && GeneratorHelpers.GetNamedInt(paramAttr, "DbType") is { } dbTypeValue
            ? ((System.Data.DbType)dbTypeValue).ToString()
            : null;
        var declaredLength = paramAttr is not null ? GeneratorHelpers.GetNamedInt(paramAttr, "Length") : null;
        var declaredPrecision = paramAttr is not null ? GeneratorHelpers.GetNamedInt(paramAttr, "Precision") : null;
        var declaredScale = paramAttr is not null ? GeneratorHelpers.GetNamedInt(paramAttr, "Scale") : null;

        var typeData = TypeData.Create(parameter.Type, parameter.NullableAnnotation);
        var dbType = DbTypeMapper.TryGetDbTypeExpression(typeData, isUnicode);

        var elementTypeData = GetEnumerableElementType(parameter.Type);

        return new(
            parameter.Name,
            parameter.Type.ToDisplayString(KnownSymbols.FullyQualifiedNullableFormat),
            parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            GeneratorHelpers.IsCancellationToken(parameter.Type))
        {
            ElementComparisonDisplay = GetEnumerableElementComparisonDisplay(parameter.Type),
            ElementNonNullableComparisonDisplay = elementTypeData?.NonNullableDisplayName,
            ElementIsNullable = elementTypeData?.IsNullable == true,
            NonNullableComparisonDisplay = typeData.NonNullableDisplayName,
            IsNullable = typeData.IsNullable,
            DefaultValueLiteral = GetDefaultValueLiteral(parameter),
            DbTypeExpression = dbType,
            IsStringType = typeData.SpecialType == SpecialType.System_String,
            IsDecimalType = typeData.SpecialType == SpecialType.System_Decimal,
            IsBinaryType = typeData.IsByteArray,
            DeclaredLength = declaredLength ?? 0,
            DeclaredLengthSpecified = declaredLength.HasValue,
            DeclaredIsUnicode = isUnicode,
            DeclaredIsUnicodeSpecified = isUnicodeSpecified,
            DeclaredDbType = declaredDbType,
            DeclaredPrecision = declaredPrecision ?? 0,
            DeclaredPrecisionSpecified = declaredPrecision.HasValue,
            IsInputOutput = paramAttr is not null && GeneratorHelpers.GetNamedBool(paramAttr, "IsInputOutput"),
            DeclaredScale = declaredScale ?? 0,
            DeclaredScaleSpecified = declaredScale.HasValue,
            ProcedureValueExpression = BuildProcedureValueExpression(GeneratorHelpers.EscapeIdentifier(parameter.Name), typeData),
            TvpTypeName = paramAttr is not null ? GeneratorHelpers.GetNamedString(paramAttr, "TvpTypeName") : null,
            ElementDbTypeClass = elementTypeData is not null ? MapElementDbTypeClass(elementTypeData) : null,
            ElementType = elementTypeData,
            ValueType = typeData,
        };
    }

    private static DbTypeClass? MapElementDbTypeClass(TypeData type)
    {
        var result = EntityProcessor.MapTypeClass(type);
        if (result == DbTypeClass.String && type.SpecialType is not SpecialType.System_String and not SpecialType.System_Char)
        {
            return null;
        }

        return result;
    }

    private static string? BuildProcedureValueExpression(string name, TypeData typeData)
    {
        if (typeData.IsEnum)
        {
            var (castType, unchecked_) = typeData.EnumUnderlyingSpecialType switch
            {
                SpecialType.System_Byte => ("byte", false),
                SpecialType.System_SByte => ("byte", true),
                SpecialType.System_Int16 => ("short", false),
                SpecialType.System_UInt16 => ("short", true),
                SpecialType.System_Int32 => ("int", false),
                SpecialType.System_UInt32 => ("int", true),
                SpecialType.System_Int64 => ("long", false),
                SpecialType.System_UInt64 => ("long", true),
                _ => ("int", false),
            };
            var cast = unchecked_ ? $"unchecked(({castType}){name})" : $"({castType}){name}";
            var castValue = unchecked_ ? $"unchecked(({castType}){name}.Value)" : $"({castType}){name}.Value";
            return typeData.IsNullable
                ? $"{name}.HasValue ? (object){castValue} : global::System.DBNull.Value"
                : $"(object){cast}";
        }

        var reinterpreted = typeData.SpecialType switch
        {
            SpecialType.System_SByte => ("byte", true),
            SpecialType.System_UInt16 => ("short", true),
            SpecialType.System_UInt32 => ("int", true),
            SpecialType.System_UInt64 => ("long", true),
            _ => (null, false),
        };
        if (reinterpreted is { Item1: not null })
        {
            var (castType, _) = reinterpreted;
            return typeData.IsNullable
                ? $"{name}.HasValue ? (object)unchecked(({castType}){name}.Value) : global::System.DBNull.Value"
                : $"(object)unchecked(({castType}){name})";
        }

        return null;
    }

    private static bool HasGenerateInterfaceAttribute(INamedTypeSymbol storeSymbol)
        => storeSymbol.GetAttributes().Any(static a =>
            a.AttributeClass?.Name == "InquiryGenerateInterfaceAttribute" && GeneratorHelpers.IsStoreAttribute(a));

    /// <summary>
    /// Renders the parameter's explicit default value as source, or null when it has none. Only the
    /// constant shapes legal as default parameter values need handling: null / <c>default</c>, bool,
    /// char, string, enum (rendered as a fully-qualified cast of the underlying constant), and the
    /// numeric primitives (suffixed where the bare literal would not convert, e.g. <c>float</c>).
    /// Consumed by the generated <c>I{StoreName}</c> interface signatures (see
    /// <see cref="ParameterData.DefaultValueLiteral"/>).
    /// </summary>
    private static string? GetDefaultValueLiteral(IParameterSymbol parameter)
    {
        if (!parameter.HasExplicitDefaultValue)
        {
            return null;
        }

        var value = parameter.ExplicitDefaultValue;
        if (value is null)
        {
            // `= null` on a reference / nullable-value type, or `= default` on a value type
            // (the trailing CancellationToken being the overwhelmingly common case).
            return parameter.Type.IsValueType ? "default" : "null";
        }

        var type = parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : parameter.Type;

        if (type.TypeKind == TypeKind.Enum)
        {
            return $"({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({System.Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)})";
        }

        return value switch
        {
            bool b => b ? "true" : "false",
            string s => "\"" + GeneratorHelpers.Escape(s) + "\"",
            char c => SymbolDisplay.FormatPrimitive(c, quoteStrings: true, useHexadecimalNumbers: false),
            float f => f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "f",
            double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "d",
            decimal m => m.ToString(System.Globalization.CultureInfo.InvariantCulture) + "m",
            uint ui => ui.ToString(System.Globalization.CultureInfo.InvariantCulture) + "U",
            long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture) + "L",
            ulong ul => ul.ToString(System.Globalization.CultureInfo.InvariantCulture) + "UL",
            _ => System.Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "default",
        };
    }

    /// <summary>
    /// Returns the <c>FullyQualifiedFormat</c> of the element type when <paramref name="type"/> is (or
    /// implements) <c>IEnumerable&lt;T&gt;</c> but is not a string; otherwise null. Used for IN-collection
    /// element-type validation.
    /// </summary>
    private static string? GetEnumerableElementComparisonDisplay(ITypeSymbol type)
        => GetEnumerableElementSymbol(type)?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static TypeData? GetEnumerableElementType(ITypeSymbol type)
    {
        var element = GetEnumerableElementSymbol(type);
        return element is null ? null : TypeData.Create(element, element.NullableAnnotation);
    }

    private static ITypeSymbol? GetEnumerableElementSymbol(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String)
        {
            return null;
        }

        var enumerable = type.AllInterfaces.FirstOrDefault(static i =>
            i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T);

        if (enumerable is null &&
            type is INamedTypeSymbol named &&
            named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
        {
            enumerable = named;
        }

        return enumerable is { TypeArguments.Length: 1 } ? enumerable.TypeArguments[0] : null;
    }

    // A null element stays as an empty name so INQ123 reports it instead of dropping it.
    private static ImmutableArray<string> ReadUpsertMatchOn(AttributeData attribute)
    {
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == "MatchOn" && argument.Value.Kind == TypedConstantKind.Array && !argument.Value.IsNull)
            {
                return argument.Value.Values.Select(static value => value.Value as string ?? string.Empty).ToImmutableArray();
            }
        }

        return ImmutableArray<string>.Empty;
    }

    /// <summary>
    /// Reads every <c>[InquiryIgnoreFilter("name")]</c> on the method in declaration order. Blank
    /// names are kept — they fail INQ091 validation at emit (no entity filter can carry one), which
    /// is where the caller learns the attribute did nothing.
    /// </summary>
    private static ImmutableArray<string> ReadIgnoredFilterNames(IMethodSymbol method)
    {
        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var candidate in method.GetAttributes())
        {
            if (candidate.AttributeClass?.Name != "InquiryIgnoreFilterAttribute" || !GeneratorHelpers.IsStoreAttribute(candidate))
            {
                continue;
            }

            if (candidate.ConstructorArguments.Length > 0 && candidate.ConstructorArguments[0].Value is string name)
            {
                builder.Add(name);
            }
            else
            {
                // A null argument ([InquiryIgnoreFilter(null!)]) must not vanish silently — record an
                // empty name so INQ091's unknown-name branch fires (blank declared names are rejected
                // by INQ092, so "" can never legitimately match a filter).
                builder.Add(string.Empty);
            }
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Reads every <c>[InquiryInclude("name")]</c> on the method in declaration order. A null name is
    /// kept as an empty string so INQ107 reports it instead of the method silently loading everything.
    /// </summary>
    private static ImmutableArray<string> ReadIncludedRelations(IMethodSymbol method)
    {
        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var candidate in method.GetAttributes())
        {
            if (candidate.AttributeClass?.Name != "InquiryIncludeAttribute" || !GeneratorHelpers.IsStoreAttribute(candidate))
            {
                continue;
            }

            builder.Add(candidate.ConstructorArguments.Length > 0 && candidate.ConstructorArguments[0].Value is string name
                ? name
                : string.Empty);
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Returns the entity as an eager method sees it: only the relations named by its
    /// <c>[InquiryInclude]</c> attributes, or every relation when it has none. Validation (INQ107)
    /// guarantees each name matches one relation, so the entity's declaration order is kept.
    /// </summary>
    internal static EntityData WithLoadedRelations(EntityData entity, StoreMethodData method)
    {
        if (method.IncludedRelations.Count == 0)
        {
            return entity;
        }

        var included = method.IncludedRelations.AsImmutableArray();
        return entity with
        {
            Relations = new EquatableArray<RelationData>(
                entity.Relations.AsImmutableArray().Where(relation => included.Contains(relation.PropertyName)).ToImmutableArray()),
        };
    }

    /// <summary>
    /// Reads every <c>[InquiryWhere]</c> on the method in declaration order. <c>GetAttributes()</c>
    /// preserves source order for a single symbol, so the criteria bind positionally to the method's
    /// parameters exactly as written. The <c>Compare</c> enum value arrives as its underlying int and
    /// maps one-to-one onto <see cref="SqlCompareOp"/> (same declaration order).
    /// </summary>
    private static ImmutableArray<PredicateData> ReadWherePredicates(IMethodSymbol method)
    {
        var builder = ImmutableArray.CreateBuilder<PredicateData>();
        foreach (var candidate in method.GetAttributes())
        {
            if (candidate.AttributeClass?.Name == "InquiryWhereAttribute" && GeneratorHelpers.IsStoreAttribute(candidate))
            {
                Add(candidate);
                continue;
            }

            var specification = candidate.AttributeClass?.GetAttributes().Any(static attribute =>
                attribute.AttributeClass?.Name == "InquirySpecificationAttribute" &&
                GeneratorHelpers.IsStoreAttribute(attribute)) == true;
            if (!specification)
            {
                continue;
            }

            foreach (var criterion in candidate.AttributeClass!.GetAttributes())
            {
                if (criterion.AttributeClass?.Name == "InquiryWhereAttribute" && GeneratorHelpers.IsStoreAttribute(criterion))
                {
                    Add(criterion);
                }
            }
        }

        return builder.ToImmutable();

        void Add(AttributeData candidate)
        {
            if (candidate.ConstructorArguments.Length == 0 || candidate.ConstructorArguments[0].Value is not string field)
            {
                return;
            }

            var op = candidate.ConstructorArguments.Length > 1 && candidate.ConstructorArguments[1].Value is int opValue
                ? (SqlCompareOp)opValue
                : SqlCompareOp.Equal;
            builder.Add(new PredicateData(
                field,
                op,
                GeneratorHelpers.GetNamedBool(candidate, "Or"),
                GeneratorHelpers.GetNamedInt(candidate, "OpenGroups") ?? 0,
                GeneratorHelpers.GetNamedInt(candidate, "CloseGroups") ?? 0,
                GeneratorHelpers.GetNamedBool(candidate, "Not"),
                GeneratorHelpers.GetNamedBool(candidate, "Optional"))
            {
                JsonPath = GeneratorHelpers.GetNamedString(candidate, "JsonPath"),
                Parameter = GeneratorHelpers.GetNamedString(candidate, "Parameter"),
                UpperParameter = GeneratorHelpers.GetNamedString(candidate, "UpperParameter"),
                InListBinding = GeneratorHelpers.GetNamedInt(candidate, "InListBinding") ?? 0,
            });
        }
    }

    private static bool HasWhereCriteria(IMethodSymbol method)
        => ReadWherePredicates(method).Length > 0;

    private static bool AppliesWhereCriteria(StoreOperation operation)
        => operation is StoreOperation.SelectAllByPredicate or StoreOperation.UpdateByPredicate or StoreOperation.DeleteByPredicate
            or StoreOperation.Exists or StoreOperation.Aggregate or StoreOperation.Count;

    private static ImmutableArray<SetExpressionData> ReadSetExpressions(IMethodSymbol method)
    {
        var builder = ImmutableArray.CreateBuilder<SetExpressionData>();
        foreach (var candidate in method.GetAttributes())
        {
            if (candidate.AttributeClass?.Name != "InquirySetAttribute" || !GeneratorHelpers.IsStoreAttribute(candidate) ||
                candidate.ConstructorArguments.Length < 2 ||
                candidate.ConstructorArguments[0].Value is not string field ||
                candidate.ConstructorArguments[1].Value is not string expression)
            {
                continue;
            }

            builder.Add(new SetExpressionData(field, expression));
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Parses an <c>OrderBy</c> attribute string (<c>"field [ASC|DESC], field2 [ASC|DESC]"</c>) into
    /// ordered terms. Fields are kept raw (resolved + quoted at emit). v1 supports only
    /// <c>field [ASC|DESC]</c> — collation/NULLS ordering is out of scope. A direction token that
    /// is not ASC or DESC (case-insensitive), or any trailing tokens beyond the direction, reports
    /// INQ042 — the pre-INQ042 parser silently fell back to ASC on typos like "DESCS" or "DEC".
    /// </summary>
    private static ImmutableArray<OrderItem> ParseOrderBy(
        string? spec,
        string methodName,
        Location? location,
        ImmutableArray<DiagnosticData>.Builder diagnostics)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return ImmutableArray<OrderItem>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<OrderItem>();
        foreach (var rawTerm in spec!.Split(','))
        {
            var term = rawTerm.Trim();
            if (term.Length == 0)
            {
                continue;
            }

            var parts = term.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var field = parts[0];
            var descending = false;

            if (parts.Length == 2)
            {
                if (string.Equals(parts[1], "DESC", StringComparison.OrdinalIgnoreCase))
                {
                    descending = true;
                }
                else if (!string.Equals(parts[1], "ASC", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.InvalidOrderByDirection, location, methodName, term, parts[1]));
                    continue;
                }
            }
            else if (parts.Length > 2)
            {
                // Trailing garbage (e.g. "Name ASC NULLS FIRST") — name the first unrecognised token.
                diagnostics.Add(DiagnosticData.Create(InquiryDiagnosticDescriptors.InvalidOrderByDirection, location, methodName, term, parts[2]));
                continue;
            }

            builder.Add(new OrderItem(field, descending));
        }

        return builder.ToImmutable();
    }

    public static StoreOperation GetOperation(IMethodSymbol method, out AttributeData? attribute)
    {
        foreach (var candidate in method.GetAttributes())
        {
            if (!GeneratorHelpers.IsStoreAttribute(candidate))
            {
                continue;
            }

            switch (candidate.AttributeClass?.Name)
            {
                case "InquirySelectAllAttribute":
                    attribute = candidate;
                    return StoreOperation.SelectAll;
                case "InquirySelectAllEagerAttribute":
                    attribute = candidate;
                    return StoreOperation.SelectAllEager;
                case "InquirySelectOneByKeyAttribute":
                    attribute = candidate;
                    return StoreOperation.SelectOneByKey;
                case "InquirySelectOneByKeyEagerAttribute":
                    attribute = candidate;
                    return StoreOperation.SelectOneByKeyEager;
                case "InquirySelectAllByFieldAttribute":
                    attribute = candidate;
                    return StoreOperation.SelectAllByField;
                case "InquirySelectOneByFieldAttribute":
                    attribute = candidate;
                    return StoreOperation.SelectOneByField;
                case "InquirySelectAllByPredicateAttribute":
                    attribute = candidate;
                    return StoreOperation.SelectAllByPredicate;
                case "InquiryKeysetPageAttribute":
                    attribute = candidate;
                    return StoreOperation.KeysetPage;
                case "InquiryCountAttribute":
                    attribute = candidate;
                    return StoreOperation.Count;
                case "InquiryExistsAttribute":
                    attribute = candidate;
                    return StoreOperation.Exists;
                case "InquiryAggregateAttribute":
                    attribute = candidate;
                    return StoreOperation.Aggregate;
                case "InquiryFullTextSearchAttribute":
                    attribute = candidate;
                    return StoreOperation.FullTextSearch;
                case "InquiryBulkInsertAttribute":
                    attribute = candidate;
                    return StoreOperation.BulkInsert;
                case "InquiryDeleteAllAttribute":
                    attribute = candidate;
                    return StoreOperation.DeleteAll;
                case "InquiryHardDeleteAllAttribute":
                    attribute = candidate;
                    return StoreOperation.DeleteAll;
                case "InquiryInsertAttribute":
                    attribute = candidate;
                    return StoreOperation.Insert;
                case "InquiryUpdateAttribute":
                    attribute = candidate;
                    return HasWhereCriteria(method) ? StoreOperation.UpdateByPredicate : StoreOperation.Update;
                case "InquiryUpsertAttribute":
                    attribute = candidate;
                    return StoreOperation.Upsert;
                case "InquiryDeleteAttribute":
                    attribute = candidate;
                    return HasWhereCriteria(method) ? StoreOperation.DeleteByPredicate : StoreOperation.DeleteOneByKey;
                case "InquiryHardDeleteAttribute":
                    attribute = candidate;
                    return HasWhereCriteria(method) ? StoreOperation.DeleteByPredicate : StoreOperation.DeleteOneByKey;
                case "InquiryRestoreOneByKeyAttribute":
                    attribute = candidate;
                    return StoreOperation.RestoreOneByKey;
                case "InquiryStoredProcedureAttribute":
                    attribute = candidate;
                    return StoreOperation.StoredProcedure;
                case "InquirySelectTopByOrderAttribute":
                    attribute = candidate;
                    return StoreOperation.SelectTopByOrder;
                case "InquiryGroupCountAttribute":
                    attribute = candidate;
                    return StoreOperation.GroupCount;
                case "InquiryQueryAttribute":
                    attribute = candidate;
                    return StoreOperation.Query;
            }
        }

        attribute = null;
        return StoreOperation.None;
    }

    private static bool IsPartial(INamedTypeSymbol storeSymbol)
        => storeSymbol.DeclaringSyntaxReferences.Any(static r =>
            r.GetSyntax() is ClassDeclarationSyntax cls && cls.Modifiers.Any(SyntaxKind.PartialKeyword));

    private static bool HasSupportedReturnType(StoreOperation operation, ITypeSymbol returnType, ITypeSymbol entityType, bool returnsEntity, AttributeData attribute, bool hasInputOutputParameter = false)
    {
        return operation switch
        {
            // SelectAll and SelectAllByField element types may be the entity OR an
            // [InquiryProjection] of it, so they are accepted by shape here (any named element) and
            // resolved against the projection registry at emit.
            StoreOperation.SelectAll or StoreOperation.SelectAllByField =>
                TryGetSelectElementType(returnType, out _, out _) || IsTaskOfInquiryPagedResult(returnType, out _),
            StoreOperation.SelectAllByPredicate =>
                GeneratorHelpers.IsGenericType(returnType, "System.Collections.Generic.IAsyncEnumerable<T>", entityType) ||
                IsTaskOfReadOnlyList(returnType, entityType) ||
                IsTaskOfInquiryPagedResult(returnType, out var predicatePageType) && SymbolEqualityComparer.Default.Equals(predicatePageType, entityType),
            StoreOperation.FullTextSearch =>
                GeneratorHelpers.IsGenericType(returnType, "System.Collections.Generic.IAsyncEnumerable<T>", entityType) ||
                IsTaskOfReadOnlyList(returnType, entityType),
            StoreOperation.KeysetPage =>
                IsTaskOfInquiryPage(returnType, entityType),
            StoreOperation.SelectAllEager =>
                GeneratorHelpers.IsGenericType(returnType, "System.Collections.Generic.IAsyncEnumerable<T>", entityType) ||
                IsTaskOfReadOnlyList(returnType, entityType),
            StoreOperation.SelectOneByKey or StoreOperation.SelectOneByKeyEager or StoreOperation.SelectTopByOrder =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", entityType),
            // The element may be the entity or an [InquiryProjection] of it, resolved at emit.
            StoreOperation.SelectOneByField => TryGetSingleRowElementType(returnType, out _),
            StoreOperation.Insert or StoreOperation.Upsert when returnsEntity =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", entityType),
            StoreOperation.Insert or StoreOperation.Upsert =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", SpecialType.System_Int32),
            StoreOperation.Update when returnsEntity =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", entityType),
            StoreOperation.DeleteOneByKey when returnsEntity =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", entityType),
            StoreOperation.Update or StoreOperation.DeleteOneByKey or StoreOperation.RestoreOneByKey =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", SpecialType.System_Boolean),
            StoreOperation.Count =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", SpecialType.System_Int64),
            StoreOperation.Exists =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", SpecialType.System_Boolean),
            StoreOperation.GroupCount =>
                TryGetSelectElementType(returnType, out var groupElement, out var isGroupList) && isGroupList &&
                IsGroupCountElement(groupElement),
            StoreOperation.Aggregate => IsTaskOfSingleTypeArgument(returnType),
            StoreOperation.UpdateByPredicate =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", SpecialType.System_Int32) ||
                TryGetPredicateUpdateReturn(returnType, entityType, out _, out _, out _),
            StoreOperation.InsertAll or StoreOperation.DeleteAll or StoreOperation.UpdateAll or
            StoreOperation.DeleteByPredicate =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", SpecialType.System_Int32),
            // Bulk insert returns the rows-written count as long (SqlBulkCopy's RowsCopied is Int64).
            StoreOperation.BulkInsert =>
                GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", SpecialType.System_Int64),
            // With OutputParameter/ReturnsValue, the method shape is Task<TScalar> for any single
            // scalar T; the detailed validation (mutual exclusion, RETURN-must-be-int) emits INQ051
            // in discovery. Without it, the classic IAsyncEnumerable/Task<Entity?>/Task<int> shapes.
            StoreOperation.StoredProcedure when HasScalarProcedureOutput(attribute) || hasInputOutputParameter =>
                IsTaskOfSingleTypeArgument(returnType),
            StoreOperation.StoredProcedure when TryGetProcedureResultSetElements(returnType, out _) =>
                true,
            StoreOperation.StoredProcedure =>
                ClassifyProcedureReturn(returnType, entityType) != ProcedureReturnKind.None,
            // ClassifyQueryReturn reports INQ123 with the reason instead.
            StoreOperation.Query => true,
            _ => false,
        };
    }

    /// <summary>
    /// Reads the row or value return of a set-based update: <c>Task&lt;T?&gt;</c> for one row or
    /// <c>Task&lt;IReadOnlyList&lt;T&gt;&gt;</c> for many. <c>Task&lt;int&gt;</c> stays the row count, so
    /// it is not a value return. A row type is the entity or an <c>[InquiryProjection]</c>; any other
    /// type is the value of the single SET column, checked against that column at emit.
    /// </summary>
    private static bool TryGetPredicateUpdateReturn(
        ITypeSymbol returnType, ITypeSymbol entityType, out PredicateUpdateReturn kind, out ITypeSymbol element, out bool isList)
    {
        kind = PredicateUpdateReturn.RowCount;
        element = null!;
        isList = false;
        if (returnType is not INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } task ||
            task.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::System.Threading.Tasks.Task<TResult>" ||
            task.TypeArguments[0].SpecialType == SpecialType.System_Int32)
        {
            return false;
        }

        var result = task.TypeArguments[0];
        if (result is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } list &&
            list.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Collections.Generic.IReadOnlyList<T>")
        {
            element = list.TypeArguments[0];
            isList = true;
        }
        else if (result.IsValueType
            ? result is not INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
            : result.NullableAnnotation == NullableAnnotation.NotAnnotated)
        {
            // One row returns null when nothing matched, so the result must be nullable: Nullable<T> for a
            // value type, and T? for a reference type where nullable annotations are enabled.
            return false;
        }
        else
        {
            element = result;
        }

        var isRow = SymbolEqualityComparer.Default.Equals(element, entityType) ||
            GeneratorHelpers.GetEntityAttribute(element, "InquiryProjectionAttribute") is not null;
        kind = isRow ? PredicateUpdateReturn.Rows : PredicateUpdateReturn.Scalar;
        return true;
    }

    /// <summary>True when an <c>[InquiryStoredProcedure]</c> sets <c>OutputParameter</c> or <c>ReturnsValue</c>.</summary>
    private static bool HasScalarProcedureOutput(AttributeData attribute)
        => !string.IsNullOrEmpty(GeneratorHelpers.GetNamedString(attribute, "OutputParameter"))
            || GeneratorHelpers.GetNamedBool(attribute, "ReturnsValue");

    /// <summary>
    /// Attempts to parse <c>Task&lt;(IReadOnlyList&lt;A&gt;, IReadOnlyList&lt;B&gt;, …)&gt;</c> return types
    /// for multi-result-set stored procedures. Returns the element type symbols (A, B, …) in order.
    /// </summary>
    private static bool TryGetProcedureResultSetElements(ITypeSymbol returnType, out ImmutableArray<ITypeSymbol> elementTypes)
    {
        elementTypes = ImmutableArray<ITypeSymbol>.Empty;
        if (returnType is not INamedTypeSymbol task || !task.IsGenericType || task.TypeArguments.Length != 1
            || task.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::System.Threading.Tasks.Task<TResult>")
        {
            return false;
        }

        var inner = task.TypeArguments[0] as INamedTypeSymbol;
        if (inner is null || !inner.IsTupleType || inner.TupleElements.Length < 2)
        {
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<ITypeSymbol>(inner.TupleElements.Length);
        foreach (var element in inner.TupleElements)
        {
            if (element.Type is not INamedTypeSymbol listType || !listType.IsGenericType || listType.TypeArguments.Length != 1)
            {
                return false;
            }

            var listFqn = listType.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (listFqn != "global::System.Collections.Generic.IReadOnlyList<T>")
            {
                return false;
            }

            builder.Add(listType.TypeArguments[0]);
        }

        elementTypes = builder.MoveToImmutable();
        return true;
    }

    /// <summary>True when any non-CT parameter carries <c>[InquiryParameter(IsInputOutput = true)]</c>.</summary>
    private static bool HasInputOutputParameter(IMethodSymbol method)
        => method.Parameters.Any(static p => !GeneratorHelpers.IsCancellationToken(p.Type) && p.GetAttributes().Any(
            static a => a.AttributeClass?.Name == "InquiryParameterAttribute"
                && a.AttributeClass.ContainingNamespace?.ToDisplayString() == KnownSymbols.StoreAttributeNamespace
                && GeneratorHelpers.GetNamedBool(a, "IsInputOutput")));

    private static bool IsEnumerableOfEntity(ParameterData parameter, EntityData entity)
        => IsEnumerableOfType(parameter, entity.FullyQualifiedName);

    /// <summary>True when the parameter implements <c>IEnumerable&lt;T&gt;</c> for <paramref name="elementTypeDisplay"/>.</summary>
    private static bool IsEnumerableOfType(ParameterData parameter, string elementTypeDisplay)
        => parameter.ElementComparisonDisplay == elementTypeDisplay;

    private static bool IsTaskOfSingleTypeArgument(ITypeSymbol returnType)
        => returnType is INamedTypeSymbol task
            && task.IsGenericType
            && task.TypeArguments.Length == 1
            && task.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Threading.Tasks.Task<TResult>";

    /// <summary>
    /// Extracts the element type of a select-list return — the <c>T</c> in
    /// <c>Task&lt;IReadOnlyList&lt;T&gt;&gt;</c> (<c>isList</c> true) or
    /// <c>IAsyncEnumerable&lt;T&gt;</c> (false), where <c>T</c> is a named type. Returns false for any
    /// other shape. The element may be the store's entity or an <c>[InquiryProjection]</c> of it.
    /// </summary>
    /// <summary>True when the list element of a GroupCount method is <c>Inquiry.GroupCount&lt;TKey&gt;</c>.</summary>
    /// <remarks>
    /// The emitter materializes the key from this type argument, so any other element type leaves it
    /// with nothing to emit; requiring the shape here turns that into an INQ005 instead.
    /// </remarks>
    private static bool IsGroupCountElement(INamedTypeSymbol element)
        => element.IsGenericType &&
            element.TypeArguments.Length == 1 &&
            element.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::Inquiry.GroupCount<TKey>";

    // Task<T?> where T is a non-generic class: the entity or a projection of it. Lists, streams,
    // scalars and a non-nullable T fail here so they report INQ005; no match returns null.
    private static bool TryGetSingleRowElementType(ITypeSymbol returnType, out INamedTypeSymbol element)
    {
        element = null!;
        if (returnType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } task &&
            task.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Threading.Tasks.Task<TResult>" &&
            task.TypeArguments[0] is INamedTypeSymbol { TypeKind: TypeKind.Class, IsGenericType: false, SpecialType: SpecialType.None } candidate &&
            candidate.NullableAnnotation != NullableAnnotation.NotAnnotated)
        {
            element = candidate;
            return true;
        }

        return false;
    }

    private static bool TryGetSelectElementType(ITypeSymbol returnType, out INamedTypeSymbol element, out bool isList)
    {
        element = null!;
        isList = false;

        if (returnType is not INamedTypeSymbol outer || !outer.IsGenericType || outer.TypeArguments.Length != 1)
        {
            return false;
        }

        var outerName = outer.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (outerName == "global::System.Collections.Generic.IAsyncEnumerable<T>")
        {
            if (outer.TypeArguments[0] is INamedTypeSymbol asyncElement)
            {
                element = asyncElement;
                isList = false;
                return true;
            }

            return false;
        }

        if (outerName == "global::System.Threading.Tasks.Task<TResult>" &&
            outer.TypeArguments[0] is INamedTypeSymbol inner &&
            inner.IsGenericType &&
            inner.TypeArguments.Length == 1 &&
            inner.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Collections.Generic.IReadOnlyList<T>" &&
            inner.TypeArguments[0] is INamedTypeSymbol listElement)
        {
            element = listElement;
            isList = true;
            return true;
        }

        return false;
    }

    private static bool IsTaskOfReadOnlyList(ITypeSymbol returnType, ITypeSymbol entitySymbol)
    {
        if (returnType is not INamedTypeSymbol task ||
            !task.IsGenericType ||
            task.TypeArguments.Length != 1 ||
            task.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::System.Threading.Tasks.Task<TResult>")
        {
            return false;
        }

        if (task.TypeArguments[0] is not INamedTypeSymbol inner ||
            !inner.IsGenericType ||
            inner.TypeArguments.Length != 1 ||
            inner.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::System.Collections.Generic.IReadOnlyList<T>")
        {
            return false;
        }

        return SymbolEqualityComparer.Default.Equals(inner.TypeArguments[0], entitySymbol);
    }

    /// <summary>
    /// True when <paramref name="returnType"/> is <c>Task&lt;InquiryPage&lt;TEntity, TCursor&gt;&gt;</c>
    /// for the store's entity. The cursor type argument is unconstrained here (validated against the
    /// keyset key parameter at emit).
    /// </summary>
    private static bool IsTaskOfInquiryPage(ITypeSymbol returnType, ITypeSymbol entitySymbol)
    {
        if (returnType is not INamedTypeSymbol task ||
            !task.IsGenericType ||
            task.TypeArguments.Length != 1 ||
            task.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::System.Threading.Tasks.Task<TResult>")
        {
            return false;
        }

        if (task.TypeArguments[0] is not INamedTypeSymbol page ||
            !page.IsGenericType ||
            page.TypeArguments.Length != 2 ||
            page.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::Inquiry.Paging.InquiryPage<TEntity, TCursor>")
        {
            return false;
        }

        return SymbolEqualityComparer.Default.Equals(page.TypeArguments[0], entitySymbol);
    }

    private static bool IsTaskOfInquiryPagedResult(ITypeSymbol returnType, out INamedTypeSymbol? elementType)
    {
        elementType = null;
        if (returnType is not INamedTypeSymbol task ||
            !task.IsGenericType ||
            task.TypeArguments.Length != 1 ||
            task.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::System.Threading.Tasks.Task<TResult>")
        {
            return false;
        }

        if (task.TypeArguments[0] is not INamedTypeSymbol paged ||
            !paged.IsGenericType ||
            paged.TypeArguments.Length != 1 ||
            paged.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::Inquiry.Paging.InquiryPagedResult<TEntity>")
        {
            return false;
        }

        elementType = paged.TypeArguments[0] as INamedTypeSymbol;
        return elementType is not null;
    }

    private static ProcedureReturnKind ClassifyProcedureReturn(ITypeSymbol returnType, ITypeSymbol entityType)
    {
        if (GeneratorHelpers.IsGenericType(returnType, "System.Collections.Generic.IAsyncEnumerable<T>", entityType))
        {
            return ProcedureReturnKind.AsyncEnumerableOfEntity;
        }

        if (GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", entityType))
        {
            return ProcedureReturnKind.TaskOfEntity;
        }

        if (IsTaskOfReadOnlyList(returnType, entityType))
        {
            return ProcedureReturnKind.TaskOfEntityList;
        }

        if (GeneratorHelpers.IsGenericType(returnType, "System.Threading.Tasks.Task<TResult>", SpecialType.System_Int32))
        {
            return ProcedureReturnKind.TaskOfInt;
        }

        return ProcedureReturnKind.None;
    }

    // ---- Emit (combined output stage) ----------------------------------------------------

    public static StoreEmissionResult? Emit(
        EmissionCollector context,
        StoreData store,
        IReadOnlyDictionary<string, EntityData> entities,
        IReadOnlyDictionary<string, ProjectionData> projections,
        SqlBuilder sqlBuilder,
        bool emitUnsupportedOperationStubs,
        ISet<string>? invalidEntityNames = null,
        ISet<string>? incomingRelationKeys = null)
    {
        if (!store.IsEmittable)
        {
            return null;
        }

        if (!entities.TryGetValue(store.EntityFullyQualifiedName, out var entity) || !entity.IsMapped)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                InquiryDiagnosticDescriptors.StoreEntityNotMapped,
                store.Location?.ToLocation(),
                store.Name,
                StripGlobalPrefix(store.EntityFullyQualifiedName)));
            return EmitConstructorOnlyStore(context, store);
        }
        if (invalidEntityNames is not null && (entity.Relations.AsImmutableArray().Any(relation => invalidEntityNames.Contains(relation.ChildEntityFullyQualifiedName)
                || relation.JunctionEntityFullyQualifiedName is not null && invalidEntityNames.Contains(relation.JunctionEntityFullyQualifiedName))
            || store.Methods.AsImmutableArray().Any(method => method.ResultElementTypeFqn is not null && invalidEntityNames.Contains(method.ResultElementTypeFqn)
                || method.ProcedureResultSetTypeFqns.AsImmutableArray().Any(fqn => invalidEntityNames.Contains(fqn)))))
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.StoreEntityNotMapped,
                store.Location?.ToLocation(), store.Name, "a return or relation dependency with an invalid computed expression"));
            return EmitConstructorOnlyStore(context, store);
        }

        // Resolve the parent's relation → child-entity map up-front so per-method validation can
        // diagnose relation-shape errors (missing foreign-key column, composite-key child) before
        // the emitter runs. Previously this was built later (just before emission), causing
        // bad relations to surface as null-forgive NREs at generator time or invalid generated
        // C# with no clear diagnostic.
        var relationChildEntities = BuildRelationChildEntities(entity, entities);
        var relationJunctionEntities = BuildRelationJunctionEntities(entity, entities);

        // Per-method combined validation. Successful methods carry their resolved field columns and,
        // for SelectAllByPredicate, the resolved predicate plan; ordered/paged/keyset selects also carry
        // a resolved select plan (ORDER BY columns + pagination).
        var valid = new List<(StoreMethodData Method, IReadOnlyList<ColumnData> FieldColumns, ResolvedPredicatePlan? PredicatePlan, ResolvedSelectPlan? SelectPlan)>();
        foreach (var method in store.Methods)
        {
            if (TryValidateForEmit(context, method, entity, relationChildEntities, relationJunctionEntities, sqlBuilder, out var fieldColumns, out var predicatePlan, out var selectPlan, incomingRelationKeys))
            {
                valid.Add((method, fieldColumns, predicatePlan, selectPlan));
            }
        }

        // INQ064 (DDL lint, off by default): a non-key column the store filters on (a SelectAllByField
        // field or an [InquiryWhere] criterion) with no index makes those queries scan. Collect every
        // filtered column once and lint the un-indexed ones.
        var filteredColumns = new Dictionary<string, ColumnData>(StringComparer.Ordinal);
        foreach (var (filterMethod, fieldCols, predPlan, _) in valid)
        {
            // FieldColumns are equality-filter columns only for SelectAllByField. Other operations reuse
            // the slot for non-filter semantics — UpdateByPredicate puts its SET (written) columns there,
            // and FullTextSearch its full-text-indexed search columns — so neither is an "unindexed filter".
            if (filterMethod.Operation is StoreOperation.SelectAllByField or StoreOperation.SelectOneByField)
            {
                foreach (var fieldColumn in fieldCols)
                {
                    filteredColumns[fieldColumn.ColumnName] = fieldColumn;
                }
            }

            // Predicate columns are always WHERE criteria (predicate selects, existence tests, and the
            // set-based mutations' filter), so they are genuine filters.
            if (predPlan is not null)
            {
                foreach (var predicate in predPlan.Predicates)
                {
                    if (predicate.Column is ColumnData predicateColumn)
                    {
                        filteredColumns[predicateColumn.ColumnName] = predicateColumn;
                    }
                }
            }
        }

        foreach (var filtered in filteredColumns.Values)
        {
            if (!filtered.IsKey && !filtered.IsIndexed && !filtered.IsUnique)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InquiryDiagnosticDescriptors.UnindexedFilterColumn, location: null, entity.TableName, filtered.PropertyName));
            }
        }

        // resolve projection-returning SelectAll methods. A select whose element type is not the
        // store's entity must be a known [InquiryProjection] of it. Soft-delete / global-filter entities
        // are supported: the projection SELECT AND-composes the entity's active-row filter (the projection
        // context is built with those columns, below). Invalid ones are diagnosed and dropped.
        var projectionMethods = new Dictionary<string, ProjectionData>(StringComparer.Ordinal);
        for (var i = valid.Count - 1; i >= 0; i--)
        {
            var m = valid[i].Method;
            if (m.ResultElementTypeFqn is null || m.ResultElementTypeFqn == store.EntityFullyQualifiedName)
            {
                continue;
            }

            if (!projections.TryGetValue(m.ResultElementTypeFqn, out var projection))
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.ProjectionNotMapped,
                    m.Location?.ToLocation(), m.Name, StripGlobalPrefix(m.ResultElementTypeFqn)));
                valid.RemoveAt(i);
                continue;
            }

            if (projection.EntityFullyQualifiedName != store.EntityFullyQualifiedName)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.ProjectionEntityMismatch,
                    m.Location?.ToLocation(), m.Name, StripGlobalPrefix(m.ResultElementTypeFqn),
                    StripGlobalPrefix(projection.EntityFullyQualifiedName), StripGlobalPrefix(store.EntityFullyQualifiedName)));
                valid.RemoveAt(i);
                continue;
            }

            projectionMethods[m.MemberName] = projection;
        }

        if (valid.Count == 0)
        {
            // A store with no generator-implemented methods at all is legitimate — a partial store that
            // only hand-writes methods over the inherited Inquiry property, with its own constructor.
            // Emitting anything there would collide with that constructor.
            if (store.Methods.Count == 0 && !store.HasMethodNeedingBody)
            {
                return null;
            }

            // Otherwise every declared method was rejected (each already reported its own diagnostic).
            return EmitConstructorOnlyStore(context, store);
        }

        // a database-managed concurrency token (e.g. rowversion) is only supported on dialects with a
        // native row-version type — currently SQL Server. Schema emission also reports INQ068 at the
        // property. Upsert on a token entity has unclear conflict semantics in v1, so it is likewise
        // rejected. Either shape rejects every method on the store.
        if (entity.ConcurrencyToken is { IsDatabaseGeneratedToken: true } token && !sqlBuilder.SupportsDatabaseGeneratedConcurrencyToken)
        {
            var methodNames = store.Methods.AsImmutableArray().Select(static m => m.Name).Distinct(StringComparer.Ordinal).ToArray();
            context.ReportDiagnostic(Diagnostic.Create(
                InquiryDiagnosticDescriptors.StoreConcurrencyShapeNotSupported, store.Location?.ToLocation(), store.Name,
                (methodNames.Length == 1 ? "method " : "methods ") + string.Join(", ", methodNames.Select(static name => $"'{name}'")),
                $"the '{sqlBuilder.DialectName}' dialect does not support database-generated concurrency token '{entity.Name}.{token.PropertyName}'. Use an application-managed token, or compile against a dialect that supports database-generated tokens"));
            return store.HasMethodNeedingBody ? EmitConstructorOnlyStore(context, store) : null;
        }

        if (entity.ConcurrencyToken is { } upsertToken && store.Methods.AsImmutableArray().Any(static m => m.Operation == StoreOperation.Upsert))
        {
            foreach (var upsert in store.Methods.AsImmutableArray().Where(static m => m.Operation == StoreOperation.Upsert))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InquiryDiagnosticDescriptors.StoreConcurrencyShapeNotSupported, upsert.Location?.ToLocation(), store.Name,
                    $"method '{upsert.Name}'",
                    $"upsert is not supported for entity '{entity.Name}' because it declares concurrency token '{upsertToken.PropertyName}'. Use separate insert and update methods"));
            }

            return store.HasMethodNeedingBody ? EmitConstructorOnlyStore(context, store) : null;
        }

        var entityColumns = ToColumnList(entity.Columns);
        var mappedProperties = entity.Columns.AsImmutableArray().Select(static c => c.PropertyName).ToArray();
        var primaryKeyProperties = entity.Keys.AsImmutableArray().Select(static c => c.PropertyName).ToArray();
        var hasSecondaryUniqueConstraint = entity.Columns.AsImmutableArray().Any(static c => c.IsUnique && !c.IsKey) ||
            entity.Indexes.AsImmutableArray().Any(index =>
            {
                if (!index.IsUnique)
                {
                    return false;
                }

                var logicalKeys = index.LogicalKeyProperties.AsImmutableArray();
                if (logicalKeys.Length == 0 ||
                    logicalKeys.Distinct(System.StringComparer.Ordinal).Count() != logicalKeys.Length ||
                    logicalKeys.Any(key => !mappedProperties.Contains(key, System.StringComparer.Ordinal)))
                {
                    return false;
                }

                // A unique index containing the complete primary key cannot win while the full PK
                // differs, so it does not make MySQL's explicit-key returning lookup ambiguous.
                return !primaryKeyProperties.All(key => logicalKeys.Contains(key, System.StringComparer.Ordinal));
            });
        var ctx = new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, entityColumns,
            hasSecondaryUniqueConstraint: hasSecondaryUniqueConstraint);

        var collectionResolutions = ImmutableArray.CreateBuilder<CollectionParameterResolution>();
        var collectionErrors = new Dictionary<StoreMethodData, string>();
        var queryPlans = new Dictionary<StoreMethodData, ResolvedQueryPlan>();
        foreach (var item in valid)
        {
            if (item.Method.Operation == StoreOperation.Query)
            {
                if (BuildQueryPlan(item.Method) is { } queryPlan)
                {
                    queryPlans[item.Method] = queryPlan;
                }

                continue;
            }

            if (item.PredicatePlan is null)
            {
                continue;
            }

            foreach (var binding in item.PredicatePlan.Bindings)
            {
                if (!binding.IsCollection || binding.IsNegatedCollection)
                {
                    continue;
                }

                binding.CollectionResolution = ResolveCollection(item.Method, binding.Column, binding.ElementIsNullable, binding.UsesJsonCollection);
            }
        }

        ResolvedQueryPlan? BuildQueryPlan(StoreMethodData method)
        {
            var paramCount = method.Parameters.Count - 1;
            var hasCollection = false;
            for (var pi = 0; pi < paramCount; pi++)
            {
                if (method.Parameters[pi].IsCollection)
                {
                    hasCollection = true;
                    break;
                }
            }

            if (!hasCollection)
            {
                return null;
            }

            var sql = method.QuerySql!;
            var tokens = HandwrittenSql.FindBindTokens(sql, sqlBuilder.HandwrittenSqlSyntax);
            var inListTokens = HandwrittenSql.FindInListTokens(sql, sqlBuilder.HandwrittenSqlSyntax);
            var bindingsByIndex = new Dictionary<int, QueryCollectionBinding>();
            var bindingsByName = new Dictionary<string, QueryCollectionBinding>(StringComparer.Ordinal);
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var pi = 0; pi < paramCount; pi++)
            {
                usedNames.Add(method.Parameters[pi].Name);
            }

            var usesJson = sqlBuilder.UsesJsonInList(0);
            var maxLength = sqlBuilder.GetScalarInListMaxLength(usesJson);
            for (var pi = 0; pi < paramCount; pi++)
            {
                var p = method.Parameters[pi];
                if (!p.IsCollection)
                {
                    continue;
                }

                var column = BuildQueryCollectionColumn(p);
                var resolution = ResolveCollection(method, column, p.ElementIsNullable, usesJson);
                var sqlParameterName = sqlBuilder.ParameterName(p.Name);
                var subquerySql = sqlBuilder.RenderInSubquery(column, sqlParameterName, usesJson);
                var binding = new QueryCollectionBinding(pi, p.Name, sqlParameterName, column, p.ElementIsNullable, usesJson, subquerySql)
                {
                    CollectionResolution = resolution,
                };

                var collectionFragment = "(" + subquerySql + ")";
                if (maxLength > 0
                    && sqlBuilder.CanBindInListAsScalars(column)
                    && sql.IndexOf(collectionFragment, StringComparison.Ordinal) < 0)
                {
                    var sqlNames = new string[maxLength];
                    var runtimeNames = new string[maxLength];
                    for (var k = 0; k < maxLength; k++)
                    {
                        var logical = AllocateQueryElementName(p.Name + "_in" + k.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        sqlNames[k] = sqlBuilder.ParameterName(logical);
                        runtimeNames[k] = sqlBuilder.RuntimeParameterNameFromSql(sqlNames[k]);
                    }

                    var buckets = new List<string>();
                    for (var bucket = 1; bucket <= maxLength; bucket <<= 1)
                    {
                        buckets.Add("(" + string.Join(", ", sqlNames, 0, bucket) + ")");
                    }

                    binding.ScalarList = new ScalarInListPlan(collectionFragment, runtimeNames, buckets);
                }

                bindingsByIndex[pi] = binding;
                bindingsByName[p.Name] = binding;
            }

            var rewrittenSql = HandwrittenSql.Rewrite(
                sql,
                tokens,
                inListTokens,
                name => bindingsByName.ContainsKey(name),
                name => bindingsByName.TryGetValue(name, out var collectionBinding)
                    ? collectionBinding.SubquerySql
                    : sqlBuilder.ParameterName(name));
            return new ResolvedQueryPlan(rewrittenSql, bindingsByIndex);

            string AllocateQueryElementName(string candidate)
            {
                var name = candidate;
                var suffix = 2;
                while (usedNames.Contains(name) || sql.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    name = candidate + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    suffix++;
                }

                usedNames.Add(name);
                return name;
            }
        }

        CollectionParameterResolution ResolveCollection(StoreMethodData method, ColumnData column, bool elementIsNullable, bool usesJson)
        {
            var resolution = sqlBuilder.ResolveCollectionParameter(
                new CollectionParameterContext(entity.Schema, method.Name, column, elementIsNullable, usesJson));
            if (resolution.IsValid)
            {
                collectionResolutions.Add(resolution);
                return resolution;
            }
            var diagnostic = resolution.Diagnostic!;
            if (collectionErrors.ContainsKey(method))
            {
                return resolution;
            }

            collectionErrors.Add(method, diagnostic.FailureMessage);
            var location = diagnostic.Facet switch
            {
                "SqlType" => column.SqlTypeLocation,
                "Length" => column.LengthLocation,
                "Precision" => column.PrecisionLocation,
                "Scale" => column.ScaleLocation,
                "IsUnicode" => column.IsUnicodeLocation,
                _ => method.Location,
            };
            context.ReportDiagnostic(Diagnostic.Create(diagnostic.Descriptor, location?.ToLocation(),
                diagnostic.MessageArguments.Cast<object>().ToArray()));
            return resolution;
        }

        var sprocTvpResolutions = new Dictionary<StoreMethodData, Dictionary<string, (ProcedureTvpResolution Resolution, string FieldName)>>();
        foreach (var procedure in valid.Select(static item => item.Method))
        {
            if (procedure.Operation != StoreOperation.StoredProcedure)
            {
                continue;
            }

            var paramCount = procedure.Parameters.Count - 1;
            for (var pi = 0; pi < paramCount; pi++)
            {
                var p = procedure.Parameters[pi];
                if (p.ElementComparisonDisplay is null || p.IsBinaryType)
                {
                    continue;
                }

                if (collectionErrors.ContainsKey(procedure))
                {
                    break;
                }

                if (p.TvpTypeName is null)
                {
                    if (!collectionErrors.ContainsKey(procedure))
                    {
                        collectionErrors.Add(procedure, $"collection parameter '{p.Name}' requires [InquiryParameter(TvpTypeName = ...)]");
                        context.ReportDiagnostic(Diagnostic.Create(
                            InquiryDiagnosticDescriptors.StoredProcedureTvpInvalid, procedure.Location?.ToLocation(),
                            procedure.Name, p.Name, "TvpTypeName is required for collection parameters on stored-procedure methods"));
                    }
                    continue;
                }
                if (p.ElementDbTypeClass is null)
                {
                    if (!collectionErrors.ContainsKey(procedure))
                    {
                        collectionErrors.Add(procedure, $"collection parameter '{p.Name}' has an unsupported element type");
                        context.ReportDiagnostic(Diagnostic.Create(
                            InquiryDiagnosticDescriptors.StoredProcedureTvpInvalid, procedure.Location?.ToLocation(),
                            procedure.Name, p.Name, "the collection element type has no supported TVP mapping"));
                    }
                    continue;
                }
                var tvpContext = new ProcedureTvpContext(
                    procedure.Name, p.Name, p.TvpTypeName,
                    p.ElementDbTypeClass.Value, p.ElementIsNullable,
                    p.DeclaredIsUnicode, p.DeclaredLength, p.DeclaredPrecision, p.DeclaredScale);
                var tvpResolution = sqlBuilder.ResolveProcedureTvp(tvpContext);
                if (tvpResolution is null)
                {
                    if (!collectionErrors.ContainsKey(procedure))
                    {
                        collectionErrors.Add(procedure, "this provider does not support TVP parameters on stored procedures");
                        context.ReportDiagnostic(Diagnostic.Create(
                            InquiryDiagnosticDescriptors.StoredProcedureTvpInvalid, procedure.Location?.ToLocation(),
                            procedure.Name, p.Name, "the active database provider does not support TVP parameters on stored procedures"));
                    }
                    continue;
                }
                if (!tvpResolution.IsValid)
                {
                    var diag = tvpResolution.Diagnostic!;
                    if (!collectionErrors.ContainsKey(procedure))
                    {
                        collectionErrors.Add(procedure, diag.FailureMessage);
                        context.ReportDiagnostic(Diagnostic.Create(
                            InquiryDiagnosticDescriptors.StoredProcedureTvpInvalid, procedure.Location?.ToLocation(),
                            procedure.Name, p.Name, diag.FailureMessage));
                    }
                    continue;
                }
                var fieldName = "_sprocTvp_" + procedure.MemberName + "_" + p.Name;
                if (!sprocTvpResolutions.TryGetValue(procedure, out var dict))
                {
                    dict = new Dictionary<string, (ProcedureTvpResolution, string)>();
                    sprocTvpResolutions[procedure] = dict;
                }
                dict[p.Name] = (tvpResolution, fieldName);
            }
        }

        // [InquiryGlobalFilter] columns: a projection's column subset omits them, so they must be passed
        // explicitly to projection contexts (like the soft-delete column) to keep the active-row filter intact.
        var entityGlobalFilters = entityColumns.Where(static c => c.IsGlobalFilter).ToList();

        // when the entity has a soft-delete column, an IncludeDeleted select is built from a context
        // with the soft-delete filter suppressed (keeps the SqlBuilder select signatures stable). When
        // there is no soft-delete column this is identical to ctx and is never used.
        var hasSoftDelete = entity.SoftDeleteColumn is not null;
        var ctxIncludeDeleted = hasSoftDelete
            ? new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, entityColumns,
                suppressSoftDelete: true, hasSecondaryUniqueConstraint: hasSecondaryUniqueConstraint)
            : ctx;
        // A method bypassing named filters ([InquiryIgnoreFilter]) needs a context whose active-row
        // predicate omits them. Cached per distinct (soft-delete-suppressed, name-set) — bypassing
        // methods are rare, so the dictionary usually never allocates.
        Dictionary<string, SqlBuildContext>? ignoreFilterContexts = null;
        SqlBuildContext CtxFor(StoreMethodData m)
        {
            var suppressSoftDeleteForMethod = hasSoftDelete && m.IncludeDeleted;
            // An Exclude select reads a column subset, so its context never matches a shared one.
            // Validation (INQ123) keeps the soft-delete and global-filter columns in the subset, so the
            // context still detects them and composes the active-row filter.
            if (m.ExcludedColumnNames.Count > 0)
            {
                return new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, ToColumnList(ReadColumns(m)),
                    suppressSoftDelete: suppressSoftDeleteForMethod,
                    hasSecondaryUniqueConstraint: hasSecondaryUniqueConstraint,
                    ignoredGlobalFilterNames: m.IgnoredFilterNames.Count > 0 ? new HashSet<string>(m.IgnoredFilterNames.AsImmutableArray(), StringComparer.Ordinal) : null)
                {
                    LockMode = m.LockMode,
                };
            }

            // A locking select never shares a context: SQL Server writes its lock hint from the context.
            if (m.LockMode != 0)
            {
                return new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, entityColumns,
                    suppressSoftDelete: suppressSoftDeleteForMethod,
                    hasSecondaryUniqueConstraint: hasSecondaryUniqueConstraint,
                    ignoredGlobalFilterNames: m.IgnoredFilterNames.Count > 0 ? new HashSet<string>(m.IgnoredFilterNames.AsImmutableArray(), StringComparer.Ordinal) : null)
                {
                    LockMode = m.LockMode,
                };
            }

            if (m.IgnoredFilterNames.Count == 0)
            {
                return suppressSoftDeleteForMethod ? ctxIncludeDeleted : ctx;
            }

            var ignored = new HashSet<string>(m.IgnoredFilterNames.AsImmutableArray(), StringComparer.Ordinal);
            // Length-prefixed serialization: a bare join would let the sets {"a|b"} and {"a","b"}
            // collide on one cache key (filter names may contain any non-blank characters), handing
            // one bypass method the other's context.
            var cacheKey = (suppressSoftDeleteForMethod ? "1" : "0") + string.Concat(
                ignored.OrderBy(static n => n, StringComparer.Ordinal).Select(static n => "|" + n.Length + ":" + n));
            ignoreFilterContexts ??= new Dictionary<string, SqlBuildContext>(StringComparer.Ordinal);
            if (!ignoreFilterContexts.TryGetValue(cacheKey, out var built))
            {
                built = new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, entityColumns,
                    suppressSoftDelete: suppressSoftDeleteForMethod,
                    hasSecondaryUniqueConstraint: hasSecondaryUniqueConstraint,
                    ignoredGlobalFilterNames: ignored);
                ignoreFilterContexts[cacheKey] = built;
            }

            return built;
        }

        // The columns an Exclude select reads, in entity order. The SELECT list and the subset
        // materializer both use this list, so each column's ordinal matches its read.
        EquatableArray<ColumnData> ReadColumns(StoreMethodData m)
        {
            var excludedProperties = new HashSet<string>(m.ExcludedColumnNames.AsImmutableArray()
                .Select(name => ResolveExcludedColumn(entity, name, out _)!.PropertyName), StringComparer.Ordinal);
            return new EquatableArray<ColumnData>(entity.Columns.AsImmutableArray()
                .Where(column => !excludedProperties.Contains(column.PropertyName)).ToImmutableArray());
        }

        // Keyless (view) entities have no key column; the database-supplied-key upsert check below is
        // upsert-only, and views reject upserts (INQ052), so a keyless entity short-circuits to false.
        var key = entity.Keys.Count > 0 ? entity.Keys[0] : null;
        var keyMayBeDatabaseSupplied = key is not null && (key.IsGenerated || key.UseDatabaseDefault);
        // A MatchOn upsert has its own per-method consts and never takes the null-key insert path, so
        // every shared upsert gate below counts key-matched upserts only.
        static bool IsKeyUpsert(StoreMethodData method)
            => method.Operation == StoreOperation.Upsert && method.UpsertMatchOn.Count == 0;
        var nullableDatabaseSuppliedKeyUpsert = keyMayBeDatabaseSupplied && key!.Type.IsNullable &&
            valid.Any(static m => IsKeyUpsert(m.Method));

        // A SelectAll method with a resolved plan (ORDER BY / paging) emits its own per-method const, so
        // only a plain SelectAll or any SelectAllEager needs the shared _sqlSelectAll. A method that
        // opts into IncludeDeleted gets its own unfiltered per-method const instead of the shared one.
        // Exact complement of the needsPerMethodSql gate below, for the operations that have a shared
        // const (SelectOneByField has none and always gets its own) — a method is served by the shared
        // const precisely when no per-method shape (IncludeDeleted, Distinct, LockMode, named-filter
        // bypass) forces its own. Keeping the two in lockstep is what prevents both dead shared
        // consts and a bypass method silently falling back to filtered SQL.
        bool UsesSharedSelect((StoreMethodData Method, IReadOnlyList<ColumnData> FieldColumns, ResolvedPredicatePlan? PredicatePlan, ResolvedSelectPlan? SelectPlan) m)
            => !(hasSoftDelete && m.Method.IncludeDeleted) && !m.Method.Distinct && m.Method.LockMode == 0
                && m.Method.IgnoredFilterNames.Count == 0 && m.Method.ExcludedColumnNames.Count == 0;

        var needsSelectAll = valid.Any(m => UsesSharedSelect(m) &&
            ((m.Method.Operation == StoreOperation.SelectAll && m.SelectPlan is null) ||
             m.Method.Operation == StoreOperation.SelectAllEager));
        var needsSelectByKey = valid.Any(m => UsesSharedSelect(m) && m.Method.Operation is StoreOperation.SelectOneByKey or StoreOperation.SelectOneByKeyEager);
        var needsInsert = valid.Any(static m => m.Method.Operation == StoreOperation.Insert && !m.Method.ReturnsEntity) ||
            nullableDatabaseSuppliedKeyUpsert && valid.Any(static m => IsKeyUpsert(m.Method) && !m.Method.ReturnsEntity) ||
            valid.Any(m => (m.Method.Operation == StoreOperation.InsertAll ||
                (m.Method.Operation == StoreOperation.BulkInsert && !sqlBuilder.SupportsBulkCopy)) &&
                (sqlBuilder.UsesArrayBindingForBatchMutations ||
                 sqlBuilder.BatchInsertStrategy != BatchInsertStrategy.SetBased ||
                 ctx.InsertableColumns.Count == 0));
        // UpdateAll keeps the single-row SQL for the default path and guarded provider fallbacks.
        var needsUpdate = valid.Any(static m =>
            (m.Method.Operation == StoreOperation.Update && !m.Method.ReturnsEntity) ||
            m.Method.Operation == StoreOperation.UpdateAll);
        var needsUpsert = valid.Any(static m => IsKeyUpsert(m.Method) && !m.Method.ReturnsEntity);
        var needsInsertReturning = valid.Any(static m => m.Method.Operation == StoreOperation.Insert && m.Method.ReturnsEntity) ||
            nullableDatabaseSuppliedKeyUpsert && valid.Any(static m => IsKeyUpsert(m.Method) && m.Method.ReturnsEntity);
        var needsUpdateReturning = valid.Any(static m => m.Method.Operation == StoreOperation.Update && m.Method.ReturnsEntity);
        var needsUpsertReturning = valid.Any(static m => IsKeyUpsert(m.Method) && m.Method.ReturnsEntity);

        // delete routing. The shared _sqlDeleteByKey is the "default" delete statement: a literal
        // DELETE for an ordinary entity, or the soft UPDATE for a soft-delete entity. A HardDelete method
        // on a soft-delete entity additionally needs a separate literal-DELETE const so both can coexist.
        var needsDeleteByKey = valid.Any(m => m.Method.Operation == StoreOperation.DeleteOneByKey && !m.Method.ReturnsEntity && !(m.Method.HardDelete && hasSoftDelete));
        var needsHardDeleteByKey = hasSoftDelete && valid.Any(static m => m.Method.Operation == StoreOperation.DeleteOneByKey && !m.Method.ReturnsEntity && m.Method.HardDelete);
        var needsDeleteReturning = valid.Any(m => m.Method.Operation == StoreOperation.DeleteOneByKey && m.Method.ReturnsEntity && (!hasSoftDelete || m.Method.HardDelete));
        var needsSoftDeleteReturning = hasSoftDelete && valid.Any(static m => m.Method.Operation == StoreOperation.DeleteOneByKey && m.Method.ReturnsEntity && !m.Method.HardDelete);
        var needsRestore = valid.Any(static m => m.Method.Operation == StoreOperation.RestoreOneByKey);
        var needsCount = valid.Any(static m => m.Method.Operation == StoreOperation.Count && m.Method.IgnoredFilterNames.Count == 0 && m.Method.Predicates.Count == 0);
        // A [InquiryBulkInsert] on a dialect without a native bulk-copy API compiles down to the
        // batch-insert body, so it needs the same baked consts.
        var needsInsertAll = valid.Any(m => m.Method.Operation == StoreOperation.InsertAll
            || (m.Method.Operation == StoreOperation.BulkInsert && !sqlBuilder.SupportsBulkCopy));

        var byFieldOps = valid
            .Where(m => UsesSharedSelect(m) && m.Method.Operation == StoreOperation.SelectAllByField && m.SelectPlan is null && m.FieldColumns.Count > 0)
            .GroupBy(static m => StoreOperationEmitter.BuildFieldSuffix(m.FieldColumns))
            .Select(static g => g.First().FieldColumns)
            .ToArray();

        // per-method base SELECT const name for each non-plan select. Defaults to the shared const.
        // An IncludeDeleted select on a soft-delete entity gets its own unfiltered per-method const.
        var baseSelectFields = new Dictionary<string, string>(System.StringComparer.Ordinal);

        var source = new StringBuilder();
        var generatedSql = new Dictionary<string, string>(StringComparer.Ordinal);
        void AppendSql(string fieldName, string sql)
        {
            AppendConstSql(source, fieldName, sql);
            generatedSql[fieldName] = sql;
        }

        source.AppendLine("// <auto-generated />");
        source.AppendLine("#nullable enable");
        GeneratorHelpers.AppendNamespaceStart(source, store.Namespace);
        // An [InquiryGenerateInterface] store implements its generated I{Store} interface; adding
        // the base list on the generated partial declaration is legal and keeps the user's half clean.
        source.AppendLine(store.GenerateInterface
            ? $"partial class {store.Name} : I{store.Name}"
            : $"partial class {store.Name}");
        source.AppendLine("{");

        if (needsSelectAll)
        {
            AppendSql("_sqlSelectAll", sqlBuilder.BuildSelectAllSql(ctx));
        }

        if (needsSelectByKey)
        {
            AppendSql("_sqlSelectByKey", sqlBuilder.BuildSelectByKeySql(ctx));
        }

        if (needsInsert)
        {
            AppendSql("_sqlInsert", sqlBuilder.BuildInsertSql(ctx));
        }

        if (needsUpdate)
        {
            AppendSql("_sqlUpdate", sqlBuilder.BuildUpdateSql(ctx));
        }
        // Some operations are not universally supported (e.g. Oracle has no RETURNING result set, and no
        // MERGE upsert on a database-generated key). The builder throws NotSupportedException for those.
        // Catch it so a single unsupported operation degrades to a diagnostic + throwing stub (below)
        // instead of silently aborting the whole generator. A null reason means "supported (or not needed)".
        var upsertError = TryBuildDegradableConst(source, generatedSql, "_sqlUpsert", needsUpsert, () => sqlBuilder.BuildUpsertSql(ctx));
        var insertReturningError = TryBuildDegradableConst(source, generatedSql, "_sqlInsertReturning", needsInsertReturning, () => sqlBuilder.BuildInsertReturningSql(ctx));
        var updateReturningError = TryBuildDegradableConst(source, generatedSql, "_sqlUpdateReturning", needsUpdateReturning, () => sqlBuilder.BuildUpdateReturningSql(ctx));
        var upsertReturningError = TryBuildDegradableConst(source, generatedSql, "_sqlUpsertReturning", needsUpsertReturning, () => sqlBuilder.BuildUpsertReturningSql(ctx));
        var deleteReturningError = TryBuildDegradableConst(source, generatedSql, "_sqlDeleteReturning", needsDeleteReturning, () => sqlBuilder.BuildDeleteByKeyReturningSql(ctx));
        var softDeleteReturningError = TryBuildDegradableConst(source, generatedSql, "_sqlSoftDeleteReturning", needsSoftDeleteReturning, () => sqlBuilder.BuildSoftDeleteByKeyReturningSql(ctx));

        // Each MatchOn upsert builds the dialect's key-upsert SQL from a context whose key is the match
        // columns. The name follows the method, so two methods never share a const.
        var matchOnUpsertErrors = new Dictionary<StoreMethodData, string>();
        foreach (var (method, _, _, _) in valid)
        {
            if (method.Operation != StoreOperation.Upsert || method.UpsertMatchOn.Count == 0)
            {
                continue;
            }

            var matchCtx = new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, entityColumns,
                upsertMatchProperties: method.UpsertMatchOn.AsImmutableArray());
            var matchError = method.ReturnsEntity
                ? TryBuildDegradableConst(source, generatedSql, StoreOperationEmitter.MatchOnUpsertField(method), true, () => sqlBuilder.BuildUpsertReturningSql(matchCtx))
                : TryBuildDegradableConst(source, generatedSql, StoreOperationEmitter.MatchOnUpsertField(method), true, () => sqlBuilder.BuildUpsertSql(matchCtx));
            if (matchError is not null)
            {
                matchOnUpsertErrors[method] = matchError;
            }
        }
        if (needsDeleteByKey)
        {
            AppendSql("_sqlDeleteByKey", hasSoftDelete ? sqlBuilder.BuildSoftDeleteByKeySql(ctx) : sqlBuilder.BuildDeleteByKeySql(ctx));
        }

        if (needsHardDeleteByKey)
        {
            AppendSql("_sqlHardDeleteByKey", sqlBuilder.BuildDeleteByKeySql(ctx));
        }

        if (needsRestore)
        {
            AppendSql("_sqlRestoreByKey", sqlBuilder.BuildRestoreByKeySql(ctx));
        }

        if (needsCount)
        {
            AppendSql("_sqlCount", sqlBuilder.BuildCountSql(ctx));
        }
        // InsertAll is supported on every dialect via the SqlBuilder batch-insert shape hooks (Oracle emits
        // INSERT INTO … SELECT … FROM dual UNION ALL; everyone else uses multi-row VALUES). The header + per-row open are
        // baked consts the emitter assembles at runtime.
        if (needsInsertAll && sqlBuilder.BatchInsertStrategy != BatchInsertStrategy.Row)
        {
            AppendSql("_sqlInsertAllPrefix", sqlBuilder.BuildBatchInsertHeader(ctx));
            AppendSql("_sqlInsertAllRowOpen", sqlBuilder.BuildBatchInsertRowOpen(ctx));
        }
        foreach (var deleteAllMethod in valid
            .Where(static item => item.Method.Operation == StoreOperation.DeleteAll)
            .Select(static item => item.Method))
        {
            AppendSql("_sqlDeleteAll_" + deleteAllMethod.MemberName, hasSoftDelete && !deleteAllMethod.HardDelete
                ? sqlBuilder.BuildSoftDeleteAllSql(ctx)
                : sqlBuilder.BuildDeleteAllSql(ctx));
        }

        // Provider descriptor fields must be initialized before any cached batch descriptor captures
        // them. C# correctly treats a later static field as potentially null while an earlier field
        // initializer is running, even when the later field's declared type is non-nullable.
        foreach (var artifact in collectionResolutions
            .Where(static resolution => resolution.Artifact is not null)
            .Select(static resolution => resolution.Artifact!)
            .GroupBy(static artifact => artifact.RuntimeDescriptorFieldName, StringComparer.Ordinal)
            .Select(static group => group.First()))
        {
            source.AppendLine();
            source.AppendLine($"    private static readonly {artifact.RuntimeDescriptorTypeName} {artifact.RuntimeDescriptorFieldName} = {artifact.RuntimeDescriptorExpression};");
        }

        foreach (var kvp in sprocTvpResolutions)
        {
            foreach (var entry in kvp.Value)
            {
                var (resolution, fieldName) = entry.Value;
                source.AppendLine();
                source.AppendLine($"    private static readonly {resolution.DescriptorTypeFqn} {fieldName} = {resolution.DescriptorExpression};");
            }
        }

        // Batch descriptors are immutable generated support values. Keep them on the store type so
        // every invocation reuses the same static binder delegate instead of constructing batch
        // command state per call.
        foreach (var (method, _, _, _) in valid)
        {
            if (method.Operation == StoreOperation.InsertAll ||
                (method.Operation == StoreOperation.BulkInsert && !sqlBuilder.SupportsBulkCopy))
            {
                StoreOperationEmitter.EmitInsertAllSupport(source, method, entity, sqlBuilder);
            }
            else if (method.Operation == StoreOperation.UpdateAll)
            {
                StoreOperationEmitter.EmitUpdateAllDescriptor(source, method, entity, sqlBuilder,
                    ctx.SoftDeletePredicate.Length == 0 ? ctx.WriteEnforcedPredicateTerms :
                    ctx.WriteEnforcedPredicateTerms.Concat(new[] { ctx.SoftDeletePredicate }).ToArray());
            }
        }

        foreach (var fieldColumns in byFieldOps)
        {
            AppendSql("_sqlSelectBy_" + StoreOperationEmitter.BuildFieldSuffix(fieldColumns), sqlBuilder.BuildSelectByFieldSql(ctx, ToColumnList(fieldColumns)));
        }

        var lockErrors = new Dictionary<string, string>(System.StringComparer.Ordinal);
        foreach (var (method, _, predicatePlan, predicateSelectPlan) in valid)
        {
            if (method.Operation == StoreOperation.SelectAllByPredicate && predicatePlan is not null && predicateSelectPlan is null)
            {
                var predSql = sqlBuilder.BuildSelectByPredicateSql(CtxFor(method), predicatePlan.Predicates, method.Distinct);
                if (method.LockMode != 0)
                {
                    var lockError = TryApplyLockClause(ref predSql, sqlBuilder, CtxFor(method), method);
                    if (lockError is not null)
                    { lockErrors[method.MemberName] = lockError; continue; }
                }
                AppendSql("_sqlPredicate_" + method.MemberName, predSql);
            }
            else if (method.Operation == StoreOperation.Exists && predicatePlan is not null)
            {
                AppendSql("_sqlExists_" + method.MemberName, sqlBuilder.BuildExistsSql(CtxFor(method), predicatePlan.Predicates));
            }
        }

        // Per-method set-based mutation consts. UpdateByPredicate carries its SET columns in the
        // resolved field columns; DeleteByPredicate picks the soft UPDATE form on a soft-delete entity
        // unless HardDelete forces the literal DELETE (mirroring DeleteOneByKey's routing).
        var predicateUpdateReturningErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (method, fieldColumns, predicatePlan, _) in valid)
        {
            if (predicatePlan is null)
            {
                continue;
            }

            if (method.Operation == StoreOperation.UpdateByPredicate && method.PredicateUpdateReturn != PredicateUpdateReturn.RowCount)
            {
                // A value return reads only the SET column, through that method's own materializer.
                // A projection returns its own columns, described by the entity's column metadata:
                // projection columns carry no store type, and SQL Server types its OUTPUT table from it.
                var returningCtx = projectionMethods.TryGetValue(method.MemberName, out var returnedProjection)
                    ? new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, ToColumnList(returnedProjection.Columns.AsImmutableArray()
                        .Select(column => entity.Columns.AsImmutableArray().FirstOrDefault(entityColumn =>
                            string.Equals(entityColumn.ColumnName, column.ColumnName, StringComparison.OrdinalIgnoreCase)) ?? column)
                        .ToList()))
                    : ctx;
                if (method.PredicateUpdateReturn == PredicateUpdateReturn.Scalar)
                {
                    returningCtx = new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, ToColumnList(fieldColumns));
                }

                string setClause;
                if (predicatePlan.StampBindings.Count > 0)
                {
                    setClause = sqlBuilder.RenderUpdateSetClause(StampedSetAssignments(sqlBuilder, fieldColumns, predicatePlan));
                }
                else
                {
                    setClause = predicatePlan.SetAssignments.Count > 0
                        ? sqlBuilder.RenderUpdateSetClause(predicatePlan.SetAssignments)
                        : sqlBuilder.RenderUpdateSetClause(ToColumnList(fieldColumns));
                }
                var returningError = TryBuildDegradableConst(source, generatedSql, "_sqlUpdateWhere_" + method.MemberName, needed: true,
                    () => sqlBuilder.BuildUpdateByPredicateReturningSql(ctx, returningCtx, setClause, sqlBuilder.RenderUpdateByPredicateWhere(ctx, predicatePlan.Predicates)));
                if (returningError is not null)
                {
                    predicateUpdateReturningErrors[method.MemberName] = returningError;
                }
            }
            else if (method.Operation == StoreOperation.UpdateByPredicate)
            {
                string updateSql;
                if (predicatePlan.StampBindings.Count > 0)
                {
                    updateSql = sqlBuilder.BuildUpdateByPredicateSql(ctx, StampedSetAssignments(sqlBuilder, fieldColumns, predicatePlan), predicatePlan.Predicates);
                }
                else
                {
                    updateSql = predicatePlan.SetAssignments.Count > 0
                        ? sqlBuilder.BuildUpdateByPredicateSql(ctx, predicatePlan.SetAssignments, predicatePlan.Predicates)
                        : sqlBuilder.BuildUpdateByPredicateSql(ctx, ToColumnList(fieldColumns), predicatePlan.Predicates);
                }

                AppendSql("_sqlUpdateWhere_" + method.MemberName, updateSql);
            }
            else if (method.Operation == StoreOperation.DeleteByPredicate)
            {
                AppendSql("_sqlDeleteWhere_" + method.MemberName, hasSoftDelete && !method.HardDelete
                    ? sqlBuilder.BuildSoftDeleteByPredicateSql(ctx, predicatePlan.Predicates)
                    : sqlBuilder.BuildDeleteByPredicateSql(ctx, predicatePlan.Predicates));
            }
        }

        foreach (var (method, _, aggregatePredicatePlan, _) in valid)
        {
            if (method.Operation == StoreOperation.Aggregate)
            {
                var aggColumn = FindColumn(entity, method.AggregateColumn!)!;
                AppendSql("_sqlAgg_" + method.MemberName, sqlBuilder.BuildAggregateSql(
                    CtxFor(method), method.AggregateFunction!, sqlBuilder.QuoteIdentifier(aggColumn.ColumnName), aggregatePredicatePlan!.Predicates));
            }
            else if (method.Operation == StoreOperation.Count && method.Predicates.Count > 0)
            {
                AppendSql("_sqlCountFor_" + method.MemberName, sqlBuilder.BuildCountByPredicateSql(CtxFor(method), aggregatePredicatePlan!.Predicates));
            }
            else if (method.Operation == StoreOperation.SelectTopByOrder)
            {
                var orderColumn = FindColumn(entity, method.TopByOrderColumn!)!;
                AppendSql("_sqlTop_" + method.MemberName, sqlBuilder.BuildSelectTopByOrderSql(CtxFor(method), sqlBuilder.QuoteIdentifier(orderColumn.ColumnName), method.TopByOrderDescending));
            }
            else if (method.Operation == StoreOperation.GroupCount)
            {
                var groupColumn = FindColumn(entity, method.GroupCountColumn!)!;
                AppendSql("_sqlGroupCount_" + method.MemberName, sqlBuilder.BuildGroupCountSql(CtxFor(method), sqlBuilder.QuoteIdentifier(groupColumn.ColumnName)));
            }
        }

        foreach (var (method, fieldColumns, _, _) in valid)
        {
            if (method.Operation == StoreOperation.FullTextSearch)
            {
                AppendSql("_sqlFts_" + method.MemberName, sqlBuilder.BuildFullTextSearchSql(CtxFor(method), fieldColumns));
            }
        }

        // [InquiryQuery] SQL keeps the developer's text and rewrites only each parameter to the
        // dialect's form. InquiryResultColumnAnalyzer checks its result columns (INQ120).
        foreach (var (method, _, _, _) in valid)
        {
            if (method.Operation == StoreOperation.Query)
            {
                if (queryPlans.TryGetValue(method, out var queryPlan))
                {
                    AppendSql("_sqlQuery_" + method.MemberName, queryPlan.RewrittenSql);
                }
                else
                {
                    var tokens = HandwrittenSql.FindBindTokens(method.QuerySql!, sqlBuilder.HandwrittenSqlSyntax);
                    AppendSql("_sqlQuery_" + method.MemberName, HandwrittenSql.Rewrite(method.QuerySql!, tokens, sqlBuilder.ParameterName));
                }

                // The body names the const through the store type, so a method parameter with the
                // same name cannot replace the SQL.
                baseSelectFields[method.MemberName] = store.FullyQualifiedName + "._sqlQuery_" + method.MemberName;
            }
        }

        // Ordered / paged / keyset selects each get a self-contained per-method const built from the
        // base SELECT plus a uniform ORDER BY and a (dialect-specific) pagination or keyset tail.
        foreach (var (method, fieldColumns, plannedPredicates, selectPlan) in valid)
        {
            if (selectPlan is not null)
            {
                // an ordered/paged projection method builds its plan SQL over the projection's columns,
                // composing the entity's active-row filter (soft-delete suppressed for IncludeDeleted)
                // just like a non-projection select — the projection columns don't carry those
                // indicator/filter columns, so pass them explicitly.
                SqlBuildContext planCtx;
                if (projectionMethods.TryGetValue(method.MemberName, out var projForPlan))
                {
                    planCtx = new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, ToColumnList(projForPlan.Columns),
                        suppressSoftDelete: hasSoftDelete && method.IncludeDeleted,
                        softDeletePredicateColumn: entity.SoftDeleteColumn,
                        globalFilterPredicateColumns: entityGlobalFilters,
                        ignoredGlobalFilterNames: method.IgnoredFilterNames.Count > 0 ? new HashSet<string>(method.IgnoredFilterNames.AsImmutableArray(), StringComparer.Ordinal) : null)
                    {
                        LockMode = method.LockMode,
                    };
                }
                else
                {
                    planCtx = CtxFor(method);
                }

                var planSql = BuildSelectPlanSql(sqlBuilder, planCtx, fieldColumns, selectPlan, method.Distinct, plannedPredicates);
                if (method.LockMode != 0)
                {
                    var lockError = TryApplyLockClause(ref planSql, sqlBuilder, planCtx, method);
                    if (lockError is not null)
                    { lockErrors[method.MemberName] = lockError; continue; }
                }
                AppendSql(selectPlan.SqlFieldName, planSql);

                // Keyset paging emits a second const: the first-page (null-cursor) query has no cursor
                // predicate, so the seek query above can use the plain sargable `key > @cursor` (index seek)
                // instead of a non-sargable (@cursor IS NULL OR …) guard. The emitter picks between them.
                if (selectPlan.Pagination == Pagination.Keyset)
                {
                    AppendSql(selectPlan.SqlFieldName + "_first", BuildKeysetFirstPageSql(sqlBuilder, planCtx, selectPlan, method.Distinct));
                }

                if (method.ReturnsPagedResult)
                {
                    AppendSql("_sqlCount_" + method.MemberName, plannedPredicates is not null
                        ? sqlBuilder.BuildCountByPredicateSql(planCtx, plannedPredicates.Predicates)
                        : sqlBuilder.BuildCountByFieldSql(planCtx, ToColumnList(fieldColumns)));
                }
            }
        }

        // emit a per-method base SELECT const for each non-plan select that needs one: IncludeDeleted
        // on a soft-delete entity (unfiltered), Distinct (SELECT DISTINCT), LockMode, a named-filter
        // bypass, or any combination. The ignore-filter term MUST be in this gate — a method whose
        // only customization is [InquiryIgnoreFilter] would otherwise fall back to the shared const
        // and silently keep the filter it claims to bypass.
        foreach (var (method, fieldColumns, _, selectPlan) in valid)
        {
            // A select-one-by-field always gets its own const: it has no shared form to fall back to.
            var needsPerMethodSql = (hasSoftDelete && method.IncludeDeleted) || method.Distinct || method.LockMode != 0
                || method.IgnoredFilterNames.Count > 0 || method.ExcludedColumnNames.Count > 0
                || method.Operation == StoreOperation.SelectOneByField;
            // A projection method runs its _sqlProj_ const, built below, so an entity const here is never used.
            if (!needsPerMethodSql || selectPlan is not null || projectionMethods.ContainsKey(method.MemberName))
            {
                continue;
            }

            var methodCtx = CtxFor(method);

            switch (method.Operation)
            {
                case StoreOperation.SelectAll:
                case StoreOperation.SelectAllEager:
                    {
                        var field = "_sqlSelectAll_" + method.MemberName;
                        var sql = sqlBuilder.BuildSelectAllSql(methodCtx, method.Distinct);
                        if (method.LockMode != 0)
                        {
                            var lockError = TryApplyLockClause(ref sql, sqlBuilder, methodCtx, method);
                            if (lockError is not null)
                            { lockErrors[method.MemberName] = lockError; break; }
                        }
                        AppendSql(field, sql);
                        baseSelectFields[method.MemberName] = field;
                        break;
                    }

                case StoreOperation.SelectOneByKey:
                case StoreOperation.SelectOneByKeyEager:
                    {
                        var field = "_sqlSelectByKey_" + method.MemberName;
                        var sql = sqlBuilder.BuildSelectByKeySql(methodCtx);
                        if (method.LockMode != 0)
                        {
                            var lockError = TryApplyLockClause(ref sql, sqlBuilder, methodCtx, method);
                            if (lockError is not null)
                            { lockErrors[method.MemberName] = lockError; break; }
                        }
                        AppendSql(field, sql);
                        baseSelectFields[method.MemberName] = field;
                        break;
                    }

                case StoreOperation.SelectAllByField when fieldColumns.Count > 0:
                    {
                        var field = "_sqlSelectBy_" + StoreOperationEmitter.BuildFieldSuffix(fieldColumns) + "_" + method.MemberName;
                        var sql = sqlBuilder.BuildSelectByFieldSql(methodCtx, ToColumnList(fieldColumns), method.Distinct);
                        if (method.LockMode != 0)
                        {
                            var lockError = TryApplyLockClause(ref sql, sqlBuilder, methodCtx, method);
                            if (lockError is not null)
                            { lockErrors[method.MemberName] = lockError; break; }
                        }
                        AppendSql(field, sql);
                        baseSelectFields[method.MemberName] = field;
                        break;
                    }

                case StoreOperation.SelectOneByField:
                    {
                        // The member name alone is unique; a field-name prefix could make two names collide.
                        var field = "_sqlSelectOneBy_" + method.MemberName;
                        var lockError = TryBuildSelectOneByFieldSql(out var sql, sqlBuilder, methodCtx, method, fieldColumns);
                        if (lockError is not null)
                        { lockErrors[method.MemberName] = lockError; break; }
                        AppendSql(field, sql);
                        baseSelectFields[method.MemberName] = field;
                        break;
                    }

                // Count shares one _sqlCount const; a named-filter bypass is the only per-method shape
                // it supports, so the per-method const exists exactly when the emitter picks the
                // per-method name (StoreOperationEmitter's Count case keys off IgnoredFilterNames too).
                // "_sqlCountFor_" rather than "_sqlCount_": the ReturnsPagedResult plan path already
                // emits _sqlCount_<name>, and a paged overload sharing this method's name would
                // otherwise collide into a CS0102 duplicate const in the generated store.
                case StoreOperation.Count when method.IgnoredFilterNames.Count > 0 && method.Predicates.Count == 0:
                    AppendSql("_sqlCountFor_" + method.MemberName, sqlBuilder.BuildCountSql(methodCtx));
                    break;
            }
        }

        // Relation SELECT consts (_sql_<PropertyName>) are consumed only by the eager loaders
        // (EmitSelectAllEager / EmitSelectOneByKeyEager). Emit them only when a valid eager method
        // survives. This avoids dead consts and, crucially, avoids running the relation-const
        // emission for a malformed relation (e.g. a typo'd collection foreign key) on a store with
        // no eager method, which would otherwise null-forgive FindColumn(...) into an NRE. A bad
        // relation that IS eager-loaded is reported as INQ040/INQ041 by TryValidateForEmit, which
        // drops the eager method — so no valid eager method remains and this block is skipped.
        var hasEagerMethod = valid.Any(static m =>
            m.Method.Operation is StoreOperation.SelectAllEager or StoreOperation.SelectOneByKeyEager);
        var hasIncludeDeletedSelectAllEager = hasSoftDelete && valid.Any(static m =>
            m.Method.Operation == StoreOperation.SelectAllEager && m.Method.IncludeDeleted);
        var hasIncludeDeletedSelectOneByKeyEager = hasSoftDelete && valid.Any(static m =>
            m.Method.Operation == StoreOperation.SelectOneByKeyEager && m.Method.IncludeDeleted);
        if (relationChildEntities.Count > 0 && hasEagerMethod)
        {
            // Only relations that a valid eager method loads get consts. A relation that no method
            // selects with [InquiryInclude] may be malformed, because its method-level checks never ran.
            var loadedRelations = new HashSet<string>(valid
                .Where(static m => m.Method.Operation is StoreOperation.SelectAllEager or StoreOperation.SelectOneByKeyEager)
                .SelectMany(m => WithLoadedRelations(entity, m.Method).Relations.AsImmutableArray())
                .Select(static relation => relation.PropertyName), StringComparer.Ordinal);
            var emittedRelations = new HashSet<string>();
            foreach (var relation in entity.Relations)
            {
                if (!loadedRelations.Contains(relation.PropertyName))
                {
                    continue;
                }

                if (!relationChildEntities.TryGetValue(relation.PropertyName, out var childEntity))
                {
                    continue;
                }

                // Dedup by relation property name, not child entity type. A parent with two
                // navigations to the same child (CreatedBy / UpdatedBy → User) needs distinct
                // _sql_<PropertyName> consts: each generated eager loader references its own
                // relation's const by property name (line 877-878). Deduping by child type
                // would skip the second relation's consts and leave a dangling reference.
                if (!emittedRelations.Add(relation.PropertyName))
                {
                    continue;
                }

                var childCtx = new SqlBuildContext(sqlBuilder, childEntity.Schema, childEntity.TableName, ToColumnList(childEntity.Columns));

                if (relation.IsManyToMany)
                {
                    // M:N consts: the single-parent JOIN through the junction, plus the two filtered batch
                    // selects the all-eager loader assembles in memory.
                    var junctionEntity = relationJunctionEntities[relation.PropertyName];
                    var junctionParentFk = FindRelationColumn(junctionEntity, relation.JunctionParentForeignKeyProperty!)!;
                    var junctionParentFkColumn = junctionParentFk.ColumnName;
                    var junctionCtx = new SqlBuildContext(sqlBuilder, junctionEntity.Schema, junctionEntity.TableName, ToColumnList(junctionEntity.Columns));

                    // The child side of the association is a column list: one junction foreign key per
                    // child key column, paired by position (validation enforces the arity, so the two
                    // lengths always agree here). Single-element for the common single-column key.
                    var junctionChildFks = new ColumnData[relation.JunctionChildForeignKeyProperties.Count];
                    var junctionChildFkColumns = new string[junctionChildFks.Length];
                    for (var i = 0; i < junctionChildFks.Length; i++)
                    {
                        junctionChildFks[i] = FindRelationColumn(junctionEntity, relation.JunctionChildForeignKeyProperties[i])!;
                        junctionChildFkColumns[i] = junctionChildFks[i].ColumnName;
                    }

                    var childKeyColumns = new string[childEntity.Keys.Count];
                    for (var i = 0; i < childKeyColumns.Length; i++)
                    {
                        childKeyColumns[i] = childEntity.Keys[i].ColumnName;
                    }

                    // The batch junction read only groups child keys under parent keys, so it needs exactly
                    // the two foreign keys. Narrowing the projection is what lets the grid loader read those
                    // two values straight off the reader instead of materializing a junction row. The
                    // non-grid fallback still materializes one — its materializer reads every entity column
                    // by ordinal — so it keeps the full select list. Only this builder reads SelectColumns
                    // off the junction context; the other two take it for its table name and active-row
                    // predicate, which the narrowed context reproduces exactly.
                    var junctionSelectCtx = sqlBuilder.SupportsMultiResultBatch
                        ? JunctionKeyProjectionContext(sqlBuilder, junctionEntity, junctionParentFk, junctionChildFks)
                        : junctionCtx;

                    var projectParentKey = sqlBuilder.ProjectRelationKey(entity.Keys[0], junctionParentFk);
                    var projectChildKey = false;
                    for (var i = 0; i < childEntity.Keys.Count; i++)
                    {
                        if (sqlBuilder.ProjectRelationKey(childEntity.Keys[i], junctionChildFks[i]))
                        {
                            projectChildKey = true;
                            break;
                        }
                    }

                    var useParentCollation = sqlBuilder.UseParentCollationForByKeyCollection && projectParentKey;
                    var useChildCollation = sqlBuilder.UseParentCollationForByKeyCollection && projectChildKey;

                    AppendSql("_sql_" + relation.PropertyName, sqlBuilder.BuildManyToManySelectByParentSql(
                        childCtx, ToColumnList(childEntity.Columns), junctionCtx,
                        junctionChildFkColumns, childKeyColumns, junctionParentFkColumn, entity.Keys[0].PropertyName,
                        ctx, entity.Keys[0].ColumnName, useParentCollation, useChildCollation));
                    AppendSql("_sql_" + relation.PropertyName + "_All",
                        sqlBuilder.BuildManyToManySelectAllFilteredSql(
                            childCtx, junctionCtx, ctx, childKeyColumns,
                            junctionChildFkColumns, junctionParentFkColumn, entity.Keys[0].ColumnName,
                            useParentCollation, useChildCollation));
                    AppendSql("_sql_" + relation.PropertyName + "_Junction",
                        sqlBuilder.BuildManyToManyJunctionAllFilteredSql(
                            junctionSelectCtx, ctx, childCtx, junctionParentFkColumn, entity.Keys[0].ColumnName,
                            junctionChildFkColumns, childKeyColumns, projectParentKey, projectChildKey));
                    if (hasIncludeDeletedSelectAllEager)
                    {
                        AppendSql("_sql_" + relation.PropertyName + "_All_IncludeDeleted",
                            sqlBuilder.BuildManyToManySelectAllFilteredSql(
                                childCtx, junctionCtx, ctxIncludeDeleted, childKeyColumns,
                                junctionChildFkColumns, junctionParentFkColumn, entity.Keys[0].ColumnName,
                                useParentCollation, useChildCollation));
                        AppendSql("_sql_" + relation.PropertyName + "_Junction_IncludeDeleted",
                            sqlBuilder.BuildManyToManyJunctionAllFilteredSql(
                                junctionSelectCtx, ctxIncludeDeleted, childCtx, junctionParentFkColumn,
                                entity.Keys[0].ColumnName, junctionChildFkColumns, childKeyColumns,
                                projectParentKey, projectChildKey));
                    }
                    continue;
                }

                var filterColumn = relation.IsCollection
                    ? FindRelationColumn(childEntity, relation.ForeignKeyProperty)!
                    : childEntity.Keys[0];

                var parentKeyColumn = relation.IsCollection
                    ? entity.Keys[0]
                    : FindRelationColumn(entity, relation.ForeignKeyProperty)!;

                AppendSql("_sql_" + relation.PropertyName, relation.IsCollection
                    ? sqlBuilder.BuildSelectAllFilteredSql(childCtx, filterColumn, ctx, parentKeyColumn, collection: true, byKey: true)
                    : sqlBuilder.BuildSelectByFieldSql(childCtx, new List<IColumn> { filterColumn }));
                AppendSql("_sql_" + relation.PropertyName + "_All",
                    sqlBuilder.BuildSelectAllFilteredSql(childCtx, filterColumn, ctx, parentKeyColumn, relation.IsCollection));
                if (!relation.IsCollection && !relation.IsManyToMany)
                {
                    AppendSql("_sql_" + relation.PropertyName + "_ByKey",
                        sqlBuilder.BuildSelectByKeySubquerySql(childCtx, filterColumn.ColumnName, ctx, parentKeyColumn.ColumnName));
                    if (hasIncludeDeletedSelectOneByKeyEager)
                    {
                        // The subquery reads the foreign key from the parent row. With IncludeDeleted the
                        // parent may be soft-deleted, so the subquery must not filter it out.
                        AppendSql("_sql_" + relation.PropertyName + "_ByKey_IncludeDeleted",
                            sqlBuilder.BuildSelectByKeySubquerySql(childCtx, filterColumn.ColumnName, ctxIncludeDeleted, parentKeyColumn.ColumnName));
                    }
                }
                if (hasIncludeDeletedSelectAllEager)
                {
                    AppendSql("_sql_" + relation.PropertyName + "_All_IncludeDeleted",
                        sqlBuilder.BuildSelectAllFilteredSql(
                            childCtx, filterColumn, ctxIncludeDeleted, parentKeyColumn, relation.IsCollection));
                }
            }
        }

        // one SELECT-over-projection-columns const per non-plan projection-returning method
        // (SelectAll → SELECT all projection cols; SelectAllByField → … WHERE field = @x). Ordered/paged
        // projection methods get their const from the plan loop above (also over the projection ctx).
        // On a soft-delete entity the projection AND-composes the active-row filter (suppressed for
        // IncludeDeleted): the projection columns don't carry the indicator, so the entity's soft-delete
        // column is passed in for predicate computation only — it never joins the projection SELECT list.
        foreach (var (method, fieldColumns, _, selectPlan) in valid)
        {
            // A set-based update returns its projection through _sqlUpdateWhere_, built above.
            if (selectPlan is not null || method.Operation == StoreOperation.UpdateByPredicate ||
                !projectionMethods.TryGetValue(method.MemberName, out var proj))
            {
                continue;
            }

            var projCtx = new SqlBuildContext(sqlBuilder, entity.Schema, entity.TableName, ToColumnList(proj.Columns),
                suppressSoftDelete: hasSoftDelete && method.IncludeDeleted,
                softDeletePredicateColumn: entity.SoftDeleteColumn,
                globalFilterPredicateColumns: entityGlobalFilters,
                ignoredGlobalFilterNames: method.IgnoredFilterNames.Count > 0 ? new HashSet<string>(method.IgnoredFilterNames.AsImmutableArray(), StringComparer.Ordinal) : null)
            {
                LockMode = method.LockMode,
            };
            if (method.Operation == StoreOperation.SelectOneByField)
            {
                var oneError = TryBuildSelectOneByFieldSql(out var oneSql, sqlBuilder, projCtx, method, fieldColumns);
                if (oneError is not null)
                { lockErrors[method.MemberName] = oneError; continue; }
                AppendSql("_sqlProj_" + method.MemberName, oneSql);
                continue;
            }

            var projSql = method.Operation == StoreOperation.SelectAllByField
                ? sqlBuilder.BuildSelectByFieldSql(projCtx, ToColumnList(fieldColumns), method.Distinct)
                : sqlBuilder.BuildSelectAllSql(projCtx, method.Distinct);
            if (method.LockMode != 0)
            {
                var lockError = TryApplyLockClause(ref projSql, sqlBuilder, projCtx, method);
                if (lockError is not null)
                { lockErrors[method.MemberName] = lockError; continue; }
            }
            AppendSql("_sqlProj_" + method.MemberName, projSql);
        }

        // __BindGlobalFilters* helper bodies for runtime-parameterized filters: one per distinct
        // helper NAME the emitters reference (the full-set helper plus one per bypass method with a
        // reduced set). Name selection and the active set both come from StoreOperationEmitter so the
        // helper that is emitted and the helper that is called can never disagree.
        var emittedFilterBinders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (method, _, _, _) in valid)
        {
            var binderName = StoreOperationEmitter.GlobalFilterBinderName(entity, method);
            if (binderName is null || !emittedFilterBinders.Add(binderName))
            {
                continue;
            }

            StoreOperationEmitter.AppendGlobalFilterBinderHelper(
                source, sqlBuilder, binderName, StoreOperationEmitter.ActiveParameterizedFilters(entity, method));
        }

        // The write-site helper (EnforceOnWrites filters). Its set is entity-global, so one body serves
        // every write in the store; emitted only when a method that composes the write predicate exists,
        // so a read-only store never carries a dead helper.
        foreach (var (method, _, _, _) in valid)
        {
            if (!StoreOperationEmitter.ComposesWriteEnforcedFilters(method, entity))
            {
                continue;
            }

            var writeBinderName = StoreOperationEmitter.GlobalFilterBinderName(entity, method, StoreOperationEmitter.GlobalFilterSite.Write);
            if (writeBinderName is null || !emittedFilterBinders.Add(writeBinderName))
            {
                break;
            }

            StoreOperationEmitter.AppendGlobalFilterBinderHelper(
                source, sqlBuilder, writeBinderName,
                StoreOperationEmitter.ActiveParameterizedFilters(entity, method, StoreOperationEmitter.GlobalFilterSite.Write),
                StoreOperationEmitter.GlobalFilterSite.Write);
            break;
        }

        source.AppendLine();
        source.AppendLine($"    public {store.Name}(global::Inquiry.IInquiry inquiry)");
        source.AppendLine("        : base(inquiry)");
        source.AppendLine("    {");
        source.AppendLine("    }");

        var documentedMethods = new Dictionary<StoreMethodData, StoreMethodData>();
        foreach (var (method, fieldColumns, predicatePlan, selectPlan) in valid)
        {
            source.AppendLine();

            // Graceful degradation: if this method's RETURNING operation could not be emitted for the
            // active dialect, report INQ039 and emit a throwing stub instead of an un-compilable body.
            var unsupportedReason = method.Operation switch
            {
                StoreOperation.Upsert when method.UpsertMatchOn.Count > 0 =>
                    matchOnUpsertErrors.TryGetValue(method, out var matchOnError) ? matchOnError : null,
                StoreOperation.Insert when method.ReturnsEntity => insertReturningError,
                StoreOperation.Update when method.ReturnsEntity => updateReturningError,
                // Returning upsert uses _sqlUpsertReturning, or _sqlInsertReturning on the null-key path.
                StoreOperation.Upsert when method.ReturnsEntity => upsertReturningError ??
                    (nullableDatabaseSuppliedKeyUpsert ? insertReturningError : null),
                StoreOperation.DeleteOneByKey when method.ReturnsEntity && hasSoftDelete && !method.HardDelete => softDeleteReturningError,
                StoreOperation.DeleteOneByKey when method.ReturnsEntity => deleteReturningError,
                // Non-returning upsert uses _sqlUpsert (throws for a generated-key MERGE on Oracle).
                StoreOperation.Upsert => upsertError,
                _ => null,
            };
            if (unsupportedReason is null && lockErrors.TryGetValue(method.MemberName, out var lockError))
            {
                unsupportedReason = lockError;
            }
            if (unsupportedReason is null && method.Operation == StoreOperation.UpdateByPredicate &&
                predicateUpdateReturningErrors.TryGetValue(method.MemberName, out var returningError))
            {
                unsupportedReason = returningError;
            }
            // The provider diagnostic was already reported at the precise invalid facet above. The method
            // gets no member: only INQ039 may produce a stub.
            if (collectionErrors.ContainsKey(method))
            {
                continue;
            }
            if (unsupportedReason is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InquiryDiagnosticDescriptors.DialectOperationNotSupported,
                    method.Location?.ToLocation(),
                    method.Name, sqlBuilder.DialectName, unsupportedReason));
                if (emitUnsupportedOperationStubs)
                {
                    documentedMethods[method] = method with { UnsupportedReason = unsupportedReason };
                    StoreOperationEmitter.EmitUnsupportedStub(source, method, unsupportedReason);
                }
                continue;
            }

            StoreOperationEmitter.AppendScalarInListFields(source, method, predicatePlan);
            if (queryPlans.TryGetValue(method, out var queryPlanForFields))
            {
                StoreOperationEmitter.AppendQueryScalarInListFields(source, method, queryPlanForFields);
            }

            if (method.ProcedureReturn == ProcedureReturnKind.TaskOfMultipleResultSets)
            {
                var missingType = method.ProcedureResultSetTypeFqns.AsImmutableArray().FirstOrDefault(fqn => !entities.ContainsKey(fqn));
                if (missingType is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InquiryDiagnosticDescriptors.StoredProcedureScalarOutputInvalid,
                        method.Location?.ToLocation(),
                        method.Name,
                        $"result-set type '{StripGlobalPrefix(missingType)}' is not a mapped [InquiryTable] entity."));
                    continue;
                }
            }

            if (projectionMethods.TryGetValue(method.MemberName, out var projection))
            {
                var documentedMethod = method with
                {
                    HasConcurrencyToken = entity.ConcurrencyToken is not null,
                    GeneratedCommands = BuildGeneratedCommandDocumentation(
                        method, fieldColumns, selectPlan, entity, sqlBuilder, generatedSql,
                        selectPlan is null ? "_sqlProj_" + method.MemberName : null),
                };
                documentedMethods[method] = documentedMethod;
                // Project: select the projection's columns and materialize the projection type.
                StoreOperationEmitter.Emit(source, documentedMethod, fieldColumns, predicatePlan, selectPlan, entity, relationChildEntities, relationJunctionEntities,
                    sqlBuilder, "_sqlProj_" + method.MemberName, projection.FullyQualifiedName, projection.StructMaterializerFullName, entities: entities, storeName: store.Name,
                    procedureTvpBindings: sprocTvpResolutions.TryGetValue(method, out var tvpBindings) ? tvpBindings : null);
            }
            else
            {
                baseSelectFields.TryGetValue(method.MemberName, out var baseSelectField);
                // An Exclude select reads a column subset, so the entity's full-row materializer would
                // read past the SELECT list. A per-method struct reads only the selected columns.
                string? subsetMaterializer = null;
                if (method.ExcludedColumnNames.Count > 0)
                {
                    subsetMaterializer = "__InquiryReadMaterializer_" + method.MemberName;
                    source.AppendLine($"    private readonly struct {subsetMaterializer} : global::Inquiry.Materialization.IInquiryEntityMaterializer<{entity.FullyQualifiedName}>");
                    source.AppendLine("    {");
                    source.AppendLine($"        public {entity.FullyQualifiedName} Materialize(global::System.Data.Common.DbDataReader reader)");
                    source.AppendLine("        {");
                    MaterializerEmitter.EmitMaterializeBody(source, ReadColumns(method), entity.FullyQualifiedName, sqlBuilder, indent: "            ");
                    source.AppendLine("        }");
                    source.AppendLine("    }");
                    source.AppendLine();
                }

                // A set-based update that returns its value reads only the SET column. A box holds the
                // value, because an entity with only that column set cannot satisfy required members.
                string? valueBox = null;
                if (method.Operation == StoreOperation.UpdateByPredicate && method.PredicateUpdateReturn == PredicateUpdateReturn.Scalar)
                {
                    var valueColumn = fieldColumns[0];
                    var valueType = valueColumn.Type.IsNullable ? valueColumn.Type.NonNullableDisplayName + "?" : valueColumn.Type.DisplayName;
                    valueBox = $"global::System.Runtime.CompilerServices.StrongBox<{valueType}>";
                    subsetMaterializer = "__InquiryReadMaterializer_" + method.MemberName;
                    source.AppendLine($"    private readonly struct {subsetMaterializer} : global::Inquiry.Materialization.IInquiryEntityMaterializer<{valueBox}>");
                    source.AppendLine("    {");
                    source.AppendLine($"        public {valueBox} Materialize(global::System.Data.Common.DbDataReader reader)");
                    source.AppendLine($"            => new({MaterializerEmitter.ReadExpression(valueColumn.Type, 0, sqlBuilder, valueColumn.EnumAsString, valueColumn.Converter, dateTimeKind: valueColumn.DateTimeKind)});");
                    source.AppendLine("    }");
                    source.AppendLine();
                }

                var documentedMethod = method with
                {
                    HasConcurrencyToken = entity.ConcurrencyToken is not null,
                    GeneratedCommands = BuildGeneratedCommandDocumentation(
                        method, fieldColumns, selectPlan, WithLoadedRelations(entity, method), sqlBuilder, generatedSql, baseSelectField),
                };
                documentedMethods[method] = documentedMethod;
                StoreOperationEmitter.Emit(source, documentedMethod, fieldColumns, predicatePlan, selectPlan, WithLoadedRelations(entity, method), relationChildEntities, relationJunctionEntities,
                    sqlBuilder, baseSelectField, resultTypeOverride: valueBox, structMatOverride: subsetMaterializer, entities: entities, storeName: store.Name,
                    procedureTvpBindings: sprocTvpResolutions.TryGetValue(method, out var tvpBindings2) ? tvpBindings2 : null,
                    queryPlan: queryPlans.TryGetValue(method, out var resolvedQueryPlan) ? resolvedQueryPlan : null);
            }
        }

        source.AppendLine("}");

        string? interfaceFullyQualifiedName = null;
        if (store.GenerateInterface)
        {
            interfaceFullyQualifiedName = store.Namespace is null
                ? $"global::I{store.Name}"
                : $"global::{store.Namespace}.I{store.Name}";
            // Only methods with a generated body or INQ039 stub belong to the interface. A skipped method
            // would add an interface member the store does not implement.
            EmitStoreInterface(source, store, valid.Where(m => documentedMethods.ContainsKey(m.Method)).Select(m => documentedMethods[m.Method]));
        }

        GeneratorHelpers.AppendNamespaceEnd(source, store.Namespace);

        context.AddSource(store.HintName, SourceText.From(source.ToString(), Encoding.UTF8));
        return new StoreEmissionResult(
            new StoreRegistration(store.FullyQualifiedName, interfaceFullyQualifiedName),
            collectionResolutions
                .Where(static resolution => resolution.Artifact is not null)
                .Select(static resolution => resolution.Artifact!)
                .ToImmutableArray());
    }

    /// <summary>
    /// Emits only the store constructor, plus an empty generated interface when one is requested. Used
    /// when no method can be generated: an invalid entity, every method rejected, or an unsupported
    /// concurrency-token shape. Each rejected <c>partial</c> declaration then reports CS8795, and the
    /// missing constructor does not add CS7036.
    /// </summary>
    private static StoreEmissionResult EmitConstructorOnlyStore(EmissionCollector context, StoreData store)
    {
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated />");
        source.AppendLine("#nullable enable");
        GeneratorHelpers.AppendNamespaceStart(source, store.Namespace);
        source.AppendLine(store.GenerateInterface ? $"partial class {store.Name} : I{store.Name}" : $"partial class {store.Name}");
        source.AppendLine("{");
        source.AppendLine($"    public {store.Name}(global::Inquiry.IInquiry inquiry)");
        source.AppendLine("        : base(inquiry)");
        source.AppendLine("    {");
        source.AppendLine("    }");
        source.AppendLine("}");
        string? interfaceName = null;
        if (store.GenerateInterface)
        {
            interfaceName = store.Namespace is null ? $"global::I{store.Name}" : $"global::{store.Namespace}.I{store.Name}";
            EmitStoreInterface(source, store, Enumerable.Empty<StoreMethodData>());
        }
        GeneratorHelpers.AppendNamespaceEnd(source, store.Namespace);
        context.AddSource(store.HintName, SourceText.From(source.ToString(), Encoding.UTF8));
        return new StoreEmissionResult(new StoreRegistration(store.FullyQualifiedName, interfaceName), ImmutableArray<CollectionParameterArtifact>.Empty);
    }

    /// <summary>
    /// Emits the <c>public partial interface I{StoreName}</c> for an <c>[InquiryGenerateInterface]</c>
    /// store, mirroring the signature of every generator-implemented store method. Unlike the
    /// implementation half (where repeating a default fires CS1066), the interface carries each
    /// parameter's default value so optional arguments survive calls through the interface.
    /// </summary>
    private static void EmitStoreInterface(StringBuilder source, StoreData store, IEnumerable<StoreMethodData> methods)
    {
        source.AppendLine();
        source.AppendLine("/// <summary>");
        source.AppendLine($"/// Generated interface for <see cref=\"{store.Name}\"/>. Registered in DI as a scoped");
        source.AppendLine($"/// forward to the concrete store, so services can depend on (and mock) the interface.");
        source.AppendLine("/// </summary>");
        source.AppendLine($"public partial interface I{store.Name}");
        source.AppendLine("{");

        var first = true;
        foreach (var method in methods)
        {
            if (!first)
            {
                source.AppendLine();
            }
            first = false;

            StoreOperationEmitter.AppendDocumentation(source, method);
            source.AppendLine($"    {method.ReturnTypeDisplay} {method.Name}({StoreOperationEmitter.GetInterfaceParameterDeclaration(method.Parameters)});");
        }

        source.AppendLine("}");
    }

    /// <summary>True for store operations that write — everything an [InquiryView] entity forbids.</summary>
    private static EquatableArray<GeneratedCommandDocumentation> BuildGeneratedCommandDocumentation(
        StoreMethodData method,
        IReadOnlyList<ColumnData> fieldColumns,
        ResolvedSelectPlan? selectPlan,
        EntityData entity,
        SqlBuilder sqlBuilder,
        Dictionary<string, string> generatedSql,
        string? baseSelectField)
    {
        var commands = ImmutableArray.CreateBuilder<GeneratedCommandDocumentation>();

        void Add(string label, string fieldName)
        {
            if (generatedSql.TryGetValue(fieldName, out var sql) &&
                !commands.Any(command => command.CommandText == sql && command.Label == label))
            {
                commands.Add(new GeneratedCommandDocumentation(label, sql));
            }
        }

        void AddSelect(string label = "query")
        {
            if (selectPlan is not null)
            {
                Add(label, selectPlan.SqlFieldName);
                if (selectPlan.Pagination == Pagination.Keyset)
                {
                    Add("first-page query", selectPlan.SqlFieldName + "_first");
                }
                if (method.ReturnsPagedResult)
                {
                    Add("count query", "_sqlCount_" + method.MemberName);
                }
                return;
            }

            var defaultField = method.Operation == StoreOperation.SelectAllByField
                ? "_sqlSelectBy_" + StoreOperationEmitter.BuildFieldSuffix(fieldColumns)
                : "_sqlSelectAll";
            Add(label, baseSelectField ?? defaultField);
        }

        switch (method.Operation)
        {
            case StoreOperation.SelectAll:
            case StoreOperation.SelectAllByField:
                AddSelect();
                break;
            case StoreOperation.SelectAllEager:
                AddSelect("parent query");
                foreach (var relation in entity.Relations.AsImmutableArray())
                {
                    var suffix = method.IncludeDeleted ? "_All_IncludeDeleted" : "_All";
                    Add($"{relation.PropertyName} query", "_sql_" + relation.PropertyName + suffix);
                    if (relation.IsManyToMany)
                    {
                        var junctionSuffix = method.IncludeDeleted ? "_Junction_IncludeDeleted" : "_Junction";
                        Add($"{relation.PropertyName} junction query", "_sql_" + relation.PropertyName + junctionSuffix);
                    }
                }
                break;
            case StoreOperation.SelectOneByKey:
                Add("query", baseSelectField ?? "_sqlSelectByKey");
                break;
            case StoreOperation.SelectOneByField when baseSelectField is not null:
                Add("query", baseSelectField);
                break;
            case StoreOperation.SelectOneByKeyEager:
                Add("parent query", baseSelectField ?? "_sqlSelectByKey");
                foreach (var relationName in entity.Relations.AsImmutableArray().Select(static relation => relation.PropertyName))
                {
                    Add($"{relationName} query", "_sql_" + relationName);
                }
                break;
            case StoreOperation.SelectAllByPredicate:
                Add("query", "_sqlPredicate_" + method.MemberName);
                break;
            case StoreOperation.KeysetPage:
                AddSelect();
                break;
            case StoreOperation.Count:
                Add("query", method.IgnoredFilterNames.Count > 0 || method.Predicates.Count > 0 ? "_sqlCountFor_" + method.MemberName : "_sqlCount");
                break;
            case StoreOperation.Exists:
                Add("query", "_sqlExists_" + method.MemberName);
                break;
            case StoreOperation.Aggregate:
                Add("query", "_sqlAgg_" + method.MemberName);
                break;
            case StoreOperation.SelectTopByOrder:
                Add("query", "_sqlTop_" + method.MemberName);
                break;
            case StoreOperation.GroupCount:
                Add("query", "_sqlGroupCount_" + method.MemberName);
                break;
            case StoreOperation.FullTextSearch:
                Add("query", "_sqlFts_" + method.MemberName);
                break;
            case StoreOperation.Query:
                Add("command", "_sqlQuery_" + method.MemberName);
                break;
            case StoreOperation.Insert:
                Add("command", method.ReturnsEntity ? "_sqlInsertReturning" : "_sqlInsert");
                break;
            case StoreOperation.Update:
                Add("command", method.ReturnsEntity ? "_sqlUpdateReturning" : "_sqlUpdate");
                break;
            case StoreOperation.Upsert when method.UpsertMatchOn.Count > 0:
                Add("command", StoreOperationEmitter.MatchOnUpsertField(method));
                break;
            case StoreOperation.Upsert:
                Add("command", method.ReturnsEntity ? "_sqlUpsertReturning" : "_sqlUpsert");
                if (entity.Keys[0].Type.IsNullable && (entity.Keys[0].IsGenerated || entity.Keys[0].UseDatabaseDefault))
                {
                    Add("null-key insert command", method.ReturnsEntity ? "_sqlInsertReturning" : "_sqlInsert");
                }
                break;
            case StoreOperation.DeleteOneByKey:
                if (method.ReturnsEntity)
                {
                    Add("command", entity.SoftDeleteColumn is not null && !method.HardDelete
                        ? "_sqlSoftDeleteReturning"
                        : "_sqlDeleteReturning");
                }
                else
                {
                    Add("command", method.HardDelete && entity.SoftDeleteColumn is not null
                        ? "_sqlHardDeleteByKey"
                        : "_sqlDeleteByKey");
                }
                break;
            case StoreOperation.RestoreOneByKey:
                Add("command", "_sqlRestoreByKey");
                break;
            case StoreOperation.UpdateByPredicate:
                Add("command", "_sqlUpdateWhere_" + method.MemberName);
                break;
            case StoreOperation.DeleteByPredicate:
                Add("command", "_sqlDeleteWhere_" + method.MemberName);
                break;
            case StoreOperation.InsertAll:
            case StoreOperation.BulkInsert when !sqlBuilder.SupportsBulkCopy:
                Add(sqlBuilder.BatchInsertStrategy == BatchInsertStrategy.Adaptive
                    ? "single-row fallback command"
                    : "single-row command", "_sqlInsert");
                if (!sqlBuilder.UsesArrayBindingForBatchMutations &&
                    sqlBuilder.BatchInsertStrategy != BatchInsertStrategy.Row)
                {
                    Add("batch command prefix", "_sqlInsertAllPrefix");
                    Add("batch row prefix", "_sqlInsertAllRowOpen");
                }
                break;
            case StoreOperation.UpdateAll:
                Add("single-row command", "_sqlUpdate");
                break;
            case StoreOperation.DeleteAll:
                Add("command", "_sqlDeleteAll_" + method.MemberName);
                break;
            case StoreOperation.StoredProcedure:
                {
                    var returnsRows = method.ProcedureReturn is ProcedureReturnKind.AsyncEnumerableOfEntity
                        or ProcedureReturnKind.TaskOfEntity or ProcedureReturnKind.TaskOfEntityList or ProcedureReturnKind.TaskOfMultipleResultSets;
                    var resultSetCount = method.ProcedureReturn == ProcedureReturnKind.TaskOfMultipleResultSets
                        ? method.ProcedureResultSetTypeFqns.Count
                        : 1;
                    var procedureParameters = method.Parameters.AsImmutableArray()
                        .Take(method.Parameters.Count - 1)
                        .Select(static parameter => parameter.Name)
                        .ToList();
                    var commandText = returnsRows
                        ? sqlBuilder.BuildProcedureReaderCall(method.ProcedureName!, procedureParameters, resultSetCount)
                        : null;
                    commands.Add(new GeneratedCommandDocumentation("database command", commandText ?? method.ProcedureName!));
                    break;
                }
        }

        return new EquatableArray<GeneratedCommandDocumentation>(commands.ToImmutable());
    }

    /// <summary>Returns the INQ114 reason when the dialect cannot run this procedure declaration, or null.</summary>
    private static string? GetUnsupportedProcedureReason(StoreMethodData method, SqlBuilder sqlBuilder)
    {
        if (!sqlBuilder.SupportsStoredProcedures)
        {
            return "Inquiry generates [InquiryStoredProcedure] methods only for SQL Server and Oracle. Remove the method, replace it with a supported query, or compile the store for a supported dialect.";
        }

        if (method.ProcedureReturn != ProcedureReturnKind.TaskOfOutputScalar)
        {
            return null;
        }

        if (method.ProcedureReturnsValue)
        {
            return sqlBuilder.SupportsProcedureReturnValue
                ? null
                : $"{sqlBuilder.DialectName} procedures have no RETURN status. Declare an OUT parameter in the procedure and set OutputParameter to its name instead of ReturnsValue = true.";
        }

        var inOut = method.ProcedureInOutParameterName is { } inOutName
            ? method.Parameters.AsImmutableArray().First(p => p.Name == inOutName)
            : null;
        var readBack = inOut is not null
            ? new ProcedureReadBackContext(inOut.Name, true, inOut.TypeDisplay, inOut.DbTypeExpression, inOut.DeclaredLength)
            : new ProcedureReadBackContext(method.ProcedureReadBackName!.TrimStart('@'), false, method.ScalarResultType!, method.ProcedureOutputDbType, 0);
        return sqlBuilder.GetUnsupportedProcedureReadBackReason(readBack);
    }

    /// <summary>
    /// Checks that every named parameter in <c>[InquiryQuery]</c> SQL has a method parameter of that
    /// exact name, and that the SQL uses every method parameter. Reports INQ123 otherwise.
    /// </summary>
    private static bool TryValidateQueryBinding(EmissionCollector context, StoreMethodData method, SqlBuilder sqlBuilder)
    {
        var sql = method.QuerySql!;
        var scan = HandwrittenSql.Scan(sql, sqlBuilder.HandwrittenSqlSyntax);
        var tokens = scan.BindTokens;
        var parameterNames = method.Parameters.AsImmutableArray()
            .Where(static parameter => !parameter.IsCancellationToken)
            .Select(static parameter => parameter.Name)
            .ToList();
        var usedNames = new HashSet<string>(tokens.Select(static token => token.Name), StringComparer.Ordinal);
        var valid = true;

        void Report(string reason)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.QueryInvalid, method.Location?.ToLocation(), method.Name, "[InquiryQuery]", reason));
            valid = false;
        }

        HashSet<string>? conflictingParameters = null;
        if (scan.DeclaredVariables.Count > 0 && parameterNames.Count > 0)
        {
            foreach (var variable in scan.DeclaredVariables)
            {
                foreach (var parameterName in parameterNames.Where(name => string.Equals(variable.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    conflictingParameters ??= new HashSet<string>(StringComparer.Ordinal);
                    if (conflictingParameters.Add(parameterName))
                    {
                        var rawVariable = sql.Substring(variable.Start, variable.Length);
                        Report($"the SQL declares local variable '{rawVariable}', which conflicts with method parameter '{parameterName}'. Rename either the SQL variable or the method parameter.");
                    }
                }
            }
        }

        var unknown = tokens
            .Where(token => !parameterNames.Contains(token.Name))
            .Select(token => "'" + sql.Substring(token.Start, token.Length) + "'")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (unknown.Count > 0)
        {
            var declared = parameterNames.Count == 0
                ? "The method declares no parameters."
                : "Its parameters are " + string.Join(", ", parameterNames.Select(static name => "'" + name + "'")) + ".";
            Report($"the SQL names {string.Join(", ", unknown)}, which match no method parameter. Names match exactly, including case. {declared}");
        }

        var unused = parameterNames
            .Where(name => !usedNames.Contains(name) && !(conflictingParameters?.Contains(name) ?? false))
            .ToList();
        if (unused.Count > 0)
        {
            Report($"the SQL does not use {string.Join(", ", unused.Select(static name => "'" + name + "'"))}. Reference each parameter as @name in the SQL, or remove it.");
        }

        // Most providers match parameter names without case, so two such names would bind one value.
        var caseCollision = usedNames
            .GroupBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(static group => group.Count() > 1);
        if (caseCollision is not null)
        {
            Report($"the SQL uses {string.Join(" and ", caseCollision.Select(static name => "'" + name + "'"))}, which differ only in case. Providers match parameter names without case, so rename one.");
        }

        var collectionNames = new HashSet<string>(
            method.Parameters.AsImmutableArray()
                .Where(static parameter => parameter.IsCollection)
                .Select(static parameter => parameter.Name),
            StringComparer.Ordinal);
        if (collectionNames.Count > 0)
        {
            var inListTokens = HandwrittenSql.FindInListTokens(sql, sqlBuilder.HandwrittenSqlSyntax);
            foreach (var name in tokens
                .Where(token => collectionNames.Contains(token.Name) && !inListTokens.ContainsKey(token.Start))
                .Select(static token => token.Name)
                .Distinct(StringComparer.Ordinal))
            {
                Report($"collection parameter '{name}' must appear as the sole argument of IN (@{name}) or NOT IN (@{name}).");
            }
        }

        return valid;
    }

    private static ColumnData BuildQueryCollectionColumn(ParameterData parameter)
    {
        var elementType = parameter.ElementType!;
        var isUnicode = parameter.DeclaredDbType is { } declared
            ? !declared.StartsWith("Ansi", StringComparison.Ordinal)
            : parameter.DeclaredIsUnicode;
        var typeClass = EntityProcessor.MapTypeClass(elementType);
        string? sqlType = null;
        if (typeClass == DbTypeClass.DateTime)
        {
            if (parameter.DeclaredDbType == "DateTime")
            {
                sqlType = "DATETIME";
            }
            else if (parameter.DeclaredDbType == "Date")
            {
                typeClass = DbTypeClass.DateOnly;
            }
        }

        var providerClrTypeName = elementType.IsEnum
            ? EntityProcessor.SpecialTypeDisplayName(elementType.EnumUnderlyingSpecialType)
            : elementType.NonNullableDisplayName;

        return new ColumnData
        {
            PropertyName = parameter.Name,
            ColumnName = parameter.Name,
            Type = elementType,
            TypeClass = typeClass,
            ProviderClrTypeName = providerClrTypeName,
            IsNullable = parameter.ElementIsNullable,
            SqlType = sqlType,
            Length = parameter.DeclaredLength,
            IsLengthSpecified = parameter.DeclaredLengthSpecified && typeClass is DbTypeClass.String or DbTypeClass.ByteArray,
            Precision = parameter.DeclaredPrecision,
            IsPrecisionSpecified = parameter.DeclaredPrecisionSpecified && typeClass == DbTypeClass.Decimal,
            Scale = parameter.DeclaredScale,
            IsScaleSpecified = parameter.DeclaredScaleSpecified && sqlType is null && typeClass is DbTypeClass.Decimal or DbTypeClass.DateTime or DbTypeClass.DateTimeOffset or DbTypeClass.TimeOnly,
            IsUnicode = isUnicode,
            IsUnicodeSpecified = parameter.DeclaredIsUnicodeSpecified && typeClass == DbTypeClass.String,
        };
    }

    private static bool IsMutatingOperation(StoreOperation operation)
        => operation is StoreOperation.Insert or StoreOperation.Update or StoreOperation.Upsert
            or StoreOperation.DeleteOneByKey or StoreOperation.RestoreOneByKey
            or StoreOperation.InsertAll or StoreOperation.BulkInsert or StoreOperation.UpdateAll
            or StoreOperation.DeleteAll or StoreOperation.UpdateByPredicate or StoreOperation.DeleteByPredicate;

    private static bool TryValidateForEmit(EmissionCollector context, StoreMethodData method, EntityData entity, Dictionary<string, EntityData> relationChildEntities, Dictionary<string, EntityData> relationJunctionEntities, SqlBuilder sqlBuilder, out IReadOnlyList<ColumnData> fieldColumns, out ResolvedPredicatePlan? predicatePlan, out ResolvedSelectPlan? selectPlan, ISet<string>? incomingRelationKeys = null)
    {
        fieldColumns = Array.Empty<ColumnData>();
        predicatePlan = null;
        selectPlan = null;

        // A view-mapped entity is read-only: reject any non-read operation up front (INQ052). That
        // is every mutating operation, plus [InquiryStoredProcedure] and [InquiryQuery]. Both run arbitrary SQL
        // that is not bound to the view and can write, so neither may ride a read-only view store.
        if (entity.IsView && (IsMutatingOperation(method.Operation) || method.Operation is StoreOperation.StoredProcedure or StoreOperation.Query))
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.ViewIsReadOnly, method.Location?.ToLocation(), method.Name, StripGlobalPrefix(entity.FullyQualifiedName)));
            return false;
        }

        if (method.Operation == StoreOperation.StoredProcedure &&
            GetUnsupportedProcedureReason(method, sqlBuilder) is { } procedureReason)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.StoredProcedureNotSupported, method.Location?.ToLocation(), method.Name, sqlBuilder.DialectName, procedureReason));
            return false;
        }

        if (method.Operation == StoreOperation.Query)
        {
            if (method.Parameters.Count == 0 || !method.Parameters[method.Parameters.Count - 1].IsCancellationToken)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.InvalidParameters, method.Location?.ToLocation(), method.Name));
                return false;
            }

            return TryValidateQueryBinding(context, method, sqlBuilder);
        }

        // A key-based select or eager load needs a key. Only a keyless view can reach this (tables
        // always have a key); reject it here so emission never dereferences a missing key (INQ053).
        if (entity.Keys.Count == 0 &&
            method.Operation is StoreOperation.SelectOneByKey or StoreOperation.SelectOneByKeyEager or StoreOperation.SelectAllEager)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.OperationRequiresKey, method.Location?.ToLocation(), method.Name, StripGlobalPrefix(entity.FullyQualifiedName)));
            return false;
        }

        // [InquiryInclude] must name each loaded relation exactly once, and only an eager method loads
        // relations. A typo that silently loaded everything, or nothing, would misrepresent the result
        // graph, so each failure is an error (INQ107).
        if (method.IncludedRelations.Count > 0)
        {
            if (method.Operation is not (StoreOperation.SelectAllEager or StoreOperation.SelectOneByKeyEager))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InquiryDiagnosticDescriptors.IncludeInvalid, method.Location?.ToLocation(),
                    method.Name, method.IncludedRelations[0],
                    "only [InquirySelectAllEager] and [InquirySelectOneByKeyEager] methods load relations"));
                return false;
            }

            var includedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var includedName in method.IncludedRelations)
            {
                if (!entity.Relations.AsImmutableArray().Any(relation => relation.PropertyName == includedName))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InquiryDiagnosticDescriptors.IncludeInvalid, method.Location?.ToLocation(),
                        method.Name, includedName,
                        $"entity '{entity.Name}' has no [InquiryRelation] or [InquiryManyToMany] property named '{includedName}'"));
                    return false;
                }

                // The default load skips a relation to an unmapped type; an explicit request for one
                // must fail instead of returning the navigation unpopulated.
                if (!relationChildEntities.ContainsKey(includedName))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InquiryDiagnosticDescriptors.IncludeInvalid, method.Location?.ToLocation(),
                        method.Name, includedName,
                        "the relation's type is not an [InquiryTable] entity, so it cannot be loaded"));
                    return false;
                }

                if (!includedNames.Add(includedName))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InquiryDiagnosticDescriptors.IncludeInvalid, method.Location?.ToLocation(),
                        method.Name, includedName,
                        "the method names that relation more than once"));
                    return false;
                }
            }

            entity = WithLoadedRelations(entity, method);
        }

        // Eager loaders assemble multi-entity grids whose relation consts are shared per relation.
        // This release has no per-relation binding variants, so a runtime-parameterized filter
        // anywhere in the eager tree (root, relation child, or junction) would produce SQL with an
        // unbound @__gf_* parameter. Rejecting is the fail-closed choice — a diagnostic beats a
        // runtime missing-parameter error, and silently dropping the filter is exactly the
        // cross-tenant read the feature exists to prevent.
        if (method.Operation is StoreOperation.SelectAllEager or StoreOperation.SelectOneByKeyEager)
        {
            var loadedEntities = new List<EntityData>();
            foreach (var relation in entity.Relations)
            {
                if (relationChildEntities.TryGetValue(relation.PropertyName, out var loadedChild))
                {
                    loadedEntities.Add(loadedChild);
                }

                if (relationJunctionEntities.TryGetValue(relation.PropertyName, out var loadedJunction))
                {
                    loadedEntities.Add(loadedJunction);
                }
            }

            var parameterized =
                entity.Columns.AsImmutableArray().FirstOrDefault(static c => c.IsGlobalFilter && c.GlobalFilterContextKey is not null)
                ?? loadedEntities
                    .SelectMany(static e => e.Columns.AsImmutableArray())
                    .FirstOrDefault(static c => c.IsGlobalFilter && c.GlobalFilterContextKey is not null);
            if (parameterized is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InquiryDiagnosticDescriptors.GlobalFilterContextKeyInvalid, method.Location?.ToLocation(),
                    entity.Name, parameterized.PropertyName,
                    $"eager-loading method '{method.Name}' cannot bind runtime-parameterized filters in this release — use non-eager reads for entities with ContextKey filters, or remove the eager method"));
                return false;
            }
        }

        // Upsert cannot be made to honour a write-enforced filter on any dialect (see INQ095), so the
        // method is DROPPED rather than emitted with unenforced SQL — a suppressed INQ095 must not buy
        // back a statement that writes across the boundary.
        if (method.Operation == StoreOperation.Upsert)
        {
            var enforced = entity.Columns.AsImmutableArray()
                .FirstOrDefault(static c => c.IsGlobalFilter && c.GlobalFilterEnforceOnWrites);
            if (enforced is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InquiryDiagnosticDescriptors.WriteEnforcedFilterInvalid, method.Location?.ToLocation(),
                    method.Name, entity.Name, enforced.PropertyName,
                    "an upsert's insert branch cannot be filtered — split the method into an explicit insert and update, or drop EnforceOnWrites from that filter"));
                return false;
            }

            if (method.UpsertMatchOn.Count > 0 && UpsertMatchOnError(method, entity, sqlBuilder) is { } matchOnError)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InquiryDiagnosticDescriptors.UpsertMatchOnInvalid, method.Location?.ToLocation(),
                    method.Name, entity.Name, matchOnError));
                return false;
            }
        }

        // [InquiryIgnoreFilter] must actually bypass something: every name must match a NAMED
        // [InquiryGlobalFilter] on the entity, and the operation must be one whose per-method context
        // composes the entity's filters (the non-eager select shapes). Eager loaders are excluded in
        // v1 — their relation consts are shared per-relation, not per-method, so a bypass there would
        // silently rewrite every eager method's SQL. Each failure is an error (INQ091): a typo that
        // silently left the filter composed would misrepresent what the method returns.
        if (method.IgnoredFilterNames.Count > 0)
        {
            var ignoreFilterOperationValid = method.Operation is StoreOperation.SelectAll
                or StoreOperation.SelectOneByKey or StoreOperation.SelectAllByField
                or StoreOperation.SelectOneByField
                or StoreOperation.SelectAllByPredicate or StoreOperation.SelectTopByOrder
                or StoreOperation.GroupCount or StoreOperation.KeysetPage
                or StoreOperation.FullTextSearch or StoreOperation.Count
                or StoreOperation.Exists or StoreOperation.Aggregate;
            if (!ignoreFilterOperationValid)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InquiryDiagnosticDescriptors.IgnoreFilterInvalid, method.Location?.ToLocation(),
                    method.Name, method.IgnoredFilterNames[0],
                    "the operation's SQL does not compose the entity's global filters per method — the attribute is valid only on non-eager select operations"));
                return false;
            }

            foreach (var ignoredName in method.IgnoredFilterNames)
            {
                var matches = entity.Columns.AsImmutableArray().Any(c => c.IsGlobalFilter && c.GlobalFilterName == ignoredName);
                if (!matches)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InquiryDiagnosticDescriptors.IgnoreFilterInvalid, method.Location?.ToLocation(),
                        method.Name, ignoredName,
                        $"entity '{entity.Name}' has no [InquiryGlobalFilter(Name = \"{ignoredName}\")] column — only a filter with a matching declared Name can be bypassed, and an unnamed filter never can"));
                    return false;
                }
            }
        }

        if (method.ExcludedColumnNames.Count > 0 && !TryValidateExcludedColumns(context, method, entity, incomingRelationKeys))
        {
            return false;
        }

        if (method.Operation is StoreOperation.Update or StoreOperation.UpdateAll &&
            (entity.SoftDeleteColumn is not null || entity.Columns.AsImmutableArray().Any(static c => c.PreventReassignment)) &&
            !entity.Columns.AsImmutableArray().Any(static c => !c.IsKey && !c.IsGenerated &&
                !c.PreventReassignment && !c.IsDatabaseGeneratedToken && !c.IsCreatedAudit && c.SoftDelete == SoftDeleteKind.None &&
                string.IsNullOrEmpty(c.ComputedExpression)))
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.MutationTargetInvalid,
                method.Location?.ToLocation(), method.Name, "No writable columns remain after excluding protected columns. Add a mutable column or remove this update method."));
            return false;
        }

        // restore only makes sense on a soft-delete entity. Without the indicator column the restore
        // UPDATE has nothing to clear, so reject the method (reusing the invalid-parameters diagnostic —
        // the ID block, INQ033/INQ034, is fully claimed by the column-level diagnostics).
        if (method.Operation == StoreOperation.RestoreOneByKey && entity.SoftDeleteColumn is null)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.InvalidParameters, method.Location?.ToLocation(), method.Name));
            return false;
        }

        if (method.Operation == StoreOperation.KeysetPage)
        {
            return TryValidateKeysetPage(context, method, entity, out selectPlan);
        }

        // Set-based mutations bypass the token check/advance (the WHERE binds no @token and the SET
        // never bumps it), so a concurrency-token entity rejects them outright — same rationale as the
        // batch-mutation rejection, hence the shared INQ022.
        if (entity.ConcurrencyToken is not null && method.Operation is StoreOperation.UpdateAll
            or StoreOperation.UpdateByPredicate or StoreOperation.DeleteByPredicate)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                InquiryDiagnosticDescriptors.BatchMutationUnsupportedWithConcurrencyToken,
                method.Location?.ToLocation(),
                method.Name,
                entity.Name));
            return false;
        }

        if (method.Operation == StoreOperation.FullTextSearch && !sqlBuilder.SupportsFullTextSearch)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.FullTextSearchNotSupported, method.Location?.ToLocation(), method.Name));
            return false;
        }

        if (method.Operation is StoreOperation.SelectAllByField or StoreOperation.FullTextSearch or StoreOperation.SelectOneByField)
        {
            var resolved = new List<ColumnData>(method.FieldNames.Count);
            foreach (var name in method.FieldNames)
            {
                var column = FindColumn(entity, name);
                if (column is null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.UnknownField, method.Location?.ToLocation(), method.Name, name));
                    return false;
                }
                resolved.Add(column);
            }
            fieldColumns = resolved;
        }

        if (method.Operation == StoreOperation.Aggregate && FindColumn(entity, method.AggregateColumn!) is null)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.UnknownField, method.Location?.ToLocation(), method.Name, method.AggregateColumn));
            return false;
        }

        // The ORDER BY / GROUP BY column of a top-by-order or group-count method is resolved
        // unguarded at emit time, so an unmapped name has to be rejected here first.
        if (method.Operation == StoreOperation.SelectTopByOrder && FindColumn(entity, method.TopByOrderColumn!) is null)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.UnknownField, method.Location?.ToLocation(), method.Name, method.TopByOrderColumn));
            return false;
        }

        if (method.Operation == StoreOperation.GroupCount && FindColumn(entity, method.GroupCountColumn!) is null)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.UnknownField, method.Location?.ToLocation(), method.Name, method.GroupCountColumn));
            return false;
        }

        // A Count with no criteria keeps its own parameter check, so a stray parameter still reports INQ006.
        if (method.Operation is StoreOperation.SelectAllByPredicate or StoreOperation.Exists or StoreOperation.Aggregate ||
            method.Operation == StoreOperation.Count && method.Predicates.Count > 0)
        {
            var pagingParameterCount = method.Operation == StoreOperation.SelectAllByPredicate && method.Pagination == Pagination.Offset ? 2 : 0;
            if (!TryResolvePredicates(context, method, entity, sqlBuilder, out predicatePlan, trailingParameterCount: pagingParameterCount))
            {
                return false;
            }

            // Predicate methods validate their own parameter layout in TryResolvePredicates; the
            // only remaining gate is the trailing CancellationToken.
            if (method.Parameters.Count == 0 || !method.Parameters[method.Parameters.Count - 1].IsCancellationToken)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.InvalidParameters, method.Location?.ToLocation(), method.Name));
                return false;
            }

            if (method.Operation == StoreOperation.SelectAllByPredicate &&
                (method.OrderBy.Count > 0 || method.Pagination != Pagination.None))
            {
                if (!TryResolveOrderColumns(context, method, entity, out var orderColumns))
                {
                    return false;
                }

                if (method.ReturnsPagedResult && method.Distinct)
                {
                    context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PagedResultDistinctNotSupported, method.Location?.ToLocation(), method.Name));
                    return false;
                }

                if (method.Pagination == Pagination.Offset)
                {
                    var offsetIndex = method.Parameters.Count - 3;
                    if (orderColumns.Count == 0 || !method.ReturnsList || offsetIndex < 0 ||
                        method.Parameters[offsetIndex].ComparisonDisplay != "int" ||
                        method.Parameters[offsetIndex + 1].ComparisonDisplay != "int")
                    {
                        context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PagingRequiresOrderBy, method.Location?.ToLocation(), method.Name));
                        return false;
                    }
                }

                selectPlan = new ResolvedSelectPlan
                {
                    SqlFieldName = "_sql_" + method.MemberName,
                    OrderColumns = orderColumns,
                    Pagination = method.Pagination,
                    OffsetParameterName = predicatePlan!.OffsetParameterName,
                    LimitParameterName = predicatePlan.LimitParameterName,
                };
            }

            return true;
        }

        if (method.Operation is StoreOperation.UpdateByPredicate or StoreOperation.DeleteByPredicate)
        {
            if (method.Parameters.Count == 0 || !method.Parameters[method.Parameters.Count - 1].IsCancellationToken)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.InvalidParameters, method.Location?.ToLocation(), method.Name));
                return false;
            }

            var setColumns = new List<ColumnData>();
            var setParameterIndexes = new List<int>();
            IReadOnlyList<SqlSetAssignment> setAssignments = Array.Empty<SqlSetAssignment>();
            IReadOnlyList<SetBinding> setBindings = Array.Empty<SetBinding>();
            var expressionParameterCount = 0;
            if (method.Operation == StoreOperation.UpdateByPredicate)
            {
                if (method.SetExpressions.Count > 0)
                {
                    if (!TryResolveSetExpressions(context, method, entity, sqlBuilder, setColumns,
                        out setAssignments, out setBindings, out expressionParameterCount))
                    {
                        return false;
                    }
                }
                else
                {
                    if (UsesNamedPredicateBinding(method))
                    {
                        // Named criteria claim their parameters; every other value parameter is an update value.
                        // A bad name would turn its filter parameter into an update value, so check names first.
                        var namedParameters = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var predicate in method.Predicates)
                        {
                            if (NamedCriterionShapeError(method, predicate) is { } error)
                            {
                                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.NamedPredicateBindingInvalid,
                                    method.Location?.ToLocation(), method.Name, error));
                                return false;
                            }

                            if (predicate.Parameter is not null)
                            {
                                namedParameters.Add(predicate.Parameter);
                            }

                            if (predicate.UpperParameter is not null)
                            {
                                namedParameters.Add(predicate.UpperParameter);
                            }
                        }

                        for (var i = 0; i < method.Parameters.Count - 1; i++)
                        {
                            if (!namedParameters.Contains(method.Parameters[i].Name))
                            {
                                setParameterIndexes.Add(i);
                            }
                        }

                        if (setParameterIndexes.Count == 0)
                        {
                            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.MutationTargetInvalid, method.Location?.ToLocation(), method.Name,
                                "Every parameter is bound by an [InquiryWhere] criterion. Add at least one update value parameter."));
                            return false;
                        }
                    }
                    else
                    {
                        var predicateParameterCount = 0;
                        foreach (var predicate in method.Predicates)
                        {
                            predicateParameterCount += SqlPredicate.ParameterArity(predicate.Op);
                        }

                        var setCount = method.Parameters.Count - 1 - predicateParameterCount;
                        if (setCount <= 0)
                        {
                            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.MutationTargetInvalid, method.Location?.ToLocation(), method.Name,
                                "No update parameters remain after the [InquiryWhere] parameters. Add at least one update value before them."));
                            return false;
                        }

                        for (var i = 0; i < setCount; i++)
                        {
                            setParameterIndexes.Add(i);
                        }
                    }

                    var assignedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var i in setParameterIndexes)
                    {
                        var parameter = method.Parameters[i];
                        var column = FindUniqueColumn(entity, parameter.Name, out var ambiguous);
                        if (column is null)
                        {
                            if (ambiguous)
                            {
                                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.MutationTargetInvalid, method.Location?.ToLocation(), method.Name,
                                    $"Update parameter '{parameter.Name}' matches more than one mapped column. Rename it to an unambiguous property name."));
                            }
                            else
                            {
                                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.UnknownField, method.Location?.ToLocation(), method.Name, parameter.Name));
                            }
                            return false;
                        }

                        if (!assignedColumns.Add(column.PropertyName))
                        {
                            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.MutationTargetInvalid, method.Location?.ToLocation(), method.Name,
                                $"More than one update parameter maps to column '{column.PropertyName}'."));
                            return false;
                        }

                        if (!IsSettableColumn(column))
                        {
                            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.SetFieldNotUpdatable, method.Location?.ToLocation(), method.Name, parameter.Name));
                            return false;
                        }

                        if (!ParameterMatchesColumn(parameter, column))
                        {
                            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.InvalidParameters, method.Location?.ToLocation(), method.Name));
                            return false;
                        }

                        setColumns.Add(column);
                    }
                }
            }

            IReadOnlyList<StampBinding> stampBindings = Array.Empty<StampBinding>();
            if (method.StampModified)
            {
                if (setColumns.FirstOrDefault(static column => column.IsModifiedAt || column.IsModifiedBy) is { } assignedStamp)
                {
                    context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.StampModifiedColumnAssigned,
                        method.Location?.ToLocation(), method.Name, assignedStamp.PropertyName));
                    return false;
                }

                stampBindings = ResolveStampBindings(entity, setColumns, setBindings);
            }

            fieldColumns = setColumns;
            if (!TryResolvePredicates(
                context,
                method,
                entity,
                sqlBuilder,
                out predicatePlan,
                setColumns,
                leadingParameterCount: method.SetExpressions.Count > 0 ? expressionParameterCount : null,
                reservedParameterNames: setBindings.Select(static binding => binding.SqlParameterName.Substring(1)).ToArray(),
                stampParameterNames: stampBindings.Select(static stamp => stamp.SqlParameterName).ToArray(),
                setParameterIndexes: method.SetExpressions.Count > 0
                    ? setBindings.Select(static binding => binding.MethodParameterIndex).ToArray()
                    : setParameterIndexes))
            {
                return false;
            }

            predicatePlan = new ResolvedPredicatePlan(predicatePlan!.Predicates, predicatePlan.Bindings, predicatePlan.HasIn)
            {
                SetAssignments = setAssignments,
                SetBindings = setBindings,
                SetParameterIndexes = setParameterIndexes,
                StampBindings = stampBindings,
            };

            if (method.Operation == StoreOperation.UpdateByPredicate &&
                PredicateUpdateReturnError(method, entity, setColumns, predicatePlan.Predicates) is { } returnError)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.MutationTargetInvalid, method.Location?.ToLocation(), method.Name, returnError));
                return false;
            }

            return true;
        }

        if (method.Operation is StoreOperation.SelectAllEager or StoreOperation.SelectOneByKeyEager && entity.Keys.Count > 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.EagerLoadingOnCompositeKeyParent, method.Location?.ToLocation(), method.Name, entity.Name));
            return false;
        }

        // For each relation the eager-loading method will traverse, an invalid shape (typo'd
        // ForeignKey, composite-key child, or key columns that store values differently) would
        // null-forgive into an NRE / invalid C# or a join that matches nothing at emit.
        // Those are reported once at declaration time (ValidateRelations); here we only DROP the
        // eager method so the emitter never processes the bad relation.
        if (method.Operation is StoreOperation.SelectAllEager or StoreOperation.SelectOneByKeyEager)
        {
            foreach (var relation in entity.Relations)
            {
                if (!relationChildEntities.TryGetValue(relation.PropertyName, out var childEntity))
                {
                    // Relation to a non-[InquiryTable] type; the emitter handles this gracefully.
                    continue;
                }

                if (relation.IsManyToMany)
                {
                    // M:N emit needs a resolvable junction naming one foreign-key column per child key
                    // column — one for a single-column key, one per column for a composite key —
                    // otherwise drop the eager method (INQ063/INQ087-INQ089/INQ104/INQ105 already reported at
                    // declaration time by ValidateRelations). This gate is deliberately independent of
                    // those diagnostics: suppressing one with NoWarn still drops the method rather than
                    // emitting a mis-paired join, so the failure stays a compile error.
                    var junctionOk = relation.IsCollection &&
                        relationJunctionEntities.TryGetValue(relation.PropertyName, out var junction) &&
                        FindRelationColumn(junction, relation.JunctionParentForeignKeyProperty ?? string.Empty) is not null &&
                        JunctionForeignKeysPairWithChildKeys(junction, childEntity, relation.JunctionChildForeignKeyProperties) &&
                        DescribeJunctionTargetConflict(entity, relation, junction, childEntity) is null &&
                        FindKeyStorageMismatch(entity, relation, childEntity, junction, sqlBuilder) is null;
                    if (!junctionOk)
                    {
                        return false;
                    }

                    continue;
                }

                var ownerHasFk = relation.IsCollection
                    ? FindRelationColumn(childEntity, relation.ForeignKeyProperty) is not null
                    : FindRelationColumn(entity, relation.ForeignKeyProperty) is not null;

                if (!ownerHasFk || childEntity.Keys.Count > 1 ||
                    FindKeyStorageMismatch(entity, relation, childEntity, junction: null, sqlBuilder) is not null)
                {
                    return false;
                }
            }
        }

        // ORDER BY / offset pagination for SelectAll / SelectAllByField. Resolve order fields and,
        // when paging, validate the trailing (offset, limit) int parameters; emit a per-method const.
        if (method.Operation is StoreOperation.SelectAll or StoreOperation.SelectAllByField &&
            (method.OrderBy.Count > 0 || method.Pagination != Pagination.None))
        {
            if (!TryResolveOrderColumns(context, method, entity, out var orderColumns))
            {
                return false;
            }

            if (method.ReturnsPagedResult && method.Distinct)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PagedResultDistinctNotSupported, method.Location?.ToLocation(), method.Name));
                return false;
            }

            // Offset paging requires ORDER BY (deterministic order; SqlServer FETCH needs it) and must be
            // buffered (Task<IReadOnlyList<T>>) so the offset/limit ints can sit ahead of the token.
            if (method.Pagination == Pagination.Offset)
            {
                if (orderColumns.Count == 0 || !method.ReturnsList || !HasOffsetPagingParameters(method, fieldColumns))
                {
                    context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PagingRequiresOrderBy, method.Location?.ToLocation(), method.Name));
                    return false;
                }
            }
            else if (!HasSupportedParameters(method, entity, fieldColumns))
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.InvalidParameters, method.Location?.ToLocation(), method.Name));
                return false;
            }

            var paged = method.Pagination == Pagination.Offset;
            selectPlan = new ResolvedSelectPlan
            {
                SqlFieldName = "_sql_" + method.MemberName,
                OrderColumns = orderColumns,
                Pagination = method.Pagination,
                OffsetParameterName = paged ? OffsetPagingParameterName(entity) : null,
                LimitParameterName = paged ? LimitPagingParameterName(entity) : null,
            };

            return true;
        }

        if (!HasSupportedParameters(method, entity, fieldColumns))
        {
            if (method.Operation is StoreOperation.Insert or StoreOperation.InsertAll or StoreOperation.Update or StoreOperation.UpdateAll)
            {
                var isInsert = method.Operation is StoreOperation.Insert or StoreOperation.InsertAll;
                var isBatch = method.Operation is StoreOperation.InsertAll or StoreOperation.UpdateAll;
                var attributeName = isInsert ? "InquiryInsert" : "InquiryUpdate";
                var operationName = isInsert ? "insert" : "update";
                var writtenShape = isBatch ? "contains an entity collection" : "does not contain an entity collection";
                var expectedShape = isBatch ? "one IEnumerable<TEntity>" : "one TEntity";
                string inferredMode;
                if (isBatch)
                {
                    inferredMode = $"a batch {operationName}";
                }
                else
                {
                    inferredMode = isInsert ? "a single-row insert" : "an update by entity key";
                }

                string correction;
                if (isBatch)
                {
                    correction = $"Pass one entity to select single-row {operationName} mode.";
                }
                else if (isInsert)
                {
                    correction = "Pass an IEnumerable<TEntity> to select batch mode.";
                }
                else if (method.Parameters.AsImmutableArray().Any(parameter => parameter.ComparisonDisplay == entity.FullyQualifiedName))
                {
                    correction = "Remove the extra parameters to update that entity by key.";
                }
                else
                {
                    correction = "Add [InquiryWhere] to select predicate-update mode with scalar SET parameters.";
                }
                context.ReportDiagnostic(Diagnostic.Create(
                    InquiryDiagnosticDescriptors.MutationTargetInvalid,
                    method.Location?.ToLocation(),
                    method.Name,
                    $"Its [{attributeName}] signature {writtenShape}, so it reads as {inferredMode}. This mode requires exactly {expectedShape} followed by CancellationToken. {correction}"));
            }
            else
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.InvalidParameters, method.Location?.ToLocation(), method.Name));
            }
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves a method's parsed ORDER BY terms against the entity columns, reporting INQ021 for an
    /// unknown field. Empty input yields an empty list (caller decides whether that is allowed).
    /// </summary>
    private static bool TryResolveOrderColumns(EmissionCollector context, StoreMethodData method, EntityData entity, out IReadOnlyList<(ColumnData Column, bool Descending)> orderColumns)
    {
        var resolved = new List<(ColumnData, bool)>(method.OrderBy.Count);
        foreach (var term in method.OrderBy.AsImmutableArray())
        {
            var column = FindColumn(entity, term.Field);
            if (column is null)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.UnknownOrderField, method.Location?.ToLocation(), method.Name, term.Field));
                orderColumns = Array.Empty<(ColumnData, bool)>();
                return false;
            }

            resolved.Add((column, term.Descending));
        }

        orderColumns = resolved;
        return true;
    }

    /// <summary>
    /// Validates the parameter shape of an offset-paged method: the field/filter parameters (none for
    /// SelectAll, the field columns for SelectAllByField) followed by two <c>int</c> parameters
    /// (offset, limit) and the trailing cancellation token.
    /// </summary>
    private static bool HasOffsetPagingParameters(StoreMethodData method, IReadOnlyList<ColumnData> fieldColumns)
    {
        var parameters = method.Parameters;
        if (parameters.Count == 0 || !parameters[parameters.Count - 1].IsCancellationToken)
        {
            return false;
        }

        var filterCount = method.Operation == StoreOperation.SelectAllByField ? fieldColumns.Count : 0;
        var nonCancellationCount = parameters.Count - 1;
        if (nonCancellationCount != filterCount + 2)
        {
            return false;
        }

        if (method.Operation == StoreOperation.SelectAllByField &&
            !MatchesPositionalColumns(method, filterCount, fieldColumns))
        {
            return false;
        }

        // The two paging parameters must be int (offset, then limit).
        return parameters[filterCount].ComparisonDisplay == "int" &&
            parameters[filterCount + 1].ComparisonDisplay == "int";
    }

    /// <summary>The INQ123 reason for an invalid <c>MatchOn</c>, or null when it is valid.</summary>
    private static string? UpsertMatchOnError(StoreMethodData method, EntityData entity, SqlBuilder sqlBuilder)
    {
        var names = method.UpsertMatchOn.AsImmutableArray();
        var columns = entity.Columns.AsImmutableArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var column = columns.FirstOrDefault(c => string.Equals(c.PropertyName, name, StringComparison.Ordinal));
            if (column is null)
            {
                return $"'{name}' is not a mapped property of '{entity.Name}'";
            }

            if (!seen.Add(name))
            {
                return $"'{name}' is listed more than once";
            }

            // The match predicate binds the caller's value, so the database must not supply it.
            if (column.IsGenerated || column.UseDatabaseDefault || !string.IsNullOrEmpty(column.ComputedExpression))
            {
                return $"'{name}' gets its value from the database, so the upsert cannot match on it";
            }

            // The generated method stamps these before the statement runs, so the value never matches.
            if (column.IsCreatedAudit || column.IsModifiedAt || column.IsModifiedBy)
            {
                return $"'{name}' is an auditing column that the upsert stamps, so the upsert cannot match on it";
            }

            // A unique index treats NULLs as distinct (or rejects a second NULL) and NULL = NULL is never
            // true, so a NULL value never finds the row it should update.
            if (column.IsNullable || column.ProviderValueIsNullable)
            {
                return $"'{name}' is nullable, or its converter stores a nullable value, and a NULL value never matches an existing row. Make the property and its stored value non-nullable";
            }
        }

        // A natural key may share columns with a composite key. A match set that holds the whole key
        // finds at most the key's row, and a key conflict with other match values fails the insert.
        if (entity.Keys.Count > 0 && entity.Keys.AsImmutableArray().All(k => seen.Contains(k.PropertyName)))
        {
            return "it contains the whole entity key. Remove MatchOn to match on the key";
        }

        bool SameSet(IReadOnlyCollection<string> properties)
            => properties.Count == seen.Count && properties.All(seen.Contains);

        // Generated DDL drops a column-level unique flag on an unbounded string where keys must be
        // bounded, with only a warning (INQ032), so that flag declares no index here.
        var uniqueKeys = columns.Where(c => c.IsUnique && !c.IsKey &&
                !(sqlBuilder.RequiresBoundedStringKeys && sqlBuilder.MapsToUnboundedString(c)))
            .Select(static c => (IReadOnlyCollection<string>)new[] { c.PropertyName })
            .Concat(entity.Indexes.AsImmutableArray().Where(static i => i.IsUnique)
                .Select(static i => (IReadOnlyCollection<string>)i.LogicalKeyProperties.AsImmutableArray()))
            .ToArray();
        if (!uniqueKeys.Any(SameSet))
        {
            return "no unique index covers exactly (" + string.Join(", ", names) + "). Declare [InquiryIndex(" +
                string.Join(", ", names.Select(static n => "\"" + n + "\"")) + ", IsUnique = true)] on the entity. " +
                "On a GenerateDdl = false table the attribute asserts that the deployed table has this index";
        }

        if (sqlBuilder.UpsertConflictsOnAnyUniqueKey)
        {
            // The primary key is a unique key too. Only AUTO_INCREMENT gives each insert a fresh key. An
            // assigned key or a database default can repeat a key and send the update to another row.
            var conflictingKey = entity.Keys.AsImmutableArray().FirstOrDefault(static k => !k.IsGenerated);
            if (conflictingKey is not null)
            {
                return $"the '{sqlBuilder.DialectName}' upsert also updates the row whose key conflicts, and key '{conflictingKey.PropertyName}' of '{entity.Name}' is not AUTO_INCREMENT, so an insert can repeat an existing key. " +
                    "Use a database-generated key, or split the method into an explicit insert and update";
            }

            // A unique key that holds the whole primary key, or every match column, can only conflict on
            // the row that the key or the match index already identifies.
            var primaryKey = entity.Keys.AsImmutableArray().Select(static k => k.PropertyName).ToArray();
            var competing = uniqueKeys.FirstOrDefault(k => !seen.All(k.Contains) && !primaryKey.All(k.Contains));
            if (competing is not null)
            {
                return $"the '{sqlBuilder.DialectName}' upsert updates the row that conflicts on any unique key, and " +
                    $"'{entity.Name}' also has a unique key on (" + string.Join(", ", competing) + "). Remove that unique key, or split the method into an explicit insert and update";
            }
        }

        return null;
    }

    /// <summary>
    /// Validates and resolves a keyset-page method: <c>Task&lt;InquiryPage&lt;TEntity, TCursor&gt;&gt;</c>
    /// return shape, a nullable cursor parameter, an <c>int pageSize</c>, then the cancellation token. The
    /// cursor parameter type must match the single key column's nullable type, or a nullable value tuple of
    /// the key column types for a composite keyset.
    /// </summary>
    private static bool TryValidateKeysetPage(EmissionCollector context, StoreMethodData method, EntityData entity, out ResolvedSelectPlan? selectPlan)
    {
        selectPlan = null;

        var keysetColumns = new List<ColumnData>(method.KeysetFields.Count);
        foreach (var name in method.KeysetFields.AsImmutableArray())
        {
            var column = FindColumn(entity, name);
            if (column is null)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.UnknownOrderField, method.Location?.ToLocation(), method.Name, name));
                return false;
            }

            if (column.IsNullable || column.ProviderValueIsNullable)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.NullableKeysetField,
                    method.Location?.ToLocation(), method.Name, name));
                return false;
            }

            keysetColumns.Add(column);
        }

        var parameters = method.Parameters;
        // (cursor, pageSize, cancellationToken)
        if (parameters.Count != 3 ||
            !parameters[2].IsCancellationToken ||
            parameters[1].ComparisonDisplay != "int" ||
            !CursorParameterMatches(parameters[0], keysetColumns))
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PagingRequiresOrderBy, method.Location?.ToLocation(), method.Name));
            return false;
        }

        var orderColumns = keysetColumns.Select(c => (c, method.KeysetDescending)).ToList();
        selectPlan = new ResolvedSelectPlan
        {
            SqlFieldName = "_sql_" + method.MemberName,
            OrderColumns = orderColumns,
            Pagination = Pagination.Keyset,
            KeysetColumns = keysetColumns,
        };

        return true;
    }

    /// <summary>
    /// True when the keyset cursor parameter is the nullable form of the single key column's type, or a
    /// nullable value tuple of the composite key columns' types.
    /// </summary>
    private static bool CursorParameterMatches(ParameterData cursor, List<ColumnData> keysetColumns)
    {
        if (keysetColumns.Count == 1)
        {
            // Null selects the first page; the ordering field itself cannot be null.
            var columnType = keysetColumns[0].Type;
            var expectedNullable = columnType.NonNullableDisplayName + "?";
            return cursor.TypeDisplay == expectedNullable;
        }

        var tupleElements = string.Join(", ", keysetColumns.Select(c => c.Type.NonNullableDisplayName));
        var expectedTuple = "(" + tupleElements + ")?";
        return cursor.TypeDisplay == expectedTuple;
    }

    /// <summary>
    /// Resolves expression-based SET assignments and their leading method parameters.
    /// </summary>
    /// <summary>
    /// Returns why a set-based update cannot return its declared rows or value, or null when it can.
    /// A value return reads the single SET column. A single-row return needs criteria that match at
    /// most one row, because the UPDATE changes every matching row before any row is read.
    /// </summary>
    private static string? PredicateUpdateReturnError(
        StoreMethodData method, EntityData entity, List<ColumnData> setColumns, IReadOnlyList<SqlPredicate> predicates)
    {
        if (method.PredicateUpdateReturn == PredicateUpdateReturn.RowCount)
        {
            return null;
        }

        if (method.PredicateUpdateReturn == PredicateUpdateReturn.Scalar)
        {
            if (setColumns.Count != 1)
            {
                return $"A '{method.ReturnTypeDisplay}' return reads the value of the single updated column, but this update sets {setColumns.Count} columns. " +
                    "Return the entity or an [InquiryProjection] to read several columns.";
            }

            var column = setColumns[0];
            if (column.Type.NonNullableDisplayName != method.ScalarResultComparisonType ||
                column.Type.IsValueType && column.Type.IsNullable && !method.ScalarResultIsNullableValueType)
            {
                return $"The return type '{method.ReturnTypeDisplay}' does not match updated column '{column.PropertyName}' of type '{column.Type.DisplayName}'. " +
                    "Return that type, or its nullable form.";
            }
        }

        if (!method.ReturnsList && !MatchesAtMostOneRow(entity, predicates))
        {
            return "A single-row return needs [InquiryWhere] criteria that match at most one row: Equal on every primary-key column, or Equal on a unique column, joined with AND. " +
                "Return Task<IReadOnlyList<T>> to read every updated row.";
        }

        return null;
    }

    private static bool MatchesAtMostOneRow(EntityData entity, IReadOnlyList<SqlPredicate> predicates)
    {
        // NOT on a group opener negates the whole group, so any negation can hide the key equality.
        if (predicates.Any(static predicate => predicate.IsOr || predicate.IsNegated))
        {
            return false;
        }

        var equalColumns = new HashSet<string>(
            predicates
                .Where(static predicate => predicate.Op == SqlCompareOp.Equal && !predicate.IsOptional && predicate.JsonPath is null)
                .Select(static predicate => predicate.Column.ColumnName),
            StringComparer.Ordinal);
        return entity.Keys.Count > 0 && entity.Keys.AsImmutableArray().All(key => equalColumns.Contains(key.ColumnName)) ||
            entity.Columns.AsImmutableArray().Any(column => column.IsUnique && equalColumns.Contains(column.ColumnName));
    }

    private static bool TryResolveSetExpressions(
        EmissionCollector context,
        StoreMethodData method,
        EntityData entity,
        SqlBuilder sqlBuilder,
        List<ColumnData> setColumns,
        out IReadOnlyList<SqlSetAssignment> assignments,
        out IReadOnlyList<SetBinding> bindings,
        out int leadingParameterCount)
    {
        assignments = Array.Empty<SqlSetAssignment>();
        bindings = Array.Empty<SetBinding>();
        leadingParameterCount = 0;
        var resolvedAssignments = new List<SqlSetAssignment>(method.SetExpressions.Count);
        var resolvedBindings = new Dictionary<string, SetBinding>(StringComparer.Ordinal);
        var assignedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var highestParameterIndex = -1;

        foreach (var setExpression in method.SetExpressions)
        {
            if (string.IsNullOrWhiteSpace(setExpression.Expression))
            {
                return Fail("the expression is empty");
            }

            var target = FindColumn(entity, setExpression.Field);
            if (target is null)
            {
                return Fail("the target is not a mapped field");
            }

            if (!assignedColumns.Add(target.PropertyName))
            {
                return Fail("the target is assigned more than once");
            }

            if (!IsSettableColumn(target))
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.SetFieldNotUpdatable,
                    method.Location?.ToLocation(), method.Name, setExpression.Field));
                return false;
            }

            var expression = new StringBuilder(setExpression.Expression.Length);
            var validationExpression = new StringBuilder(setExpression.Expression.Length);
            var inStringLiteral = false;
            var next = 0;
            for (var i = 0; i < setExpression.Expression.Length; i = next)
            {
                next = i + 1;
                var ch = setExpression.Expression[i];
                if (ch == '\'')
                {
                    expression.Append(ch);
                    validationExpression.Append(ch);
                    if (inStringLiteral && i + 1 < setExpression.Expression.Length && setExpression.Expression[i + 1] == '\'')
                    {
                        expression.Append('\'');
                        validationExpression.Append('\'');
                        next = i + 2;
                    }
                    else
                    {
                        inStringLiteral = !inStringLiteral;
                    }
                    continue;
                }

                if (inStringLiteral)
                {
                    expression.Append(ch);
                    validationExpression.Append(ch);
                    continue;
                }

                if (ch is '"' or '`' or '[' or ']')
                {
                    return Fail("raw quoted identifiers are not allowed; use a {Field} placeholder");
                }

                if (ch == '{')
                {
                    var close = setExpression.Expression.IndexOf('}', i + 1);
                    if (close < 0)
                    {
                        return Fail("a column placeholder has no closing brace");
                    }

                    var field = setExpression.Expression.Substring(i + 1, close - i - 1);
                    var column = FindColumn(entity, field);
                    if (column is null)
                    {
                        return Fail($"column placeholder '{{{field}}}' is not mapped");
                    }

                    expression.Append(sqlBuilder.QuoteIdentifier(column.ColumnName));
                    validationExpression.Append('0');
                    next = close + 1;
                    continue;
                }

                if (ch == '@')
                {
                    var start = i + 1;
                    var end = start;
                    while (end < setExpression.Expression.Length &&
                        (char.IsLetterOrDigit(setExpression.Expression[end]) || setExpression.Expression[end] == '_'))
                    {
                        end++;
                    }

                    if (end == start)
                    {
                        return Fail("a parameter marker has no parameter name");
                    }

                    var name = setExpression.Expression.Substring(start, end - start);
                    var parameterIndex = -1;
                    for (var candidate = 0; candidate < method.Parameters.Count - 1; candidate++)
                    {
                        if (string.Equals(method.Parameters[candidate].Name, name, StringComparison.Ordinal))
                        {
                            parameterIndex = candidate;
                            break;
                        }
                    }

                    if (parameterIndex < 0)
                    {
                        return Fail($"parameter '@{name}' is not declared by the method");
                    }

                    if (!ParameterMatchesColumnIgnoringNullability(method.Parameters[parameterIndex], target))
                    {
                        return Fail($"parameter '@{name}' does not match the target column type");
                    }

                    highestParameterIndex = Math.Max(highestParameterIndex, parameterIndex);
                    if (resolvedBindings.TryGetValue(name, out var existingBinding) &&
                        !string.Equals(existingBinding.Column.PropertyName, target.PropertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return Fail($"parameter '@{name}' cannot bind assignments with different target-column metadata");
                    }

                    // Only a bare "@name" assignment stores the value as is. Inside an expression the value
                    // keeps its plain type, so a call such as to_jsonb(@name) still receives text.
                    var isBareAssignment = setExpression.Expression.Trim() == "@" + name;
                    var sqlName = existingBinding?.SqlParameterName.Substring(1)
                        ?? SetExpressionSqlName(name, entity, method, resolvedBindings.Values);
                    resolvedBindings[name] = new SetBinding("@" + sqlName, parameterIndex, target,
                        isBareAssignment && (existingBinding?.UsesProviderType ?? true));
                    expression.Append(sqlBuilder.ParameterName(sqlName));
                    validationExpression.Append('0');
                    next = end;
                    continue;
                }

                if (ch == '}')
                {
                    return Fail("the expression contains an unmatched closing brace");
                }

                expression.Append(ch);
                validationExpression.Append(ch);
            }

            var failures = sqlBuilder.ValidateSetExpression(validationExpression.ToString());
            if (failures.Count > 0)
            {
                return Fail(string.Join("; ", failures));
            }

            setColumns.Add(target);
            resolvedAssignments.Add(new SqlSetAssignment(target, sqlBuilder.RenderComputedExpression(expression.ToString())));

            bool Fail(string reason)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.SetExpressionInvalid,
                    method.Location?.ToLocation(), method.Name, setExpression.Field, reason));
                return false;
            }
        }

        leadingParameterCount = highestParameterIndex + 1;
        // Named criteria bind every value by name, so SET parameters may appear in any position.
        for (var i = 0; i < leadingParameterCount && !UsesNamedPredicateBinding(method); i++)
        {
            if (!resolvedBindings.Values.Any(binding => binding.MethodParameterIndex == i))
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.SetExpressionInvalid,
                    method.Location?.ToLocation(), method.Name, method.SetExpressions[0].Field,
                    "SET parameters must form a contiguous prefix before predicate parameters"));
                return false;
            }
        }

        assignments = resolvedAssignments;
        bindings = resolvedBindings.Values.OrderBy(static binding => binding.MethodParameterIndex).ToArray();
        return true;
    }

    private static bool IsSettableColumn(ColumnData column)
        => !column.IsKey && !column.IsGenerated && !column.PreventReassignment && column.SoftDelete == SoftDeleteKind.None &&
            !column.IsConcurrencyToken && string.IsNullOrEmpty(column.ComputedExpression);

    private static bool TryResolvePredicates(
        EmissionCollector context,
        StoreMethodData method,
        EntityData entity,
        SqlBuilder sqlBuilder,
        out ResolvedPredicatePlan? plan,
        List<ColumnData>? setColumns = null,
        int trailingParameterCount = 0,
        int? leadingParameterCount = null,
        IReadOnlyCollection<string>? reservedParameterNames = null,
        IReadOnlyCollection<int>? setParameterIndexes = null,
        IReadOnlyCollection<string>? stampParameterNames = null)
    {
        plan = null;
        var nonCancellationCount = method.Parameters.Count - 1 - trailingParameterCount;
        var predicates = new List<SqlPredicate>(method.Predicates.Count);
        var bindings = new List<PredicateBinding>();
        var positiveIns = new List<(PredicateBinding Binding, SqlPredicate Predicate, string NameBase)>();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var paramIndex = 0;
        var hasIn = false;
        var groupDepth = 0;
        var named = UsesNamedPredicateBinding(method);
        var boundIndexes = new HashSet<int>();
        var positionalValueTypes = new List<(string Field, string Type)>();

        // For a set-based UPDATE the leading parameters supply the SET values (bound as
        // "@{PropertyName}"), so predicate binding starts after them and the SET property names are
        // pre-claimed: a column that is both assigned and filtered binds its filter parameter as
        // "@{PropertyName}2" via UniqueName, so SET and WHERE parameters can never collide.
        if (setColumns is not null)
        {
            paramIndex = leadingParameterCount ?? setColumns.Count;
            foreach (var setColumn in setColumns)
            {
                usedNames.Add(setColumn.PropertyName);
            }
        }

        if (reservedParameterNames is not null)
        {
            foreach (var reservedName in reservedParameterNames)
            {
                usedNames.Add(reservedName);
            }
        }

        // Filter bind names, and SET names moved away from them, are reserved ignoring case (#288).
        // usedNames stays ordinal so names that touch no filter name keep their current spelling.
        var reservedIgnoringCase = new HashSet<string>(
            entity.Columns.AsImmutableArray()
                .Select(static column => column.GlobalFilterParameterName)
                .OfType<string>(),
            StringComparer.OrdinalIgnoreCase);
        if (reservedParameterNames is not null)
        {
            reservedIgnoringCase.UnionWith(reservedParameterNames.Where(reservedName =>
                !method.Parameters.AsImmutableArray().Any(parameter => string.Equals(parameter.Name, reservedName, StringComparison.Ordinal))));
        }

        // A stamp has no method parameter, so a predicate name must avoid it ignoring case even when
        // a parameter shares its exact spelling.
        if (stampParameterNames is not null)
        {
            usedNames.UnionWith(stampParameterNames);
            reservedIgnoringCase.UnionWith(stampParameterNames);
        }

        // Paging names are reserved after the filter above, because a C# parameter may use one (#543).
        string? offsetName = null;
        string? limitName = null;
        if (method.Operation == StoreOperation.SelectAllByPredicate && method.Pagination == Pagination.Offset)
        {
            offsetName = OffsetPagingParameterName(entity);
            limitName = LimitPagingParameterName(entity);
            reservedIgnoringCase.Add(offsetName);
            reservedIgnoringCase.Add(limitName);
        }

        foreach (var predicate in method.Predicates.AsImmutableArray())
        {
            if (predicate.OpenGroups < 0 || predicate.CloseGroups < 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PredicateStructureInvalid, method.Location?.ToLocation(), method.Name));
                return false;
            }

            groupDepth += predicate.OpenGroups;
            if (predicate.CloseGroups > groupDepth)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PredicateStructureInvalid, method.Location?.ToLocation(), method.Name));
                return false;
            }

            var column = FindColumn(entity, predicate.Field);
            if (column is null)
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.UnknownField, method.Location?.ToLocation(), method.Name, predicate.Field));
                return false;
            }

            var arity = SqlPredicate.ParameterArity(predicate.Op);
            int first;
            int second;
            if (named)
            {
                if (!TryResolveNamedParameters(predicate, arity, out first, out second))
                {
                    return false;
                }
            }
            else
            {
                if (paramIndex + arity > nonCancellationCount)
                {
                    context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PredicateParameterMismatch, method.Location?.ToLocation(), method.Name));
                    return false;
                }

                first = paramIndex;
                second = paramIndex + 1;
                if (arity > 0)
                {
                    positionalValueTypes.Add((predicate.Field, method.Parameters[first].ComparisonDisplay));
                }
            }

            if (predicate.IsOptional &&
                (arity != 1 || predicate.Op is SqlCompareOp.In or SqlCompareOp.NotIn || !method.Parameters[first].IsNullable))
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.OptionalPredicateInvalid, method.Location?.ToLocation(), method.Name, predicate.Field));
                return false;
            }

            // A JSON-path criterion ([InquiryWhere.JsonPath]) filters inside a JSON text column: the field
            // must be a plain string column (no value converter — the comparison value binds as text, not
            // through the column's converter) and the path must be a well-formed dotted object path. The
            // strict path grammar keeps the value safe to embed in a single-quoted SQL literal across every
            // dialect (no quote/escape hazard) and uniformly translatable (no array indices that PostgreSQL
            // would mistranslate). The operator-specific parameter checks below then enforce string
            // parameters, since the column is string-typed.
            if (predicate.JsonPath is { } jsonPath &&
                (column.Type.NonNullableDisplayName != "string" || column.Converter is not null ||
                 !IsWellFormedJsonPath(jsonPath)))
            {
                context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.JsonPathPredicateInvalid, method.Location?.ToLocation(), method.Name, predicate.Field));
                return false;
            }

            // Parameter names derive from the column property; a JSON-path criterion instead derives from
            // the path's leaf segment ("$.address.city" → "city") so the generated SQL binds @city rather
            // than @<column>, and two paths on the same column don't collide as @<column>/@<column>2.
            var paramBase = predicate.JsonPath is { } leafPath ? JsonPathParameterBase(leafPath, column.PropertyName) : column.PropertyName;
            // A JSON-path value is compared with extracted text, so it must not bind as the column's native JSON type.
            var usesProviderType = predicate.JsonPath is null;

            switch (predicate.Op)
            {
                case SqlCompareOp.IsNull:
                case SqlCompareOp.IsNotNull:
                    predicates.Add(ToSqlPredicate(predicate, column, null, null));
                    break;

                case SqlCompareOp.Between:
                case SqlCompareOp.NotBetween:
                    {
                        if (!ParameterMatchesColumn(method.Parameters[first], column) ||
                            !ParameterMatchesColumn(method.Parameters[second], column))
                        {
                            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PredicateParameterMismatch, method.Location?.ToLocation(), method.Name));
                            return false;
                        }

                        var lo = UniqueName(usedNames, reservedIgnoringCase, paramBase + "_lo");
                        var hi = UniqueName(usedNames, reservedIgnoringCase, paramBase + "_hi");
                        // SqlPredicate carries the bare logical name; SqlBuilder.RenderPredicate applies the
                        // dialect sigil (':' on Oracle, '@' elsewhere) when emitting the SQL. The runtime
                        // PredicateBinding keeps '@' — the binder is dialect-agnostic and FinalizeCommand
                        // reconciles the sigil on Oracle.
                        predicates.Add(ToSqlPredicate(predicate, column, lo, hi));
                        bindings.Add(new PredicateBinding("@" + lo, first, column, isCollection: false, usesProviderType: usesProviderType));
                        bindings.Add(new PredicateBinding("@" + hi, second, column, isCollection: false, usesProviderType: usesProviderType));
                        paramIndex += 2;
                        break;
                    }

                case SqlCompareOp.In:
                case SqlCompareOp.NotIn:
                    {
                        // IN/NOT IN match the collection element against the column's non-nullable type: a set
                        // of values to test membership against is never itself nullable.
                        var parameter = method.Parameters[first];
                        var element = parameter.ElementNonNullableComparisonDisplay;
                        if (element is null || element != column.Type.NonNullableDisplayName)
                        {
                            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PredicateInRequiresCollection, method.Location?.ToLocation(), method.Name, predicate.Field));
                            return false;
                        }

                        var name = UniqueName(usedNames, reservedIgnoringCase, paramBase);
                        predicates.Add(ToSqlPredicate(predicate, column, name, null));
                        // Unlike scalar bindings (which keep the runtime binder's '@' form and let Oracle's
                        // FinalizeCommand reconcile the sigil), IN/NOT IN route through InquiryInExpansion, which
                        // rewrites the command TEXT by locating the baked sentinel. That sentinel takes the
                        // dialect sigil (RenderIn/RenderNotIn → ParameterName), so the Expand name must match it
                        // exactly — ':name' on Oracle, '@name' elsewhere. FinalizeCommand only renames
                        // parameters, not the text, so it cannot bridge a mismatch here. NOT IN always uses the
                        // sentinel path (isNegatedCollection) so its empty-collection rewrite is dialect-uniform.
                        bindings.Add(new PredicateBinding(sqlBuilder.ParameterName(name), first, column,
                            isCollection: true, isNegatedCollection: predicate.Op == SqlCompareOp.NotIn,
                            elementIsNullable: parameter.ElementIsNullable, usesProviderType: usesProviderType));
                        if (predicate.Op == SqlCompareOp.In)
                        {
                            var usesJson = sqlBuilder.UsesJsonInList(predicate.InListBinding);
                            predicates[predicates.Count - 1].UsesJsonCollection = usesJson;
                            bindings[bindings.Count - 1].UsesJsonCollection = usesJson;
                            positiveIns.Add((bindings[bindings.Count - 1], predicates[predicates.Count - 1], paramBase));
                        }

                        paramIndex += 1;
                        hasIn = true;
                        break;
                    }

                case SqlCompareOp.Like:
                case SqlCompareOp.NotLike:
                    {
                        if (column.Type.NonNullableDisplayName != "string" ||
                            !ParameterMatchesColumn(method.Parameters[first], column))
                        {
                            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PredicateParameterMismatch, method.Location?.ToLocation(), method.Name));
                            return false;
                        }

                        var name = UniqueName(usedNames, reservedIgnoringCase, paramBase);
                        predicates.Add(ToSqlPredicate(predicate, column, name, null));
                        bindings.Add(new PredicateBinding("@" + name, first, column, isCollection: false, usesProviderType: usesProviderType));
                        paramIndex += 1;
                        break;
                    }

                default:
                    {
                        if (!(predicate.IsOptional
                            ? ParameterMatchesColumnIgnoringNullability(method.Parameters[first], column)
                            : ParameterMatchesColumn(method.Parameters[first], column)))
                        {
                            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PredicateParameterMismatch, method.Location?.ToLocation(), method.Name));
                            return false;
                        }

                        var name = UniqueName(usedNames, reservedIgnoringCase, paramBase);
                        predicates.Add(ToSqlPredicate(predicate, column, name, null));
                        bindings.Add(new PredicateBinding("@" + name, first, column, isCollection: false, usesProviderType: usesProviderType));
                        paramIndex += 1;
                        break;
                    }
            }

            groupDepth -= predicate.CloseGroups;
        }

        if ((!named && paramIndex != nonCancellationCount) || groupDepth != 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                groupDepth == 0 ? InquiryDiagnosticDescriptors.PredicateParameterMismatch : InquiryDiagnosticDescriptors.PredicateStructureInvalid,
                method.Location?.ToLocation(), method.Name));
            return false;
        }

        if (named)
        {
            for (var i = 0; i < nonCancellationCount; i++)
            {
                if (!boundIndexes.Contains(i) && setParameterIndexes?.Contains(i) != true)
                {
                    return FailNamed($"parameter '{method.Parameters[i].Name}' is not bound by any criterion.");
                }
            }
        }
        else
        {
            ReportPositionalSameType();
        }

        AllocateScalarInLists();
        plan = new ResolvedPredicatePlan(predicates, bindings, hasIn)
        {
            OffsetParameterName = offsetName,
            LimitParameterName = limitName,
        };
        return true;

        // Element names are allocated after every criterion name, so existing bind names never move.
        // NOT IN expansion picks element names at run time and cannot see these, so such methods keep the
        // collection transport for every list length.
        void AllocateScalarInLists()
        {
            if (sqlBuilder.ScalarInListMaxLength <= 0 || bindings.Any(static binding => binding.IsNegatedCollection))
            {
                return;
            }

            foreach (var (binding, sqlPredicate, nameBase) in positiveIns)
            {
                var maxLength = sqlBuilder.GetScalarInListMaxLength(binding.UsesJsonCollection);
                if (maxLength <= 0 || !sqlBuilder.CanBindInListAsScalars(binding.Column))
                {
                    continue;
                }

                var sqlNames = new string[maxLength];
                var runtimeNames = new string[maxLength];
                for (var i = 0; i < maxLength; i++)
                {
                    var logical = AllocateElementName(nameBase + "_in" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    sqlNames[i] = sqlBuilder.ParameterName(logical);
                    runtimeNames[i] = sqlBuilder.RuntimeParameterNameFromSql(sqlNames[i]);
                }

                var buckets = new List<string>();
                for (var bucket = 1; bucket <= maxLength; bucket <<= 1)
                {
                    buckets.Add(sqlBuilder.RenderInScalarFragment(sqlPredicate, sqlNames, bucket));
                }

                binding.ScalarList = new ScalarInListPlan(sqlBuilder.RenderInCollectionFragment(sqlPredicate), runtimeNames, buckets);
            }
        }

        // SQL Server and MySQL compare parameter names ignoring case, so a new name avoids every name that way.
        string AllocateElementName(string candidate)
        {
            var name = candidate;
            var suffix = 2;
            while (reservedIgnoringCase.Contains(name) || usedNames.Any(used => string.Equals(used, name, StringComparison.OrdinalIgnoreCase)))
            {
                name = candidate + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                suffix++;
            }

            usedNames.Add(name);
            return name;
        }

        bool TryResolveNamedParameters(PredicateData predicate, int arity, out int lower, out int upper)
        {
            lower = -1;
            upper = -1;
            if (NamedCriterionShapeError(method, predicate) is { } error)
            {
                return FailNamed(error);
            }

            return arity == 0 ||
                (TryFindParameter(predicate.Parameter!, predicate.Field, out lower) &&
                (arity == 1 || TryFindParameter(predicate.UpperParameter!, predicate.Field, out upper)));
        }

        bool TryFindParameter(string name, string field, out int index)
        {
            index = IndexOfParameter(method, name);
            if (index >= nonCancellationCount)
            {
                return FailNamed($"the criterion on '{field}' names '{name}', a paging or cancellation parameter. Those parameters stay trailing and positional.");
            }

            if (setParameterIndexes?.Contains(index) == true)
            {
                return FailNamed($"the criterion on '{field}' names '{name}', which already supplies an update value.");
            }

            return boundIndexes.Add(index) ||
                FailNamed($"parameter '{name}' is bound by more than one criterion.");
        }

        bool FailNamed(string reason)
        {
            context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.NamedPredicateBindingInvalid,
                method.Location?.ToLocation(), method.Name, reason));
            return false;
        }

        void ReportPositionalSameType()
        {
            for (var i = 0; i < positionalValueTypes.Count; i++)
            {
                for (var j = i + 1; j < positionalValueTypes.Count; j++)
                {
                    if (positionalValueTypes[i].Type == positionalValueTypes[j].Type)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(InquiryDiagnosticDescriptors.PositionalPredicateParametersShareType,
                            method.Location?.ToLocation(), method.Name, positionalValueTypes[i].Field, positionalValueTypes[j].Field, positionalValueTypes[i].Type));
                        return;
                    }
                }
            }
        }

        static SqlPredicate ToSqlPredicate(PredicateData source, ColumnData column, string? parameterName, string? parameterNameHi)
            => new(column, source.Op, parameterName, parameterNameHi, source.IsOr, source.JsonPath,
                source.OpenGroups, source.CloseGroups, source.IsNegated, source.IsOptional);
    }

    private static bool ParameterMatchesColumn(ParameterData parameter, ColumnData column)
        => parameter.ComparisonDisplay == column.Type.DisplayName;

    private static bool UsesNamedPredicateBinding(StoreMethodData method)
        => method.Predicates.AsImmutableArray().Any(static predicate => predicate.Parameter is not null || predicate.UpperParameter is not null);

    private static int IndexOfParameter(StoreMethodData method, string name)
    {
        for (var i = 0; i < method.Parameters.Count; i++)
        {
            if (string.Equals(method.Parameters[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Returns the INQ109 reason for a named criterion whose names do not fit its operator or the method,
    /// or null. A set-based update runs this before it infers update values from the unnamed parameters.
    /// </summary>
    private static string? NamedCriterionShapeError(StoreMethodData method, PredicateData predicate)
    {
        var arity = SqlPredicate.ParameterArity(predicate.Op);
        if (arity == 0)
        {
            return predicate.Parameter is null && predicate.UpperParameter is null
                ? null
                : $"the criterion on '{predicate.Field}' uses {predicate.Op}, which takes no parameter. Remove Parameter and UpperParameter.";
        }

        if (predicate.Parameter is null)
        {
            return $"the criterion on '{predicate.Field}' names no parameter. When one criterion sets Parameter, every criterion that takes a value must set it.";
        }

        if (arity == 2 && predicate.UpperParameter is null)
        {
            return $"the criterion on '{predicate.Field}' uses {predicate.Op}, which needs UpperParameter for the upper bound.";
        }

        if (arity == 1 && predicate.UpperParameter is not null)
        {
            return $"the criterion on '{predicate.Field}' sets UpperParameter, which only Between and NotBetween accept.";
        }

        var names = arity == 1 ? new[] { predicate.Parameter } : new[] { predicate.Parameter, predicate.UpperParameter! };
        var unknown = names.FirstOrDefault(name => IndexOfParameter(method, name) < 0);
        return unknown is null
            ? null
            : $"the criterion on '{predicate.Field}' names parameter '{unknown}', which the method does not declare.";
    }

    private static bool ParameterMatchesColumnIgnoringNullability(ParameterData parameter, ColumnData column)
        => parameter.NonNullableComparisonDisplay == column.Type.NonNullableDisplayName;

    /// <summary>
    /// Names the modified-* stamp parameters of a <c>StampModified</c> update. Each takes its property
    /// name unless that matches a SET or filter parameter ignoring case, because SQL Server and MySQL
    /// compare parameter names that way.
    /// </summary>
    private static List<StampBinding> ResolveStampBindings(
        EntityData entity,
        IReadOnlyList<ColumnData> setColumns,
        IReadOnlyList<SetBinding> setBindings)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        taken.UnionWith(setBindings.Count > 0
            ? setBindings.Select(static binding => binding.SqlParameterName.Substring(1))
            : setColumns.Select(static column => column.PropertyName));
        taken.UnionWith(entity.Columns.AsImmutableArray().Select(static column => column.GlobalFilterParameterName).OfType<string>());

        var stamps = new List<StampBinding>();
        foreach (var column in entity.Columns.AsImmutableArray())
        {
            if (!(column.IsModifiedAt || column.IsModifiedBy) || !IsSettableColumn(column))
            {
                continue;
            }

            var name = column.PropertyName;
            var suffix = 2;
            while (!taken.Add(name))
            {
                name = column.PropertyName + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                suffix++;
            }

            stamps.Add(new StampBinding(column, name));
        }

        return stamps;
    }

    /// <summary>
    /// The SQL bind name for a SET-expression parameter. It is the parameter name unless that equals a
    /// filter bind name ignoring case (#288); then a numbered name that no column, parameter, filter
    /// or earlier SET binding uses.
    /// </summary>
    private static string SetExpressionSqlName(
        string name,
        EntityData entity,
        StoreMethodData method,
        IEnumerable<SetBinding> assigned)
    {
        if (!IsFilterParameterName(name))
        {
            return name;
        }

        var suffix = 2;
        string candidate;
        do
        {
            candidate = name + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            suffix++;
        }
        while (IsFilterParameterName(candidate) ||
            entity.Columns.AsImmutableArray().Any(column => SameName(column.PropertyName, candidate)) ||
            method.Parameters.AsImmutableArray().Any(parameter => SameName(parameter.Name, candidate)) ||
            assigned.Any(binding => SameName(binding.SqlParameterName.Substring(1), candidate)));

        return candidate;

        bool IsFilterParameterName(string value)
            => entity.Columns.AsImmutableArray().Any(column => SameName(column.GlobalFilterParameterName, value));

        static bool SameName(string? left, string right)
            => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static string UniqueName(HashSet<string> used, HashSet<string> reserved, string candidate)
    {
        // A name moved off a reserved name must not match any other name ignoring case, and later
        // names must avoid it too. Names that never touch the reserved set follow the old rule.
        var moved = reserved.Contains(candidate);
        if (!moved && used.Add(candidate))
        {
            return candidate;
        }

        var suffix = 2;
        string next;
        while (true)
        {
            next = candidate + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            suffix++;
            if (reserved.Contains(next))
            {
                moved = true;
                continue;
            }

            if (moved && used.Any(name => string.Equals(name, next, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (used.Add(next))
            {
                break;
            }
        }

        if (moved)
        {
            reserved.Add(next);
        }

        return next;
    }

    /// <summary>
    /// Derives a readable parameter base name from a JSON path's leaf segment (e.g. <c>$.address.city</c>
    /// → <c>city</c>), keeping only identifier characters. Falls back to <paramref name="fallback"/> (the
    /// column property name) when the leaf yields no usable identifier.
    /// </summary>
    private static string JsonPathParameterBase(string jsonPath, string fallback)
    {
        var lastDot = jsonPath.LastIndexOf('.');
        var leaf = lastDot >= 0 ? jsonPath.Substring(lastDot + 1) : jsonPath;
        var sb = new System.Text.StringBuilder(leaf.Length);
        foreach (var ch in leaf.Where(static c => char.IsLetterOrDigit(c) || c == '_'))
        {
            sb.Append(ch);
        }

        var name = sb.ToString();
        // A parameter base must start with a letter or underscore (a digit-leading leaf falls back).
        return name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') ? name : fallback;
    }

    /// <summary>
    /// Validates an <c>[InquiryWhere.JsonPath]</c> value against the v1 grammar: a dotted object path
    /// <c>$.a.b</c> whose segments are unquoted identifiers — each starts with a letter or <c>_</c> and
    /// continues with letters, digits or <c>_</c>. This is the cross-dialect subset that needs no quoting
    /// in any engine's JSON-path syntax (SQL Server / MySQL / Oracle require quoting for hyphenated or
    /// digit-leading keys, which v1 doesn't emit). Rejecting everything else — quotes, brackets/array
    /// indices, hyphens, digit-leading segments, empty/trailing segments, bare <c>$</c> — keeps the path
    /// safe to embed in a single-quoted SQL literal and uniformly translatable to PostgreSQL's
    /// <c>#&gt;&gt;</c> text-path form. Those cases are out of v1 scope rather than silently mis-handled.
    /// </summary>
    private static bool IsWellFormedJsonPath(string path)
    {
        // Must start with "$." and carry at least one segment after it.
        if (path.Length < 3 || path[0] != '$' || path[1] != '.')
        {
            return false;
        }

        var atSegmentStart = true; // just consumed a '.', so the next char begins a segment
        for (var i = 2; i < path.Length; i++)
        {
            var ch = path[i];
            if (ch == '.')
            {
                if (atSegmentStart)
                {
                    return false; // empty segment ("..", trailing dot)
                }

                atSegmentStart = true;
            }
            else if (atSegmentStart)
            {
                if (!IsJsonIdentifierStart(ch))
                {
                    return false; // digit-leading, hyphen, quote, bracket, whitespace, …
                }

                atSegmentStart = false;
            }
            else if (!IsJsonIdentifierPart(ch))
            {
                return false;
            }
        }

        return !atSegmentStart; // must not end on a dangling '.'
    }

    private static bool IsJsonIdentifierStart(char ch)
        => (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || ch == '_';

    private static bool IsJsonIdentifierPart(char ch)
        => IsJsonIdentifierStart(ch) || (ch >= '0' && ch <= '9');

    private static bool HasSupportedParameters(StoreMethodData method, EntityData entity, IReadOnlyList<ColumnData> fieldColumns)
    {
        var parameters = method.Parameters;
        if (parameters.Count == 0 || !parameters[parameters.Count - 1].IsCancellationToken)
        {
            return false;
        }

        var nonCancellationCount = parameters.Count - 1;

        return method.Operation switch
        {
            StoreOperation.SelectAll or StoreOperation.SelectAllEager or StoreOperation.Count or StoreOperation.Aggregate
                or StoreOperation.SelectTopByOrder or StoreOperation.GroupCount => parameters.Count == 1,
            StoreOperation.FullTextSearch => parameters.Count == 2 && parameters[0].ComparisonDisplay == "string",
            StoreOperation.InsertAll or StoreOperation.UpdateAll => parameters.Count == 2 && IsEnumerableOfEntity(parameters[0], entity),
            StoreOperation.BulkInsert =>
                (parameters.Count == 2 ||
                    (parameters.Count == 3 && parameters[1].ComparisonDisplay == "global::Inquiry.BulkCopy.InquiryBulkInsertOptions")) &&
                IsEnumerableOfEntity(parameters[0], entity),
            // DeleteAll is an explicit table-wide operation and takes no target parameters.
            StoreOperation.DeleteAll => parameters.Count == 1,
            StoreOperation.SelectOneByKey or StoreOperation.SelectOneByKeyEager or StoreOperation.RestoreOneByKey =>
                MatchesPositionalColumns(method, nonCancellationCount, entity.Keys.AsImmutableArray()),
            // a concurrency-checked DELETE takes the whole entity (so the expected token value
            // binds, symmetric with UPDATE); a plain DELETE on a non-token entity stays key-positional.
            StoreOperation.DeleteOneByKey =>
                entity.ConcurrencyToken is not null
                    ? parameters.Count == 2 && parameters[0].ComparisonDisplay == entity.FullyQualifiedName
                    : MatchesPositionalColumns(method, nonCancellationCount, entity.Keys.AsImmutableArray()),
            StoreOperation.SelectAllByField or StoreOperation.SelectOneByField =>
                fieldColumns.Count > 0 && MatchesPositionalColumns(method, nonCancellationCount, fieldColumns),
            StoreOperation.Insert or StoreOperation.Update or StoreOperation.Upsert =>
                parameters.Count == 2 && parameters[0].ComparisonDisplay == entity.FullyQualifiedName,
            StoreOperation.StoredProcedure => true,
            _ => false,
        };
    }

    private static bool MatchesPositionalColumns(StoreMethodData method, int nonCancellationCount, IReadOnlyList<ColumnData> columns)
    {
        if (nonCancellationCount != columns.Count)
        {
            return false;
        }

        for (var i = 0; i < columns.Count; i++)
        {
            // ColumnData.Type.DisplayName and ParameterData.ComparisonDisplay are both
            // FullyQualifiedFormat, so string equality matches SymbolEqualityComparer.Default here.
            if (method.Parameters[i].ComparisonDisplay != columns[i].Type.DisplayName)
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, EntityData> BuildRelationChildEntities(EntityData entity, IReadOnlyDictionary<string, EntityData> entities)
    {
        var result = new Dictionary<string, EntityData>();
        foreach (var relation in entity.Relations)
        {
            if (entities.TryGetValue(relation.ChildEntityFullyQualifiedName, out var child))
            {
                result[relation.PropertyName] = child;
            }
        }

        return result;
    }

    /// <summary>Maps each many-to-many relation property to its mapped junction (link) entity.</summary>
    private static Dictionary<string, EntityData> BuildRelationJunctionEntities(EntityData entity, IReadOnlyDictionary<string, EntityData> entities)
    {
        var result = new Dictionary<string, EntityData>();
        foreach (var relation in entity.Relations)
        {
            if (relation.IsManyToMany && relation.JunctionEntityFullyQualifiedName is { } fqn && entities.TryGetValue(fqn, out var junction))
            {
                result[relation.PropertyName] = junction;
            }
        }

        return result;
    }

    /// <summary>
    /// True when the junction's named child foreign keys pair one-for-one with the related entity's key
    /// columns: same count, each name resolving to a mapped junction column, names distinct, and each
    /// foreign key carrying the same model type as the key column it sits opposite.
    /// </summary>
    /// <remarks>
    /// The pairing is positional — foreign key <c>i</c> references key column <c>i</c> — and both the SQL
    /// correlation and the in-memory tuple lookup follow it, so a mis-paired list is not a compile error
    /// but a silently wrong join. Matching types is what catches a transposed list; two components of the
    /// same type stay indistinguishable, which is why the attribute documents that order matters.
    /// Type equality also keeps the generated dictionary key and its lookup assignment-compatible, so a
    /// mismatch surfaces here rather than as an unattributable error inside generated code.
    /// </remarks>
    internal static bool JunctionForeignKeysPairWithChildKeys(
        EntityData junction,
        EntityData child,
        EquatableArray<string> foreignKeyNames)
    {
        if (foreignKeyNames.Count == 0 || foreignKeyNames.Count != child.Keys.Count)
        {
            return false;
        }

        // Distinctness and type pairing apply only to a composite key. At arity 1 there is nothing to
        // transpose, so neither rule can catch anything — and the type rule would REJECT a mapping that
        // has always worked, a junction foreign key narrower than the key it references (int against a
        // long key: the SQL comparison is fine everywhere and TryGetValue binds by implicit widening).
        var pairwise = foreignKeyNames.Count > 1;

        for (var i = 0; i < foreignKeyNames.Count; i++)
        {
            if (pairwise)
            {
                for (var j = i + 1; j < foreignKeyNames.Count; j++)
                {
                    if (string.Equals(foreignKeyNames[i], foreignKeyNames[j], StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
            }

            var foreignKey = FindRelationColumn(junction, foreignKeyNames[i]);
            if (foreignKey is null)
            {
                return false;
            }

            if (pairwise &&
                !string.Equals(
                    foreignKey.Type.NonNullableDisplayName,
                    child.Keys[i].Type.NonNullableDisplayName,
                    StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves a foreign-key name from <c>[InquiryRelation]</c> or <c>[InquiryManyToMany]</c> to a mapped
    /// column. The name must equal the C# property name exactly.
    /// </summary>
    /// <remarks>
    /// Validation, the generated SQL, and parameter binding all use this one rule. A looser match here let
    /// the SQL use a column that validation had rejected, with a parameter the binder named differently.
    /// </remarks>
    internal static ColumnData? FindRelationColumn(EntityData entity, string propertyName)
        => entity.Columns.AsImmutableArray().FirstOrDefault(column => string.Equals(column.PropertyName, propertyName, StringComparison.Ordinal));

    /// <summary>A foreign-key column and the key column it is joined to.</summary>
    internal sealed record RelationKeyPair(EntityData ForeignKeyOwner, ColumnData ForeignKey, EntityData KeyOwner, ColumnData Key);

    /// <summary>
    /// Returns the first foreign-key/key pair of a relation whose stored values cannot match, or
    /// <see langword="null"/>. Pairs that do not resolve are skipped; other diagnostics report them.
    /// </summary>
    /// <remarks>
    /// The join compares stored values, so the same CLR type is not enough. An enum stored as text never
    /// equals the same enum stored as a number, and two converters can store one model value in two ways.
    /// Both shapes compiled and then matched no rows. Joining across different converters is not
    /// supported in 1.0, so two different converters are rejected rather than reconciled.
    /// </remarks>
    internal static RelationKeyPair? FindKeyStorageMismatch(
        EntityData entity, RelationData relation, EntityData child, EntityData? junction, SqlBuilder sqlBuilder)
        => RelationKeyPairs(entity, relation, child, junction)
            .FirstOrDefault(pair => !KeyStorageMatches(pair.ForeignKey, pair.Key, sqlBuilder));

    /// <summary>
    /// Returns the first foreign-key/key pair where one column converts an enum to a numeric type
    /// and the other stores the same enum with no converter, or <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// The converter's signature does not show if it changes the stored numbers. If it does, the join
    /// misses rows. If it only validates or narrows the value without changing the numbers, the join
    /// works. So this is a warning (INQ124), and the relation is still generated.
    /// </remarks>
    internal static RelationKeyPair? FindOneSidedEnumConverter(
        EntityData entity, RelationData relation, EntityData child, EntityData? junction)
        => RelationKeyPairs(entity, relation, child, junction).FirstOrDefault(static pair =>
        {
            var converted = pair.ForeignKey.Converter is not null ? pair.ForeignKey : pair.Key;
            var plain = pair.ForeignKey.Converter is not null ? pair.Key : pair.ForeignKey;
            return converted.Converter is { } converter && plain.Converter is null &&
                plain.Type.IsEnum && !plain.EnumAsString &&
                string.Equals(plain.Type.NonNullableDisplayName, converted.Type.NonNullableDisplayName, StringComparison.Ordinal) &&
                IsNumericSpecialType(converter.ProviderSpecialType);
        });

    private static IEnumerable<RelationKeyPair> RelationKeyPairs(
        EntityData entity, RelationData relation, EntityData child, EntityData? junction)
    {
        if (relation.IsManyToMany)
        {
            if (junction is null)
            {
                yield break;
            }

            if (entity.Keys.Count == 1 &&
                FindRelationColumn(junction, relation.JunctionParentForeignKeyProperty ?? string.Empty) is { } parentForeignKey)
            {
                yield return new RelationKeyPair(junction, parentForeignKey, entity, entity.Keys[0]);
            }

            var names = relation.JunctionChildForeignKeyProperties;
            for (var i = 0; i < names.Count && i < child.Keys.Count; i++)
            {
                if (FindRelationColumn(junction, names[i]) is { } childForeignKey)
                {
                    yield return new RelationKeyPair(junction, childForeignKey, child, child.Keys[i]);
                }
            }

            yield break;
        }

        var foreignKeyOwner = relation.IsCollection ? child : entity;
        var keyOwner = relation.IsCollection ? entity : child;
        if (keyOwner.Keys.Count == 1 &&
            FindRelationColumn(foreignKeyOwner, relation.ForeignKeyProperty) is { } foreignKey)
        {
            yield return new RelationKeyPair(foreignKeyOwner, foreignKey, keyOwner, keyOwner.Keys[0]);
        }
    }

    /// <remarks>
    /// Only certain mismatches are rejected. A converter on one side only is valid when its provider
    /// value equals the other column's stored value, and typed IDs rely on that. Whether a Guid converted
    /// to text equals a native Guid depends on the provider, so the dialect decides.
    /// </remarks>
    private static bool KeyStorageMatches(ColumnData foreignKey, ColumnData key, SqlBuilder sqlBuilder)
    {
        if (foreignKey.Converter is { } foreignKeyConverter && key.Converter is { } keyConverter)
        {
            return string.Equals(foreignKeyConverter.ConverterTypeDisplay, keyConverter.ConverterTypeDisplay, StringComparison.Ordinal);
        }

        if (foreignKey.Converter is not null || key.Converter is not null)
        {
            // An explicit SqlType replaces the dialect's column type, so the stored type is not known.
            return !string.IsNullOrEmpty(foreignKey.SqlType) || !string.IsNullOrEmpty(key.SqlType) ||
                !sqlBuilder.KeyTypesNeverMatch(foreignKey.TypeClass, key.TypeClass);
        }

        if (foreignKey.EnumAsString == key.EnumAsString)
        {
            return true;
        }

        // Enum names stored as text never equal a stored number. Against plain text they can match.
        var other = foreignKey.EnumAsString ? key : foreignKey;
        return !(other.Type.IsEnum || IsNumericSpecialType(other.Type.SpecialType));
    }

    private static bool IsNumericSpecialType(SpecialType specialType)
        => specialType is
            SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Decimal or SpecialType.System_Single or SpecialType.System_Double;

    /// <summary>
    /// Describes the first junction foreign key whose declared <c>[InquiryForeignKey]</c> target
    /// contradicts the key it is paired with, or returns <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// Junction keys pair by position, and two key columns of one type cannot be told apart by type. A
    /// declared target can tell them apart. Only that explicit metadata is used: a foreign key without it
    /// keeps the documented positional meaning, and names are never compared, because matching property
    /// or column names would reject valid legacy schemas.
    /// </remarks>
    internal static string? DescribeJunctionTargetConflict(
        EntityData entity, RelationData relation, EntityData junction, EntityData child)
    {
        if (entity.Keys.Count == 1 &&
            FindRelationColumn(junction, relation.JunctionParentForeignKeyProperty ?? string.Empty) is { } parentForeignKey &&
            DescribeTargetConflict(parentForeignKey, entity, entity.Keys[0], child) is { } parentConflict)
        {
            return parentConflict;
        }

        var names = relation.JunctionChildForeignKeyProperties;
        for (var i = 0; i < names.Count && i < child.Keys.Count; i++)
        {
            if (FindRelationColumn(junction, names[i]) is { } childForeignKey &&
                DescribeTargetConflict(childForeignKey, child, child.Keys[i], entity) is { } childConflict)
            {
                return childConflict;
            }
        }

        return null;
    }

    private static string? DescribeTargetConflict(
        ColumnData foreignKey, EntityData pairedEntity, ColumnData pairedKey, EntityData otherEntity)
    {
        if (foreignKey.ForeignKeyTable is not { } table)
        {
            return null;
        }

        // Checked first so that a self-referencing association, where both sides are one table, is
        // judged by the referenced column alone.
        var conflict = DeclaresTargetTable(foreignKey, pairedEntity)
            ? foreignKey.ForeignKeyColumn is { } column &&
                !string.Equals(column, pairedKey.ColumnName, StringComparison.OrdinalIgnoreCase)
            : DeclaresTargetTable(foreignKey, otherEntity);
        if (!conflict)
        {
            return null;
        }

        var target = foreignKey.ForeignKeyColumn is { } targetColumn ? table + "." + targetColumn : table;
        return $"'{foreignKey.PropertyName}' declares a foreign key to '{target}', but the relation pairs it with "
            + $"'{pairedEntity.TableName}.{pairedKey.ColumnName}'.";
    }

    private static bool DeclaresTargetTable(ColumnData foreignKey, EntityData entity)
        => string.Equals(foreignKey.ForeignKeyTable, entity.TableName, StringComparison.OrdinalIgnoreCase) &&
            (foreignKey.ForeignKeySchema is null || entity.Schema is null ||
                string.Equals(foreignKey.ForeignKeySchema, entity.Schema, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Validates a select's <c>Exclude</c> names (INQ123). The read must keep every column that
    /// identifies the row, guards a later write, filters the active rows, or that the SQL or the
    /// materializer needs, so excluding one of those is an error rather than a silently wrong read.
    /// </summary>
    private static bool TryValidateExcludedColumns(EmissionCollector context, StoreMethodData method, EntityData entity, ISet<string>? incomingRelationKeys)
    {
        bool Reject(string name, string reason)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                InquiryDiagnosticDescriptors.SelectExcludeInvalid, method.Location?.ToLocation(), method.Name, name, reason));
            return false;
        }

        if (method.ResultElementTypeFqn is not null && method.ResultElementTypeFqn != entity.FullyQualifiedName)
        {
            return Reject(method.ExcludedColumnNames[0],
                "the method returns a projection, which already reads only its own columns");
        }

        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in method.ExcludedColumnNames)
        {
            var ambiguous = false;
            var column = string.IsNullOrWhiteSpace(name) ? null : ResolveExcludedColumn(entity, name, out ambiguous);
            if (column is null)
            {
                return Reject(name, ambiguous
                    ? $"the name matches more than one column of entity '{entity.Name}'. Use the property name exactly, as nameof gives it"
                    : $"entity '{entity.Name}' has no mapped property or column with that name");
            }

            if (!excluded.Add(column.PropertyName))
            {
                return Reject(name, "the column is listed more than once");
            }

            if (GetExcludeRejection(method, entity, column) is { } reason)
            {
                return Reject(name, reason);
            }

            if (incomingRelationKeys?.Contains(column.PropertyName) == true)
            {
                return Reject(name, "it is a foreign key that a relation on another entity joins on");
            }
        }

        // Only a keyless view can reach this, because a table keeps its key column.
        if (excluded.Count == entity.Columns.Count)
        {
            return Reject(method.ExcludedColumnNames[0], "no column would remain to select");
        }

        return true;
    }

    /// <summary>
    /// Resolves one <c>Exclude</c> name. An exact property name wins, because <c>nameof</c> gives one.
    /// Otherwise the name must match exactly one property or mapped column name, ignoring case.
    /// </summary>
    internal static ColumnData? ResolveExcludedColumn(EntityData entity, string name, out bool ambiguous)
    {
        ambiguous = false;
        var exact = FindRelationColumn(entity, name);
        return exact ?? FindUniqueColumn(entity, name, out ambiguous);
    }

    private static string? GetExcludeRejection(StoreMethodData method, EntityData entity, ColumnData column)
    {
        if (column.IsKey)
        {
            return "it is a key column";
        }

        if (column.IsConcurrencyToken)
        {
            return "it is the concurrency token, which a later update or delete must send back";
        }

        if (column.SoftDelete != SoftDeleteKind.None)
        {
            return "it is the soft-delete column";
        }

        if (column.IsGlobalFilter)
        {
            return "it is a global-filter column";
        }

        if (column.IsRequiredMember)
        {
            return "the property is a required member, which the materializer must set";
        }

        if (entity.Relations.AsImmutableArray().Any(relation => !relation.IsCollection && !relation.IsManyToMany &&
            string.Equals(relation.ForeignKeyProperty, column.PropertyName, StringComparison.Ordinal)))
        {
            return "it is the foreign key of a relation";
        }

        return method.OrderBy.AsImmutableArray().Any(order => FindColumn(entity, order.Field) == column)
            ? "the method orders by it"
            : null;
    }

    private static ColumnData? FindColumn(EntityData entity, string nameOrColumn)
        => entity.Columns.AsImmutableArray().FirstOrDefault(column =>
            string.Equals(column.PropertyName, nameOrColumn, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(column.ColumnName, nameOrColumn, StringComparison.OrdinalIgnoreCase));

    private static ColumnData? FindUniqueColumn(EntityData entity, string nameOrColumn, out bool ambiguous)
    {
        ColumnData? match = null;
        ambiguous = false;
        foreach (var column in entity.Columns.AsImmutableArray())
        {
            if (!string.Equals(column.PropertyName, nameOrColumn, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(column.ColumnName, nameOrColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (match is not null && !string.Equals(match.PropertyName, column.PropertyName, StringComparison.Ordinal))
            {
                ambiguous = true;
                return null;
            }

            match = column;
        }

        return match;
    }

    /// <summary>
    /// Builds a junction context whose select list is just the parent foreign key followed by the child
    /// foreign keys, in that order — the ordinals the grid eager loader reads (parent at 0, child key
    /// components from 1). Shaped like a projection context: a subset column list drops the soft-delete
    /// and global-filter columns, so those are handed over separately to keep the active-row predicate
    /// byte-identical to the full-column context's.
    /// </summary>
    private static SqlBuildContext JunctionKeyProjectionContext(
        SqlBuilder sqlBuilder, EntityData junction, ColumnData parentForeignKey, ColumnData[] childForeignKeys)
    {
        var projection = new List<IColumn>(childForeignKeys.Length + 1) { parentForeignKey };
        foreach (var childForeignKey in childForeignKeys)
        {
            projection.Add(childForeignKey);
        }

        // SqlBuildContext concatenates the detected and supplied global-filter columns rather than
        // unioning them, so a foreign key that is itself a global filter must not be passed twice —
        // that would emit its predicate term twice. (The soft-delete column needs no such guard: the
        // context prefers the detected one with ??.)
        var supplied = new List<IColumn>();
        foreach (var column in junction.Columns.AsImmutableArray())
        {
            if (column.IsGlobalFilter && !IsProjected(column))
            {
                supplied.Add(column);
            }
        }

        return new SqlBuildContext(sqlBuilder, junction.Schema, junction.TableName, projection,
            softDeletePredicateColumn: junction.SoftDeleteColumn,
            globalFilterPredicateColumns: supplied);

        bool IsProjected(ColumnData column)
            => projection.Any(projected => string.Equals(column.PropertyName, projected.PropertyName, StringComparison.Ordinal));
    }

    private static List<IColumn> ToColumnList(EquatableArray<ColumnData> columns)
    {
        var list = new List<IColumn>(columns.Count);
        foreach (var column in columns.AsImmutableArray())
        {
            list.Add(column);
        }

        return list;
    }

    private static List<IColumn> ToColumnList(IReadOnlyList<ColumnData> columns)
    {
        var list = new List<IColumn>(columns.Count);
        foreach (var column in columns)
        {
            list.Add(column);
        }

        return list;
    }

    /// <summary>
    /// The SET list of a <c>StampModified</c> update: the method's own assignments, then one
    /// parameter per stamped column. Plain SET columns render as they do without stamps.
    /// </summary>
    private static List<SqlSetAssignment> StampedSetAssignments(
        SqlBuilder sqlBuilder,
        IReadOnlyList<ColumnData> setColumns,
        ResolvedPredicatePlan plan)
    {
        var assignments = plan.SetAssignments.Count > 0
            ? plan.SetAssignments.ToList()
            : setColumns.Select(column => new SqlSetAssignment(column, sqlBuilder.ParameterName(column.PropertyName))).ToList();
        foreach (var stamp in plan.StampBindings)
        {
            assignments.Add(new SqlSetAssignment(stamp.Column, sqlBuilder.ParameterName(stamp.SqlParameterName)));
        }

        return assignments;
    }

    private static void AppendConstSql(StringBuilder source, string fieldName, string sql)
    {
        source.AppendLine($"    private const string {fieldName} = \"{GeneratorHelpers.Escape(sql)}\";");
    }

    /// <summary>
    /// Builds and emits a SQL const when <paramref name="needed"/>. Returns null when the const was
    /// emitted (supported) or not needed; returns the <see cref="System.NotSupportedException"/> message
    /// when the active dialect cannot emit the operation — the caller then degrades the affected methods
    /// to throwing stubs (INQ039) rather than aborting the whole generator.
    /// </summary>
    private static string? TryBuildDegradableConst(
        StringBuilder source,
        Dictionary<string, string> generatedSql,
        string fieldName,
        bool needed,
        System.Func<string> build)
    {
        if (!needed)
        {
            return null;
        }

        try
        {
            var sql = build();
            AppendConstSql(source, fieldName, sql);
            generatedSql[fieldName] = sql;
            return null;
        }
        catch (System.NotSupportedException ex)
        {
            return ex.Message;
        }
    }

    // Returns the INQ039 reason when the provider cannot limit this locked shape to two rows correctly.
    private static string? TryBuildSelectOneByFieldSql(out string sql, SqlBuilder sqlBuilder, SqlBuildContext context, StoreMethodData method, IReadOnlyList<ColumnData> fieldColumns)
    {
        try
        {
            sql = sqlBuilder.BuildSelectOneByFieldSql(context, ToColumnList(fieldColumns));
        }
        catch (System.NotSupportedException ex)
        {
            sql = string.Empty;
            return ex.Message;
        }

        return method.LockMode == 0 ? null : TryApplyLockClause(ref sql, sqlBuilder, context, method);
    }

    private static string? TryApplyLockClause(ref string sql, SqlBuilder sqlBuilder, SqlBuildContext context, StoreMethodData method)
    {
        try
        {
            sqlBuilder.EnsureLockShapeSupported(method.LockMode, method.Distinct, method.Pagination == Pagination.Offset);
            sql = sqlBuilder.ApplyLockClause(sql, context, method.LockMode);
            return null;
        }
        catch (System.NotSupportedException ex)
        {
            return ex.Message;
        }
    }

    // Synthetic paging parameter LOGICAL names (no sigil). The SQL text takes the dialect sigil and any
    // dialect-specific safe-name transform via SqlBuilder.ParameterName; the generated paging binder emits
    // the matching '@__…' runtime parameter, which FinalizeCommand reconciles on Oracle.
    private const string PageSizeLogicalName = "__pageSize";

    // Offset and limit names avoid every mapped property name, so a field read or criterion on a property
    // named __offset never shares a parameter with the page bounds (#543). Keyset methods bind no
    // property-named value, so their names stay fixed.
    private static string OffsetPagingParameterName(EntityData entity)
        => SqlBuildContext.SyntheticParameterName(entity.Columns.AsImmutableArray(), "__offset");

    private static string LimitPagingParameterName(EntityData entity)
        => SqlBuildContext.SyntheticParameterName(entity.Columns.AsImmutableArray(), "__limit");

    private static string KeysetCursorLogicalName(int index) => "__cursor" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Composes the per-method SQL for an ordered / offset-paged / keyset-paged select: the dialect's
    /// base SELECT (with WHERE for SelectAllByField or the keyset cursor predicate), a uniform ORDER BY,
    /// and the dialect-specific pagination tail.
    /// </summary>
    private static string BuildSelectPlanSql(SqlBuilder sqlBuilder, SqlBuildContext ctx, IReadOnlyList<ColumnData> fieldColumns, ResolvedSelectPlan plan, bool distinct = false, ResolvedPredicatePlan? predicatePlan = null)
    {
        var orderTerms = new List<OrderByTerm>(plan.OrderColumns.Count);
        foreach (var (column, descending) in plan.OrderColumns)
        {
            orderTerms.Add(new OrderByTerm(sqlBuilder.QuoteIdentifier(column.ColumnName), descending));
        }

        string baseSql;
        SqlSelectOptions options;

        if (plan.Pagination == Pagination.Keyset)
        {
            var keysetColumns = plan.KeysetColumns.Select(c => sqlBuilder.QuoteIdentifier(c.ColumnName)).ToList();
            var cursorParams = new List<string>(keysetColumns.Count);
            for (var i = 0; i < keysetColumns.Count; i++)
            {
                cursorParams.Add(sqlBuilder.ParameterName(KeysetCursorLogicalName(i)));
            }

            // Keyset requests pageSize+1 rows via FETCH/LIMIT. SqlServer FETCH needs an OFFSET, which is
            // a literal 0 here (keyset never skips), so the same BuildPaginationClause serves all dialects.
            // Keyset terms all share one direction, so the first order column's direction is the keyset's.
            options = new SqlSelectOptions(
                orderTerms,
                offsetParameter: "0",
                limitParameter: sqlBuilder.ParameterName(PageSizeLogicalName),
                keysetColumns: keysetColumns,
                keysetCursorParameters: cursorParams,
                keysetDescending: plan.OrderColumns.Count > 0 && plan.OrderColumns[0].Descending);

            var keysetWhere = sqlBuilder.BuildKeysetPredicate(options);
            // keyset selects compose the active-row filter (soft-delete + global filters) onto the cursor
            // predicate (the keyset op has no IncludeDeleted opt-out). AppendWhere is internal to
            // SqlBuilder, so the same AND-composition is applied inline here against the precomputed fragment.
            if (ctx.ActiveRowPredicate.Length > 0)
            {
                keysetWhere += " AND " + ctx.ActiveRowPredicate;
            }
            baseSql = (distinct ? "SELECT DISTINCT " : "SELECT ") + ctx.SelectColumns + " FROM " + ctx.Table + " WHERE " + keysetWhere;
        }
        else
        {
            options = plan.Pagination == Pagination.Offset
                ? new SqlSelectOptions(orderTerms, offsetParameter: sqlBuilder.ParameterName(plan.OffsetParameterName!), limitParameter: sqlBuilder.ParameterName(plan.LimitParameterName!))
                : new SqlSelectOptions(orderTerms);

            if (predicatePlan is not null)
            {
                baseSql = sqlBuilder.BuildSelectByPredicateSql(ctx, predicatePlan.Predicates, distinct);
            }
            else
            {
                baseSql = fieldColumns.Count > 0
                    ? sqlBuilder.BuildSelectByFieldSql(ctx, ToColumnList(fieldColumns), distinct)
                    : sqlBuilder.BuildSelectAllSql(ctx, distinct);
            }
        }

        var orderByClause = sqlBuilder.BuildOrderByClause(options);
        var sql = orderByClause.Length > 0 ? baseSql + " " + orderByClause : baseSql;

        if (plan.Pagination != Pagination.None)
        {
            sql += " " + sqlBuilder.BuildPaginationClause(options);
        }

        return sql;
    }

    /// <summary>
    /// The keyset <b>first-page</b> query (null cursor): the same ordered, page-sized SELECT as the seek
    /// query built by <see cref="BuildSelectPlanSql"/> but with no cursor predicate, so it returns from the
    /// start. Split out from the seek query because folding both into one <c>(@cursor IS NULL OR …)</c>
    /// predicate is non-sargable and defeats the index seek (see <see cref="SqlBuilder.BuildKeysetPredicate"/>),
    /// while binding <c>key &gt; NULL</c> on the seek query would match no rows.
    /// </summary>
    private static string BuildKeysetFirstPageSql(SqlBuilder sqlBuilder, SqlBuildContext ctx, ResolvedSelectPlan plan, bool distinct = false)
    {
        var orderTerms = new List<OrderByTerm>(plan.OrderColumns.Count);
        foreach (var (column, descending) in plan.OrderColumns)
        {
            orderTerms.Add(new OrderByTerm(sqlBuilder.QuoteIdentifier(column.ColumnName), descending));
        }

        // Same offset("0")/limit(@__pageSize) as the keyset seek query so the pagination tail matches.
        var options = new SqlSelectOptions(
            orderTerms,
            offsetParameter: "0",
            limitParameter: sqlBuilder.ParameterName(PageSizeLogicalName));

        // a soft-delete entity still filters deleted rows on the first page (no cursor predicate to AND with).
        var where = ctx.ActiveRowPredicate;
        var baseSql = (distinct ? "SELECT DISTINCT " : "SELECT ") + ctx.SelectColumns + " FROM " + ctx.Table
            + (where.Length > 0 ? " WHERE " + where : string.Empty);

        var orderByClause = sqlBuilder.BuildOrderByClause(options);
        var sql = orderByClause.Length > 0 ? baseSql + " " + orderByClause : baseSql;
        return sql + " " + sqlBuilder.BuildPaginationClause(options);
    }

    private static string StripGlobalPrefix(string fullyQualifiedName)
        => fullyQualifiedName.StartsWith("global::", StringComparison.Ordinal)
            ? fullyQualifiedName.Substring("global::".Length)
            : fullyQualifiedName;
}
