[assembly: Xunit.TestFramework(
    "Inquiry.IntegrationTesting.Xunit.ParallelCollectionTestFramework",
    "Inquiry.MariaDb.Tests")]

namespace Inquiry.MariaDb.Tests.Fixtures;

[CollectionDefinition(Name)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711", Justification = "xUnit collection definitions use the <Name>Collection convention; this type is not a collection.")]
public sealed class MariaDbCollection : ICollectionFixture<MariaDbContainerFixture>
{
    public const string Name = "MariaDb";
}
