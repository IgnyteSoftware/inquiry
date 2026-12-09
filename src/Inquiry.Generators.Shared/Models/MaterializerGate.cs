using System.Collections.Immutable;
using Inquiry.Generators.Infrastructure;

namespace Inquiry.Generators.Models;

/// <summary>
/// Decides whether a model gets its own materializer output. <see cref="Emit"/> is true when this
/// generator owns the dialect and some model needs code. A fully qualified name that more than one
/// mapped declaration uses is left to the duplicate-materializer output, which keeps one materializer for it.
/// </summary>
internal sealed record MaterializerGate(
    bool Emit,
    EquatableArray<string> DuplicateEntityNames,
    EquatableArray<string> DuplicateProjectionNames,
    EquatableArray<string> DuplicateAdHocNames)
{
    public static MaterializerGate Create(
        bool emit,
        ImmutableArray<ResolvedEntity> tables,
        ImmutableArray<ResolvedEntity> views,
        ImmutableArray<ProjectionData> projections,
        ImmutableArray<AdHocData> adHocs)
        => new(
            emit,
            EntityDuplicates(tables, views),
            ProjectionDuplicates(projections),
            AdHocDuplicates(adHocs));

    public bool Emits(EntityData entity) => Emit && entity.IsMapped && !IsDuplicateEntity(entity.FullyQualifiedName);

    public bool Emits(ProjectionData projection) => Emit && projection.IsMapped && !IsDuplicateProjection(projection.FullyQualifiedName);

    public bool Emits(AdHocData adHoc) => Emit && adHoc.IsMapped && !IsDuplicateAdHoc(adHoc.FullyQualifiedName);

    public bool IsDuplicateEntity(string fullyQualifiedName) => Contains(DuplicateEntityNames, fullyQualifiedName);

    public bool IsDuplicateProjection(string fullyQualifiedName) => Contains(DuplicateProjectionNames, fullyQualifiedName);

    public bool IsDuplicateAdHoc(string fullyQualifiedName) => Contains(DuplicateAdHocNames, fullyQualifiedName);

    private static bool Contains(EquatableArray<string> names, string name)
        => names.Count > 0 && names.AsImmutableArray().Contains(name, System.StringComparer.Ordinal);

    private static EquatableArray<string> EntityDuplicates(
        ImmutableArray<ResolvedEntity> tables,
        ImmutableArray<ResolvedEntity> views)
    {
        var total = tables.Length + views.Length;
        if (total <= 1)
        {
            return EquatableArray<string>.Empty;
        }

        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        HashSet<string>? dupSet = null;
        ImmutableArray<string>.Builder? duplicates = null;
        for (var i = 0; i < tables.Length; i++)
        {
            var entity = tables[i].Entity;
            if (entity.IsMapped)
            {
                TrackDuplicate(entity.FullyQualifiedName, seen, ref dupSet, ref duplicates);
            }
        }

        for (var i = 0; i < views.Length; i++)
        {
            var entity = views[i].Entity;
            if (entity.IsMapped)
            {
                TrackDuplicate(entity.FullyQualifiedName, seen, ref dupSet, ref duplicates);
            }
        }

        return duplicates is null ? EquatableArray<string>.Empty : new EquatableArray<string>(duplicates.ToImmutable());
    }

    private static EquatableArray<string> ProjectionDuplicates(ImmutableArray<ProjectionData> projections)
    {
        if (projections.Length <= 1)
        {
            return EquatableArray<string>.Empty;
        }

        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        HashSet<string>? dupSet = null;
        ImmutableArray<string>.Builder? duplicates = null;
        foreach (var item in projections)
        {
            if (item.IsMapped)
            {
                TrackDuplicate(item.FullyQualifiedName, seen, ref dupSet, ref duplicates);
            }
        }

        return duplicates is null ? EquatableArray<string>.Empty : new EquatableArray<string>(duplicates.ToImmutable());
    }

    private static EquatableArray<string> AdHocDuplicates(ImmutableArray<AdHocData> adHocs)
    {
        if (adHocs.Length <= 1)
        {
            return EquatableArray<string>.Empty;
        }

        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        HashSet<string>? dupSet = null;
        ImmutableArray<string>.Builder? duplicates = null;
        foreach (var item in adHocs)
        {
            if (item.IsMapped)
            {
                TrackDuplicate(item.FullyQualifiedName, seen, ref dupSet, ref duplicates);
            }
        }

        return duplicates is null ? EquatableArray<string>.Empty : new EquatableArray<string>(duplicates.ToImmutable());
    }

    private static void TrackDuplicate(
        string name,
        HashSet<string> seen,
        ref HashSet<string>? dupSet,
        ref ImmutableArray<string>.Builder? duplicates)
    {
        if (!seen.Add(name))
        {
            dupSet ??= new HashSet<string>(System.StringComparer.Ordinal);
            if (dupSet.Add(name))
            {
                duplicates ??= ImmutableArray.CreateBuilder<string>();
                duplicates.Add(name);
            }
        }
    }
}
