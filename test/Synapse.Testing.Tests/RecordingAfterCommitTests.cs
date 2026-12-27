using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing.Tests;

public sealed class RecordingAfterCommitTests
{
    [Fact]
    public void Register_WithAnAction_RecordsItWithoutRunningIt()
    {
        // Arrange
        var afterCommit = new RecordingAfterCommit();
        var ran = false;
        Func<CancellationToken, ValueTask> action = _ =>
        {
            ran = true;
            return ValueTask.CompletedTask;
        };

        // Act
        afterCommit.Register(action);

        // Assert
        Assert.Same(action, Assert.Single(afterCommit.Actions));
        Assert.False(ran);
    }

    [Fact]
    public void Register_WithNull_Throws()
    {
        // Arrange
        var afterCommit = new RecordingAfterCommit();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => afterCommit.Register(null!));
    }

    [Fact]
    public async Task RunAsync_WithSeveralActions_AwaitsThemInRegistrationOrder()
    {
        // Arrange
        var afterCommit = new RecordingAfterCommit();
        var ran = new List<int>();
        afterCommit.Register(async _ =>
        {
            await Task.Yield();
            ran.Add(1);
        });
        afterCommit.Register(_ =>
        {
            ran.Add(2);
            return ValueTask.CompletedTask;
        });

        // Act
        await afterCommit.RunAsync();

        // Assert
        Assert.Equal([1, 2], ran);
    }

    [Fact]
    public async Task RunAsync_CalledTwice_RunsEachActionOnce()
    {
        // Arrange
        var afterCommit = new RecordingAfterCommit();
        var runs = 0;
        afterCommit.Register(_ =>
        {
            runs++;
            return ValueTask.CompletedTask;
        });

        // Act
        await afterCommit.RunAsync();
        await afterCommit.RunAsync();

        // Assert
        Assert.Equal(1, runs);
        Assert.Empty(afterCommit.Actions);
    }

    [Fact]
    public async Task RunAsync_WithAThrowingAction_ThrowsItsExceptionAndKeepsTheNextActions()
    {
        // Arrange
        var afterCommit = new RecordingAfterCommit();
        var exception = new IOException("disk");
        Func<CancellationToken, ValueTask> next = _ => ValueTask.CompletedTask;
        afterCommit.Register(_ => throw exception);
        afterCommit.Register(next);

        // Act
        var thrown = await Assert.ThrowsAsync<IOException>(() => afterCommit.RunAsync().AsTask());

        // Assert
        Assert.Same(exception, thrown);
        Assert.Same(next, Assert.Single(afterCommit.Actions));
    }

    [Fact]
    public async Task Register_FromARunningAction_ThrowsLikeTheRealOne()
    {
        // Arrange
        var afterCommit = new RecordingAfterCommit();
        afterCommit.Register(_ =>
        {
            afterCommit.Register(_ => ValueTask.CompletedTask);
            return ValueTask.CompletedTask;
        });

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => afterCommit.RunAsync().AsTask());

        // Assert: the run is over, so registering works again.
        afterCommit.Register(_ => ValueTask.CompletedTask);
        Assert.Single(afterCommit.Actions);
    }
}
