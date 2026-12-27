using Microsoft.Extensions.DependencyInjection;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplaceEmitterAndInvoker_BeforeOrAfterAddSynapse_ResolvesTheTestDoubles(bool replaceFirst)
    {
        // Arrange
        var emitter = new RecordingEmitter();
        var invoker = new StubInvoker();
        var services = new ServiceCollection().AddLogging();

        // Act
        if (replaceFirst)
        {
            services.ReplaceEmitterAndInvoker(emitter, invoker).AddSynapse(_ => { });
        }
        else
        {
            services.AddSynapse(_ => { }).ReplaceEmitterAndInvoker(emitter, invoker);
        }

        // Assert
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.Same(emitter, Assert.Single(scope.ServiceProvider.GetServices<IEmitter>()));
        Assert.Same(invoker, Assert.Single(scope.ServiceProvider.GetServices<IInvoker>()));
    }
}
