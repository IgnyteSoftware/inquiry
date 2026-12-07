namespace Inquiry.Generators.Tests;

/// <summary>
/// Auditing timestamps: <c>[InquiryCreatedAt]</c> is stamped on insert when unset and excluded from
/// every UPDATE SET + update bind; <c>[InquiryModifiedAt]</c> is stamped on every generated
/// insert/update/upsert (including batch forms) before binding.
/// </summary>
public sealed partial class InquiryGeneratorTests
{
    private const string AuditedSource = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Inquiry;
        using Inquiry.Entities;
        using Inquiry.Stores;

        namespace Demo;

        [InquiryTable("Doc")]
        public sealed class Doc
        {
            [InquiryKey(IsGenerated = true)]
            public long Id { get; set; }

            [InquiryColumn]
            public string Title { get; set; } = string.Empty;

            [InquiryCreatedAt]
            public DateTime CreatedAt { get; set; }

            [InquiryModifiedAt]
            public DateTime ModifiedAt { get; set; }
        }

        public partial class DocStore : InquiryStore<Doc>
        {
            [InquiryInsert]
            public partial Task<int> InsertAsync(Doc doc, CancellationToken cancellationToken = default);

            [InquiryUpdate]
            public partial Task<bool> UpdateAsync(Doc doc, CancellationToken cancellationToken = default);

            [InquiryUpdate]
            public partial Task<int> UpdateAllAsync(IEnumerable<Doc> docs, CancellationToken cancellationToken = default);
        }
        """;

    [Fact]
    public void AuditedEntityStampsInsertAndExcludesCreatedAtFromUpdate()
    {
        var result = RunGenerator(AuditedSource);
        AssertNoErrors(result);

        var tree = Assert.Single(result.RunResult.GeneratedTrees, static t => t.FilePath.EndsWith("DocStore.InquiryStore.g.cs", StringComparison.Ordinal));
        var text = tree.GetText().ToString();

        // Insert: CreatedAt stamped only when unset; ModifiedAt stamped unconditionally.
        Assert.Contains("if (doc.CreatedAt == default)", text);
        // Both stamps of one operation read the injected clock once.
        Assert.Contains("var _now = Inquiry.TimeProvider.GetUtcNow();", text);
        Assert.Contains("doc.CreatedAt = _now.UtcDateTime;", text);
        Assert.Contains("doc.ModifiedAt = _now.UtcDateTime;", text);
        Assert.DoesNotContain(".UtcNow", text);

        // The UPDATE SET must not touch CreatedAt — and the update binder must not bind it
        // (an unreferenced parameter is rejected by some providers).
        Assert.Contains("_sqlUpdate = \"UPDATE \\\"Doc\\\" SET \\\"Title\\\" = @Title, \\\"ModifiedAt\\\" = @ModifiedAt WHERE \\\"Id\\\" = @Id\";", text);

        // Insert SQL still writes CreatedAt.
        Assert.Contains("_sqlInsert = \"INSERT INTO \\\"Doc\\\" (\\\"Title\\\", \\\"CreatedAt\\\", \\\"ModifiedAt\\\") VALUES (@Title, @CreatedAt, @ModifiedAt)\";", text);

        // Batch update: ModifiedAt is stamped in the descriptor binder when an item is admitted to a
        // bounded runtime chunk. CreatedAt remains immutable and is not present in the update binder.
        // The descriptor is built per call, so every item of the batch gets the same instant.
        Assert.Contains("_it.ModifiedAt = _now.UtcDateTime;", text);
        Assert.Matches(@"private static global::Inquiry\.Commands\.InquiryBatchCommand<global::Demo\.Doc> _batch_UpdateAllAsync_\w+\(global::System\.DateTimeOffset _now\) => new\(", text);
        Assert.Matches(@"return Inquiry\.ExecuteBatchAsync\(_batch_UpdateAllAsync_\w+\(Inquiry\.TimeProvider\.GetUtcNow\(\)\), ", text);
        Assert.DoesNotContain("_it.CreatedAt", text);
    }

    [Fact]
    public void AuditedUpsertExcludesCreatedAtFromConflictBranchOnly()
    {
        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry;
            using Inquiry.Entities;
            using Inquiry.Stores;

            namespace Demo;

            [InquiryTable("Doc")]
            public sealed class Doc
            {
                [InquiryKey]
                public string Id { get; set; } = string.Empty;

                [InquiryColumn]
                public string Title { get; set; } = string.Empty;

                [InquiryCreatedAt]
                public DateTimeOffset? CreatedAt { get; set; }

                [InquiryModifiedAt]
                public DateTimeOffset? ModifiedAt { get; set; }
            }

            public partial class DocStore : InquiryStore<Doc>
            {
                [InquiryUpsert]
                public partial Task<int> UpsertAsync(Doc doc, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source);
        AssertNoErrors(result);

        var tree = Assert.Single(result.RunResult.GeneratedTrees, static t => t.FilePath.EndsWith("DocStore.InquiryStore.g.cs", StringComparison.Ordinal));
        var text = tree.GetText().ToString();

        // Nullable DateTimeOffset: null-check + the clock's instant, unconverted.
        Assert.Contains("if (doc.CreatedAt is null)", text);
        Assert.Contains("var _now = Inquiry.TimeProvider.GetUtcNow();", text);
        Assert.Contains("doc.CreatedAt = _now;", text);
        Assert.Contains("doc.ModifiedAt = _now;", text);

        // Insert half writes CreatedAt; the conflict UPDATE SET excludes it.
        Assert.Contains("INSERT INTO \\\"Doc\\\" (\\\"Id\\\", \\\"Title\\\", \\\"CreatedAt\\\", \\\"ModifiedAt\\\")", text);
        Assert.Contains("DO UPDATE SET \\\"Title\\\" = @Title, \\\"ModifiedAt\\\" = @ModifiedAt\";", text);
    }

    [Theory]
    [InlineData("MySql")]
    [InlineData("MariaDb")]
    public void MySqlAuditedUpsertExcludesCreatedAtFromOnDuplicateKeyBranch(string dialect)
    {
        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry;
            using Inquiry.Entities;
            using Inquiry.Stores;

            namespace Demo;

            [InquiryTable("Doc")]
            public sealed class Doc
            {
                [InquiryKey(Length = 40)]
                public string Id { get; set; } = string.Empty;

                [InquiryColumn]
                public string Title { get; set; } = string.Empty;

                [InquiryCreatedAt]
                public DateTime CreatedAt { get; set; }

                [InquiryModifiedAt]
                public DateTime ModifiedAt { get; set; }
            }

            public partial class DocStore : InquiryStore<Doc>
            {
                [InquiryUpsert]
                public partial Task<int> UpsertAsync(Doc doc, CancellationToken cancellationToken = default);
            }
            """;

        var result = RunGenerator(source, dialect: dialect);
        AssertNoErrors(result);

        var tree = Assert.Single(result.RunResult.GeneratedTrees, static t => t.FilePath.EndsWith("DocStore.InquiryStore.g.cs", StringComparison.Ordinal));
        var text = tree.GetText().ToString();

        // MySQL/MariaDb conflict branch uses VALUES(col) assignments built by its own enumerator —
        // CreatedAt must be excluded there too, while the insert list still writes it.
        Assert.Contains("ON DUPLICATE KEY UPDATE `Title` = VALUES(`Title`), `ModifiedAt` = VALUES(`ModifiedAt`)", text);
        Assert.Contains("INSERT INTO `Doc` (`Id`, `Title`, `CreatedAt`, `ModifiedAt`)", text);
    }

    [Fact]
    public void NonTimestampAuditColumnReportsINQ049()
    {
        const string source = """
            using Inquiry.Entities;

            namespace Demo;

            [InquiryTable("Doc")]
            public sealed class Doc
            {
                [InquiryKey]
                public long Id { get; set; }

                [InquiryCreatedAt]
                public string CreatedBy { get; set; } = string.Empty;
            }
            """;

        var result = RunGenerator(source);
        Assert.Contains(result.RunResult.Diagnostics, d => d.Id == "INQ049");
    }

    [Fact]
    public void DuplicateModifiedAtReportsINQ050()
    {
        const string source = """
            using System;
            using Inquiry.Entities;

            namespace Demo;

            [InquiryTable("Doc")]
            public sealed class Doc
            {
                [InquiryKey]
                public long Id { get; set; }

                [InquiryModifiedAt]
                public DateTime A { get; set; }

                [InquiryModifiedAt]
                public DateTime B { get; set; }
            }
            """;

        var result = RunGenerator(source);
        Assert.Contains(result.RunResult.Diagnostics, d => d.Id == "INQ050");
    }
}
