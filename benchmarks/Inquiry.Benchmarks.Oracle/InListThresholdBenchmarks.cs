using System.Data;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Order;
using Dapper;
using Inquiry.Northwind.Models;
using Inquiry.Stores;
using Oracle.ManagedDataAccess.Client;

namespace Inquiry.Benchmarks.Oracle;

/// <summary>
/// Small <c>IN</c> lists (#509). The generated store binds a list up to the dialect threshold as padded
/// scalar parameters, and a longer list through the collection transport. The two ADO.NET legs run the same
/// query and reader with each transport, so the threshold can be chosen from measurements.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[Orderer(SummaryOrderPolicy.Declared, MethodOrderPolicy.Declared)]
public class InListThresholdBenchmarks
{
    private const string SelectSql = "SELECT SHIPPERID, COMPANYNAME, PHONE FROM SHIPPERS";
    private const string TransportSql = SelectSql + " WHERE SHIPPERID IN (SELECT jt.val FROM JSON_TABLE(:ids, '$[*]' COLUMNS(val NUMBER(10) PATH '$')) jt)";

    private OracleBenchmarkDatabase _db = null!;
    private InListShipperStore _store = null!;
    private int[] _ids = null!;
    private string[] _names = null!;
    private string _scalarSql = null!;

    [Params(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 16, 17, 32, 33, 64, 100, 128, 1000)]
    public int ListSize { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _db = OracleBenchmarkDatabase.CreateAsync(1000).GetAwaiter().GetResult();
        _store = new InListShipperStore(_db.Inquiry);
        _ids = Enumerable.Range(0, ListSize).Select(static i => (i * 7 % 1000) + 1).ToArray();
        // The scalar leg sends the padded shape Inquiry sends below its threshold: the next power of two, up to 128.
        var scalarCount = ListSize <= 128 ? (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)ListSize) : ListSize;
        _names = Enumerable.Range(0, scalarCount).Select(static i => "p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        _scalarSql = SelectSql + " WHERE SHIPPERID IN (" + string.Join(", ", _names.Select(static name => ":" + name)) + ")";
    }

    [GlobalCleanup]
    public void GlobalCleanup()
        => _db.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static Shipper ReadShipper(System.Data.Common.DbDataReader reader) => new Shipper
    {
        ShipperID = reader.GetInt32(0),
        CompanyName = reader.GetString(1),
        Phone = reader.IsDBNull(2) ? null : reader.GetString(2),
    };

    private static async Task<int> ReadAllAsync(System.Data.Common.DbCommand command)
    {
        var list = new List<Shipper>();
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult | CommandBehavior.SequentialAccess);
        while (await reader.ReadAsync())
        {
            list.Add(ReadShipper(reader));
        }

        return list.Count;
    }

    private static string Json(int[] ids) => "[" + string.Join(",", ids) + "]";

    /// <summary>One scalar parameter per element, padded by repeating the last value as Inquiry pads short lists.</summary>
    [BenchmarkCategory("InList"), Benchmark(Baseline = true)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077", Justification = "The IN list holds generated parameter names only; the values are bound as parameters.")]
    public async Task<int> Scalar_AdoNet()
    {
        await using var connection = new OracleConnection(_db.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.BindByName = true;
        command.CommandText = _scalarSql;
        for (var i = 0; i < _names.Length; i++)
        {
            command.Parameters.Add(new OracleParameter(_names[i], OracleDbType.Int32) { Value = _ids[Math.Min(i, _ids.Length - 1)] });
        }

        return await ReadAllAsync(command);
    }

    /// <summary>The collection transport Inquiry binds above the threshold.</summary>
    [BenchmarkCategory("InList"), Benchmark]
    public async Task<int> Transport_AdoNet()
    {
        await using var connection = new OracleConnection(_db.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.BindByName = true;
        command.CommandText = TransportSql;
        command.Parameters.Add(new OracleParameter("ids", OracleDbType.Varchar2) { Value = Json(_ids) });
        return await ReadAllAsync(command);
    }

    [BenchmarkCategory("InList"), Benchmark]
    public async Task<int> Dapper()
    {
        await using var connection = new OracleConnection(_db.ConnectionString);
        await connection.OpenAsync();
        return (await connection.QueryAsync<Shipper>(SelectSql + " WHERE SHIPPERID IN :ids", new { ids = _ids })).AsList().Count;
    }

    [BenchmarkCategory("InList"), Benchmark]
    public async Task<int> Inquiry()
        => (await _store.ByIdsAsync(_ids)).Count;
}

/// <summary>A by-ids lookup over the seeded <c>Shippers</c> rows.</summary>
public partial class InListShipperStore : InquiryStore<Shipper>
{
    [InquirySelectAllByPredicate]
    [InquiryWhere("ShipperID", Compare.In)]
    public partial Task<IReadOnlyList<Shipper>> ByIdsAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken = default);
}
