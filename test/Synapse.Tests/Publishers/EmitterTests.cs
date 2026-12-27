using JetBrains.Annotations;
using Microsoft.Extensions.Options;
using NSubstitute;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Publish;
using UnambitiousFx.Synapse.Publish.Outbox;
using UnambitiousFx.Synapse.Tests.Definitions;

namespace UnambitiousFx.Synapse.Tests.Publishers;

[TestSubject(typeof(Emitter))]
public sealed class EmitterTests
{
    private readonly List<string> _dispatched = [];
    private readonly Emitter _emitter;
    private readonly IEventDispatcher _eventDispatcher;
    private readonly IOutboxManager _outboxManager;
    private readonly List<string> _stored = [];

    public EmitterTests()
    {
        _eventDispatcher = Substitute.For<IEventDispatcher>();
        _outboxManager = Substitute.For<IOutboxManager>();

        _emitter = new Emitter(
            _eventDispatcher,
            _outboxManager,
            Options.Create(new PublisherOptions())
        );
    }

    [Fact]
    public async Task GivenAnEvent_WhenPublish_ShouldDispatchEvent()
    {
        var @event = new EventExample("Event 1");
        _eventDispatcher.DispatchAsync(@event, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var result = await _emitter.EmitAsync(
            @event,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task GivenAnEvent_WhenPublishWithOutbox_ShouldDispatchEvent()
    {
        _outboxManager.StoreAsync(Arg.Any<IEvent>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        var @event = new EventExample("Event 1");
        _eventDispatcher.DispatchAsync(@event, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var result = await _emitter.EmitAsync(
            @event,
            EmitMode.Outbox,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData(EmitMode.Now)]
    [InlineData(EmitMode.Outbox)]
    public async Task EmitAsync_WithDefaultMode_UsesTheConfiguredMode(EmitMode configured)
    {
        // Arrange (Given)
        var emitter = CreateEmitter(configured);
        SetupResults(_ => Result.Success());

        // Act (When)
        await emitter.EmitAsync(new EventExample("1"), EmitMode.Default, TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.Equal(["1"], configured == EmitMode.Now ? _dispatched : _stored);
        Assert.Empty(configured == EmitMode.Now ? _stored : _dispatched);
    }

    [Theory]
    [InlineData(EmitMode.Now)]
    [InlineData(EmitMode.Outbox)]
    public async Task EmitBatchAsync_WithDefaultMode_SendsEveryEventThroughTheConfiguredMode(EmitMode configured)
    {
        // Arrange (Given)
        var emitter = CreateEmitter(configured);
        SetupResults(_ => Result.Success());

        // Act (When)
        var result = await emitter.EmitBatchAsync([new EventExample("1"), new EventExample("2")],
            EmitMode.Default, TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(["1", "2"], configured == EmitMode.Now ? _dispatched : _stored);
        Assert.Empty(configured == EmitMode.Now ? _stored : _dispatched);
    }

    [Theory]
    [InlineData(EmitMode.Now, "1 out of 3 events failed to dispatch")]
    [InlineData(EmitMode.Outbox, "1 out of 3 events failed to store in outbox")]
    public async Task EmitBatchAsync_WhenOneEventFails_SendsTheOthersAndReportsTheFailure(EmitMode mode, string message)
    {
        // Arrange (Given)
        SetupResults(e => e.Name == "2" ? Result.Failure("boom") : Result.Success());

        // Act (When)
        var result = await _emitter.EmitBatchAsync(
            [new EventExample("1"), new EventExample("2"), new EventExample("3")], mode,
            TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.True(result.TryGetFailure(out var failure));
        Assert.Equal(message, failure.Message);
        Assert.Equal(["1", "2", "3"], mode == EmitMode.Now ? _dispatched : _stored);
    }

    [Fact]
    public async Task EmitBatchAsync_WithoutEvents_SucceedsWithoutSendingAnything()
    {
        // Arrange (Given)
        SetupResults(_ => Result.Success());

        // Act (When)
        var result = await _emitter.EmitBatchAsync(Array.Empty<EventExample>(), TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Empty(_dispatched);
        Assert.Empty(_stored);
    }

    [Fact]
    public async Task EmitBatchAsync_WhenTheConfiguredModeIsDefault_Throws()
    {
        // Arrange (Given)
        var emitter = CreateEmitter(EmitMode.Default);

        // Act (When)
        var exception = await Record.ExceptionAsync(async () =>
            await emitter.EmitBatchAsync([new EventExample("1")], TestContext.Current.CancellationToken));

        // Assert (Then)
        Assert.IsType<InvalidOperationException>(exception);
    }

    private Emitter CreateEmitter(EmitMode defaultMode)
    {
        return new Emitter(_eventDispatcher, _outboxManager,
            Options.Create(new PublisherOptions { DefaultMode = defaultMode }));
    }

    private void SetupResults(Func<EventExample, Result> resultOf)
    {
        _eventDispatcher.DispatchAsync(Arg.Any<EventExample>(), Arg.Any<CancellationToken>())
            .Returns(call => Record(_dispatched, call.Arg<EventExample>()));
        _outboxManager.StoreAsync(Arg.Any<EventExample>(), Arg.Any<CancellationToken>())
            .Returns(call => Record(_stored, call.Arg<EventExample>()));

        ValueTask<Result> Record(List<string> names, EventExample @event)
        {
            names.Add(@event.Name);
            return new ValueTask<Result>(resultOf(@event));
        }
    }

    [Fact]
    public async Task GivenOutboxEvent_WhenCommit_ShouldDelegateToOutboxManager()
    {
        var @event = new EventExample("Event 1");
        _outboxManager.ProcessPendingAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var outboxCommit = new OutboxCommit(_outboxManager);
        var result = await outboxCommit.CommitAsync(TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        await _outboxManager.Received(1).ProcessPendingAsync(Arg.Any<CancellationToken>());
    }
}