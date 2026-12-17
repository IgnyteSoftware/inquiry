using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework(
    "Inquiry.Generators.Tests.ParallelMethodTestFramework",
    "Inquiry.Generators.Tests")]

namespace Inquiry.Generators.Tests;

public sealed class ParallelMethodTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName)
        => new ParallelMethodTestFrameworkExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class ParallelMethodTestFrameworkExecutor(
        AssemblyName assemblyName,
        ISourceInformationProvider sourceInformationProvider,
        IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("AsyncUsage", "S3168", Justification = "xUnit v2 XunitTestFrameworkExecutor.RunTestCases requires a void signature.")]
        protected override async void RunTestCases(
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions)
        {
            using var assemblyRunner = new ParallelMethodTestAssemblyRunner(
                TestAssembly,
                testCases,
                DiagnosticMessageSink,
                executionMessageSink,
                executionOptions);
            await assemblyRunner.RunAsync().ConfigureAwait(false);
        }
    }

    private sealed class ParallelMethodTestAssemblyRunner(
        ITestAssembly testAssembly,
        IEnumerable<IXunitTestCase> testCases,
        IMessageSink diagnosticMessageSink,
        IMessageSink executionMessageSink,
        ITestFrameworkExecutionOptions executionOptions)
        : XunitTestAssemblyRunner(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions)
    {
        protected override Task<RunSummary> RunTestCollectionAsync(
            IMessageBus messageBus,
            ITestCollection testCollection,
            IEnumerable<IXunitTestCase> testCases,
            CancellationTokenSource cancellationTokenSource)
            => new ParallelMethodTestCollectionRunner(
                testCollection,
                testCases,
                DiagnosticMessageSink,
                messageBus,
                TestCaseOrderer,
                new ExceptionAggregator(Aggregator),
                cancellationTokenSource).RunAsync();
    }

    private sealed class ParallelMethodTestCollectionRunner(
        ITestCollection testCollection,
        IEnumerable<IXunitTestCase> testCases,
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        ITestCaseOrderer testCaseOrderer,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
        : XunitTestCollectionRunner(testCollection, testCases, diagnosticMessageSink, messageBus, testCaseOrderer, aggregator, cancellationTokenSource)
    {
        protected override Task<RunSummary> RunTestClassAsync(
            ITestClass testClass,
            IReflectionTypeInfo @class,
            IEnumerable<IXunitTestCase> testCases)
            => new ParallelMethodTestClassRunner(
                testClass,
                @class,
                testCases,
                DiagnosticMessageSink,
                MessageBus,
                TestCaseOrderer,
                new ExceptionAggregator(Aggregator),
                CancellationTokenSource,
                CollectionFixtureMappings).RunAsync();
    }

    private sealed class ParallelMethodTestClassRunner(
        ITestClass testClass,
        IReflectionTypeInfo @class,
        IEnumerable<IXunitTestCase> testCases,
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        ITestCaseOrderer testCaseOrderer,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource,
        IDictionary<Type, object> collectionFixtureMappings)
        : XunitTestClassRunner(testClass, @class, testCases, diagnosticMessageSink, messageBus, testCaseOrderer, aggregator, cancellationTokenSource, collectionFixtureMappings)
    {
        protected override async Task<RunSummary> RunTestMethodsAsync()
        {
            var methodGroups = TestCases
                .GroupBy(static tc => tc.TestMethod, TestMethodComparer.Instance)
                .ToArray();

            if (methodGroups.Length <= 1)
            {
                return await base.RunTestMethodsAsync().ConfigureAwait(false);
            }

            var maxParallelism = Math.Max(1, Environment.ProcessorCount);
            using var gate = new SemaphoreSlim(maxParallelism, maxParallelism);
            var aggregateLock = new Lock();
            var tasks = methodGroups.Select(async group =>
            {
                var acquired = false;
                try
                {
                    try
                    {
                        await gate.WaitAsync(CancellationTokenSource.Token).ConfigureAwait(false);
                        acquired = true;
                    }
                    catch (OperationCanceledException) when (CancellationTokenSource.IsCancellationRequested)
                    {
                        return new RunSummary();
                    }

                    var methodAggregator = new ExceptionAggregator(Aggregator);
                    var runner = new XunitTestMethodRunner(
                        group.Key,
                        Class,
                        (IReflectionMethodInfo)group.Key.Method,
                        group,
                        DiagnosticMessageSink,
                        MessageBus,
                        methodAggregator,
                        CancellationTokenSource,
                        CreateTestClassConstructorArguments());
                    var methodSummary = await Task.Run(runner.RunAsync).ConfigureAwait(false);
                    if (methodAggregator.HasExceptions)
                    {
                        lock (aggregateLock)
                        {
                            Aggregator.Aggregate(methodAggregator);
                        }
                    }

                    return methodSummary;
                }
                finally
                {
                    if (acquired)
                    {
                        gate.Release();
                    }
                }
            }).ToArray();

            var summaries = await Task.WhenAll(tasks).ConfigureAwait(false);
            var summary = new RunSummary();
            foreach (var item in summaries)
            {
                summary.Aggregate(item);
            }

            return summary;
        }
    }
}
