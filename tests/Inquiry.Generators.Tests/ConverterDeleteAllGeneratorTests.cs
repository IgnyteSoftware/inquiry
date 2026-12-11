namespace Inquiry.Generators.Tests;

public sealed partial class InquiryGeneratorTests
{
    private const string ConverterDeleteAllSource = """
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Inquiry.Entities;
        using Inquiry.Stores;
        namespace Demo;
        public readonly record struct StrongId(long Value);
        public sealed class StrongIdConverter : IInquiryValueConverter<StrongId, long>
        {
            public long ToProvider(StrongId value) => value.Value;
            public StrongId FromProvider(long value) => new(value);
        }
        [InquiryTable("ConvertedKeys")]
        public sealed class ConvertedKey
        {
            [InquiryKey(Converter = typeof(StrongIdConverter))] public StrongId Id { get; set; }
            [InquiryColumn] public string Name { get; set; } = string.Empty;
        }
        public partial class ConvertedKeyStore : InquiryStore<ConvertedKey>
        {
            [InquiryDelete, InquiryWhere("Id", Compare.In)]
            public partial Task<int> DeleteAllAsync(IEnumerable<StrongId> ids, CancellationToken ct = default);
        }
        """;

    [Theory]
    [InlineData("Sqlite", "global::Inquiry.Parameters.InquiryJsonArrayParameter", "\"Id\" INTEGER")]
    [InlineData("SqlServer", "global::Inquiry.SqlServer.Parameters.InquiryTvpParameter", "[Id] BIGINT")]
    [InlineData("PostgreSql", "global::Inquiry.Parameters.InquiryArrayParameter", "\"Id\" BIGINT")]
    [InlineData("MySql", "global::Inquiry.Parameters.InquiryJsonArrayParameter", "`Id` BIGINT")]
    [InlineData("MariaDb", "global::Inquiry.Parameters.InquiryJsonArrayParameter", "`Id` BIGINT")]
    [InlineData("Oracle", "global::Inquiry.Parameters.InquiryJsonArrayParameter", "Id NUMBER(19)")]
    public void ConverterDeleteAllProjectsProviderValuesIntoEveryDialectTransport(
        string dialect,
        string binder,
        string providerDdl)
    {
        var result = RunGenerator(ConverterDeleteAllSource, dialect: dialect);
        AssertNoErrors(result);
        var store = ConverterDeleteAllStore(result, "ConvertedKeyStore");
        const string projected = "_args.Arg0 is null ? null : global::System.Linq.Enumerable.Select(_args.Arg0, static _e => global::Inquiry.Entities.InquiryConverterCache<global::Demo.StrongIdConverter>.Instance.ToProvider(_e))";

        Assert.Contains(providerDdl, ExtractSchemaDdl(result));
        Assert.Contains(ExpectedDeleteAllSql(dialect, "ConvertedKeys", providerIsString: false), store);
        var typeName = dialect == "SqlServer"
            ? ", \"[dbo].[Inquiry_Tvp_7fd6c8a95588d206e3cbdd54c1dd765afffea824af43008e3f37179b9e033cfc]\", _inquiryTvpDescriptor_7fd6c8a95588d206e3cbdd54c1dd765afffea824af43008e3f37179b9e033cfc"
            : string.Empty;
        var parameterName = dialect == "Oracle" ? ":iq1$Idxxxx$30d4cf864d6e68" : "@Id";
        Assert.Contains($"{binder}.Bind(_c, \"{parameterName}\", {projected}{typeName});", store);
        Assert.DoesNotContain($"{binder}.Bind(_c, \"{parameterName}\", _args.Arg0);", store);
        Assert.Contains("static _e =>", store);
        // One projection for the transport, plus one scalar conversion where short lists bind as scalars.
        Assert.Equal(dialect == "PostgreSql" ? 1 : 2, StrongIdToProviderRegex().Count(store));
        Assert.DoesNotContain(".ToArray()", store);
        Assert.DoesNotContain(".ToList()", store);
    }

    [Theory]
    [InlineData("Sqlite", "global::Inquiry.Parameters.InquiryJsonArrayParameter")]
    [InlineData("SqlServer", "global::Inquiry.SqlServer.Parameters.InquiryTvpParameter")]
    [InlineData("PostgreSql", "global::Inquiry.Parameters.InquiryArrayParameter")]
    [InlineData("MySql", "global::Inquiry.Parameters.InquiryJsonArrayParameter")]
    [InlineData("MariaDb", "global::Inquiry.Parameters.InquiryJsonArrayParameter")]
    [InlineData("Oracle", "global::Inquiry.Parameters.InquiryJsonArrayParameter")]
    public void ConverterDeleteAllGuardsNullableValueAndReferenceElements(string dialect, string binder)
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry.Entities;
            using Inquiry.Stores;
            namespace Demo;
            public readonly record struct StrongId(long Value);
            public sealed class RefId { public string Value { get; set; } = string.Empty; }
            public sealed class StrongIdConverter : IInquiryValueConverter<StrongId, long>
            { public long ToProvider(StrongId value) => value.Value; public StrongId FromProvider(long value) => new(value); }
            public sealed class RefIdConverter : IInquiryValueConverter<RefId, string>
            { public string ToProvider(RefId value) => value.Value; public RefId FromProvider(string value) => new() { Value = value }; }

            [InquiryTable("NullableKeys")]
            public sealed class NullableKey
            { [InquiryKey(Converter = typeof(StrongIdConverter))] public StrongId? Id { get; set; } }
            public partial class NullableKeyStore : InquiryStore<NullableKey>
            {
                [InquiryDelete, InquiryWhere("Id", Compare.In)]
                public partial Task<int> DeleteAllAsync(IEnumerable<StrongId?> ids, CancellationToken ct = default);
            }

            [InquiryTable("ReferenceKeys")]
            public sealed class ReferenceKey
            { [InquiryKey(Length = 64, Converter = typeof(RefIdConverter))] public RefId Id { get; set; } = new(); }
            public partial class ReferenceKeyStore : InquiryStore<ReferenceKey>
            {
                [InquiryDelete, InquiryWhere("Id", Compare.In)]
                public partial Task<int> DeleteAllAsync(IEnumerable<RefId> ids, CancellationToken ct = default);
            }
            """;

        var result = RunGenerator(source, dialect: dialect);
        AssertNoErrors(result);
        var nullableValue = ConverterDeleteAllStore(result, "NullableKeyStore");
        var reference = ConverterDeleteAllStore(result, "ReferenceKeyStore");
        var parameterName = dialect == "Oracle" ? ":iq1$Idxxxx$30d4cf864d6e68" : "@Id";
        const string nullableProjection = "_args.Arg0 is null ? null : global::System.Linq.Enumerable.Select(_args.Arg0, static _e => _e.HasValue ? (long?)global::Inquiry.Entities.InquiryConverterCache<global::Demo.StrongIdConverter>.Instance.ToProvider(_e.Value) : null)";
        const string referenceProjection = "_args.Arg0 is null ? null : global::System.Linq.Enumerable.Select(_args.Arg0, static _e => _e is null ? (string?)null : global::Inquiry.Entities.InquiryConverterCache<global::Demo.RefIdConverter>.Instance.ToProvider(_e))";

        Assert.Contains(ExpectedDeleteAllSql(dialect, "NullableKeys", providerIsString: false), nullableValue);
        Assert.Contains(ExpectedDeleteAllSql(dialect, "ReferenceKeys", providerIsString: true), reference);
        var nullableTypeName = dialect == "SqlServer"
            ? ", \"[dbo].[Inquiry_Tvp_cbf1884dfb169a6aea6812ce91ba77ade5483b7a07639554520bb82e4b08cfa7]\", _inquiryTvpDescriptor_cbf1884dfb169a6aea6812ce91ba77ade5483b7a07639554520bb82e4b08cfa7"
            : string.Empty;
        var referenceTypeName = dialect == "SqlServer"
            ? ", \"[dbo].[Inquiry_Tvp_f2eaaa262a5392ae45922f38ea30b9ed4c414a6e6c502340e41458a5e1eded0f]\", _inquiryTvpDescriptor_f2eaaa262a5392ae45922f38ea30b9ed4c414a6e6c502340e41458a5e1eded0f"
            : string.Empty;
        Assert.Contains($"{binder}.Bind(_c, \"{parameterName}\", {nullableProjection}{nullableTypeName});", nullableValue);
        Assert.Contains($"{binder}.Bind(_c, \"{parameterName}\", {referenceProjection}{referenceTypeName});", reference);
        Assert.DoesNotContain($"{binder}.Bind(_c, \"{parameterName}\", _args.Arg0);", nullableValue);
        Assert.DoesNotContain($"{binder}.Bind(_c, \"{parameterName}\", _args.Arg0);", reference);
        Assert.Equal(dialect == "PostgreSql" ? 1 : 2, StrongIdToProviderRegex().Count(nullableValue));
        var stringBindsAsScalars = dialect is "Sqlite" or "MariaDb";
        Assert.Equal(stringBindsAsScalars ? 2 : 1, RefIdToProviderRegex().Count(reference));
        if (dialect != "PostgreSql")
        {
            Assert.Contains("static _e => _e is null ? global::System.DBNull.Value : (object)global::Inquiry.Entities.InquiryConverterCache<global::Demo.StrongIdConverter>.Instance.ToProvider(_e.Value)", nullableValue);
            if (stringBindsAsScalars)
            {
                Assert.Contains("static _e => _e is null ? global::System.DBNull.Value : (object)global::Inquiry.Entities.InquiryConverterCache<global::Demo.RefIdConverter>.Instance.ToProvider(_e!)", reference);
            }
            else
            {
                Assert.DoesNotContain("TryBindScalarList", reference);
            }
        }
    }

    [Fact]
    public void ConverterDeleteAllUsesSharedProjectionForSoftDeleteAndEnumAsString()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Inquiry.Entities;
            using Inquiry.Stores;
            namespace Demo;
            public readonly record struct StrongId(long Value);
            public sealed class StrongIdConverter : IInquiryValueConverter<StrongId, long>
            { public long ToProvider(StrongId value) => value.Value; public StrongId FromProvider(long value) => new(value); }
            [InquiryTable("SoftKeys")]
            public sealed class SoftKey
            {
                [InquiryKey(Converter = typeof(StrongIdConverter))] public StrongId Id { get; set; }
                [InquiryColumn, InquirySoftDelete] public bool IsDeleted { get; set; }
            }
            public partial class SoftKeyStore : InquiryStore<SoftKey>
            {
                [InquiryDelete, InquiryWhere("Id", Compare.In)] public partial Task<int> DeleteAllAsync(IEnumerable<StrongId> ids, CancellationToken ct = default);
            }
            public enum Code { A, B }
            [InquiryTable("EnumKeys")]
            public sealed class EnumKey
            { [InquiryKey, InquiryEnumAsString] public Code Id { get; set; } }
            public partial class EnumKeyStore : InquiryStore<EnumKey>
            {
                [InquiryDelete, InquiryWhere("Id", Compare.In)] public partial Task<int> DeleteAllAsync(IEnumerable<Code> ids, CancellationToken ct = default);
            }
            """;

        var result = RunGenerator(source);
        AssertNoErrors(result);
        var softDelete = ConverterDeleteAllStore(result, "SoftKeyStore");
        var enumStore = ConverterDeleteAllStore(result, "EnumKeyStore");

        Assert.Contains("UPDATE \\\"SoftKeys\\\" SET \\\"IsDeleted\\\" = 1", softDelete);
        Assert.Contains("Enumerable.Select(_args.Arg0, static _e => global::Inquiry.Entities.InquiryConverterCache<global::Demo.StrongIdConverter>.Instance.ToProvider(_e))", softDelete);
        Assert.Contains("Enumerable.Select(_args.Arg0, static _e => _e.ToString())", enumStore);
    }

    private static string ConverterDeleteAllStore(GeneratorTestResult result, string name)
    {
        var tree = Assert.Single(result.RunResult.GeneratedTrees,
            tree => tree.FilePath.EndsWith(name + ".InquiryStore.g.cs", StringComparison.Ordinal));
        return tree.GetText().ToString();
    }

    private static string ExpectedDeleteAllSql(string dialect, string table, bool providerIsString)
        => dialect switch
        {
            "Sqlite" => $"private const string _sqlDeleteWhere_DeleteAllAsync = \"DELETE FROM \\\"{table}\\\" WHERE \\\"Id\\\" IN (SELECT value FROM json_each(@Id))\";",
            "SqlServer" => $"private const string _sqlDeleteWhere_DeleteAllAsync = \"DELETE FROM [{table}] WHERE [Id] IN (SELECT [Value] FROM @Id)\";",
            "PostgreSql" => $"private const string _sqlDeleteWhere_DeleteAllAsync = \"DELETE FROM \\\"{table}\\\" WHERE \\\"Id\\\" = ANY(@Id)\";",
            "MySql" or "MariaDb" => $"private const string _sqlDeleteWhere_DeleteAllAsync = \"DELETE FROM `{table}` WHERE `Id` IN (SELECT jt.val FROM JSON_TABLE(@Id, '$[*]' COLUMNS(val {(providerIsString ? "LONGTEXT" : "BIGINT")} PATH '$')) jt)\";",
            "Oracle" => $"private const string _sqlDeleteWhere_DeleteAllAsync = \"DELETE FROM {table} WHERE Id IN (SELECT jt.val FROM JSON_TABLE(:iq1$Idxxxx$30d4cf864d6e68, '$[*]' COLUMNS(val {(providerIsString ? "VARCHAR2(4000)" : "NUMBER(19)")} PATH '$')) jt)\";",
            _ => throw new global::System.ArgumentOutOfRangeException(nameof(dialect)),
        };

    [global::System.Text.RegularExpressions.GeneratedRegex("StrongIdConverter>.Instance.ToProvider\\(")]
    private static partial global::System.Text.RegularExpressions.Regex StrongIdToProviderRegex();

    [global::System.Text.RegularExpressions.GeneratedRegex("RefIdConverter>.Instance.ToProvider\\(")]
    private static partial global::System.Text.RegularExpressions.Regex RefIdToProviderRegex();
}
