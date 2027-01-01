using FluxIndex.Core.Application.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace FluxIndex.Core.Application.Services;

/// <summary>Registers <see cref="HeadingEmbeddingService"/> over the embedding service of a container.</summary>
public static class HeadingEmbeddingServiceCollectionExtensions
{
    /// <summary>
    /// Makes the registered <see cref="IEmbeddingService"/> embed each chunk with its title and headings
    /// (<see cref="HeadingEmbeddingService"/>). Call it after the embedding service is registered; a second call changes nothing. The
    /// keyword-only placeholder stays as it is.
    /// </summary>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">No embedding service is registered yet.</exception>
    public static IServiceCollection AddHeadingEmbedding(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var registered = services.LastOrDefault(d => d.ServiceType == typeof(IEmbeddingService) && !d.IsKeyedService)
            ?? throw new InvalidOperationException(
                "No IEmbeddingService is registered to embed headings with. Register the embedding service first, then call AddHeadingEmbedding().");

        // The container disposes what the factory below returns, so the wrapper disposes the service it stands in for -
        // except an instance the caller registered, which the container would not have disposed either.
        var owned = registered.ImplementationInstance is null;
        services.Add(new ServiceDescriptor(typeof(IEmbeddingService), provider =>
        {
            var inner = Resolve(provider, registered);
            return inner is HeadingEmbeddingService || NoEmbeddingService.IsKeywordOnly(inner)
                ? inner
                : new HeadingEmbeddingService(inner, owned);
        }, registered.Lifetime));
        services.Remove(registered);
        return services;
    }

    private static IEmbeddingService Resolve(IServiceProvider provider, ServiceDescriptor registered) =>
        (IEmbeddingService)(registered.ImplementationInstance
            ?? registered.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!));
}
