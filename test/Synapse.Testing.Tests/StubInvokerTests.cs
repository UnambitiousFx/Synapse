using UnambitiousFx.Functional.Failures;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing.Tests;

public sealed class StubInvokerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task InvokeAsync_WithConfiguredValue_ReturnsItAndRecordsTheRequest()
    {
        // Arrange
        var invoker = new StubInvoker().Returns<Count, int>(1).Returns<Count, int>(3);

        // Act
        var result = await invoker.InvokeAsync(new Count("a"), Token);

        // Assert
        Assert.True(result.TryGetValue(out var value));
        Assert.Equal(3, value);
        Assert.Equal([new Count("a")], invoker.Sent<Count>());
    }

    [Fact]
    public async Task InvokeAsync_WithConfiguredFailure_ReturnsItWithAndWithoutResponse()
    {
        // Arrange
        var failure = new ConflictFailure("no");
        var invoker = new StubInvoker().Fails<Count>(failure).Fails<Delete>(failure);

        // Act
        var withResponse = await invoker.InvokeAsync(new Count("a"), Token);
        var withoutResponse = await invoker.InvokeAsync(new Delete(1), Token);

        // Assert
        Assert.True(withResponse.TryGetFailure(out var first));
        Assert.Same(failure, first);
        Assert.True(withoutResponse.TryGetFailure(out var second));
        Assert.Same(failure, second);
    }

    [Fact]
    public async Task InvokeAsync_WithSucceeds_ReturnsSuccess()
    {
        // Arrange
        var invoker = new StubInvoker().Succeeds<Delete>();

        // Act
        var result = await invoker.InvokeAsync(new Delete(1), Token);

        // Assert
        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvokeAsync_WithRequestWithAndWithoutResponse_KeepsBothAnswers(bool valueFirst)
    {
        // Arrange
        var invoker = new StubInvoker();
        _ = valueFirst
            ? invoker.Returns<Both, int>(3).Succeeds<Both>()
            : invoker.Succeeds<Both>().Returns<Both, int>(3);

        // Act
        var withResponse = await invoker.InvokeAsync<int>(new Both(), Token);
        var withoutResponse = await invoker.InvokeAsync<Both>(new Both(), Token);

        // Assert
        Assert.True(withResponse.TryGetValue(out var value));
        Assert.Equal(3, value);
        Assert.True(withoutResponse.IsSuccess);
    }

    [Fact]
    public async Task InvokeAsync_WithoutAnswer_ThrowsNamingTheRequestTypeAndRecordsTheRequest()
    {
        // Arrange
        var invoker = new StubInvoker();

        // Act
        var withResponse = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await invoker.InvokeAsync(new Count("a"), Token));
        var withoutResponse = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await invoker.InvokeAsync(new Delete(1), Token));

        // Assert
        Assert.Equal(
            "No answer configured for request type 'Count'. " +
            "Call Returns<Count, Int32>(value) or Fails<Count>(failure) on the StubInvoker.",
            withResponse.Message);
        Assert.Equal(
            "No answer configured for request type 'Delete'. " +
            "Call Succeeds<Delete>() or Fails<Delete>(failure) on the StubInvoker.",
            withoutResponse.Message);
        Assert.Equal([new Count("a"), new Delete(1)], invoker.Requests);
    }

    [Fact]
    public void InvokeStreamAsync_Always_ThrowsNamingTheRequestType()
    {
        // Arrange
        var invoker = new StubInvoker();

        // Act
        var exception = Assert.Throws<NotSupportedException>(() =>
            invoker.InvokeStreamAsync(new Watch(), Token));

        // Assert
        Assert.Equal("StubInvoker does not support streaming requests, but received 'Watch'.", exception.Message);
    }

    private sealed record Count(string Filter) : IQuery<int>;

    private sealed record Delete(int Id) : ICommand;

    private sealed record Both : IRequest, IRequest<int>;

    private sealed record Watch : IStreamRequest<int>;
}
