[assembly: Xunit.TestFramework(
    "Inquiry.IntegrationTesting.Xunit.ParallelCollectionTestFramework",
    "Inquiry.SqlServer.Tests")]

namespace Inquiry.SqlServer.Tests.Fixtures;

[CollectionDefinition(Name)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711", Justification = "xUnit collection definitions use the <Name>Collection convention; this type is not a collection.")]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerContainerFixture>
{
    public const string Name = "SqlServer";
}
