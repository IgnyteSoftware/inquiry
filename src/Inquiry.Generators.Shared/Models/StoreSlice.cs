using System.Collections.Immutable;
using Inquiry.Generators.Abstractions;
using Inquiry.Generators.Infrastructure;

namespace Inquiry.Generators.Models;

/// <summary>
/// Everything one store's emission reads: the store, the mapped entities and projections it names, which of
/// those names have an invalid computed expression, and the stub policy. A store re-emits only when this changes.
/// </summary>
internal sealed record StoreSlice(
    StoreData Store,
    EquatableArray<EntityData> Entities,
    EquatableArray<ProjectionData> Projections,
    EquatableArray<string> InvalidEntityNames,
    bool EmitUnsupportedOperationStubs,
    bool Emit,
    int DefaultInListBinding = 0)
{
    /// <summary>
    /// The store entity's properties that a relation declared on another entity joins on. Collected only
    /// when a method uses <c>Exclude</c>, because only Exclude validation (INQ122) reads it, and an
    /// empty set keeps every other store's slice unchanged.
    /// </summary>
    public EquatableArray<string> IncomingRelationKeys { get; init; } = EquatableArray<string>.Empty;

    public static StoreSlice Build(StoreData store, EntityIndex index, ProjectionIndex projections, (bool EmitUnsupportedOperationStubs, int DefaultInListBinding) options)
    {
        if (!index.Emit)
        {
            return new StoreSlice(store, EquatableArray<EntityData>.Empty, EquatableArray<ProjectionData>.Empty,
                EquatableArray<string>.Empty, false, false);
        }

        var methods = store.Methods.AsImmutableArray();
        var hasRoot = index.Mapped.TryGetValue(store.EntityFullyQualifiedName, out var root);
        var relations = hasRoot
            ? root.Relations.AsImmutableArray()
            : ImmutableArray<RelationData>.Empty;

        var hasProcResultSets = false;
        var hasExcludedColumns = false;
        foreach (var method in methods)
        {
            if (method.ProcedureResultSetTypeFqns.Count > 0)
            {
                hasProcResultSets = true;
            }

            if (method.ExcludedColumnNames.Count > 0)
            {
                hasExcludedColumns = true;
            }
        }

        EquatableArray<EntityData> entities;
        if (relations.IsEmpty && !hasProcResultSets)
        {
            entities = hasRoot
                ? new EquatableArray<EntityData>(ImmutableArray.Create(root))
                : EquatableArray<EntityData>.Empty;
        }
        else
        {
            var seenEntities = new HashSet<string>(StringComparer.Ordinal);
            var entityBuilder = ImmutableArray.CreateBuilder<EntityData>(1 + relations.Length);
            if (seenEntities.Add(store.EntityFullyQualifiedName) && hasRoot)
            {
                entityBuilder.Add(root);
            }

            foreach (var relation in relations)
            {
                var childName = relation.ChildEntityFullyQualifiedName;
                if (childName is not null && seenEntities.Add(childName) && index.Mapped.TryGetValue(childName, out var child))
                {
                    entityBuilder.Add(child);
                }

                var junctionName = relation.JunctionEntityFullyQualifiedName;
                if (junctionName is not null && seenEntities.Add(junctionName) && index.Mapped.TryGetValue(junctionName, out var junction))
                {
                    entityBuilder.Add(junction);
                }
            }

            if (hasProcResultSets)
            {
                foreach (var method in methods)
                {
                    foreach (var resultSetName in method.ProcedureResultSetTypeFqns)
                    {
                        if (resultSetName is not null && seenEntities.Add(resultSetName) && index.Mapped.TryGetValue(resultSetName, out var resultEntity))
                        {
                            entityBuilder.Add(resultEntity);
                        }
                    }
                }
            }

            entities = new EquatableArray<EntityData>(entityBuilder.ToImmutable());
        }

        var invalid = EquatableArray<string>.Empty;
        if (index.ComputedInvalid.Count > 0)
        {
            HashSet<string>? seenInvalid = null;
            ImmutableArray<string>.Builder? invalidBuilder = null;
            foreach (var relation in relations)
            {
                AddIfInvalid(relation.ChildEntityFullyQualifiedName, index.ComputedInvalid, ref seenInvalid, ref invalidBuilder);
                AddIfInvalid(relation.JunctionEntityFullyQualifiedName, index.ComputedInvalid, ref seenInvalid, ref invalidBuilder);
            }

            foreach (var method in methods)
            {
                AddIfInvalid(method.ResultElementTypeFqn, index.ComputedInvalid, ref seenInvalid, ref invalidBuilder);
                if (hasProcResultSets)
                {
                    foreach (var resultSetName in method.ProcedureResultSetTypeFqns)
                    {
                        AddIfInvalid(resultSetName, index.ComputedInvalid, ref seenInvalid, ref invalidBuilder);
                    }
                }
            }

            if (invalidBuilder is not null)
            {
                invalid = new EquatableArray<string>(invalidBuilder.ToImmutable());
            }
        }

        var mappedProjections = EquatableArray<ProjectionData>.Empty;
        if (projections.Mapped.Count > 0 && methods.Length > 0)
        {
            HashSet<string>? seenProj = null;
            ImmutableArray<ProjectionData>.Builder? projBuilder = null;
            for (var i = 0; i < methods.Length; i++)
            {
                var name = methods[i].ResultElementTypeFqn;
                if (name is not null && projections.Mapped.TryGetValue(name, out var projection))
                {
                    seenProj ??= new HashSet<string>(StringComparer.Ordinal);
                    if (seenProj.Add(name))
                    {
                        projBuilder ??= ImmutableArray.CreateBuilder<ProjectionData>();
                        projBuilder.Add(projection);
                    }
                }
            }

            if (projBuilder is not null)
            {
                mappedProjections = new EquatableArray<ProjectionData>(projBuilder.ToImmutable());
            }
        }

        return new StoreSlice(store, entities, mappedProjections, invalid, options.EmitUnsupportedOperationStubs, true, options.DefaultInListBinding)
        {
            IncomingRelationKeys = hasExcludedColumns
                ? IncomingRelationKeysOf(store.EntityFullyQualifiedName, index)
                : EquatableArray<string>.Empty,
        };
    }

    private static void AddIfInvalid(
        string? name,
        HashSet<string> computedInvalid,
        ref HashSet<string>? seen,
        ref ImmutableArray<string>.Builder? builder)
    {
        if (name is not null && computedInvalid.Contains(name))
        {
            seen ??= new HashSet<string>(StringComparer.Ordinal);
            if (seen.Add(name))
            {
                builder ??= ImmutableArray.CreateBuilder<string>();
                builder.Add(name);
            }
        }
    }

    private static EquatableArray<string> IncomingRelationKeysOf(string entityName, EntityIndex index)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var other in index.Mapped.Values)
        {
            foreach (var relation in other.Relations)
            {
                if (relation.IsManyToMany)
                {
                    if (relation.JunctionEntityFullyQualifiedName == entityName)
                    {
                        if (relation.JunctionParentForeignKeyProperty is { } parentKey)
                        {
                            keys.Add(parentKey);
                        }

                        keys.UnionWith(relation.JunctionChildForeignKeyProperties.AsImmutableArray());
                    }
                }
                else if (relation.IsCollection && relation.ChildEntityFullyQualifiedName == entityName)
                {
                    keys.Add(relation.ForeignKeyProperty);
                }
            }
        }

        return new EquatableArray<string>(keys.ToImmutableArray());
    }
}

/// <summary>Registration and collection-parameter artifacts of one store, which registration and the schema read.</summary>
internal sealed record StoreFacts(string StoreName, StoreRegistration? Registration, EquatableArray<CollectionParameterArtifact> Artifacts);

/// <summary>The buffered output of one store: its sources and diagnostics in order, and its facts.</summary>
internal sealed record StoreEmission(
    string StoreName,
    EquatableArray<EmittedSource> Sources,
    EquatableArray<EmittedDiagnostic> Diagnostics,
    StoreFacts Facts)
{
    public static StoreEmission Create(StoreSlice slice, SqlBuilder sqlBuilder, CancellationToken cancellationToken)
    {
        var store = slice.Store;
        if (!slice.Emit)
        {
            return new StoreEmission(store.Name, EquatableArray<EmittedSource>.Empty, EquatableArray<EmittedDiagnostic>.Empty,
                new StoreFacts(store.Name, null, EquatableArray<CollectionParameterArtifact>.Empty));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var collector = new EmissionCollector();
        foreach (var diagnostic in store.Diagnostics)
        {
            collector.ReportDiagnostic(diagnostic.ToDiagnostic());
        }

        var entities = new Dictionary<string, EntityData>();
        foreach (var entity in slice.Entities)
        {
            entities[entity.FullyQualifiedName] = entity;
        }

        var projections = new Dictionary<string, ProjectionData>();
        foreach (var projection in slice.Projections)
        {
            projections[projection.FullyQualifiedName] = projection;
        }

        sqlBuilder.DefaultInListBinding = slice.DefaultInListBinding;
        var emission = StoreProcessor.Emit(
            collector,
            store,
            entities,
            projections,
            sqlBuilder,
            slice.EmitUnsupportedOperationStubs,
            new HashSet<string>(slice.InvalidEntityNames.AsImmutableArray(), StringComparer.Ordinal),
            new HashSet<string>(slice.IncomingRelationKeys.AsImmutableArray(), StringComparer.Ordinal));
        return new StoreEmission(store.Name, collector.Sources, collector.Diagnostics,
            new StoreFacts(store.Name, emission?.Registration, emission?.Artifacts ?? ImmutableArray<CollectionParameterArtifact>.Empty));
    }
}
