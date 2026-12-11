using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Inquiry.Generators.Tests;

/// <summary>
/// <c>[InquiryQuery]</c> (#620) runs handwritten SQL from a store method. Each named parameter binds
/// to the method parameter of that name, and names in literals, quoted identifiers and comments do not.
/// </summary>
public sealed partial class InquiryGeneratorTests
{
    private const string QueryHeader = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Inquiry;
        using Inquiry.Entities;
        using Inquiry.Stores;

        namespace Demo;

        [InquiryTable("Activity")]
        public sealed class Activity
        {
            [InquiryKey]
            public long Id { get; set; }

            [InquiryColumn("TMemberKey")]
            public int MemberKey { get; set; }
        }

        [InquiryAdHoc]
        public sealed class ActivitySummaryRow
        {
            public int MemberKey { get; set; }

            public long Visits { get; set; }
        }

        public partial class ActivityStore : InquiryStore<Activity>
        {
        """;

    private static string GetActivityStore(GeneratorTestResult result)
        => Assert.Single(
            result.RunResult.GeneratedTrees,
            static t => t.FilePath.EndsWith("ActivityStore.InquiryStore.g.cs", StringComparison.Ordinal)).GetText().ToString();

    private static Diagnostic[] QueryDiagnostics(GeneratorTestResult result)
        => result.RunResult.Diagnostics.Where(static d => d.Id == "INQ123").ToArray();

    [Fact]
    public void Query_ListBindsEachNamedParameterAndMapsRowsByName()
    {
        var source = QueryHeader + """
                private const string Cte = "WITH recent AS (SELECT [TMemberKey], [Id] FROM [Activity] WHERE [CheckIn] >= @startUtc) ";

                [InquiryQuery(Cte + "SELECT [TMemberKey] AS MemberKey, COUNT(*) AS Visits FROM recent WHERE [TMemberKey] = @memberKey GROUP BY [TMemberKey]")]
                public partial Task<IReadOnlyList<ActivitySummaryRow>> QueryAsync(int memberKey, DateTime startUtc, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("private const string _sqlQuery_QueryAsync = \"WITH recent AS (SELECT [TMemberKey], [Id] FROM [Activity] WHERE [CheckIn] >= @startUtc) SELECT [TMemberKey] AS MemberKey, COUNT(*) AS Visits FROM recent WHERE [TMemberKey] = @memberKey GROUP BY [TMemberKey]\";", text);
        Assert.Contains("_p0.ParameterName = \"@memberKey\";", text);
        Assert.Contains("_p0.DbType = global::System.Data.DbType.Int32;", text);
        Assert.Contains("_p1.ParameterName = \"@startUtc\";", text);
        Assert.Contains("return this.Inquiry.QueryListAsync<global::Demo.ActivitySummaryRow, (int Arg0, global::System.DateTime Arg1), global::Demo.ActivitySummaryRowInquiryAdHocStructMaterializer>(", text);
    }

    [Fact]
    public void Query_IgnoresNamesInLiteralsIdentifiersAndComments()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM [Activity @x] WHERE [TMemberKey] = @memberKey AND Note <> 'it''s @y' AND @@ROWCOUNT >= 0 -- @z\n /* @w */")]
                public partial Task<long> CountAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("_p0.ParameterName = \"@memberKey\";", text);
        Assert.DoesNotContain("_p1", text);
        Assert.Contains("return this.Inquiry.ExecuteScalarAsync<long, int>(", text);
    }

    [Fact]
    public void Query_OracleRewritesEitherPrefixToItsBindName()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM Activity@remote WHERE TMemberKey = :memberKey OR TMemberKey = @memberKey OR Note = q'[:x]'")]
                public partial Task<long> CountAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "Oracle");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        var sqlLine = Assert.Single(text.Split('\n'), static line => line.Contains("_sqlQuery_CountAsync =", StringComparison.Ordinal));
        Assert.Contains("FROM Activity@remote WHERE TMemberKey = :iq1$member$", sqlLine);
        Assert.DoesNotContain(":memberKey", sqlLine);
        Assert.DoesNotContain("@memberKey", sqlLine);
        Assert.Contains("Note = q'[:x]'", sqlLine);
        Assert.Contains("_p0.ParameterName = \"iq1$member$", text);
    }

    [Fact]
    public void Query_SqliteAcceptsEachPrefixAndUsesAtSign()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE TMemberKey IN (@memberKey, :memberKey, $memberKey) AND `x` <> '$y'")]
                public partial Task<long> CountAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("TMemberKey IN (@memberKey, @memberKey, @memberKey) AND `x` <> '$y'", text);
    }

    [Fact]
    public void Query_PostgreSqlSkipsCastsAndDollarQuotes()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*)::bigint FROM \"Activity\" WHERE \"TMemberKey\" = @memberKey AND note <> $tag$ @x $tag$ AND note <> E'\\' @y'")]
                public partial Task<long> CountAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "PostgreSql");
        AssertNoErrors(result);
        Assert.Contains("_p0.ParameterName = \"@memberKey\";", GetActivityStore(result));
    }

    [Fact]
    public void Query_MySqlSkipsBackticksHashCommentsAndBackslashEscapes()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM `Activity @x` WHERE TMemberKey = @memberKey AND note <> 'it\\'s @y' # @z")]
                public partial Task<long> CountAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "MySql");
        AssertNoErrors(result);
        Assert.Contains("_p0.ParameterName = \"@memberKey\";", GetActivityStore(result));
    }

    [Fact]
    public void Query_UnknownAndUnusedParametersReportINQ123()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM [Activity] WHERE [TMemberKey] = @MemberKey")]
                public partial Task<long> CountAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        var messages = QueryDiagnostics(result).Select(static d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();

        Assert.Equal(2, messages.Length);
        Assert.Contains(messages, static m => m.Contains("names '@MemberKey', which match no method parameter", StringComparison.Ordinal) && m.Contains("Its parameters are 'memberKey'.", StringComparison.Ordinal));
        Assert.Contains(messages, static m => m.Contains("does not use 'memberKey'", StringComparison.Ordinal));
        Assert.All(QueryDiagnostics(result), static d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
    }

    [Fact]
    public void Query_ParametersThatDifferOnlyInCaseReportINQ123()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM [Activity] WHERE [TMemberKey] = @key OR [Id] = @Key")]
                public partial Task<long> CountAsync(int key, long Key, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        var diagnostic = Assert.Single(QueryDiagnostics(result));
        Assert.Contains("'key' and 'Key', which differ only in case", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Query_ReturnShapesSelectTheMatchingCall()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT * FROM Activity WHERE Id = @id")]
                public partial Task<Activity?> FindAsync(long id, CancellationToken cancellationToken = default);

                [InquiryQuery("DELETE FROM Activity WHERE Id = @id")]
                public partial Task<int> DeleteAsync(long id, CancellationToken cancellationToken = default);

                [InquiryQuery("SELECT COUNT(*) FROM Activity", Scalar = true)]
                public partial Task<int> CountAsync(CancellationToken cancellationToken = default);

                [InquiryQuery("SELECT MAX(TMemberKey) FROM Activity")]
                public partial Task<int?> MaxMemberAsync(CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("return this.Inquiry.QuerySingleOrDefaultAsync<global::Demo.Activity, long, global::Demo.ActivityInquiryEntityNameMappedMaterializer>(", text);
        Assert.Contains("return this.Inquiry.ExecuteAsync(", text);
        Assert.Contains("return this.Inquiry.ExecuteScalarAsync<int, byte>(", text);
        Assert.Contains("return this.Inquiry.ExecuteScalarAsync<int?, byte>(", text);
    }

    [Theory]
    [InlineData("public partial IAsyncEnumerable<Activity> RunAsync(CancellationToken cancellationToken = default);", "is not supported")]
    [InlineData("public partial Task<IReadOnlyList<Uri>> RunAsync(CancellationToken cancellationToken = default);", "is not an [InquiryTable]")]
    [InlineData("public partial Task<Uri> RunAsync(CancellationToken cancellationToken = default);", "neither a mapped row type nor a scalar")]
    [InlineData("public partial Task<int> RunAsync(Uri value, CancellationToken cancellationToken = default);", "not a scalar type Inquiry can bind")]
    [InlineData("public partial Task<int> RunAsync(IEnumerable<Uri> values, CancellationToken cancellationToken = default);", "has element type 'global::System.Uri', which is not a scalar type Inquiry can bind")]
    [InlineData("public partial Task<int> RunAsync(IReadOnlyList<int[]> nested, CancellationToken cancellationToken = default);", "has element type 'int[]', which is not a scalar type Inquiry can bind")]
    [InlineData("public partial Task<int> RunAsync(IDictionary<int, string> map, CancellationToken cancellationToken = default);", "not a scalar type Inquiry can bind")]
    [InlineData("public partial Task<DateOnly> RunAsync(CancellationToken cancellationToken = default);", "converts on every provider")]
    [InlineData("public partial Task<Guid?> RunAsync(CancellationToken cancellationToken = default);", "converts on every provider")]
    [InlineData("public partial Task<uint> RunAsync(CancellationToken cancellationToken = default);", "converts on every provider")]
    [InlineData("public partial Task<Activity> RunAsync(CancellationToken cancellationToken = default);", "Declare Task<Activity?>")]
    [InlineData("public partial Task<long> RunAsync(CancellationToken first, CancellationToken cancellationToken = default);", "CancellationToken before the last parameter")]
    [InlineData("public partial Task<DayOfWeek> RunAsync(CancellationToken cancellationToken = default);", "converts on every provider")]
    public void Query_UnsupportedShapesReportINQ123(string declaration, string expected)
    {
        var source = QueryHeader + $$"""
                [InquiryQuery("SELECT 1")]
                {{declaration}}
            }
            """;

        var result = RunGenerator(source);
        var diagnostic = Assert.Single(QueryDiagnostics(result));
        Assert.Contains(expected, diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("SqlServer", "DateTime", "DateTime")]
    [InlineData("SqlServer", "DateTime2", "DateTime2")]
    [InlineData("SqlServer", "Date", "Date")]
    [InlineData("PostgreSql", "DateTime", "DateTime2")]
    [InlineData("MySql", "DateTime", "DateTime2")]
    [InlineData("Sqlite", "DateTime", "DateTime2")]
    [InlineData("Oracle", "DateTime", "DateTime")]
    [InlineData("Oracle", "DateTime2", "DateTime")]
    public void Query_ParameterDbTypeSetsTheBoundType(string dialect, string declared, string expected)
    {
        var source = QueryHeader + $$"""
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE CheckIn >= @startUtc AND CheckIn < @endUtc")]
                public partial Task<long> CountAsync([InquiryParameter(DbType = System.Data.DbType.{{declared}})] DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: dialect);
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains($"_p0.DbType = global::System.Data.DbType.{expected};", text);
        // A parameter without the setting keeps the dialect's default type.
        Assert.Contains($"_p1.DbType = global::System.Data.DbType.{(dialect == "Oracle" ? "DateTime" : "DateTime2")};", text);
    }

    [Fact]
    public void Query_StringParameterDbTypeAlsoSetsTheSizeLimit()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE Code = @code")]
                public partial Task<long> CountAsync(
                    [InquiryParameter(DbType = System.Data.DbType.AnsiStringFixedLength, Length = 6000)] string code,
                    CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("_p0.DbType = global::System.Data.DbType.AnsiStringFixedLength;", text);
        Assert.Contains("_p0.Size = 6000;", text);
    }

    [Theory]
    [InlineData("[InquiryParameter(DbType = System.Data.DbType.DateTime)] int value", "cannot bind as DbType.DateTime")]
    [InlineData("[InquiryParameter(DbType = System.Data.DbType.String)] DateTime value", "cannot bind as DbType.String")]
    [InlineData("[InquiryParameter(DbType = System.Data.DbType.DateTime)] DateTimeOffset value", "cannot bind as DbType.DateTime")]
    [InlineData("[InquiryParameter(DbType = System.Data.DbType.Int64)] DayOfWeek value", "cannot bind as DbType.Int64")]
    [InlineData("[InquiryParameter(DbType = System.Data.DbType.Currency)] decimal value", "cannot bind as DbType.Currency")]
    [InlineData("[InquiryParameter(DbType = (System.Data.DbType)999)] DateTime value", "cannot bind as DbType.999")]
    public void Query_IncompatibleParameterDbTypeReportsINQ123(string parameter, string expected)
    {
        var source = QueryHeader + $$"""
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE Value = @value")]
                public partial Task<long> CountAsync({{parameter}}, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        var diagnostic = Assert.Single(QueryDiagnostics(result));
        Assert.Contains(expected, diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Query_ScalarWithRowResultReportsINQ123()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT * FROM Activity", Scalar = true)]
                public partial Task<IReadOnlyList<Activity>> AllAsync(CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        Assert.Contains("Scalar = true cannot be combined with a row result", Assert.Single(QueryDiagnostics(result)).GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Query_OnAViewStoreReportsINQ052()
    {
        var source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry.Entities;
            using Inquiry.Stores;

            namespace Demo;

            [InquiryView("ActiveActivity")]
            public sealed class ActiveActivity
            {
                [InquiryColumn]
                public long Id { get; set; }
            }

            public partial class ActiveActivityStore : InquiryStore<ActiveActivity>
            {
                [InquiryQuery("DELETE FROM ActiveActivity")]
                public partial Task<int> ClearAsync(CancellationToken cancellationToken = default);

                [InquiryQuery("SELECT COUNT(*) FROM ActiveActivity")]
                public partial Task<long> CountAsync(CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        var messages = result.RunResult.Diagnostics.Where(static d => d.Id == "INQ052").Select(static d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(2, messages.Length);
        Assert.Contains(messages, static m => m.Contains("ClearAsync", StringComparison.Ordinal));
        Assert.Contains(messages, static m => m.Contains("CountAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void Query_ParameterNamesMatchingGeneratedNamesStillCompile()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE Id IN (@_args, @_c, @_cmd, @_p0, @Inquiry)")]
                public partial Task<long> CountAsync(long _args, long _c, long _cmd, long _p0, long Inquiry, CancellationToken cancellationToken = default);

                [InquiryQuery("SELECT * FROM Activity WHERE Id = @_args")]
                public partial Task<Activity?> FindAsync(long _args, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        AssertNoErrors(result);
    }

    [Fact]
    public void Query_ParameterNamedLikeTheSqlConstDoesNotReplaceTheSql()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE Note = @_sqlQuery_CountAsync")]
                public partial Task<long> CountAsync(string _sqlQuery_CountAsync, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        AssertNoErrors(result);
        Assert.Contains("global::Demo.ActivityStore._sqlQuery_CountAsync,", GetActivityStore(result));
    }

    [Fact]
    public void Query_NameWithACombiningMarkMatchesItsParameter()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE Id = @café")]
                public partial Task<long> CountAsync(long café, CancellationToken cancellationToken = default);
            }
            """;

        AssertNoErrors(RunGenerator(source));
    }

    [Theory]
    [InlineData("SqlServer", "SELECT COUNT(*) FROM Activity WHERE Id = @id /* outer /* inner */ @ignored */")]
    [InlineData("PostgreSql", "SELECT COUNT(*) FROM Activity WHERE Id = @id /* outer /* inner */ @ignored */")]
    [InlineData("MySql", "SELECT COUNT(*) FROM Activity WHERE Id = 10--@id")]
    [InlineData("MySql", "SELECT COUNT(*) FROM Activity WHERE Id = @id -- @ignored")]
    [InlineData("Oracle", "SELECT COUNT(*) FROM \"Order Details\"@remote WHERE Id = :id")]
    [InlineData("Oracle", "SELECT COUNT(*) FROM ACTIVITY#@remote WHERE Id = :id")]
    [InlineData("SqlServer", "-- comment\\rSELECT COUNT(*) FROM Activity WHERE Id = @id")]
    [InlineData("Sqlite", "SELECT:id")]
    [InlineData("Oracle", "SELECT COUNT(*) FROM Activity WHERE Id=:id")]
    [InlineData("Oracle", "SELECT COUNT(*) FROM Activity WHERE Id = :id AND Note <> nq'[it's @ghost]'")]
    public void Query_DialectScanFindsOnlyRealParameters(string dialect, string sql)
    {
        var source = QueryHeader + $$"""
                [InquiryQuery("{{sql.Replace("\"", "\\\"", StringComparison.Ordinal)}}")]
                public partial Task<long> CountAsync(long id, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: dialect);
        AssertNoErrors(result);
    }

    [Fact]
    public void Query_SqlServerAllowsScalarDeclareAndCaseInsensitiveReferences()
    {
        var source = QueryHeader + """
                [InquiryQuery("DECLARE @Total int = 0; SELECT @total = COUNT(*) FROM [Activity] WHERE [TMemberKey] = @memberKey; SELECT @TOTAL")]
                public partial Task<int> CountAsync(int memberKey, CancellationToken cancellationToken = default);

                [InquiryQuery("declare @offset AS int = @seed\nSELECT @OFFSET + [TMemberKey] FROM [Activity]")]
                public partial Task<int> OffsetAsync(int seed, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("DECLARE @Total int = 0; SELECT @total = COUNT(*) FROM [Activity] WHERE [TMemberKey] = @memberKey; SELECT @TOTAL", text);
        Assert.Contains("_p0.ParameterName = \"@memberKey\";", text);
        Assert.Contains("_p0.ParameterName = \"@seed\";", text);
        Assert.DoesNotContain("_p1", text);
    }

    [Fact]
    public void Query_SqlServerAllowsTableVariableDeclareWithAndWithoutSemicolons()
    {
        var source = QueryHeader + """
                [InquiryQuery(@"
                    DECLARE @Matched TABLE (
                        [Id] bigint NOT NULL PRIMARY KEY,
                        [TMemberKey] int NOT NULL,
                        [Note] nvarchar(100) NULL DEFAULT (N'a, b')
                    )
                    INSERT INTO @Matched ([Id], [TMemberKey])
                    SELECT [Id], [TMemberKey] FROM [Activity] WHERE [TMemberKey] = @memberKey
                    SELECT [TMemberKey] AS MemberKey, COUNT(*) AS Visits FROM @matched GROUP BY [TMemberKey]
                    ")]
                public partial Task<IReadOnlyList<ActivitySummaryRow>> MatchedAsync(int memberKey, CancellationToken cancellationToken = default);

                [InquiryQuery(@"
                    DECLARE @Sessions TABLE ([Id] bigint NOT NULL);
                    DELETE FROM [Activity]
                    OUTPUT DELETED.[Id] INTO @Sessions ([Id])
                    WHERE [TMemberKey] = @memberKey;
                    SELECT COUNT(*) FROM @Sessions
                    ")]
                public partial Task<long> PurgeAndCountAsync(int memberKey, CancellationToken cancellationToken = default);

                [InquiryQuery("DECLARE @t [dbo].[MyTableType]; INSERT INTO @t VALUES (@memberKey); SELECT COUNT(*) FROM @t")]
                public partial Task<long> UserDefinedTableTypeAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("DECLARE @Matched TABLE", text);
        Assert.Contains("DECLARE @Sessions TABLE", text);
        Assert.Contains("DECLARE @t [dbo].[MyTableType]", text);
        Assert.DoesNotContain("_p1", text);
    }

    [Fact]
    public void Query_SqlServerAllowsMultiDeclareWithComplexInitializers()
    {
        var source = QueryHeader + """
                [InquiryQuery(@"
                    DECLARE @id int = SCHEMA_ID(@schema),
                            @live bit = CASE WHEN EXISTS (SELECT 1 FROM sys.tables WHERE schema_id = @id) THEN 1 ELSE 0 END;
                    SELECT @id AS MemberKey, CAST(@live AS bigint) AS Visits
                    ")]
                public partial Task<ActivitySummaryRow?> ProbeWithSemicolonAsync(string schema, CancellationToken cancellationToken = default);

                [InquiryQuery(@"
                    DECLARE @id int = SCHEMA_ID(@schema),
                            @score decimal(18, 2) = COALESCE(@first, @second),
                            @live bit = CASE WHEN @id IS NOT NULL THEN 1 ELSE 0 END
                    SELECT @id AS MemberKey, CAST(@live AS bigint) AS Visits WHERE @score >= 0
                    ")]
                public partial Task<ActivitySummaryRow?> ProbeWithoutSemicolonAsync(string schema, decimal first, decimal second, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("_p0.ParameterName = \"@schema\";", text);
        Assert.Contains("_p1.ParameterName = \"@first\";", text);
        Assert.Contains("_p2.ParameterName = \"@second\";", text);
        Assert.DoesNotContain("_p3", text);
    }

    [Fact]
    public void Query_SqlServerDeclareStillReportsTrulyUnboundParameters()
    {
        var source = QueryHeader + """
                [InquiryQuery("DECLARE @x int = @memberKey; SELECT @x + @missing")]
                public partial Task<int> RunAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        var diagnostic = Assert.Single(QueryDiagnostics(result));
        Assert.Contains("'@missing'", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("DECLARE @memberKey int = 1; SELECT @memberKey", "@memberKey")]
    [InlineData("DECLARE @MemberKey int = 1; SELECT @MemberKey", "@MemberKey")]
    [InlineData("DECLARE @memberKey TABLE (Id int); SELECT Id FROM @memberKey", "@memberKey")]
    public void Query_SqlServerDeclareCollidingWithMethodParameterReportsINQ123(string sql, string expectedVariable)
    {
        var source = QueryHeader + $$"""
                [InquiryQuery("{{sql}}")]
                public partial Task<int> RunAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        var diagnostic = Assert.Single(QueryDiagnostics(result));
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains($"declares local variable '{expectedVariable}'", message, StringComparison.Ordinal);
        Assert.Contains("conflicts with method parameter 'memberKey'", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT 'DECLARE @fake int', @fake")]
    [InlineData("-- DECLARE @fake int\\nSELECT @fake")]
    [InlineData("/* DECLARE @fake int */ SELECT @fake")]
    [InlineData("SELECT [DECLARE @fake int], @fake")]
    public void Query_SqlServerDeclareInLiteralIdentifierOrCommentDoesNotDeclareVariable(string sql)
    {
        var source = QueryHeader + $$"""
                [InquiryQuery("{{sql}}")]
                public partial Task<int> RunAsync(CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        var diagnostic = Assert.Single(QueryDiagnostics(result));
        Assert.Contains("'@fake'", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("Sqlite")]
    [InlineData("PostgreSql")]
    [InlineData("MySql")]
    [InlineData("Oracle")]
    public void Query_NonSqlServerDialectsStillReportINQ123ForDeclare(string dialect)
    {
        var source = QueryHeader + """
                [InquiryQuery("DECLARE @x int; SELECT @x")]
                public partial Task<int> RunAsync(CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: dialect);
        var diagnostic = Assert.Single(QueryDiagnostics(result));
        Assert.Contains("'@x'", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Query_SqlServerDeclareStillRunsINQ120ColumnValidation()
    {
        var source = QueryHeader + """
                [InquiryQuery("DECLARE @cutoff int = @memberKey; SELECT [TMemberKey] AS MemberKey, COUNT(*) AS Visits FROM [Activity] WHERE [TMemberKey] >= @cutoff GROUP BY [TMemberKey]")]
                public partial Task<IReadOnlyList<ActivitySummaryRow>> ValidAsync(int memberKey, CancellationToken cancellationToken = default);

                [InquiryQuery("DECLARE @cutoff int = @memberKey; SELECT [TMemberKey] AS MemberKey FROM [Activity] WHERE [TMemberKey] >= @cutoff")]
                public partial Task<IReadOnlyList<ActivitySummaryRow>> MissingColumnAsync(int memberKey, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);

        var withAnalyzers = result.Compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(new InquiryResultColumnAnalyzer()));
        var analyzerDiagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync();
        var diagnostic = Assert.Single(analyzerDiagnostics, static d => d.Id == "INQ120");
        Assert.Contains("no column named 'Visits' for property 'Visits'", diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Query_CollectionSqlServerDefaultUsesTvpArtifactAndScalarExpansion()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT [TMemberKey] AS MemberKey, COUNT(*) AS Visits FROM [Activity] WHERE [TMemberKey] IN (@ids) GROUP BY [TMemberKey]")]
                public partial Task<IReadOnlyList<ActivitySummaryRow>> ByIdsAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken = default);

                [InquiryQuery("SELECT COUNT(*) FROM [Activity] WHERE [Note] IN (@notes)")]
                public partial Task<long> ByNotesAsync(IReadOnlyList<string> notes, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("WHERE [TMemberKey] IN (SELECT [Value] FROM @ids) GROUP BY [TMemberKey]", text);
        Assert.Contains("global::Inquiry.SqlServer.Parameters.InquiryTvpParameter.Bind(_c, \"@ids\", _args.Arg0, \"[dbo].[Inquiry_Tvp_", text);
        Assert.Contains("TryBindScalarList(_c, _args.Arg0, _args.MaxParameters, \"(SELECT [Value] FROM @ids)\", _inBuckets_ByIdsAsync_0, _inNames_ByIdsAsync_0,", text);
        Assert.Contains("\"@ids_in15\"", text);
        Assert.Contains("WHERE [Note] IN (SELECT [Value] FROM @notes)", text);
        Assert.DoesNotContain("TryBindScalarList(_c, _args, ", text);
        Assert.Contains("private static readonly global::Inquiry.SqlServer.Parameters.InquiryTvpDescriptor _inquiryTvpDescriptor_", text);

        var schema = Assert.Single(result.RunResult.GeneratedTrees,
            static tree => tree.FilePath.EndsWith("InquiryGeneratedSchema.g.cs", StringComparison.Ordinal)).GetText().ToString();
        Assert.Contains("ProviderArtifactsDdl", schema);
        Assert.Contains("ProviderArtifactsValidationSql", schema);
        Assert.Contains("N'int|nullable=0' AS [ExpectedElementSignature]", schema);
        Assert.Contains("N'nvarchar(max)|nullable=0' AS [ExpectedElementSignature]", schema);
    }

    [Fact]
    public void Query_CollectionSqlServerJsonBindingUsesOpenJsonAndEmitsNoTvpArtifact()
    {
        var source = QueryHeader.Replace(
            "namespace Demo;",
            "[assembly: global::Inquiry.SqlServer.SqlServerInListBinding(global::Inquiry.Stores.InListBinding.Json)]\n\nnamespace Demo;",
            StringComparison.Ordinal) + """
                [InquiryQuery("SELECT [TMemberKey] AS MemberKey, COUNT(*) AS Visits FROM [Activity] WHERE [TMemberKey] IN (@ids) GROUP BY [TMemberKey]")]
                public partial Task<IReadOnlyList<ActivitySummaryRow>> ByIdsAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken = default);

                [InquiryQuery("SELECT COUNT(*) FROM [Activity] WHERE [Note] NOT IN (@notes)")]
                public partial Task<long> ExcludeNotesAsync(IReadOnlyList<string> notes, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("WHERE [TMemberKey] IN (SELECT [value] FROM OPENJSON(@ids) WITH ([value] INT '$')) GROUP BY [TMemberKey]", text);
        Assert.Contains("global::Inquiry.SqlServer.Parameters.InquiryJsonInParameter.Bind(_c, \"@ids\", _args.Arg0, \"int\", 7, false);", text);
        Assert.Contains("TryBindScalarList(_c, _args.Arg0, _args.MaxParameters, \"(SELECT [value] FROM OPENJSON(@ids) WITH ([value] INT '$'))\", _inBuckets_ByIdsAsync_0, _inNames_ByIdsAsync_0,", text);
        Assert.Contains("WHERE [Note] NOT IN (SELECT [value] FROM OPENJSON(@notes) WITH ([value] NVARCHAR(MAX) '$'))", text);
        Assert.Contains("global::Inquiry.SqlServer.Parameters.InquiryJsonInParameter.Bind(_c, \"@notes\", _args, \"nvarchar\", 7, false);", text);
        Assert.DoesNotContain("InquiryTvpParameter", text);
        Assert.DoesNotContain("_inquiryTvpDescriptor_", text);

        var schema = Assert.Single(result.RunResult.GeneratedTrees,
            static tree => tree.FilePath.EndsWith("InquiryGeneratedSchema.g.cs", StringComparison.Ordinal)).GetText().ToString();
        Assert.DoesNotContain("ProviderArtifactsDdl", schema);
        Assert.DoesNotContain("ProviderArtifactsValidationSql", schema);
    }

    [Fact]
    public void Query_CollectionPostgreSqlUsesUnnestAndNativeArray()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM \"Activity\" WHERE \"TMemberKey\" IN (@ids) AND \"Id\" NOT IN (@excluded)")]
                public partial Task<long> CountAsync(IReadOnlyList<int> ids, IEnumerable<long> excluded, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "PostgreSql");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("\\\"TMemberKey\\\" IN (SELECT * FROM unnest(@ids)) AND \\\"Id\\\" NOT IN (SELECT * FROM unnest(@excluded))", text);
        Assert.Contains("global::Inquiry.Parameters.InquiryArrayParameter.Bind(_c, \"@ids\", _args.Arg0);", text);
        Assert.Contains("global::Inquiry.Parameters.InquiryArrayParameter.Bind(_c, \"@excluded\", _args.Arg1);", text);
        Assert.DoesNotContain("TryBindScalarList", text);
    }

    [Fact]
    public void Query_CollectionSqliteUsesJsonEachAndKeepsByteArrayScalar()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE TMemberKey IN (@ids) AND Hash = @hash AND Payload IN (@payloads)")]
                public partial Task<long> CountAsync(
                    IReadOnlyList<int> ids,
                    byte[] hash,
                    IReadOnlyList<byte[]> payloads,
                    CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "Sqlite");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("WHERE TMemberKey IN (SELECT value FROM json_each(@ids)) AND Hash = @hash AND Payload IN (SELECT unhex(value) FROM json_each(@payloads))", text);
        Assert.Contains("TryBindScalarList(_c, _args.Arg0, _args.MaxParameters - 2, \"(SELECT value FROM json_each(@ids))\", _inBuckets_CountAsync_0, _inNames_CountAsync_0,", text);
        Assert.Contains("\"@ids_in3\"", text);
        Assert.DoesNotContain("\"@ids_in4\"", text);
        Assert.Contains("_p1.ParameterName = \"@hash\";", text);
        Assert.Contains("_p1.DbType = global::System.Data.DbType.Binary;", text);
        Assert.Contains("Convert.ToHexString(_b)", text);
        Assert.Contains("global::Inquiry.Parameters.InquiryJsonArrayParameter.Bind(_c, \"@payloads\",", text);
    }

    [Theory]
    [InlineData("MySql", 15)]
    [InlineData("MariaDb", 7)]
    public void Query_CollectionMySqlFamilyUsesJsonTableAndDialectScalarThreshold(string dialect, int expectedLastScalarIndex)
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM `Activity` WHERE `TMemberKey` IN (@ids)")]
                public partial Task<long> CountAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: dialect);
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("WHERE `TMemberKey` IN (SELECT jt.val FROM JSON_TABLE(@ids, '$[*]' COLUMNS(val INT PATH '$')) jt)", text);
        Assert.Contains("global::Inquiry.Parameters.InquiryJsonArrayParameter.Bind(_c, \"@ids\", _args.Arg0);", text);
        Assert.Contains($"\"@ids_in{expectedLastScalarIndex}\"", text);
        Assert.DoesNotContain($"\"@ids_in{expectedLastScalarIndex + 1}\"", text);
    }

    [Fact]
    public void Query_CollectionOracleUsesJsonTableAndRewritesPrefixes()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE TMemberKey IN (@ids) OR Id NOT IN (:ids)")]
                public partial Task<long> CountAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "Oracle");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        var sqlLine = Assert.Single(text.Split('\n'), static line => line.Contains("_sqlQuery_CountAsync =", StringComparison.Ordinal));
        Assert.Contains("TMemberKey IN (SELECT jt.val FROM JSON_TABLE(:iq1$idsxxx$", sqlLine);
        Assert.Contains("OR Id NOT IN (SELECT jt.val FROM JSON_TABLE(:iq1$idsxxx$", sqlLine);
        Assert.Contains("COLUMNS(val NUMBER(10) PATH '$')) jt)", sqlLine);
        Assert.DoesNotContain("@ids", sqlLine);
        Assert.DoesNotContain(":ids", sqlLine);
        Assert.Contains("global::Inquiry.Parameters.InquiryJsonArrayParameter.Bind(_c, \":iq1$idsxxx$", text);

        // Oracle scalar IN-list threshold is 128 (#563).
        var namesLine = Assert.Single(text.Split('\n'), static line => line.Contains("_inNames_CountAsync_0 =", StringComparison.Ordinal));
        Assert.Equal(128, namesLine.Split("iq1$idsin", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Query_CollectionSupportsVarietyOfCollectionTypesWhitespaceCommentsAndPrefixNames()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM [Activity] WHERE [Id] in /* c1 */ ( /* c2 */ @id /* c3 */ ) AND [TMemberKey] NOT IN (\n  @ids\n) AND [Id] IN (@arr) AND [Id] IN (@set) AND [Id] IN (@list) AND [Id] IN (@nullable) AND [TMemberKey] = @Inquiry")]
                public partial Task<long> FilterAsync(
                    IEnumerable<long> id,
                    IList<int> ids,
                    long[] arr,
                    HashSet<long> set,
                    List<long> list,
                    IReadOnlyList<long?>? nullable,
                    int Inquiry,
                    CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        // Parenthesized collectionFragment prevents @id from matching inside @ids on SQL Server TVP.
        Assert.Contains("\"(SELECT [Value] FROM @id)\"", text);
        Assert.Contains("\"(SELECT [Value] FROM @ids)\"", text);
        Assert.Contains("MaxParameters: this.Inquiry.MaxParametersPerCommand", text);
        Assert.Contains("WHERE [Id] in /* c1 */ (SELECT [Value] FROM @id) AND [TMemberKey] NOT IN (SELECT [Value] FROM @ids)", text);
    }

    [Fact]
    public void Query_CollectionParameterFacetsFlowIntoSqlServerOpenJsonAndTvp()
    {
        var source = QueryHeader.Replace(
            "namespace Demo;",
            "[assembly: global::Inquiry.SqlServer.SqlServerInListBinding(global::Inquiry.Stores.InListBinding.Json)]\n\nnamespace Demo;",
            StringComparison.Ordinal) + """
                [InquiryQuery("SELECT COUNT(*) FROM [Activity] WHERE [Code] IN (@codes) AND [Amount] IN (@amounts) AND [Legacy] IN (@legacy) AND [At] IN (@at) AND [Day] IN (@days)")]
                public partial Task<long> CountAsync(
                    [InquiryParameter(DbType = System.Data.DbType.AnsiString, Length = 50)] IReadOnlyList<string> codes,
                    [InquiryParameter(Precision = 10, Scale = 4)] IReadOnlyList<decimal> amounts,
                    [InquiryParameter(DbType = System.Data.DbType.DateTime)] IReadOnlyList<DateTime> legacy,
                    [InquiryParameter(Scale = 3)] IReadOnlyList<DateTime> at,
                    [InquiryParameter(DbType = System.Data.DbType.Date)] IReadOnlyList<DateTime> days,
                    CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);

        Assert.Contains("OPENJSON(@codes) WITH ([value] VARCHAR(50) '$')", text);
        Assert.Contains("OPENJSON(@amounts) WITH ([value] DECIMAL(10,4) '$')", text);
        Assert.Contains("OPENJSON(@legacy) WITH ([value] DATETIME '$')", text);
        Assert.Contains("InquiryJsonInParameter.Bind(_c, \"@legacy\", _args.Arg2, \"datetime\", 7, false);", text);
        Assert.Contains("OPENJSON(@at) WITH ([value] DATETIME2(3) '$')", text);
        Assert.Contains("InquiryJsonInParameter.Bind(_c, \"@at\", _args.Arg3, \"datetime2\", 3, false);", text);
        Assert.Contains("OPENJSON(@days) WITH ([value] DATE '$')", text);
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE Id = @ids")]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE Id IN (@ids, 1)")]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE Id IN (1, @ids)")]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE Id = (@ids)")]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE MyFunc(@ids) = 1")]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE Id JOIN (@ids)")]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE Id IN ((@ids))")]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE Id IN (@ids) OR Id = @ids")]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE t.in(@ids) = 1")]
    [InlineData("SELECT COUNT(*) FROM Activity WHERE \"IN\" (@ids) = 1")]
    public void Query_CollectionOutsideInListReportsINQ123(string sql)
    {
        var source = QueryHeader + $$"""
                [InquiryQuery("{{sql.Replace("\"", "\\\"", StringComparison.Ordinal)}}")]
                public partial Task<long> CountAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "Sqlite");
        var diagnostic = Assert.Single(QueryDiagnostics(result));
        Assert.Contains("collection parameter 'ids' must appear as the sole argument of IN (@ids) or NOT IN (@ids)", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("[InquiryParameter(Length = -1)] IReadOnlyList<string> values", "invalid Length -1")]
    [InlineData("[InquiryParameter(Precision = 40)] IReadOnlyList<decimal> values", "Decimal precision must be 1..38")]
    [InlineData("[InquiryParameter(Scale = 2)] IReadOnlyList<decimal> values", "Decimal Scale requires an explicit Precision")]
    [InlineData("[InquiryParameter(Precision = 5, Scale = 6)] IReadOnlyList<decimal> values", "Decimal scale must be 0..5")]
    [InlineData("[InquiryParameter(Scale = 8)] IReadOnlyList<DateTime> values", "Temporal scale must be 0..7")]
    [InlineData("[InquiryParameter(DbType = System.Data.DbType.DateTime, Scale = 3)] IReadOnlyList<DateTime> values", "does not take a scale")]
    [InlineData("[InquiryParameter(DbType = System.Data.DbType.DateTime)] IReadOnlyList<int> values", "cannot bind as DbType.DateTime")]
    [InlineData("[InquiryParameter(TvpTypeName = \"[dbo].[Ids]\")] IReadOnlyList<int> values", "apply only to [InquiryStoredProcedure]")]
    [InlineData("[InquiryParameter(IsInputOutput = true)] IReadOnlyList<int> values", "apply only to [InquiryStoredProcedure]")]
    public void Query_InvalidCollectionParameterFacetsReportINQ123(string parameter, string expected)
    {
        var source = QueryHeader + $$"""
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE Id IN (@values)")]
                public partial Task<long> CountAsync({{parameter}}, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        var diagnostic = Assert.Single(QueryDiagnostics(result));
        Assert.Contains(expected, diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Query_CollectionCaseCollisionAndUnusedStillReportINQ123()
    {
        var source = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM Activity WHERE Id IN (@ids) OR TMemberKey IN (@Ids)")]
                public partial Task<long> CollisionAsync(IReadOnlyList<int> ids, IReadOnlyList<int> Ids, CancellationToken cancellationToken = default);

                [InquiryQuery("SELECT COUNT(*) FROM Activity")]
                public partial Task<long> UnusedAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "Sqlite");
        var messages = QueryDiagnostics(result).Select(static d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(2, messages.Length);
        Assert.Contains(messages, static m => m.Contains("'ids' and 'Ids', which differ only in case", StringComparison.Ordinal));
        Assert.Contains(messages, static m => m.Contains("does not use 'ids'", StringComparison.Ordinal));
    }

    [Fact]
    public void Query_SqlServerDeclareWithSpecialIdentifierCharsDoesNotCollideWithCollectionParameter()
    {
        var source = QueryHeader + """
                [InquiryQuery("DECLARE @ids$local int = 1, @ids#tmp int = 2, @#flag bit = 1, @$toggle bit = 1, @1step int = 1; SELECT COUNT(*) FROM [Activity] WHERE [TMemberKey] IN (@ids) AND (@ids$local + @ids#tmp + @#flag + @$toggle + @1step + @@ROWCOUNT) > 0")]
                public partial Task<long> CountAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);
        Assert.Contains("DECLARE @ids$local int = 1, @ids#tmp int = 2, @#flag bit = 1, @$toggle bit = 1, @1step int = 1;", text);
        Assert.Contains("WHERE [TMemberKey] IN (SELECT [Value] FROM @ids)", text);

        var unbound = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM [Activity] WHERE [TMemberKey] IN (@ids) AND [Id] = @ids$missing")]
                public partial Task<long> UnboundAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken = default);
            }
            """;

        var unboundResult = RunGenerator(unbound, dialect: "SqlServer");
        var diagnostic = Assert.Single(QueryDiagnostics(unboundResult));
        Assert.Contains("'@ids$missing'", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Query_SqlServerDeclareHandlesSpecialTsqlIdentifierChars()
    {
        var source = QueryHeader + """
                [InquiryQuery("DECLARE @id$local int = 1, @id#tmp int = 2, @#flag bit = 1, @$toggle bit = 1, @1step int = 1; SELECT COUNT(*) FROM [Activity] WHERE [TMemberKey] = @id AND (@id$local + @id#tmp + @#flag + @$toggle + @1step + @@ROWCOUNT) > 0")]
                public partial Task<long> CountAsync(int id, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var text = GetActivityStore(result);
        Assert.Contains("DECLARE @id$local int = 1, @id#tmp int = 2, @#flag bit = 1, @$toggle bit = 1, @1step int = 1;", text);

        var unbound = QueryHeader + """
                [InquiryQuery("SELECT COUNT(*) FROM [Activity] WHERE [TMemberKey] = @id AND [Id] = @id$missing")]
                public partial Task<long> UnboundAsync(int id, CancellationToken cancellationToken = default);
            }
            """;

        var unboundResult = RunGenerator(unbound, dialect: "SqlServer");
        var diagnostic = Assert.Single(QueryDiagnostics(unboundResult));
        Assert.Contains("'@id$missing'", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }
}
