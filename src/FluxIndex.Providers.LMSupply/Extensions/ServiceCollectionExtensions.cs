using Flux.Abstractions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Providers.LMSupply.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FluxIndex.Providers.LMSupply.Extensions;

/// <summary>
/// Extension methods for registering LMSupply-based AI services with dependency injection.
/// All services use local ONNX inference — no API key required.
/// </summary>
/// <remarks>
/// Every registration is lazy: building the container and resolving the service never loads (or
/// downloads) a model. The load happens on first use — with the caller's cancellation token, and the
/// configured progress reporting and timeout — or at host start when <c>WarmUpOnStart</c> is set.
/// </remarks>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers an <see cref="IEmbeddingService"/> backed by a local LMSupply ONNX embedding model,
    /// loaded on first use.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="modelId">LMSupply catalog alias (e.g., "default", "entry", "multilingual-e5-large") or model ID.</param>
    /// <param name="revision">
    /// Optional pipeline revision — raise it when an upgrade makes this model's vectors
    /// incomparable with what is already indexed, so the collection separates instead of mixing.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddLMSupplyEmbedding(
        this IServiceCollection services,
        string modelId = "default",
        string? revision = null)
        => services.AddLMSupplyEmbedding(o =>
        {
            o.ModelId = modelId;
            o.Revision = revision;
        });

    /// <summary>
    /// Registers an <see cref="IEmbeddingService"/> backed by a local LMSupply ONNX embedding model,
    /// loaded on first use, with full control over progress, timeout, warm-up and the pre-load identity.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the <see cref="LMSupplyEmbeddingOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddLMSupplyEmbedding(
        this IServiceCollection services,
        Action<LMSupplyEmbeddingOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new LMSupplyEmbeddingOptions();
        configure(options);

        services.AddSingleton<IEmbeddingService>(sp => new LMSupplyEmbeddingService(
            options, sp.GetService<ILoggerFactory>()?.CreateLogger<LMSupplyEmbeddingService>() ?? NullLogger<LMSupplyEmbeddingService>.Instance));

        // UseVectorSpaceRevision needs the revision before anything reads the identity. It is read from the cached
        // files at host start (LMSupply 0.72.0) and the model loads on first use; only when the files cannot answer
        // does the host load the model. A hand-set Revision wins, so nothing is needed then; WarmUpOnStart loads anyway.
        if (options.UseVectorSpaceRevision && options.Revision is null && !options.WarmUpOnStart)
        {
            services.AddSingleton<IHostedService>(sp => new LMSupplyRevisionPreReadService(
                () => Unwrap(sp.GetRequiredService<IEmbeddingService>()) as LMSupplyEmbeddingService,
                CreateLogger<LMSupplyRevisionPreReadService>(sp)));
        }
        else
        {
            AddWarmUp<IEmbeddingService>(services, options);
        }

        return services;
    }

    /// <summary>
    /// Registers an <see cref="IReranker"/> backed by a local LMSupply ONNX cross-encoder model,
    /// loaded on first use.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="modelId">
    /// Reranker alias or model id. Defaults to <c>"auto"</c> (by hardware tier, multilingual on Medium and above); the
    /// English-only <c>"default"</c> misranks non-English corpora.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddLMSupplyReranker(
        this IServiceCollection services,
        string modelId = "auto")
        => services.AddLMSupplyReranker(o => o.ModelId = modelId);

    /// <summary>
    /// Registers an <see cref="IReranker"/> backed by a local LMSupply ONNX cross-encoder model,
    /// loaded on first use, with control over progress, timeout and warm-up.
    /// </summary>
    public static IServiceCollection AddLMSupplyReranker(
        this IServiceCollection services,
        Action<LMSupplyRerankerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new LMSupplyRerankerOptions();
        configure(options);

        services.AddSingleton<IReranker>(sp =>
            new LMSupplyRerankerService(options, CreateLogger<LMSupplyRerankerService>(sp)));
        AddWarmUp<IReranker>(services, options);
        return services;
    }

    /// <summary>
    /// Registers an <see cref="ITextCompletionService"/> backed by a local LMSupply generator model,
    /// loaded on first use.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="modelId">Generator model ID or "default".</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddLMSupplyTextCompletion(
        this IServiceCollection services,
        string modelId = "default")
        => services.AddLMSupplyTextCompletion(o => o.ModelId = modelId);

    /// <summary>
    /// Registers an <see cref="ITextCompletionService"/> backed by a local LMSupply generator model,
    /// loaded on first use, with control over progress, timeout and warm-up.
    /// </summary>
    public static IServiceCollection AddLMSupplyTextCompletion(
        this IServiceCollection services,
        Action<LMSupplyTextCompletionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new LMSupplyTextCompletionOptions();
        configure(options);

        services.AddSingleton<ITextCompletionService>(sp =>
            new LMSupplyTextCompletionService(options, CreateLogger<LMSupplyTextCompletionService>(sp)));
        AddWarmUp<ITextCompletionService>(services, options);
        return services;
    }

    // The model is behind the wrapper when headings are embedded with the chunks.
    private static object Unwrap(object service) => service is HeadingEmbeddingService headings ? headings.Inner : service;

    private static ILogger CreateLogger<T>(IServiceProvider sp) =>
        sp.GetService<ILoggerFactory>()?.CreateLogger<T>() ?? NullLogger<T>.Instance;

    private static void AddWarmUp<TService>(IServiceCollection services, LMSupplyServiceOptionsBase options, bool force = false)
        where TService : class
    {
        if (!options.WarmUpOnStart && !force)
            return;

        services.AddSingleton<IHostedService>(sp => new LMSupplyWarmUpService(
            typeof(TService).Name,
            () => Unwrap(sp.GetRequiredService<TService>()) as ILazilyLoadedModel,
            CreateLogger<LMSupplyWarmUpService>(sp)));
    }
}
