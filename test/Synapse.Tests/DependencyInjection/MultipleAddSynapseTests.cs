using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Contexts;
using UnambitiousFx.Synapse.Publish;
using UnambitiousFx.Synapse.Publish.Orchestrators;
using UnambitiousFx.Synapse.Publish.Outbox;
using UnambitiousFx.Synapse.Tests.Definitions;

namespace UnambitiousFx.Synapse.Tests.DependencyInjection;

/// <summary>
///     Several <c>AddSynapse</c> calls on one service collection, as modules that register themselves make (#250).
/// </summary>
public sealed class MultipleAddSynapseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AddSynapse_CalledPerModule_KeepsTheRequestHandlersOfEveryCall()
    {
        // Arrange (Given)
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSynapse(cfg =>
            {
                cfg.RegisterRequestHandler<FirstHandler, FirstRequest, int>();
                cfg.RegisterRequestHandler<FirstVoidHandler, FirstVoidRequest>();
                cfg.RegisterStreamRequestHandler<FirstStreamHandler, FirstStream, int>();
            })
            .AddSynapse(cfg => cfg.RegisterRequestHandler<SecondHandler, SecondRequest, int>())
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var invoker = scope.ServiceProvider.GetRequiredService<IInvoker>();

        // Act (When)
        var first = await invoker.InvokeAsync(new FirstRequest(), Ct);
        var second = await invoker.InvokeAsync(new SecondRequest(), Ct);
        var firstVoid = await invoker.InvokeAsync(new FirstVoidRequest(), Ct);
        var items = new List<Result<int>>();
        await foreach (var item in invoker.InvokeStreamAsync(new FirstStream(), Ct))
        {
            items.Add(item);
        }

        // Assert (Then)
        Assert.True(first.TryGetValue(out var firstValue));
        Assert.Equal(1, firstValue);
        Assert.True(second.TryGetValue(out var secondValue));
        Assert.Equal(2, secondValue);
        Assert.True(firstVoid.IsSuccess);
        Assert.Single(items);
    }

    [Fact]
    public void AddSynapse_SameEventInTwoCalls_RegistersItsDispatcherOnce()
    {
        // Arrange (Given)
        using var provider = new ServiceCollection()
            .AddSynapse(cfg => cfg.RegisterEventHandler<EventExampleHandler1, EventExample>())
            .AddSynapse(cfg => cfg.RegisterEventHandler<EventExampleHandler2, EventExample>())
            .BuildServiceProvider();

        // Act (When)
        var options = provider.GetRequiredService<IOptions<EventDispatcherOptions>>().Value;

        // Assert (Then)
        Assert.Equal([typeof(EventExample)], options.Dispatchers.Keys);
    }

    [Fact]
    public async Task AddSynapse_CalledPerModule_DescribesThePipelinesOfEveryCall()
    {
        // Arrange (Given)
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSynapse(cfg =>
            {
                cfg.RegisterRequestHandler<FirstHandler, FirstRequest, int>();
                cfg.RegisterEventHandler<EventExampleHandler1, EventExample>();
            })
            .AddSynapse(cfg => cfg.RegisterRequestHandler<SecondHandler, SecondRequest, int>())
            .BuildServiceProvider();

        // Act (When)
        var describer = provider.GetRequiredService<IPipelineDescriber>();

        // Assert (Then)
        Assert.NotNull(describer.Describe(typeof(FirstRequest)));
        Assert.NotNull(describer.Describe(typeof(SecondRequest)));
        Assert.NotNull(describer.DescribeEvent(typeof(EventExample)));
    }

    [Fact]
    public async Task AddSynapse_LaterCallWithoutSettings_KeepsTheEarlierSettings()
    {
        // Arrange (Given)
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSynapse(Configure)
            .AddSynapse(_ => { })
            .BuildServiceProvider();

        // Act (When) / Assert (Then)
        AssertConfigured(provider);
    }

    [Fact]
    public async Task AddSynapse_LaterCallWithSettings_ReplacesTheDefaults()
    {
        // Arrange (Given)
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSynapse(_ => { })
            .AddSynapse(Configure)
            .BuildServiceProvider();

        // Act (When) / Assert (Then)
        AssertConfigured(provider);
    }

    private static void Configure(ISynapseConfig cfg)
    {
        cfg.SetEventOutboxStorage<CustomStorage>()
            .SetDefaultPublishingMode(EmitMode.Outbox)
            .SetEventOrchestrator<ConcurrentEventOrchestrator>()
            .UseSlimContextFactory()
            .DisableInMemoryOutboxProductionWarning();
    }

    private static void AssertConfigured(IServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        Assert.IsType<CustomStorage>(scope.ServiceProvider.GetRequiredService<IEventOutboxStorage>());
        Assert.IsType<ConcurrentEventOrchestrator>(scope.ServiceProvider.GetRequiredService<IEventOrchestrator>());
        Assert.IsType<SlimContextFactory>(scope.ServiceProvider.GetRequiredService<IContextFactory>());
        Assert.Equal(EmitMode.Outbox, provider.GetRequiredService<IOptions<PublisherOptions>>().Value.DefaultMode);
        Assert.Empty(provider.GetServices<IHostedService>().OfType<InMemoryOutboxProductionCheck>());
    }

    private sealed record FirstRequest : IRequest<int>;

    private sealed record SecondRequest : IRequest<int>;

    private sealed record FirstVoidRequest : IRequest;

    private sealed record FirstStream : IStreamRequest<int>;

    private sealed class FirstHandler : IRequestHandler<FirstRequest, int>
    {
        public ValueTask<Result<int>> HandleAsync(FirstRequest request, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Result.Success(1));
        }
    }

    private sealed class SecondHandler : IRequestHandler<SecondRequest, int>
    {
        public ValueTask<Result<int>> HandleAsync(SecondRequest request, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Result.Success(2));
        }
    }

    private sealed class FirstVoidHandler : IRequestHandler<FirstVoidRequest>
    {
        public ValueTask<Result> HandleAsync(FirstVoidRequest request, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Result.Success());
        }
    }

    private sealed class FirstStreamHandler : IStreamRequestHandler<FirstStream, int>
    {
        public async IAsyncEnumerable<Result<int>> HandleAsync(FirstStream request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return Result.Success(1);
        }
    }

    private sealed class CustomStorage : IEventOutboxStorage
    {
        public ValueTask<Result> AddAsync<TEvent>(TEvent @event, IReadOnlyDictionary<string, string> headers,
            CancellationToken cancellationToken = default) where TEvent : class, IEvent
        {
            throw new NotSupportedException();
        }

        public ValueTask<IReadOnlyList<OutboxEntry>> GetPendingEventsAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask<Result> MarkAsProcessedAsync(Guid id, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask<Result> ClearAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask<Result> MarkAsFailedAsync(Guid id, string reason, bool deadLetter,
            DateTimeOffset? nextAttemptAt = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask<IReadOnlyList<OutboxEntry>> GetDeadLetterEventsAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask<int?> GetAttemptCountAsync(Guid id, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask<int> GetPendingCountAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask<int> GetRetryingCountAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask<int> GetDeadLetterCountAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask<TimeSpan?> GetOldestPendingAgeAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
