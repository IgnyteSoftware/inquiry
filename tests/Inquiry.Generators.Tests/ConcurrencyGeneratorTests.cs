using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Inquiry.Generators.Tests;

/// <summary>
/// Optimistic-concurrency emission tests: an ORM-managed numeric token makes generated UPDATE
/// add <c>SET …, "Version" = "Version" + 1</c> and AND-compose <c>"Version" = @Version</c> onto the
/// key WHERE, DELETE AND-composes the same predicate, RETURNING/OUTPUT keeps projecting the token, a
/// database-managed token (SqlServer rowversion) is absent from INSERT but present in the UPDATE
/// WHERE + OUTPUT, the conflict-throw branch is emitted only for token entities, and the diagnostics
/// (INQ028 dup, INQ029 token==key, INQ068/INQ113 DB-managed-on-unsupported-dialect, INQ113 upsert+token) fire.
/// </summary>
public sealed partial class InquiryGeneratorTests
{
    private const string TokenEntity = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Inquiry;
        using Inquiry.Entities;
        using Inquiry.Stores;

        namespace Demo;

        [InquiryTable("TWidget")]
        public sealed class Widget
        {
            [InquiryKey]
            public long Id { get; set; }

            [InquiryColumn("Name")]
            public string Name { get; set; } = string.Empty;

            [InquiryConcurrencyToken]
            public int Version { get; set; }
        }
        """;

    private static string TokenStore(string methods) =>
        TokenEntity + "\n\npublic partial class WidgetStore : Inquiry.Stores.InquiryStore<Demo.Widget>\n{\n" + methods + "\n}\n";

    private static string GetTokenStore(GeneratorTestResult result)
    {
        var tree = Assert.Single(
            result.RunResult.GeneratedTrees,
            static t => t.FilePath.EndsWith("WidgetStore.InquiryStore.g.cs", StringComparison.Ordinal));
        return tree.GetText().ToString();
    }

    private const string TokenCrud = """
        [InquiryUpdate]
        public partial Task<bool> UpdateAsync(Widget widget, CancellationToken cancellationToken = default);

        [InquiryDelete]
        public partial Task<bool> DeleteAsync(Widget widget, CancellationToken cancellationToken = default);
        """;

    [Fact]
    public void OrmTokenBumpsVersionAndComposesPredicate_Sqlite()
    {
        var result = RunGenerator(TokenStore(TokenCrud));
        AssertNoErrors(result);
        var text = GetTokenStore(result);

        Assert.Contains("_sqlUpdate = \"UPDATE \\\"TWidget\\\" SET \\\"Name\\\" = @Name, \\\"Version\\\" = \\\"Version\\\" + 1 WHERE \\\"Id\\\" = @Id AND \\\"Version\\\" = @Version AND \\\"Version\\\" < 2147483647\";", text);
        Assert.Contains("_sqlDeleteByKey = \"DELETE FROM \\\"TWidget\\\" WHERE \\\"Id\\\" = @Id AND \\\"Version\\\" = @Version\";", text);
        // The concurrency DELETE takes the entity and binds BOTH the key and the token, otherwise
        // @Version in the DELETE WHERE would be unbound at runtime.
        Assert.Contains("_p0.ParameterName = \"@Id\";", text);
        Assert.Contains("_p1.ParameterName = \"@Version\";", text);
    }

    [Fact]
    public void OrmTokenUpdateReturningKeepsTokenProjected_Sqlite()
    {
        var result = RunGenerator(TokenStore("""
            [InquiryUpdate]
            public partial Task<Widget?> UpdateAsync(Widget widget, CancellationToken cancellationToken = default);
            """));
        AssertNoErrors(result);
        var text = GetTokenStore(result);

        // RETURNING projects all columns, so the incremented version flows back free.
        Assert.Contains("_sqlUpdateReturning = \"UPDATE \\\"TWidget\\\" SET \\\"Name\\\" = @Name, \\\"Version\\\" = \\\"Version\\\" + 1 WHERE \\\"Id\\\" = @Id AND \\\"Version\\\" = @Version AND \\\"Version\\\" < 2147483647 RETURNING \\\"Id\\\", \\\"Name\\\", \\\"Version\\\"\";", text);
    }

    [Theory]
    [InlineData("MySql")]
    [InlineData("MariaDb")]
    public void OrmTokenUpdateReturningRequiresAffectedRow_MySql(string dialect)
    {
        var result = RunGenerator(TokenStore("""
            [InquiryUpdate]
            public partial Task<Widget?> UpdateAsync(Widget widget, CancellationToken cancellationToken = default);
            """), dialect: dialect);
        AssertNoErrors(result);
        var text = GetTokenStore(result);

        // MySQL/MariaDb emulate RETURNING with UPDATE; SELECT. For token entities the trailing SELECT must
        // be gated by the previous UPDATE, otherwise a stale token returns the current row and bypasses the
        // generated null-result concurrency guard.
        Assert.Contains("_sqlUpdateReturning = \"UPDATE `TWidget` SET `Name` = @Name, `Version` = `Version` + 1 WHERE `Id` = @Id AND `Version` = @Version AND `Version` < 2147483647; SELECT `Id`, `Name`, `Version` FROM `TWidget` WHERE `Id` = @Id AND ROW_COUNT() > 0\";", text);
    }

    [Fact]
    public void ConflictThrowBranchEmittedForTokenEntity_Sqlite()
    {
        var result = RunGenerator(TokenStore(TokenCrud));
        AssertNoErrors(result);
        var text = GetTokenStore(result);

        // The non-returning UPDATE/DELETE gate a throw on the runtime option, gated on a 0-row result.
        Assert.Contains("if (_rows == 0 && Inquiry.ThrowOnConcurrencyConflict) throw new global::Inquiry.InquiryConcurrencyException();", text);
    }

    [Fact]
    public void NonTokenEntityEmitsNoThrowBranch_Sqlite()
    {
        // Regression: an entity without a token emits byte-identical mutation code (no throw, no _rows).
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry;
            using Inquiry.Entities;
            using Inquiry.Stores;

            namespace Demo;

            [InquiryTable("TPlain")]
            public sealed class Plain
            {
                [InquiryKey]
                public long Id { get; set; }

                [InquiryColumn("Name")]
                public string Name { get; set; } = string.Empty;
            }

            public partial class PlainStore : Inquiry.Stores.InquiryStore<Demo.Plain>
            {
                [InquiryUpdate]
                public partial Task<bool> UpdateAsync(Plain plain, CancellationToken cancellationToken = default);

                [InquiryDelete]
                public partial Task<bool> DeleteAsync(long id, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        AssertNoErrors(result);
        var tree = Assert.Single(result.RunResult.GeneratedTrees, static t => t.FilePath.EndsWith("PlainStore.InquiryStore.g.cs", StringComparison.Ordinal));
        var text = tree.GetText().ToString();

        Assert.DoesNotContain("InquiryConcurrencyException", text);
        Assert.DoesNotContain("ThrowOnConcurrencyConflict", text);
        Assert.Contains("_sqlUpdate = \"UPDATE \\\"TPlain\\\" SET \\\"Name\\\" = @Name WHERE \\\"Id\\\" = @Id\";", text);
    }

    [Fact]
    public void DatabaseGeneratedTokenAbsentFromInsertPresentInUpdate_SqlServer()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry;
            using Inquiry.Entities;
            using Inquiry.Stores;

            namespace Demo;

            [InquiryTable("TDoc")]
            public sealed class Doc
            {
                [InquiryKey]
                public long Id { get; set; }

                [InquiryColumn("Name")]
                public string Name { get; set; } = string.Empty;

                [InquiryColumn("RowVer"), InquiryConcurrencyToken(DatabaseGenerated = true)]
                public byte[] RowVer { get; set; } = System.Array.Empty<byte>();
            }

            public partial class DocStore : Inquiry.Stores.InquiryStore<Demo.Doc>
            {
                [InquiryInsert]
                public partial Task<int> InsertAsync(Doc doc, CancellationToken cancellationToken = default);

                [InquiryUpdate]
                public partial Task<Doc?> UpdateAsync(Doc doc, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        AssertNoErrors(result);
        var tree = Assert.Single(result.RunResult.GeneratedTrees, static t => t.FilePath.EndsWith("DocStore.InquiryStore.g.cs", StringComparison.Ordinal));
        var text = tree.GetText().ToString();

        // INSERT omits the rowversion (database supplies it); no version bump in SET (DB advances it).
        // WHERE still composes the token; OUTPUT returns the new value.
        // The rowversion is absent from INSERT (database supplies it); the key is client-supplied here
        // so it is insertable, but [RowVer] is not (and is not bound in the INSERT binder).
        Assert.Contains("_sqlInsert = \"INSERT INTO [TDoc] ([Id], [Name]) VALUES (@Id, @Name)\";", text);
        // No version bump in SET (DB advances it); WHERE composes the token; OUTPUT INTO @_out for trigger safety.
        Assert.Contains("OUTPUT INSERTED.[Id], INSERTED.[Name], INSERTED.[RowVer] INTO @_out WHERE [Id] = @Id AND [RowVer] = @RowVer", text);
        Assert.Contains("DECLARE @_out TABLE ([Id] BIGINT NULL, [Name] NVARCHAR(MAX) NULL, [RowVer] BINARY(8) NULL);", text);
        Assert.Contains("SELECT [Id], [Name], [RowVer] FROM @_out", text);
        // The rowversion IS bound for the UPDATE (its WHERE compares the original value) but never SET.
        Assert.Contains("_p2.ParameterName = \"@RowVer\";", text);
    }

    [Theory]
    [InlineData("int", "")]
    [InlineData("byte[]?", "")]
    [InlineData("byte[]", ", SqlType = \"BINARY(8)\"")]
    [InlineData("byte[]", ", Length = 8")]
    [InlineData("byte[]", ", DefaultExpression = \"0x00\"")]
    [InlineData("byte[]", ", Computed = \"0x00\"")]
    public void InvalidDatabaseGeneratedTokenShapeReportsInq068(string propertyType, string metadata)
    {
        var source = $$"""
            #nullable enable
            using Inquiry.Entities;

            namespace Demo;

            [InquiryTable("TBad")]
            public sealed class Bad
            {
                [InquiryKey]
                public long Id { get; set; }

                [InquiryConcurrencyToken(DatabaseGenerated = true{{metadata}})]
                public {{propertyType}} Version { get; set; }
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        Assert.Contains(result.RunResult.Diagnostics, d => d.Id == "INQ068");
    }

    [Fact]
    public void SchemaOnlyDatabaseGeneratedTokenOnUnsupportedProviderReportsPropertyDiagnostic()
    {
        const string source = """
            using Inquiry.Entities;
            namespace Demo;

            [InquiryTable("TDoc")]
            public sealed class Doc
            {
                [InquiryKey] public long Id { get; set; }
                [InquiryConcurrencyToken(DatabaseGenerated = true)]
                public byte[] Version { get; set; } = System.Array.Empty<byte>();
            }
            """;

        var result = RunGenerator(source, dialect: "PostgreSql");
        var diagnostic = Assert.Single(result.RunResult.Diagnostics, d => d.Id == "INQ068");
        Assert.Contains("Provider 'PostgreSql'", diagnostic.GetMessage(CultureInfo.CurrentCulture));
        Assert.NotEqual(Location.None, diagnostic.Location);
        Assert.Equal(8, diagnostic.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public void InvalidBinaryTokenShapeLowersToPlainColumnWithoutConcurrencySql()
    {
        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry.Entities;
            using Inquiry.Stores;
            namespace Demo;

            [InquiryTable("TDoc")]
            public sealed class Doc
            {
                [InquiryKey] public long Id { get; set; }
                [InquiryConcurrencyToken(DatabaseGenerated = true, Length = 8)]
                public byte[] Version { get; set; } = System.Array.Empty<byte>();
            }

            public partial class DocStore : InquiryStore<Doc>
            {
                [InquiryUpdate]
                public partial Task<bool> UpdateAsync(Doc doc, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: "SqlServer");
        Assert.Contains(result.RunResult.Diagnostics, d => d.Id == "INQ068");
        var text = GetTokenStoreFromNamedEntity(result, "DocStore.InquiryStore.g.cs");
        Assert.DoesNotContain("[Version] = [Version] + 1", text);
        Assert.DoesNotContain("AND [Version] = @Version", text);
        Assert.DoesNotContain("InquiryConcurrencyException", text);
        Assert.Contains("SET [Version] = @Version", text);
        Assert.DoesNotContain("ROWVERSION", ExtractSchemaDdl(result));
    }

    private static string GetTokenStoreFromNamedEntity(GeneratorTestResult result, string fileName)
        => Assert.Single(result.RunResult.GeneratedTrees, t => t.FilePath.EndsWith(fileName, StringComparison.Ordinal)).GetText().ToString();

    [Fact]
    public void MultipleTokensReportsInq028()
    {
        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry;
            using Inquiry.Entities;
            using Inquiry.Stores;

            namespace Demo;

            [InquiryTable("TBad")]
            public sealed class Bad
            {
                [InquiryKey]
                public long Id { get; set; }

                [InquiryConcurrencyToken]
                public int V1 { get; set; }

                [InquiryConcurrencyToken]
                public int V2 { get; set; }
            }
            """;

        var result = RunGenerator(source);
        Assert.Contains(result.RunResult.Diagnostics, d => d.Id == "INQ028");
    }

    [Fact]
    public void TokenOnKeyReportsInq029()
    {
        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry;
            using Inquiry.Entities;
            using Inquiry.Stores;

            namespace Demo;

            [InquiryTable("TBad")]
            public sealed class Bad
            {
                [InquiryKey, InquiryConcurrencyToken]
                public long Id { get; set; }
            }
            """;

        var result = RunGenerator(source);
        Assert.Contains(result.RunResult.Diagnostics, d => d.Id == "INQ029");
    }

    [Fact]
    public void DatabaseGeneratedTokenOnSqliteReportsSinglePropertyDiagnostic()
    {
        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry;
            using Inquiry.Entities;
            using Inquiry.Stores;

            namespace Demo;

            [InquiryTable("TDoc")]
            public sealed class Doc
            {
                [InquiryKey]
                public long Id { get; set; }

                [InquiryColumn("RowVer"), InquiryConcurrencyToken(DatabaseGenerated = true)]
                public byte[] RowVer { get; set; } = System.Array.Empty<byte>();
            }

            public partial class DocStore : Inquiry.Stores.InquiryStore<Demo.Doc>
            {
                [InquiryUpdate]
                public partial Task<bool> UpdateAsync(Doc doc, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        var diagnostic = Assert.Single(result.RunResult.Diagnostics, d => d.Id == "INQ068");
        Assert.Contains("Provider 'Sqlite'", diagnostic.GetMessage(CultureInfo.CurrentCulture));
        Assert.NotEqual(Location.None, diagnostic.Location);
        Assert.DoesNotContain(result.RunResult.Diagnostics, d => d.Id == "INQ006");
    }

    [Fact]
    public void UpsertOnTokenEntityIsRejected()
    {
        var result = RunGenerator(TokenStore("""
            [InquiryUpsert]
            public partial Task<int> UpsertAsync(Widget widget, CancellationToken cancellationToken = default);
            """));
        Assert.Contains(result.RunResult.Diagnostics, d => d.Id == "INQ113");
        Assert.DoesNotContain(result.RunResult.Diagnostics, d => d.Id == "INQ006");
    }

    [Fact]
    public void BatchUpdateOnTokenEntityIsRejected()
    {
        var result = RunGenerator(TokenStore("""
            [InquiryUpdate]
            public partial Task<int> UpdateAllAsync(IEnumerable<Widget> widgets, CancellationToken cancellationToken = default);
            """));
        Assert.Contains(result.RunResult.Diagnostics, d => d.Id == "INQ022");
    }

    [Fact]
    public void BatchDeleteOnTokenEntityIsRejected()
    {
        var result = RunGenerator(TokenStore("""
            [InquiryDelete, InquiryWhere("Id", Compare.In)]
            public partial Task<int> DeleteAllAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default);
            """));
        Assert.Contains(result.RunResult.Diagnostics, d => d.Id == "INQ022");
    }

    [Fact]
    public void OrmTokenComposesAcrossDialects()
    {
        var pg = GetTokenStore(RunGenerator(TokenStore(TokenCrud), dialect: "PostgreSql"));
        Assert.Contains("SET \\\"Name\\\" = @Name, \\\"Version\\\" = \\\"Version\\\" + 1 WHERE \\\"Id\\\" = @Id AND \\\"Version\\\" = @Version", pg);
        Assert.Contains("DELETE FROM \\\"TWidget\\\" WHERE \\\"Id\\\" = @Id AND \\\"Version\\\" = @Version", pg);

        var mysql = GetTokenStore(RunGenerator(TokenStore(TokenCrud), dialect: "MySql"));
        Assert.Contains("SET `Name` = @Name, `Version` = `Version` + 1 WHERE `Id` = @Id AND `Version` = @Version", mysql);
        Assert.Contains("DELETE FROM `TWidget` WHERE `Id` = @Id AND `Version` = @Version", mysql);

        var mariadb = GetTokenStore(RunGenerator(TokenStore(TokenCrud), dialect: "MariaDb"));
        Assert.Contains("SET `Name` = @Name, `Version` = `Version` + 1 WHERE `Id` = @Id AND `Version` = @Version", mariadb);
        Assert.Contains("DELETE FROM `TWidget` WHERE `Id` = @Id AND `Version` = @Version", mariadb);

        var oracle = GetTokenStore(RunGenerator(TokenStore(TokenCrud), dialect: "Oracle"));
        Assert.Matches("SET Name = :iq1\\$Namexx\\$[0-9a-f]{14}, Version = Version \\+ 1 WHERE Id = :iq1\\$Idxxxx\\$[0-9a-f]{14} AND Version = :iq1\\$Versio\\$[0-9a-f]{14} AND Version < 2147483647", oracle);
        Assert.Matches("DELETE FROM TWidget WHERE Id = :iq1\\$Idxxxx\\$[0-9a-f]{14} AND Version = :iq1\\$Versio\\$[0-9a-f]{14}", oracle);
    }

    [Theory]
    [InlineData("Sqlite", "\"Rev\"")]
    [InlineData("SqlServer", "[Rev]")]
    [InlineData("PostgreSql", "\"Rev\"")]
    [InlineData("MySql", "`Rev`")]
    [InlineData("MariaDb", "`Rev`")]
    [InlineData("Oracle", "Rev")]
    public void NumericTokenIncrementPredicateGuardsOverflowAndUnsignedWrapAcrossDialects(string dialect, string quoted)
    {
        static string BuildSource(string clrType) => $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry;
            using Inquiry.Entities;
            using Inquiry.Stores;

            namespace Demo;

            [InquiryTable("Items")]
            public sealed class Item
            {
                [InquiryKey] public int Id { get; set; }
                [InquiryColumn(Length = 20)] public string Name { get; set; } = string.Empty;
                [InquiryConcurrencyToken] public {{clrType}} Rev { get; set; }
                [InquiryColumn, InquirySoftDelete] public bool IsDeleted { get; set; }
            }

            public partial class ItemStore : InquiryStore<Item>
            {
                [InquiryUpdate] public partial Task<bool> UpdateAsync(Item item, CancellationToken ct = default);
                [InquiryDelete] public partial Task<bool> DeleteAsync(Item item, CancellationToken ct = default);
                [InquiryRestoreOneByKey] public partial Task<bool> RestoreAsync(int id, CancellationToken ct = default);
            }
            """;

        foreach (var (clrType, expectedGuard) in new[]
        {
            ("byte", $"{quoted} < 255"),
            ("sbyte", $"{quoted} < 255 AND {quoted} <> 127"),
            ("ushort", $"{quoted} < 32767 AND {quoted} <> -1"),
            ("uint", $"{quoted} < 2147483647 AND {quoted} <> -1"),
            ("ulong", $"{quoted} < 9223372036854775807 AND {quoted} <> -1"),
        })
        {
            var result = RunGenerator(BuildSource(clrType), dialect: dialect);
            AssertNoErrors(result);
            var text = Assert.Single(result.RunResult.GeneratedTrees, static t => t.FilePath.EndsWith("ItemStore.InquiryStore.g.cs", StringComparison.Ordinal)).GetText().ToString();
            var escapedGuard = EscapeGeneratedString(expectedGuard);
            Assert.Contains(escapedGuard, GeneratedConst(text, "_sqlUpdate"));
            Assert.Contains(escapedGuard, GeneratedConst(text, "_sqlDeleteByKey"));
            Assert.Contains(escapedGuard, GeneratedConst(text, "_sqlRestoreByKey"));
        }
    }
}
