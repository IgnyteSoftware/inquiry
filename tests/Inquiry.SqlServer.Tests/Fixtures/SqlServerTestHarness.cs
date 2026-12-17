using System.Runtime.ExceptionServices;
using Inquiry.DependencyInjection;
using Inquiry.FeatureCatalog;
using Inquiry.Northwind;
using Inquiry.Northwind.Stores;
using Inquiry.SqlServer.DependencyInjection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Inquiry.SqlServer.Tests.Fixtures;

/// <summary>
/// Creates a throwaway SQL Server database, runs the Northwind DDL against it, and exposes
/// a configured <see cref="ServiceProvider"/>. The database is dropped on disposal so
/// parallel test classes never collide on table state.
/// </summary>
internal sealed class SqlServerTestHarness : IAsyncDisposable
{
    internal static string? TmpDataDirectory { get; set; }

    private readonly string _adminConnectionString;
    private readonly string _databaseName;

    private SqlServerTestHarness(string adminConnectionString, string databaseName, string connectionString, ServiceProvider services)
    {
        _adminConnectionString = adminConnectionString;
        _databaseName = databaseName;
        ConnectionString = connectionString;
        Services = services;
    }

    public string ConnectionString { get; }

    public ServiceProvider Services { get; }

    public T GetRequiredService<T>() where T : notnull => Services.GetRequiredService<T>();

    public static Task<SqlServerTestHarness> CreateAsync(string adminConnectionString, string? namePrefix = null)
        => CreateFromDdlAsync(adminConnectionString, NorthwindSchema.SqlServerDdl, namePrefix);

    public static async Task<SqlServerTestHarness> CreateFromDdlAsync(
        string adminConnectionString,
        string ddl,
        string? namePrefix = null,
        bool provisionProviderArtifacts = true,
        Action<string>? databaseCreated = null,
        Action<IServiceCollection>? configureServices = null,
        Action<InquiryOptions>? configureOptions = null)
    {
        var prefix = namePrefix ?? "Inquiry";
        var databaseName = prefix + "_" + Guid.NewGuid().ToString("N");
        var wasCreated = false;

        var connectionString = new SqlConnectionStringBuilder(adminConnectionString)
        {
            InitialCatalog = databaseName,
        }.ToString();

        try
        {
            await using (var admin = new SqlConnection(adminConnectionString))
            {
                await admin.OpenAsync();
                var quotedName = databaseName.Replace("]", "]]", StringComparison.Ordinal);
                var tmpDataDir = TmpDataDirectory;
                await using (var cmd = admin.CreateCommand())
                {
                    if (!string.IsNullOrEmpty(tmpDataDir))
                    {
                        var literalName = databaseName.Replace("'", "''", StringComparison.Ordinal);
                        cmd.CommandText =
                            $"CREATE DATABASE [{quotedName}] " +
                            $"ON (NAME = N'{literalName}', FILENAME = N'{tmpDataDir}/{literalName}.mdf') " +
                            $"LOG ON (NAME = N'{literalName}_log', FILENAME = N'{tmpDataDir}/{literalName}_log.ldf');";
                    }
                    else
                    {
                        cmd.CommandText = $"CREATE DATABASE [{quotedName}];";
                    }

                    await cmd.ExecuteNonQueryAsync();
                }

                wasCreated = true;
                databaseCreated?.Invoke(databaseName);

                await using var alterCmd = admin.CreateCommand();
                alterCmd.CommandText = $"ALTER DATABASE [{quotedName}] SET DELAYED_DURABILITY = FORCED;";
                await alterCmd.ExecuteNonQueryAsync();
            }

            await using (var db = new SqlConnection(connectionString))
            {
                await db.OpenAsync();
                if (provisionProviderArtifacts)
                {
                    await using var artifacts = db.CreateCommand();
                    artifacts.CommandText = global::Inquiry.Generated.InquiryGeneratedSchema.ProviderArtifactsDdl;
                    await artifacts.ExecuteNonQueryAsync();
                }

                await using var cmd = db.CreateCommand();
                cmd.CommandText = ddl;
                await cmd.ExecuteNonQueryAsync();
            }

            var serviceCollection = new ServiceCollection();
            if (configureOptions is null)
            {
                serviceCollection.AddInquiry(typeof(CustomerStore).Assembly, typeof(GuidItemStore).Assembly, typeof(VersionedItemStore).Assembly);
            }
            else
            {
                serviceCollection.AddInquiry(configureOptions, typeof(CustomerStore).Assembly, typeof(GuidItemStore).Assembly, typeof(VersionedItemStore).Assembly);
            }

            serviceCollection.AddInquirySqlServer(connectionString);
            configureServices?.Invoke(serviceCollection);
            var services = serviceCollection.BuildServiceProvider();

            return new SqlServerTestHarness(adminConnectionString, databaseName, connectionString, services);
        }
        catch (Exception setupException) when (wasCreated)
        {
            ClearDatabasePool(connectionString);
            try
            {
                await DropDatabaseAsync(adminConnectionString, databaseName);
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(
                    $"SQL Server test database '{databaseName}' setup and cleanup both failed.",
                    setupException,
                    cleanupException);
            }

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Exception? serviceFailure = null;
        try
        {
            await Services.DisposeAsync();
        }
        catch (Exception ex)
        {
            serviceFailure = ex;
        }

        // Force-close pooled connections so DROP DATABASE doesn't fail with "database in use".
        ClearDatabasePool(ConnectionString);

        try
        {
            await DropDatabaseAsync(_adminConnectionString, _databaseName);
        }
        catch (Exception cleanupException) when (serviceFailure is not null)
        {
            throw new AggregateException(
                $"SQL Server test database '{_databaseName}' service disposal and cleanup both failed.",
                serviceFailure,
                cleanupException);
        }
        catch
        {
            // Best-effort cleanup. Don't fail the test on teardown.
        }

        if (serviceFailure is not null)
        {
            ExceptionDispatchInfo.Throw(serviceFailure);
        }
    }

    private static void ClearDatabasePool(string connectionString)
    {
        using var pooled = new SqlConnection(connectionString);
        SqlConnection.ClearPool(pooled);
    }

    private static async Task DropDatabaseAsync(string adminConnectionString, string databaseName)
    {
        var literalName = databaseName.Replace("'", "''", StringComparison.Ordinal);
        var quotedName = databaseName.Replace("]", "]]", StringComparison.Ordinal);

        await using var admin = new SqlConnection(adminConnectionString);
        await admin.OpenAsync();
        await using var cmd = admin.CreateCommand();
        cmd.CommandText =
            $"IF DB_ID(N'{literalName}') IS NOT NULL " +
            $"BEGIN " +
            $"  ALTER DATABASE [{quotedName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
            $"  DROP DATABASE [{quotedName}]; " +
            $"END;";
        await cmd.ExecuteNonQueryAsync();
    }
}
