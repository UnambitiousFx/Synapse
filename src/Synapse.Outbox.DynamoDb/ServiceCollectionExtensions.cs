using Amazon.DynamoDBv2;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb;

/// <summary>
///     DI registration helpers for the DynamoDB outbox storage.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers <see cref="DynamoDbEventOutboxStorage" /> and <see cref="DynamoDbOutboxTransaction" /> Scoped. Call
    ///     <c>ISynapseConfig.SetEventOutboxStorage&lt;DynamoDbEventOutboxStorage&gt;()</c> inside <c>AddSynapse</c> to
    ///     make it the active outbox storage.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Call this <b>before</b> <c>AddSynapse</c>, so <c>SetEventOutboxStorage</c> forwards
    ///         <c>IEventOutboxStorage</c> to this registration and both resolve to the same instance per scope.
    ///     </para>
    ///     <para>
    ///         Requests go through the <see cref="IAmazonDynamoDB" /> registered in DI, which the application provides.
    ///     </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets the table and, optionally, its key names and the number of shards.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException">An option is not valid.</exception>
    public static IServiceCollection AddDynamoDbEventOutbox(this IServiceCollection services,
        Action<DynamoDbOutboxOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new DynamoDbOutboxOptions();
        configure(options);
        options.Validate();

        services.AddSingleton(options);
        services.TryAddScoped<DynamoDbOutboxTransaction>();
        services.AddScoped<DynamoDbEventOutboxStorage>();
        return services;
    }
}
