using UnambitiousFx.Functional.Failures;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing.Tests;

public sealed class RecordingEmitterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EmitAsync_WithoutConfiguration_SucceedsAndRecordsInOrder()
    {
        // Arrange
        var emitter = new RecordingEmitter();
        var first = new Created(1);
        var second = new Deleted(2);
        var third = new Created(3);

        // Act
        var result = await emitter.EmitAsync(first, Token);
        await emitter.EmitAsync(second, EmitMode.Outbox, Token);
        await emitter.EmitAsync(third, EmitMode.Now, Token);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(
            [
                new EmittedEvent(first, EmitMode.Default),
                new EmittedEvent(second, EmitMode.Outbox),
                new EmittedEvent(third, EmitMode.Now)
            ],
            emitter.Events);
    }

    [Fact]
    public async Task Emitted_WithSeveralEventTypes_ReturnsOnlyTheMatchingOnes()
    {
        // Arrange
        var emitter = new RecordingEmitter();
        await emitter.EmitAsync(new Created(1), Token);
        await emitter.EmitAsync(new Deleted(2), Token);
        await emitter.EmitAsync<IEvent>(new Created(3), Token);

        // Act
        var created = emitter.Emitted<Created>();

        // Assert
        Assert.Equal([new Created(1), new Created(3)], created);
        Assert.Equal(3, emitter.Emitted<IEvent>().Count);
        Assert.Empty(emitter.Emitted<Renamed>());
    }

    [Fact]
    public async Task EmitAsync_WithFailingEventType_ReturnsTheFailureAndRecordsTheEvent()
    {
        // Arrange
        var failure = new ConflictFailure("no");
        var emitter = new RecordingEmitter().Fails<Created>(failure);

        // Act
        var failed = await emitter.EmitAsync(new Created(1), Token);
        var succeeded = await emitter.EmitAsync(new Deleted(2), Token);

        // Assert
        Assert.True(failed.TryGetFailure(out var actual));
        Assert.Same(failure, actual);
        Assert.True(succeeded.IsSuccess);
        Assert.Single(emitter.Emitted<Created>());
    }

    [Fact]
    public async Task EmitAsync_WithSeveralMatchingFailures_ReturnsTheLastConfigured()
    {
        // Arrange
        var last = new ConflictFailure("last");
        var emitter = new RecordingEmitter()
            .Fails<IEvent>(new ConflictFailure("first"))
            .Fails<Created>(last);

        // Act
        var result = await emitter.EmitAsync(new Created(1), Token);
        var other = await emitter.EmitAsync(new Deleted(1), Token);

        // Assert
        Assert.True(result.TryGetFailure(out var actual));
        Assert.Same(last, actual);
        Assert.False(other.IsSuccess);
    }

    [Fact]
    public async Task EmitBatchAsync_WithoutConfiguration_SucceedsAndRecordsEveryEvent()
    {
        // Arrange
        var emitter = new RecordingEmitter();

        // Act
        var result = await emitter.EmitBatchAsync([new Created(1), new Created(2)], Token);
        await emitter.EmitBatchAsync([new Created(3)], EmitMode.Outbox, Token);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(
            [
                new EmittedEvent(new Created(1), EmitMode.Default),
                new EmittedEvent(new Created(2), EmitMode.Default),
                new EmittedEvent(new Created(3), EmitMode.Outbox)
            ],
            emitter.Events);
    }

    [Fact]
    public async Task EmitBatchAsync_WithFailingEventType_RecordsEveryEventAndCountsTheFailures()
    {
        // Arrange
        var emitter = new RecordingEmitter().Fails<Created>(new ConflictFailure("no"));

        // Act
        var result = await emitter.EmitBatchAsync<IEvent>([new Created(1), new Deleted(2)], Token);

        // Assert
        Assert.True(result.TryGetFailure(out var failure));
        Assert.Equal("1 out of 2 events failed to emit", failure.Message);
        Assert.Equal(2, emitter.Events.Count);
    }

    [Fact]
    public async Task EmitAsync_WithNullEvent_Throws()
    {
        // Arrange
        var emitter = new RecordingEmitter();

        // Act
        var act = async () => await emitter.EmitAsync<Created>(null!, Token);

        // Assert
        await Assert.ThrowsAsync<ArgumentNullException>(act);
        Assert.Empty(emitter.Events);
    }

    private sealed record Created(int Id) : IEvent;

    private sealed record Deleted(int Id) : IEvent;

    private sealed record Renamed(int Id) : IEvent;
}
