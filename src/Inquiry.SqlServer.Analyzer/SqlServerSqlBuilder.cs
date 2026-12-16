using Inquiry.Generators;
using Inquiry.Generators.Abstractions;
using Inquiry.Generators.Infrastructure;

namespace Inquiry.SqlServer.Analyzer;

internal sealed class SqlServerSqlBuilder : SqlBuilder
{
    public override BatchInsertStrategy BatchInsertStrategy => BatchInsertStrategy.Adaptive;
    public override int BatchInsertAdaptiveThreshold => 250;

    // SQL Server rejects a VALUES table-value constructor with more than 1,000 rows.
    public override int BatchInsertMaxRowsPerCommand => 1000;

    // Documented SQL Server stored-procedure/command parameter ceiling.
    public override int HardMaxParametersPerCommand => 2100;

    public override CollectionElementExpression BuildCollectionElementExpression(CollectionElementExpressionContext context)
        => context.ProviderSpecialType switch
        {
            Microsoft.CodeAnalysis.SpecialType.System_SByte => new($"unchecked((global::System.Byte)({context.ValueExpression}))", "global::System.Byte", true),
            Microsoft.CodeAnalysis.SpecialType.System_UInt16 => new($"unchecked((global::System.Int16)({context.ValueExpression}))", "global::System.Int16", true),
            Microsoft.CodeAnalysis.SpecialType.System_UInt32 => new($"unchecked((global::System.Int32)({context.ValueExpression}))", "global::System.Int32", true),
            Microsoft.CodeAnalysis.SpecialType.System_UInt64 => new($"unchecked((global::System.Int64)({context.ValueExpression}))", "global::System.Int64", true),
            _ => new(context.ValueExpression, context.ProviderTypeName, false),
        };

    public override string DialectName => "SqlServer";
    public override string ProviderId => "sqlserver";
    protected override bool SupportsBinaryDistinctRelationKey => true;

    protected override string BuildDistinctRelationKeySubquery(SqlBuildContext parentContext, string quotedKey)
        => "SELECT MIN(" + quotedKey + ") AS " + quotedKey + " FROM " + parentContext.Table
            + WhereSuffix(AppendWhere(quotedKey + " IS NOT NULL", parentContext.ActiveRowPredicate))
            + " GROUP BY CAST(" + quotedKey + " AS VARBINARY(MAX))";
    // Measured for #563: scalar parameters beat TVP cleanly through 128 values (TVP wins at 256);
    // OPENJSON already beats padded scalars from 32 values, so JSON IN-list binding keeps 16.
    public override int ScalarInListMaxLength => 128;

    internal override int GetScalarInListMaxLength(bool usesJson)
        => usesJson ? 16 : ScalarInListMaxLength;

    // An explicit SqlType gives the TVP column a physical type that scalar parameter metadata does not reproduce.
    // Strings keep the transport (#562): non-default collations conflict on TVP while succeeding as scalars,
    // NOT NULL TVPs reject null elements, and TVP/OPENJSON beat scalar string lists from 16/4 values.
    public override bool CanBindInListAsScalars(IColumn column)
        => column.SqlType is null && base.CanBindInListAsScalars(column);
    // Stable conservative envelope for the commonly case-insensitive SQL Server collations.
    public override string GetPhysicalIdentifierSortKey(string identifier) => FoldAscii(identifier, upper: true);
    public override string GetProviderArtifactKind(CollectionParameterArtifact artifact) => "tvp";

    public override CyclicForeignKeyStrategy CyclicForeignKeyStrategy => CyclicForeignKeyStrategy.AlterTable;
    public override bool SupportsIndexIncludeColumns => true;
    public override bool SupportsCheckConstraints => true;
    public override ConstraintNameScope IndexNameScope => ConstraintNameScope.Table;
    public override IdentifierComparison IndexNameComparison => IdentifierComparison.OrdinalIgnoreCase;
    public override IdentifierComparison CheckConstraintNameComparison => IdentifierComparison.OrdinalIgnoreCase;
    public override IdentifierComparison ForeignKeyConstraintNameComparison => IdentifierComparison.OrdinalIgnoreCase;
    public override bool SupportsReferentialAction(ReferentialActionKind action, ReferentialActionEvent actionEvent) => action is ReferentialActionKind.NoAction or ReferentialActionKind.Cascade or ReferentialActionKind.SetNull or ReferentialActionKind.SetDefault;

    public override bool SupportsDatabaseGeneratedConcurrencyToken => true;

    public override string SequentialGuidFactoryExpression => "global::Inquiry.InquiryGuid.NewSqlServerSequential()";

    protected override string CountExpression => "COUNT_BIG(*)";

    /// <summary>
    /// SQL Server keys its plan cache on the <c>sp_executesql</c> parameter signature, so generated
    /// binders emit <c>Size</c>/<c>Precision</c>/<c>Scale</c> on declared string/decimal parameters to
    /// keep that signature stable across value lengths. See <see cref="SqlBuilder.EmitsParameterSizePrecision"/>.
    /// </summary>
    public override bool EmitsParameterSizePrecision => true;

    public override string LegacyDateTimeDbTypeExpression => "global::System.Data.DbType.DateTime";

    /// <summary>
    /// SQL Server binds IN collections as table-valued parameters (TVPs): the SQL stays
    /// <c>col IN (SELECT [Value] FROM @name)</c> for every list length, so prepared statements stay
    /// reusable and the per-element parameter cap does not apply to IN lists — the SQL Server
    /// counterpart of PostgreSQL's <c>= ANY(@array)</c>.
    /// </summary>
    public override bool UseArrayInParameters => true;

    /// <inheritdoc/>
    public override bool CollectionBindingBypassesBatchSizeLimit => true;

    /// <inheritdoc cref="UseArrayInParameters"/>
    protected override string RenderIn(string quotedColumn, string parameterName, DbTypeClass elementType)
        => quotedColumn + " IN (SELECT [Value] FROM " + parameterName + ")";

    // InListBinding: Default = 0, TableValuedParameter = 1, Json = 2.
    internal override bool UsesJsonInList(int requestedBinding)
        => requestedBinding == 2 || (requestedBinding == 0 && DefaultInListBinding == 2);

    // The WITH clause types each element as the column's own SQL type, so the column's collation and type rules apply.
    protected override string RenderInCollection(SqlPredicate predicate, string column)
        => predicate.UsesJsonCollection
            ? column + " IN (" + RenderInSubquery(predicate.Column, ParameterName(predicate.ParameterName!), usesJson: true) + ")"
            : base.RenderInCollection(predicate, column);

    internal override string RenderInSubquery(IColumn column, string sqlParameterName, bool usesJson)
        => usesJson
            ? "SELECT [value] FROM OPENJSON(" + sqlParameterName + ") WITH ([value] "
                + SqlServerTvpResolver.JsonElementDdl(column) + " '$')"
            : "SELECT [Value] FROM " + sqlParameterName;

    /// <inheritdoc />
    public override string ArrayParameterBinderFqn => "global::Inquiry.SqlServer.Parameters.InquiryTvpParameter";

    public override CollectionParameterResolution ResolveCollectionParameter(CollectionParameterContext context)
        => SqlServerTvpResolver.Resolve(this, context);

    public override string BuildCollectionParameterBinding(CollectionParameterBindingContext context)
    {
        if (context.Resolution.TransportArguments is { } jsonArguments)
        {
            return $"global::Inquiry.SqlServer.Parameters.InquiryJsonInParameter.Bind({context.CommandExpression}, \"{context.ParameterName}\", {context.ValueExpression}, {jsonArguments});";
        }

        var artifact = context.Resolution.Artifact
            ?? throw new System.InvalidOperationException("A successful SQL Server TVP resolution must include an artifact.");
        return $"global::Inquiry.SqlServer.Parameters.InquiryTvpParameter.Bind({context.CommandExpression}, \"{context.ParameterName}\", {context.ValueExpression}, \"{GeneratorHelpers.Escape(artifact.RuntimeTypeName)}\", {artifact.RuntimeDescriptorFieldName});";
    }

    public override ProcedureTvpResolution? ResolveProcedureTvp(ProcedureTvpContext context)
        => SqlServerTvpResolver.ResolveProcedure(context);

    public override bool SupportsStoredProcedures => true;

    internal override HandwrittenSqlSyntax HandwrittenSqlSyntax { get; } = new() { BracketIdentifiers = true, NestedBlockComments = true, TsqlDeclareVariables = true };
    public override bool SupportsProcedureReturnValue => true;

    public override string QuoteIdentifier(string identifier)
        => "[" + identifier.Replace("]", "]]") + "]";

    public override string BuildSelectByKeySql(SqlBuildContext context)
        => "SELECT " + context.SelectColumns + " FROM " + FromTable(context) + " WHERE " + AppendWhere(context.KeyWhereClause, context.ActiveRowPredicate);

    /// <summary>SQL Server uses <c>GETUTCDATE()</c> for the soft-delete (and restore) timestamp clock.</summary>
    public override string CurrentTimestampExpression => "GETUTCDATE()";

    public override bool SupportsFullTextSearch => true;

    /// <summary>SQL Server bulk inserts ride SqlBulkCopy via the provider-registered copier.</summary>
    public override bool SupportsBulkCopy => true;

    public override string BuildFullTextSearchSql(SqlBuildContext context, IReadOnlyList<IColumn> searchColumns)
    {
        // FREETEXT does natural-language matching over the searched columns (requires a full-text index).
        var cols = string.Join(", ", searchColumns.Select(c => QuoteIdentifier(c.ColumnName)));
        var predicate = "FREETEXT((" + cols + "), " + ParameterName("searchTerm") + ")";
        return "SELECT " + context.SelectColumns + " FROM " + context.Table + " WHERE " + AppendWhere(predicate, context.ActiveRowPredicate);
    }

    public override string BuildInsertSql(SqlBuildContext context)
    {
        if (context.InsertableColumns.Count == 0)
        {
            return "INSERT INTO " + context.Table + " DEFAULT VALUES";
        }

        return "INSERT INTO " + context.Table
            + " (" + context.InsertColumns + ") VALUES (" + context.InsertParameters + ")";
    }

    public override string BuildInsertReturningSql(SqlBuildContext context)
    {
        var declare = DeclareOutputTable(context);
        var outputInto = " OUTPUT " + InsertedColumns(context) + " INTO @_out";
        var trailing = SelectFromOutput(context);

        if (context.InsertableColumns.Count == 0)
        {
            return declare + " INSERT INTO " + context.Table
                + outputInto
                + " DEFAULT VALUES; " + trailing;
        }

        return declare + " INSERT INTO " + context.Table
            + " (" + context.InsertColumns + ")" + outputInto
            + " VALUES (" + context.InsertParameters + "); " + trailing;
    }

    public override string BuildUpdateSql(SqlBuildContext context)
        => "UPDATE " + context.Table + " SET " + context.SetClausesWithVersion
            + " WHERE " + context.KeyUpdateWhereClause;

    // OUTPUT emits only the rows the UPDATE actually touched, so composing the enforced predicate onto
    // the WHERE is sufficient — the trailing SELECT reads @_out, not the table.
    public override string BuildUpdateReturningSql(SqlBuildContext context)
        => DeclareOutputTable(context)
            + " UPDATE " + context.Table + " SET " + context.SetClausesWithVersion
            + " OUTPUT " + InsertedColumns(context) + " INTO @_out"
            + " WHERE " + context.KeyUpdateWhereClause
            + "; " + SelectFromOutput(context);

    internal override string BuildSoftDeleteByKeyReturningSql(SqlBuildContext context)
        => DeclareOutputTable(context)
            + " UPDATE " + context.Table + " SET " + context.SoftDeleteSetWithVersion
            + " OUTPUT " + InsertedColumns(context) + " INTO @_out"
            + " WHERE " + context.KeyUpdateWhereClause
            + "; " + SelectFromOutput(context);

    // The table variable takes the returned column set, so a projection declares only its own columns.
    internal override string BuildUpdateByPredicateReturningSql(SqlBuildContext context, SqlBuildContext returning, string setClause, string whereClause)
    {
        var output = FreeOutputTableName(setClause, whereClause);
        return DeclareOutputTable(returning, output)
            + " UPDATE " + context.Table + " SET " + setClause
            + " OUTPUT " + InsertedColumns(returning) + " INTO " + output
            + " WHERE " + whereClause
            + "; " + SelectFromOutput(returning, output);
    }

    public override string BuildDeleteByKeySql(SqlBuildContext context)
        => "DELETE FROM " + context.Table + " WHERE " + context.KeyWriteWhereClause;

    public override string BuildUpsertSql(SqlBuildContext context)
    {
        if (DatabaseMaySupplyKey(context))
        {
            return BuildGeneratedKeyUpsertSql(context, returning: false);
        }

        var body = context.SetClauses.Length == 0
            ? "IF NOT EXISTS (SELECT 1 FROM " + context.Table + " WITH (UPDLOCK, SERIALIZABLE) WHERE " + context.KeyWhereClause + ") " +
              "INSERT INTO " + context.Table + " (" + context.InsertColumns + ") VALUES (" + context.InsertParameters + "); "
            : "UPDATE " + context.Table + " WITH (UPDLOCK, SERIALIZABLE) SET " + context.SetClauses + " WHERE " + context.KeyWhereClause + "; " +
              "IF @@ROWCOUNT = 0 " +
              "INSERT INTO " + context.Table + " (" + context.InsertColumns + ") VALUES (" + context.InsertParameters + "); ";
        return WrapUpsertInTransaction(context, body, isIdentity: false).TrimEnd();
    }

    public override string BuildUpsertReturningSql(SqlBuildContext context)
    {
        if (DatabaseMaySupplyKey(context))
        {
            return BuildGeneratedKeyUpsertSql(context, returning: true);
        }

        var body = context.SetClauses.Length == 0
            ? "IF NOT EXISTS (SELECT 1 FROM " + context.Table + " WITH (UPDLOCK, SERIALIZABLE) WHERE " + context.KeyWhereClause + ") " +
              "INSERT INTO " + context.Table + " (" + context.InsertColumns + ")" +
              " OUTPUT " + InsertedColumns(context) + " INTO @_out" +
              " VALUES (" + context.InsertParameters + "); "
            : "UPDATE " + context.Table + " WITH (UPDLOCK, SERIALIZABLE) SET " + context.SetClauses +
              " OUTPUT " + InsertedColumns(context) + " INTO @_out" +
              " WHERE " + context.KeyWhereClause + "; " +
              "IF @@ROWCOUNT = 0 " +
              "INSERT INTO " + context.Table + " (" + context.InsertColumns + ")" +
              " OUTPUT " + InsertedColumns(context) + " INTO @_out" +
              " VALUES (" + context.InsertParameters + "); ";
        return DeclareOutputTable(context) + " "
            + WrapUpsertInTransaction(context, body, isIdentity: false)
            + SelectFromOutput(context);
    }

    /// <summary>
    /// SQL Server offset pagination uses the ANSI <c>OFFSET … ROWS FETCH NEXT … ROWS ONLY</c> form,
    /// which requires a preceding ORDER BY (enforced in the generator for all dialects).
    /// </summary>
    public override string BuildPaginationClause(SqlSelectOptions options)
        => "OFFSET " + options.OffsetParameter + " ROWS FETCH NEXT " + options.LimitParameter + " ROWS ONLY";

    protected override string TopOneSuffix => "OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY";

    // TOP, not OFFSET/FETCH: this query has no ORDER BY, which OFFSET/FETCH requires.
    internal override string BuildSelectOneByFieldSql(SqlBuildContext context, IReadOnlyList<IColumn> filterColumns)
        => "SELECT TOP (2) " + context.SelectColumns + " FROM " + FromTable(context)
            + " WHERE " + BuildFieldWhere(context, filterColumns);

    /// <summary>
    /// SQL Server lacks the row-value <c>(a, b) &gt; (@c0, @c1)</c> comparison, so a multi-column keyset
    /// renders the lexicographic OR-form <c>(a &gt; @c0) OR (a = @c0 AND b &gt; @c1)</c>. Single-column
    /// keysets fall back to the portable scalar form.
    /// </summary>
    public override string BuildKeysetPredicate(SqlSelectOptions options)
    {
        if (options.KeysetColumns.Count == 1)
        {
            return base.BuildKeysetPredicate(options);
        }

        // Bare lexicographic OR-form seek predicate (no IS NULL guard — see SqlBuilder.BuildKeysetPredicate
        // remarks); one outer paren wraps the OR-chain so it AND-composes correctly with a soft-delete filter.
        var op = options.KeysetDescending ? " < " : " > ";
        var sb = new System.Text.StringBuilder();
        sb.Append('(');
        for (var i = 0; i < options.KeysetColumns.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(" OR ");
            }

            sb.Append('(');
            for (var j = 0; j < i; j++)
            {
                sb.Append(options.KeysetColumns[j]).Append(" = ").Append(options.KeysetCursorParameters[j]).Append(" AND ");
            }

            sb.Append(options.KeysetColumns[i]).Append(op).Append(options.KeysetCursorParameters[i]).Append(')');
        }

        sb.Append(')');
        return sb.ToString();
    }

    private string InsertedColumns(SqlBuildContext context)
        => string.Join(", ", context.Columns.Select(c => "INSERTED." + QuoteIdentifier(c.ColumnName)));

    // OUTPUT INTO @_out requires a typed table variable. Declare it with the entity's column types so the
    // OUTPUT clause works on tables with DML triggers (bare OUTPUT without INTO raises error 334 on
    // triggered tables).
    private string DeclareOutputTable(SqlBuildContext context, string tableName = "@_out")
        => "DECLARE " + tableName + " TABLE (" + string.Join(", ", context.Columns.Select(c =>
            QuoteIdentifier(c.ColumnName) + " " + OutputColumnType(c))) + ");";

    // The table variable must hold each value without loss, so it takes the declared SqlType. The
    // inferred type differs: decimal(19,4) would pass through DECIMAL(18,2) and come back rounded.
    // A rowversion column cannot receive a value, so its eight bytes go into BINARY(8).
    // Each column is declared NULL, because an alias type can carry NOT NULL of its own. A SqlType
    // that states its own nullability keeps it.
    private string OutputColumnType(IColumn column)
    {
        var sqlType = column.SqlType?.Trim();
        if (column.IsDatabaseGeneratedToken ||
            string.Equals(sqlType, "rowversion", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sqlType, "timestamp", StringComparison.OrdinalIgnoreCase))
        {
            return "BINARY(8) NULL";
        }

        if (string.IsNullOrEmpty(sqlType))
        {
            return MapColumnType(column) + " NULL";
        }

        return sqlType!.IndexOf("NULL", StringComparison.OrdinalIgnoreCase) >= 0 ? sqlType : sqlType + " NULL";
    }

    private static string SelectFromOutput(SqlBuildContext context, string tableName = "@_out")
        => "SELECT " + context.SelectColumns + " FROM " + tableName;

    // An [InquirySet] expression can bind a method parameter named _out. Every bound parameter appears in
    // the SET or WHERE text, so a name absent from both cannot clash. SQL Server variable names ignore case.
    private static string FreeOutputTableName(string setClause, string whereClause)
    {
        var name = "@_out";
        var suffix = 0;
        while (UsesVariable(setClause, name) || UsesVariable(whereClause, name))
        {
            suffix++;
            name = "@_out" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return name;
    }

    private static bool UsesVariable(string sql, string name)
    {
        for (var at = sql.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0;
            at = sql.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + name.Length;
            if (end == sql.Length || !(char.IsLetterOrDigit(sql[end]) || sql[end] is '_' or '@' or '#' or '$'))
            {
                return true;
            }
        }

        return false;
    }

    private string BuildGeneratedKeyUpsertSql(SqlBuildContext context, bool returning)
    {
        var keyColumn = context.QuotedKeyColumns[0];
        var keyParameter = context.KeyParameters[0];
        var output = returning
            ? " OUTPUT " + InsertedColumns(context) + " INTO @_out (" + context.SelectColumns + ")"
            : string.Empty;

        var generatedInsert = context.InsertableColumns.Count == 0
            ? "INSERT INTO " + context.Table + output + " DEFAULT VALUES; "
            : "INSERT INTO " + context.Table + " (" + context.InsertColumns + ")" + output + " VALUES (" + context.InsertParameters + "); ";

        var explicitInsertCols = context.InsertableColumns.Count == 0
            ? keyColumn
            : JoinSql(keyColumn, context.InsertColumns);
        var explicitInsertParams = context.InsertableColumns.Count == 0
            ? keyParameter
            : JoinSql(keyParameter, context.InsertParameters);

        var isIdentity = context.KeyColumns[0].IsGenerated && context.KeyColumns[0].TypeClass != DbTypeClass.Guid;
        var declare = returning ? DeclareOutputTable(context) + " " : string.Empty;
        var trailing = returning ? " " + SelectFromOutput(context) : string.Empty;
        var reserved = CollectUpsertBoundParameters(context);
        var identityFlag = isIdentity ? AllocateUpsertVariable(reserved, "@_inquiry_identity_insert") : string.Empty;

        string elseBranch;
        if (context.SetClauses.Length == 0)
        {
            elseBranch = BuildGeneratedKeyEmptySetBranch(
                context,
                returning,
                keyColumn,
                keyParameter,
                explicitInsertCols,
                explicitInsertParams,
                output,
                isIdentity,
                reserved,
                identityFlag);
        }
        else
        {
            var identityOn = isIdentity
                ? "SET IDENTITY_INSERT " + context.Table + " ON; SET " + identityFlag + " = 1; "
                : string.Empty;
            var identityOff = isIdentity
                ? "SET IDENTITY_INSERT " + context.Table + " OFF; SET " + identityFlag + " = 0; "
                : string.Empty;
            var body =
                identityOn +
                "UPDATE " + context.Table + " WITH (UPDLOCK, SERIALIZABLE) SET " + context.SetClauses + output + " WHERE " + keyColumn + " = " + keyParameter + "; " +
                "IF @@ROWCOUNT = 0 " +
                "INSERT INTO " + context.Table + " (" + explicitInsertCols + ")" + output + " VALUES (" + explicitInsertParams + "); " +
                identityOff;
            elseBranch = WrapUpsertInTransaction(context, body, isIdentity, reserved, identityFlag);
        }

        return
            declare +
            "IF " + keyParameter + " IS NULL " +
            "BEGIN " +
            generatedInsert +
            "END " +
            "ELSE " +
            "BEGIN " +
            elseBranch +
            "END" +
            trailing;
    }

    private string BuildGeneratedKeyEmptySetBranch(
        SqlBuildContext context,
        bool returning,
        string keyColumn,
        string keyParameter,
        string explicitInsertColumns,
        string explicitInsertParameters,
        string output,
        bool isIdentity,
        HashSet<string> reserved,
        string identityFlag)
    {
        var identityOn = isIdentity
            ? "SET IDENTITY_INSERT " + context.Table + " ON; SET " + identityFlag + " = 1; "
            : string.Empty;
        var identityOff = isIdentity
            ? "SET IDENTITY_INSERT " + context.Table + " OFF; SET " + identityFlag + " = 0; "
            : string.Empty;
        var insert =
            identityOn +
            "INSERT INTO " + context.Table + " (" + explicitInsertColumns + ")" + output +
            " VALUES (" + explicitInsertParameters + "); " +
            identityOff;

        var lockAndInsert = returning
            ? "INSERT INTO @_out (" + context.SelectColumns + ") " +
              "SELECT " + context.SelectColumns + " FROM " + context.Table +
              " WITH (UPDLOCK, SERIALIZABLE) WHERE " + keyColumn + " = " + keyParameter + "; " +
              "IF @@ROWCOUNT = 0 BEGIN " + insert + "END; "
            : "IF NOT EXISTS (SELECT 1 FROM " + context.Table + " WITH (UPDLOCK, SERIALIZABLE) WHERE " +
              keyColumn + " = " + keyParameter + ") BEGIN " + insert + "END; ";

        return WrapUpsertInTransaction(context, lockAndInsert, isIdentity, reserved, identityFlag);
    }

    private HashSet<string> CollectUpsertBoundParameters(SqlBuildContext context)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in context.Columns)
        {
            reserved.Add(ParameterName(column.PropertyName));
        }

        return reserved;
    }

    private static string AllocateUpsertVariable(HashSet<string> reserved, string baseName, string? body = null)
    {
        var name = baseName;
        var suffix = 0;
        while (reserved.Contains(name) || (body is not null && UsesVariable(body, name)))
        {
            suffix++;
            name = baseName + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        reserved.Add(name);
        return name;
    }

    private string WrapUpsertInTransaction(
        SqlBuildContext context,
        string body,
        bool isIdentity,
        HashSet<string>? reserved = null,
        string? identityFlag = null)
    {
        reserved ??= CollectUpsertBoundParameters(context);
        var startedTx = AllocateUpsertVariable(reserved, "@_inquiry_started_transaction", body);
        var savepointCreated = AllocateUpsertVariable(reserved, "@_inquiry_savepoint_created", body);
        var savepoint = AllocateUpsertVariable(reserved, "@_inquiry_savepoint", body);
        var identityVar = string.Empty;
        if (isIdentity)
        {
            identityVar = identityFlag is { Length: > 0 }
                ? identityFlag
                : AllocateUpsertVariable(reserved, "@_inquiry_identity_insert", body);
        }

        var identityDeclare = isIdentity
            ? "DECLARE " + identityVar + " bit = 0; "
            : string.Empty;
        var identityCleanup = isIdentity
            ? "IF " + identityVar + " = 1 " +
              "BEGIN TRY SET IDENTITY_INSERT " + context.Table + " OFF; SET " + identityVar + " = 0; END TRY BEGIN CATCH END CATCH; "
            : string.Empty;

        return
            "DECLARE " + startedTx + " bit = 0; " +
            identityDeclare +
            "DECLARE " + savepointCreated + " bit = 0; " +
            "DECLARE " + savepoint + " nvarchar(32) = N'InquiryUpsert_' + RIGHT(REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N''), 16); " +
            "BEGIN TRY " +
            "IF @@TRANCOUNT = 0 BEGIN BEGIN TRANSACTION; SET " + startedTx + " = 1; END " +
            "ELSE BEGIN SAVE TRANSACTION " + savepoint + "; SET " + savepointCreated + " = 1; END; " +
            body +
            "IF " + startedTx + " = 1 COMMIT TRANSACTION; " +
            "END TRY " +
            "BEGIN CATCH " +
            identityCleanup +
            "IF " + startedTx + " = 1 BEGIN IF XACT_STATE() <> 0 ROLLBACK TRANSACTION; END " +
            "ELSE IF " + savepointCreated + " = 1 AND XACT_STATE() = 1 ROLLBACK TRANSACTION " + savepoint + "; " +
            "THROW; " +
            "END CATCH; ";
    }

    private static string JoinSql(string first, string rest)
        => string.IsNullOrEmpty(rest) ? first : first + ", " + rest;

    // ---- DDL --------------------------------------------------------------------------------

    // SQL Server cannot key on NVARCHAR(MAX); a string key needs an explicit Length.
    public override bool RequiresBoundedStringKeys => true;

    // nvarchar tops out at 4000 chars, varchar at 8000; a longer declared Length maps to NVARCHAR(MAX) /
    // VARCHAR(MAX), which cannot be keyed or indexed (see MapColumnType).
    protected internal override int MaxBoundedStringLength(bool isUnicode) => isUnicode ? 4000 : 8000;

    protected override string MapColumnType(IColumn column)
        => SqlServerTvpResolver.InferredColumnDdl(column);

    // A declared Length beyond the fixed-width ceiling (nvarchar 4000 / varchar 8000) is not a legal
    // bounded type — NVARCHAR(5000) is a DDL error — so it maps to the MAX type instead of emitting
    // invalid SQL. For a regular column that yields valid DDL; for a string KEY or indexed column the
    // MAX type cannot be keyed/indexed, which INQ031/INQ032 now report (the over-ceiling case is folded
    // into MapsToUnboundedString via MaxBoundedStringLength).

    protected override string ColumnType(IColumn column)
        => column.IsDatabaseGeneratedToken ? "ROWVERSION" : base.ColumnType(column);

    protected override string GeneratedKeyClause(IColumn column)
        => MapColumnType(column) + " IDENTITY(1,1) PRIMARY KEY";

    // The shared feature catalog uses the ANSI concatenation operator in computed expressions.
    // SQL Server spells string concatenation with +.
    public override string RenderComputedExpression(string expression)
        => SqlExpressionLexer.Analyze(expression, SqlExpressionCommentPolicy.Standard, true).RenderedExpression;

    protected override string WrapCreateTable(SqlBuildContext context, string body)
    {
        var name = string.IsNullOrEmpty(context.RawSchema)
            ? QuoteIdentifier(context.RawTableName)
            : QuoteIdentifier(context.RawSchema!) + "." + QuoteIdentifier(context.RawTableName);
        return "IF OBJECT_ID(N'" + name.Replace("'", "''") + "', N'U') IS NULL\nBEGIN\n    CREATE TABLE " + context.Table + " (\n        " + body + "\n    );\nEND;";
    }

    // SQL Server extracts a JSON scalar with JSON_VALUE (returns the value as text).
    protected override string RenderJsonPathExtract(string quotedColumn, string jsonPath)
        => "JSON_VALUE(" + quotedColumn + ", '" + jsonPath + "')";

    // The table hint is written with the FROM table (see FromTable), so a column that shares the
    // table's name cannot receive it.
    protected override string FromTable(SqlBuildContext context) => context.LockMode switch
    {
        1 => context.Table + " WITH (UPDLOCK, ROWLOCK)",
        2 => context.Table + " WITH (UPDLOCK, ROWLOCK, NOWAIT)",
        3 => context.Table + " WITH (UPDLOCK, ROWLOCK, READPAST)",
        4 => context.Table + " WITH (HOLDLOCK, ROWLOCK)",
        _ => context.Table,
    };

    public override string ApplyLockClause(string selectSql, SqlBuildContext context, int lockMode)
    {
        if (lockMode == 0)
        {
            return selectSql;
        }

        // The hint is already in place when the SELECT was built from a locked context. This check
        // only confirms that, so a SELECT built any other way fails instead of running unlocked.
        if (context.LockMode != lockMode || selectSql.IndexOf(" FROM " + FromTable(context), System.StringComparison.Ordinal) < 0)
        {
            throw new System.NotSupportedException("The SQL Server lock hint could not be placed after the FROM table of this SELECT.");
        }

        return selectSql;
    }
}
