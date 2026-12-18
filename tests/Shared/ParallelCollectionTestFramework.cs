using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Inquiry.IntegrationTesting.Xunit;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
internal sealed class ParallelTestCasesAttribute : Attribute;

public sealed class ParallelCollectionTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName)
        => new ParallelCollectionTestFrameworkExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class ParallelCollectionTestFrameworkExecutor(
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
            using var assemblyRunner = new ParallelCollectionTestAssemblyRunner(
                TestAssembly,
                testCases,
                DiagnosticMessageSink,
                executionMessageSink,
                executionOptions);
            await assemblyRunner.RunAsync().ConfigureAwait(false);
        }
    }

    private sealed class ParallelCollectionTestAssemblyRunner(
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
            => new ParallelCollectionTestCollectionRunner(
                testCollection,
                testCases,
                DiagnosticMessageSink,
                messageBus,
                TestCaseOrderer,
                new ExceptionAggregator(Aggregator),
                cancellationTokenSource).RunAsync();
    }

    private sealed class ParallelCollectionTestCollectionRunner(
        ITestCollection testCollection,
        IEnumerable<IXunitTestCase> testCases,
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        ITestCaseOrderer testCaseOrderer,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
        : XunitTestCollectionRunner(testCollection, testCases, diagnosticMessageSink, messageBus, testCaseOrderer, aggregator, cancellationTokenSource)
    {
        protected override async Task<RunSummary> RunTestClassesAsync()
        {
            var disableParallelization = TestCollection.CollectionDefinition?
                .GetCustomAttributes(typeof(CollectionDefinitionAttribute))
                .FirstOrDefault()?
                .GetNamedArgument<bool>(nameof(CollectionDefinitionAttribute.DisableParallelization)) ?? false;

            if (disableParallelization)
            {
                return await base.RunTestClassesAsync().ConfigureAwait(false);
            }

            var classGroups = TestCases
                .GroupBy(static tc => tc.TestMethod.TestClass, TestClassComparer.Instance)
                .ToArray();

            if (classGroups.Length <= 1)
            {
                return await base.RunTestClassesAsync().ConfigureAwait(false);
            }

            var maxParallelism = Math.Clamp(Environment.ProcessorCount * 2, 2, 4);
            using var gate = new SemaphoreSlim(maxParallelism, maxParallelism);
            var aggregateLock = new Lock();
            var tasks = classGroups.Select(async group =>
            {
                if (CancellationTokenSource.IsCancellationRequested)
                {
                    return new RunSummary();
                }

                var parallelCases = group.Key.Class.GetCustomAttributes(typeof(ParallelTestCasesAttribute)).Any();
                if (parallelCases)
                {
                    var classAggregator = new ExceptionAggregator(Aggregator);
                    var parallelRunner = new ParallelCasesTestClassRunner(
                        group.Key,
                        (IReflectionTypeInfo)group.Key.Class,
                        group,
                        DiagnosticMessageSink,
                        MessageBus,
                        TestCaseOrderer,
                        classAggregator,
                        CancellationTokenSource,
                        CollectionFixtureMappings,
                        gate);
                    var classSummary = await Task.Run(parallelRunner.RunAsync).ConfigureAwait(false);
                    if (classAggregator.HasExceptions)
                    {
                        lock (aggregateLock)
                        {
                            Aggregator.Aggregate(classAggregator);
                        }
                    }

                    return classSummary;
                }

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

                    var classAggregator = new ExceptionAggregator(Aggregator);
                    var runner = new XunitTestClassRunner(
                        group.Key,
                        (IReflectionTypeInfo)group.Key.Class,
                        group,
                        DiagnosticMessageSink,
                        MessageBus,
                        TestCaseOrderer,
                        classAggregator,
                        CancellationTokenSource,
                        CollectionFixtureMappings);
                    var classSummary = await Task.Run(runner.RunAsync).ConfigureAwait(false);
                    if (classAggregator.HasExceptions)
                    {
                        lock (aggregateLock)
                        {
                            Aggregator.Aggregate(classAggregator);
                        }
                    }

                    return classSummary;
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

    private sealed class ParallelCasesTestClassRunner(
        ITestClass testClass,
        IReflectionTypeInfo @class,
        IEnumerable<IXunitTestCase> testCases,
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        ITestCaseOrderer testCaseOrderer,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource,
        IDictionary<Type, object> collectionFixtureMappings,
        SemaphoreSlim gate)
        : XunitTestClassRunner(testClass, @class, testCases, diagnosticMessageSink, messageBus, testCaseOrderer, aggregator, cancellationTokenSource, collectionFixtureMappings)
    {
        protected override async Task<RunSummary> RunTestMethodsAsync()
        {
            var aggregateLock = new Lock();
            var tasks = TestCases.Select(async testCase =>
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

                    var caseAggregator = new ExceptionAggregator(Aggregator);
                    var runner = new XunitTestMethodRunner(
                        testCase.TestMethod,
                        Class,
                        (IReflectionMethodInfo)testCase.TestMethod.Method,
                        [testCase],
                        DiagnosticMessageSink,
                        MessageBus,
                        caseAggregator,
                        CancellationTokenSource,
                        CreateTestClassConstructorArguments());
                    var caseSummary = await Task.Run(runner.RunAsync).ConfigureAwait(false);
                    if (caseAggregator.HasExceptions)
                    {
                        lock (aggregateLock)
                        {
                            Aggregator.Aggregate(caseAggregator);
                        }
                    }

                    return caseSummary;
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
