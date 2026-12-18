using FluxIndex.Core.Application.Services.Base;
using LMSupply;
using LMSupply.Embedder;
using LMSupply.Embedder.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FluxIndex.Providers.LMSupply.Services;

/// <summary>
/// Adapts LMSupply's <see cref="IEmbeddingModel"/> to FluxIndex's
/// <see cref="FluxIndex.Core.Application.Interfaces.IEmbeddingService"/>
/// using the <see cref="EmbeddingServiceBase"/> template.
/// </summary>
/// <remarks>
/// <para>Uses ONNX runtime for local inference — no API key required.
/// Native batch embedding via <see cref="IEmbeddingModel.EmbedPassageAsync(IReadOnlyList{string}, CancellationToken)"/>; queries through
/// <see cref="IEmbeddingModel.EmbedQueryAsync(string, CancellationToken)"/>. The service embeds through those two retrieval paths only, so its
/// vector-space revision is the model's <see cref="IEmbeddingModel.RetrievalVectorSpaceRevision"/> (LMSupply 0.114.0).</para>
/// <para>
/// Two construction modes. <see cref="LMSupplyEmbeddingService(IEmbeddingModel)"/> (and
/// <see cref="CreateAsync"/>) wrap an already loaded model. <see cref="LMSupplyEmbeddingService(LMSupplyEmbeddingOptions)"/>
/// loads the model on first use — or at host start with <see cref="LMSupplyServiceOptionsBase.WarmUpOnStart"/> —
/// so building a container never blocks on a download. In that mode the embedding identity (model name and
/// dimension, hence the vector collection's name) is announced <i>before</i> the load from the LMSupply catalog,
/// and verified against the loaded model: a mismatch fails the load instead of silently splitting the index.
/// </para>
/// </remarks>
public sealed partial class LMSupplyEmbeddingService : EmbeddingServiceBase, IAsyncDisposable, IDisposable, ILazilyLoadedModel
{
    private readonly IEmbeddingModel? _eager;
    private readonly LazyModelHandle<IEmbeddingModel>? _handle;
    private readonly string _configuredModelId;
    private readonly string? _announcedName;
    private readonly int? _announcedDimension;
    private readonly Func<CancellationToken, Task<string?>>? _preRead;
    private string? _preReadRevision;
    private readonly bool? _announcedPrefixed;
    private int _identityReadWithoutPrefixKnowledge;

    /// <summary>
    /// Folded into the embedding revision of a model that declares a query or passage prefix (E5, nomic): its vectors are
    /// embedded with those prefixes (0.69.0), which makes them incomparable with vectors this provider wrote before — so the
    /// fingerprint, and the collection named after it, changes instead of mixing the two.
    /// </summary>
    public const string PrefixedRevisionMarker = "prefixed";

    /// <summary>
    /// Initializes a new instance wrapping the given, already loaded <paramref name="model"/>.
    /// </summary>
    /// <param name="model">LMSupply embedding model.</param>
    public LMSupplyEmbeddingService(IEmbeddingModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        _eager = model;
        _configuredModelId = model.ModelId;
    }

    /// <summary>
    /// Initializes a lazily loading instance: the model is downloaded (when not cached) and loaded on the
    /// first embedding call or <see cref="EnsureLoadedAsync"/>, under <paramref name="options"/>'
    /// progress reporting and timeout.
    /// </summary>
    /// <param name="options">Model id, revision, loader options, progress, timeout and pre-load identity overrides.</param>
    public LMSupplyEmbeddingService(LMSupplyEmbeddingOptions options)
        : this(options, preRead: null)
    {
    }

    /// <summary>
    /// Initializes a lazily loading instance that logs, when the model loads, which execution providers it runs on — so a
    /// host sees an embedder that fell back to the CPU (<c>AddLMSupplyEmbedding</c> passes the container's
    /// logger).
    /// </summary>
    /// <param name="options">See <see cref="LMSupplyEmbeddingService(LMSupplyEmbeddingOptions)"/>.</param>
    /// <param name="logger">Receives the load report.</param>
    public LMSupplyEmbeddingService(LMSupplyEmbeddingOptions options, ILogger<LMSupplyEmbeddingService> logger)
        : this(options, preRead: null, logger)
    {
    }

    /// <param name="options">See the public constructor.</param>
    /// <param name="preRead">Replaces the files-only read (<c>LocalEmbedder.GetRetrievalVectorSpaceRevisionAsync</c>) — tests only.</param>
    /// <param name="logger">Receives the load report.</param>
    internal LMSupplyEmbeddingService(
        LMSupplyEmbeddingOptions options,
        Func<CancellationToken, Task<string?>>? preRead,
        ILogger<LMSupplyEmbeddingService>? logger = null)
    {
        var log = (ILogger?)logger ?? NullLogger.Instance;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelId);

        _configuredModelId = options.ModelId;
        Revision = options.Revision;
        UseVectorSpaceRevision = options.UseVectorSpaceRevision;

        var (name, dimension) = AnnounceIdentity(options.ModelId);
        _announcedName = options.ModelName ?? name;
        _announcedDimension = options.Dimensions ?? dimension;
        _announcedPrefixed = AnnouncePrefixes(options.ModelId);

        _handle = new LazyModelHandle<IEmbeddingModel>(
            async (progress, ct) =>
            {
                var model = await LocalEmbedder.LoadAsync(options.ModelId, options.Embedder, progress, ct).ConfigureAwait(false);
                VerifyAnnouncedIdentity(model);
                VerifyPreReadRevision(model);
                VerifyAnnouncedPrefixes(model);
                ReportProviders(log, model);
                return model;
            },
            options.Progress,
            options.LoadTimeout);
        _preRead = preRead ?? (ct => LocalEmbedder.GetRetrievalVectorSpaceRevisionAsync(options.ModelId, options.Embedder, ct));
    }

    /// <summary>
    /// Creates an embedding service by loading a local ONNX model now.
    /// </summary>
    /// <param name="modelId">LMSupply catalog alias (e.g., "default", "entry", "multilingual-e5-large") or model ID.</param>
    /// <param name="revision">
    /// Optional pipeline revision. Raise it when the same model starts producing vectors that are
    /// incomparable with what is already indexed — an upgrade that changes tokenization, pooling or
    /// quantization does exactly that while leaving the model id untouched. See
    /// <see cref="FluxIndex.Core.Domain.ValueObjects.EmbeddingIdentity.Revision"/>.
    /// </param>
    /// <param name="useVectorSpaceRevision">See <see cref="UseVectorSpaceRevision"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A ready-to-use embedding service.</returns>
    public static async Task<LMSupplyEmbeddingService> CreateAsync(
        string modelId = "default",
        string? revision = null,
        bool useVectorSpaceRevision = false,
        CancellationToken cancellationToken = default)
    {
        var model = await LocalEmbedder.LoadAsync(modelId, cancellationToken: cancellationToken);
        return new LMSupplyEmbeddingService(model) { Revision = revision, UseVectorSpaceRevision = useVectorSpaceRevision };
    }

    /// <summary>
    /// Fold the loaded model's <c>RetrievalVectorSpaceRevision</c> into <see cref="EmbeddingServiceBase.Revision"/> — and so into
    /// the fingerprint — when no revision is set by hand. See <see cref="LMSupplyEmbeddingOptions.UseVectorSpaceRevision"/>
    /// for what that moves. Default: false (the value is reported on <c>EmbeddingIdentity.VectorSpaceRevision</c> only).
    /// </summary>
    public bool UseVectorSpaceRevision { get; init; }

    private IEmbeddingModel? LoadedModel => _eager ?? _handle!.LoadedModel;

    /// <summary>
    /// The execution providers the loaded model runs on (LMSupply's <c>ActiveProviders</c>, e.g.
    /// <c>CUDAExecutionProvider</c>, <c>CPUExecutionProvider</c>, <c>llama-server-Cuda12</c>); empty before the load.
    /// </summary>
    public IReadOnlyList<string> ActiveProviders => LoadedModel?.ActiveProviders ?? [];

    /// <summary>
    /// Logs where the model runs once it has loaded: a warning when a GPU provider was asked for by name and the model
    /// runs without one (LMSupply falls back to the CPU and says so only through <c>Trace</c>), information otherwise.
    /// </summary>
    internal static void ReportProviders(ILogger logger, IEmbeddingModel model)
    {
        var providers = string.Join(", ", model.ActiveProviders);
        if (model.RequestedProvider is not (ExecutionProvider.Auto or ExecutionProvider.Cpu) && !model.IsGpuActive)
            LogRanWithoutRequestedProvider(logger, model.ModelId, model.RequestedProvider, providers);
        else
            LogLoaded(logger, model.ModelId, providers, model.RequestedProvider);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "LMSupply embedding model {ModelId} loaded on {Providers} (requested {Requested})")]
    private static partial void LogLoaded(ILogger logger, string modelId, string providers, ExecutionProvider requested);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "LMSupply embedding model {ModelId} was asked to run on {Requested} but runs on {Providers}; LMSupply's Trace output says why")]
    private static partial void LogRanWithoutRequestedProvider(ILogger logger, string modelId, ExecutionProvider requested, string providers);

    /// <inheritdoc />
    /// <remarks>
    /// The loaded model's value; before the load, the value <see cref="PreReadVectorSpaceRevisionAsync"/> read from the
    /// cached files, if it was called. <c>null</c> otherwise and for a model that computes none — never throws.
    /// </remarks>
    protected override string? GetVectorSpaceRevision() => LoadedModel?.RetrievalVectorSpaceRevision ?? Volatile.Read(ref _preReadRevision);

    /// <summary>
    /// Reads the vector-space revision from the cached model files, without loading the model (LMSupply 0.72.0
    /// <c>LocalEmbedder.GetRetrievalVectorSpaceRevisionAsync</c>, 0.114.0) — no inference session, no download, no request. Once it has
    /// a value, <see cref="UseVectorSpaceRevision"/> no longer needs the model loaded before the identity is read, so a
    /// lazily loaded service can announce its final identity at start and load on first use.
    /// </summary>
    /// <returns>
    /// The revision, or <c>null</c> when it cannot be known without loading (the model is not cached, is GGUF, or its
    /// dimension is declared nowhere) — then the identity still needs the load, as before. The loaded model's value
    /// once it is loaded.
    /// </returns>
    /// <remarks>
    /// When the load later reports a different value while <see cref="UseVectorSpaceRevision"/> folded the pre-read one
    /// into the identity, the load fails: the collection was already named after the pre-read value, and embedding into
    /// it with a different vector space is the mix this option exists to prevent.
    /// </remarks>
    public async Task<string?> PreReadVectorSpaceRevisionAsync(CancellationToken cancellationToken = default)
    {
        if (LoadedModel is { } loaded)
            return loaded.RetrievalVectorSpaceRevision;
        if (Volatile.Read(ref _preReadRevision) is not null || _preRead is null)
            return Volatile.Read(ref _preReadRevision);

        var value = await _preRead(cancellationToken).ConfigureAwait(false);
        if (value is not null)
            Interlocked.CompareExchange(ref _preReadRevision, value, null);
        return Volatile.Read(ref _preReadRevision);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// <see cref="UseVectorSpaceRevision"/> is set, no hand revision is, and the model is not loaded yet — the revision is
    /// derived from what the loader did, so an identity read now would name a different collection than the one after
    /// the load.
    /// </exception>
    protected override string? GetRevision() => WithPrefixMarker(GetBaseRevision());

    private string? GetBaseRevision()
    {
        if (Revision is not null || !UseVectorSpaceRevision)
            return Revision;

        if (LoadedModel is { } model)
            return model.RetrievalVectorSpaceRevision;
        if (Volatile.Read(ref _preReadRevision) is { } preRead)
            return preRead;

        throw new InvalidOperationException(
            $"UseVectorSpaceRevision is set for '{_configuredModelId}' but the vector-space revision is not known yet: the model is not loaded and its revision was not read from the cached files. " +
            "Read it first (await PreReadVectorSpaceRevisionAsync - AddLMSupplyEmbedding does this at host start) or load the model (await EnsureLoadedAsync, or LMSupplyEmbeddingOptions.WarmUpOnStart) " +
            "before anything asks for the embedding identity: an identity announced without the revision would name a different collection than the identity after the load.");
    }

    /// <inheritdoc />
    public bool IsLoaded => _eager is not null || _handle!.IsLoaded;

    /// <inheritdoc />
    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_handle is not null)
            await _handle.GetAsync(cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<IEmbeddingModel> GetModelAsync(CancellationToken cancellationToken) =>
        _eager is not null
            ? ValueTask.FromResult(_eager)
            : new ValueTask<IEmbeddingModel>(_handle!.GetAsync(cancellationToken));

    /// <inheritdoc />
    /// <remarks>Stored text: the model's passage prefix is applied when it declares one (<c>EmbedPassageAsync</c>).</remarks>
    protected override async Task<float[]> EmbedCoreAsync(string text, CancellationToken cancellationToken)
    {
        var model = await GetModelAsync(cancellationToken).ConfigureAwait(false);
        return await model.EmbedPassageAsync(text, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>A search query: the model's query prefix is applied when it declares one (<c>EmbedQueryAsync</c>).</remarks>
    protected override async Task<float[]> EmbedQueryCoreAsync(string query, CancellationToken cancellationToken)
    {
        var model = await GetModelAsync(cancellationToken).ConfigureAwait(false);
        return await model.EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Overrides the sequential default to use LMSupply's native batch embedding,
    /// which is more efficient for ONNX inference.
    /// </remarks>
    public override async Task<IEnumerable<float[]>> GenerateEmbeddingsBatchAsync(
        IEnumerable<string> texts, CancellationToken cancellationToken = default)
    {
        var model = await GetModelAsync(cancellationToken).ConfigureAwait(false);
        return await model.EmbedPassageAsync(texts.ToList(), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// The model is not loaded yet and its dimension is not known up front — it is not an LMSupply
    /// catalog model and <see cref="LMSupplyEmbeddingOptions.Dimensions"/> was not set.
    /// </exception>
    public override int GetEmbeddingDimension() =>
        _eager?.Dimensions
        ?? _handle!.LoadedModel?.Dimensions
        ?? _announcedDimension
        ?? throw new InvalidOperationException(
            $"The embedding dimension of '{_configuredModelId}' is not known before the model is loaded: it is not an LMSupply catalog model, " +
            "so nothing announces it. Either load it first (await EnsureLoadedAsync, or set LMSupplyEmbeddingOptions.WarmUpOnStart = true in a host), " +
            "or set LMSupplyEmbeddingOptions.Dimensions (verified against the loaded model).");

    /// <inheritdoc />
    public override string GetModelName() =>
        _eager?.ModelId
        ?? _handle!.LoadedModel?.ModelId
        ?? _announcedName!;

    /// <inheritdoc />
    protected override string GetProviderName() => "LMSupply";

    /// <summary>
    /// Disposes synchronously, for a container or scope disposed with <c>Dispose()</c> (which throws on a service that is
    /// only <see cref="IAsyncDisposable"/>). Blocks on <see cref="DisposeAsync"/>.
    /// </summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <inheritdoc />
    public ValueTask DisposeAsync() =>
        _eager is not null ? _eager.DisposeAsync() : _handle!.DisposeAsync();

    /// <summary>
    /// Derives, without loading anything, the name and dimension the loaded model will report.
    /// Mirrors <see cref="LocalEmbedder.LoadAsync"/>'s naming: a local model file is named by its file
    /// name; everything else keeps the id as given, after the qualifier split and the user-alias rewrite
    /// (the registry path uses that string as the model id, for catalog models and HuggingFace repo ids
    /// alike). The dimension is only known for catalog models — every alias, full id and short name the
    /// catalog lists, which is what <c>TryResolveCatalog</c> answers. <c>TryResolve</c> also answers unknown
    /// repo ids and paths, with a placeholder entry (384) that must not be announced.
    /// </summary>
    internal static (string Name, int? Dimension) AnnounceIdentity(string modelId)
    {
        var (baseId, _) = LMSupplyOptionsBase.SplitQualifier(modelId);
        var registry = EmbedderModelRegistry.Default;

        var name = registry.TryGetUserAliasTarget(baseId, out var aliasTarget) && aliasTarget is not null
            ? aliasTarget
            : baseId;

        if (File.Exists(name) || name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
            return (Path.GetFileNameWithoutExtension(name), null);

        int? dimension = registry.TryResolveCatalog(modelId, out var info, out _) && info is not null
            ? info.Dimensions
            : null;

        return (name, dimension);
    }

    /// <summary>
    /// Whether the model applies a query or passage prefix: the loaded model's own declaration; before the load, the
    /// catalog's (<c>null</c> for a model the catalog does not know — that is only learned at the load).
    /// </summary>
    private bool? AppliesPrefixes => LoadedModel is { } model ? HasPrefixes(model.GetModelInfo()) : _announcedPrefixed;

    private static bool HasPrefixes(EmbedderModelInfo? info) =>
        !string.IsNullOrEmpty(info?.QueryPrefix) || !string.IsNullOrEmpty(info?.PassagePrefix);

    private string? WithPrefixMarker(string? revision)
    {
        var applies = AppliesPrefixes;
        if (applies is null)
            Interlocked.Exchange(ref _identityReadWithoutPrefixKnowledge, 1);
        if (applies != true)
            return revision;
        return revision is null ? PrefixedRevisionMarker : $"{revision}+{PrefixedRevisionMarker}";
    }

    /// <summary>The catalog's prefix declaration for <paramref name="modelId"/>, or <c>null</c> when the catalog does not know it.</summary>
    internal static bool? AnnouncePrefixes(string modelId) =>
        EmbedderModelRegistry.Default.TryResolveCatalog(modelId, out var info, out _) && info is not null
            ? HasPrefixes(info)
            : null;

    /// <summary>
    /// Fails the load when the identity was read before it, for a model the catalog does not know, and the loaded model
    /// turns out to apply prefixes: the collection was named without <see cref="PrefixedRevisionMarker"/>.
    /// </summary>
    internal void VerifyAnnouncedPrefixes(IEmbeddingModel model)
    {
        if (Volatile.Read(ref _identityReadWithoutPrefixKnowledge) == 0 || !HasPrefixes(model.GetModelInfo()))
            return;

        throw new InvalidOperationException(
            $"The loaded model '{model.ModelId}' applies query/passage prefixes, but the embedding identity was read before the load without knowing that " +
            "(the model is not in the LMSupply catalog), so the collection was named for unprefixed vectors. " +
            "Set LMSupplyEmbeddingOptions.WarmUpOnStart = true so the identity is read from the loaded model.");
    }

    /// <summary>
    /// Fails the load when the identity was announced with a pre-read revision the loaded model does not report.
    /// Only when that value was folded into the identity — an informational pre-read changes no collection name.
    /// </summary>
    internal void VerifyPreReadRevision(IEmbeddingModel model)
    {
        if (!UseVectorSpaceRevision || Revision is not null)
            return;
        if (Volatile.Read(ref _preReadRevision) is not { } preRead)
            return;
        if (string.Equals(model.RetrievalVectorSpaceRevision, preRead, StringComparison.Ordinal))
            return;

        throw new InvalidOperationException(
            $"The loaded model '{model.ModelId}' reports vector-space revision '{model.RetrievalVectorSpaceRevision ?? "(none)"}' but '{preRead}' was read from its cached files before the load " +
            "and the embedding identity - and the collection named after it - was announced with that value. Embedding now would put a different vector space into that collection. " +
            "Set LMSupplyEmbeddingOptions.WarmUpOnStart = true so the identity is read from the loaded model instead, and report the mismatch to LMSupply (the files-only read and the load disagree).");
    }

    private void VerifyAnnouncedIdentity(IEmbeddingModel model)
    {
        if (_announcedName is not null && !string.Equals(model.ModelId, _announcedName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The loaded model reports the name '{model.ModelId}' but '{_announcedName}' was announced for '{_configuredModelId}' before the load. " +
                "The embedding identity - and the vector collection named after it - would change once the model is loaded. " +
                $"Set LMSupplyEmbeddingOptions.ModelName = \"{model.ModelId}\" so the announced identity matches.");
        }

        if (_announcedDimension is { } announced && model.Dimensions != announced)
        {
            throw new InvalidOperationException(
                $"The loaded model '{model.ModelId}' has dimension {model.Dimensions} but {announced} was announced before the load. " +
                $"Set LMSupplyEmbeddingOptions.Dimensions = {model.Dimensions} (or remove the override for a catalog model).");
        }
    }
}
