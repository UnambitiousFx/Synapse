using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing;

/// <summary>
///     Registers the test doubles in a container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Replaces the registered <see cref="IEmitter" /> and <see cref="IInvoker" /> with test doubles, shared by every
    ///     scope. Can be called before or after <c>AddSynapse</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="emitter">The emitter to resolve as <see cref="IEmitter" />.</param>
    /// <param name="invoker">The invoker to resolve as <see cref="IInvoker" />.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection ReplaceEmitterAndInvoker(this IServiceCollection services,
        RecordingEmitter emitter,
        StubInvoker invoker)
    {
        services.Replace(ServiceDescriptor.Singleton<IEmitter>(emitter));
        services.Replace(ServiceDescriptor.Singleton<IInvoker>(invoker));
        return services;
    }
}
