using System.Data.Common;
using Inquiry.Connections;
using Inquiry.Interceptors;
using Inquiry.Pipeline;

namespace Inquiry.Tests;

public sealed class DefaultInquiryTimeProviderTests
{
    [Fact]
    public async Task ConcurrentFirstReadPublishesOneInstanceForTransientTimeProvider()
    {
        using var barrier = new Barrier(2);
        var services = new TransientTimeProviderServiceProvider(barrier);
        var factory = new UnusedConnectionFactory();
        var pipeline = new InquiryRequestPipeline(factory, Array.Empty<IInquiryCommandInterceptor>());
        var inquiry = new DefaultInquiry(pipeline, factory, Array.Empty<IInquiryCommandInterceptor>(), services);

        var first = Task.Run(() => inquiry.TimeProvider);
        var second = Task.Run(() => inquiry.TimeProvider);
        var observed = await Task.WhenAll(first, second);

        Assert.Same(observed[0], observed[1]);
        Assert.Same(observed[0], inquiry.TimeProvider);
    }

    private sealed class TransientTimeProviderServiceProvider(Barrier barrier) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType != typeof(TimeProvider))
            {
                return null;
            }

            barrier.SignalAndWait(TimeSpan.FromSeconds(5));
            return new StubTimeProvider();
        }
    }

    private sealed class StubTimeProvider : TimeProvider
    {
    }

    private sealed class UnusedConnectionFactory : IInquiryConnectionFactory
    {
        public ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
