using Inquiry.Generators.Abstractions;

namespace Inquiry.Generators.Models;

/// <summary>
/// One bound parameter of a resolved predicate: the SQL parameter name, the method parameter it reads
/// from, the column it filters, and whether it is an <c>IN</c> collection (which the runtime expands).
/// Emit-time only — never part of the cached model.
/// </summary>
internal sealed class PredicateBinding
{
    public PredicateBinding(string sqlParameterName, int methodParameterIndex, ColumnData column, bool isCollection, bool isNegatedCollection = false, bool elementIsNullable = false, bool usesProviderType = true)
    {
        SqlParameterName = sqlParameterName;
        MethodParameterIndex = methodParameterIndex;
        Column = column;
        IsCollection = isCollection;
        IsNegatedCollection = isNegatedCollection;
        ElementIsNullable = elementIsNullable;
        UsesProviderType = usesProviderType;
    }

    public string SqlParameterName { get; }
    public int MethodParameterIndex { get; }
    public ColumnData Column { get; }
    public bool IsCollection { get; }

    /// <summary>
    /// True for a <c>NOT IN</c> collection: the emitter expands it via
    /// <c>InquiryInExpansion.ExpandNotIn</c> (empty ⇒ matches every row) rather than <c>Expand</c>, and
    /// always through the sentinel path (never an array parameter) so the empty case is dialect-uniform.
    /// </summary>
    public bool IsNegatedCollection { get; }

    public bool ElementIsNullable { get; }

    /// <summary>False when the value must not take the column's provider-specific store type.</summary>
    public bool UsesProviderType { get; }

    /// <summary>True when the collection binds as one JSON parameter, so it needs no provider artifact.</summary>
    public bool UsesJsonCollection { get; set; }

    /// <summary>The exact provider resolution discovered for this binding and reused during emission.</summary>
    public CollectionParameterResolution? CollectionResolution { get; set; }

    /// <summary>The scalar binding tried before the collection transport for a short positive IN list.</summary>
    public ScalarInListPlan? ScalarList { get; set; }
}

/// <summary>
/// Generated names and SQL fragments for binding a short positive IN list as scalar parameters.
/// <see cref="ElementRuntimeNames"/> holds one name per element up to the dialect threshold;
/// <see cref="BucketFragments"/> holds the criterion for each power-of-two bucket.
/// </summary>
internal sealed class ScalarInListPlan
{
    public ScalarInListPlan(string collectionFragment, IReadOnlyList<string> elementRuntimeNames, IReadOnlyList<string> bucketFragments)
    {
        CollectionFragment = collectionFragment;
        ElementRuntimeNames = elementRuntimeNames;
        BucketFragments = bucketFragments;
    }

    public string CollectionFragment { get; }
    public IReadOnlyList<string> ElementRuntimeNames { get; }
    public IReadOnlyList<string> BucketFragments { get; }
}

internal sealed class SetBinding
{
    public SetBinding(string sqlParameterName, int methodParameterIndex, ColumnData column, bool usesProviderType)
    {
        SqlParameterName = sqlParameterName;
        MethodParameterIndex = methodParameterIndex;
        Column = column;
        UsesProviderType = usesProviderType;
    }

    public string SqlParameterName { get; }
    public int MethodParameterIndex { get; }
    public ColumnData Column { get; }

    /// <summary><inheritdoc cref="PredicateBinding.UsesProviderType" path="/summary"/></summary>
    public bool UsesProviderType { get; }
}

/// <summary>A modified-* auditing column that a set-based update stamps, and its SQL parameter name.</summary>
internal sealed class StampBinding
{
    public StampBinding(ColumnData column, string sqlParameterName)
    {
        Column = column;
        SqlParameterName = sqlParameterName;
    }

    public ColumnData Column { get; }

    /// <summary>The logical bind name, without the dialect sigil.</summary>
    public string SqlParameterName { get; }
}

/// <summary>
/// A <c>SelectAllByPredicate</c> method's criteria resolved against the entity: the
/// <see cref="SqlPredicate"/> list handed to the <see cref="SqlBuilder"/> and the parallel parameter
/// bindings the emitter writes into the command. <see cref="HasIn"/> is true when any criterion uses
/// <c>IN</c>, which routes the method through the runtime command-text-rewrite path.
/// </summary>
internal sealed class ResolvedPredicatePlan
{
    public ResolvedPredicatePlan(IReadOnlyList<SqlPredicate> predicates, IReadOnlyList<PredicateBinding> bindings, bool hasIn)
    {
        Predicates = predicates;
        Bindings = bindings;
        HasIn = hasIn;
    }

    public IReadOnlyList<SqlPredicate> Predicates { get; }
    public IReadOnlyList<PredicateBinding> Bindings { get; }
    public bool HasIn { get; }
    public IReadOnlyList<SqlSetAssignment> SetAssignments { get; init; } = System.Array.Empty<SqlSetAssignment>();
    public IReadOnlyList<SetBinding> SetBindings { get; init; } = System.Array.Empty<SetBinding>();

    /// <summary>The method-parameter index of each plain SET column, in SET-column order.</summary>
    public IReadOnlyList<int> SetParameterIndexes { get; init; } = System.Array.Empty<int>();

    /// <summary>The modified-* auditing columns a <c>StampModified</c> update writes after its SET values.</summary>
    public IReadOnlyList<StampBinding> StampBindings { get; init; } = System.Array.Empty<StampBinding>();

    /// <summary>For an offset-paged select, the logical bind name of the offset. Null otherwise.</summary>
    public string? OffsetParameterName { get; init; }

    /// <summary>For an offset-paged select, the logical bind name of the limit. Null otherwise.</summary>
    public string? LimitParameterName { get; init; }
}

/// <summary>
/// One resolved collection parameter of an <c>[InquiryQuery]</c> store method. Emit-time only —
/// never part of the cached model.
/// </summary>
internal sealed class QueryCollectionBinding
{
    public QueryCollectionBinding(
        int methodParameterIndex,
        string parameterName,
        string sqlParameterName,
        ColumnData column,
        bool elementIsNullable,
        bool usesJsonCollection,
        string subquerySql)
    {
        MethodParameterIndex = methodParameterIndex;
        ParameterName = parameterName;
        SqlParameterName = sqlParameterName;
        Column = column;
        ElementIsNullable = elementIsNullable;
        UsesJsonCollection = usesJsonCollection;
        SubquerySql = subquerySql;
    }

    public int MethodParameterIndex { get; }
    public string ParameterName { get; }
    public string SqlParameterName { get; }
    public ColumnData Column { get; }
    public bool ElementIsNullable { get; }
    public bool UsesJsonCollection { get; }
    public string SubquerySql { get; }
    public CollectionParameterResolution? CollectionResolution { get; set; }
    public ScalarInListPlan? ScalarList { get; set; }
}

/// <summary>
/// Resolved SQL text and collection parameter bindings for an <c>[InquiryQuery]</c> method that
/// declares one or more collection parameters.
/// </summary>
internal sealed class ResolvedQueryPlan
{
    public ResolvedQueryPlan(
        string rewrittenSql,
        IReadOnlyDictionary<int, QueryCollectionBinding> collectionBindings)
    {
        RewrittenSql = rewrittenSql;
        CollectionBindings = collectionBindings;
    }

    public string RewrittenSql { get; }
    public IReadOnlyDictionary<int, QueryCollectionBinding> CollectionBindings { get; }
    public bool HasScalarInList => CollectionBindings.Values.Any(static binding => binding.ScalarList is not null);
}
