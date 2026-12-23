using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluxIndex.Core.Application.Services.Base;
using Microsoft.Extensions.Logging;

namespace FluxIndex.Providers.OpenAI.Services;

/// <summary>
/// Adapts any OpenAI-compatible /v1/embeddings endpoint to FluxIndex's
/// <see cref="FluxIndex.Core.Application.Interfaces.IEmbeddingService"/>.
/// Supports OpenAI, GPUStack, Ollama, and any OpenAI-compatible embedding server.
/// </summary>
public sealed partial class OpenAICompatibleEmbeddingService : EmbeddingServiceBase, IDisposable
{
    /// <summary>The default of <see cref="MaxBatchSize"/>: what embedding servers accept without being configured.</summary>
    public const int DefaultMaxBatchSize = 32;

    private readonly int _maxBatchSize = DefaultMaxBatchSize;
    private readonly HttpClient _httpClient;
    private readonly string _model;
    private readonly int _dimension;
    private readonly ILogger<OpenAICompatibleEmbeddingService> _logger;
    private readonly bool _ownsHttpClient;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// The most texts <see cref="GenerateEmbeddingsBatchAsync"/> puts in one request; a longer batch is sent as several
    /// requests, one after the other. Raise it when the server takes more (OpenAI: 2,048), or set 1 for a server that
    /// takes no array.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int MaxBatchSize
    {
        get => _maxBatchSize;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxBatchSize = value;
        }
    }

    /// <summary>
    /// Creates an OpenAI-compatible embedding service.
    /// </summary>
    /// <param name="endpoint">Base API URL (e.g., "https://api.openai.com/v1").</param>
    /// <param name="apiKey">API key for authentication. Null for unauthenticated endpoints.</param>
    /// <param name="model">Embedding model name (e.g., "text-embedding-3-small").</param>
    /// <param name="dimension">Expected embedding vector dimension (e.g., 1024 for qwen3-embedding-0.6b).</param>
    /// <param name="logger">Logger instance.</param>
    public OpenAICompatibleEmbeddingService(
        string endpoint,
        string? apiKey,
        string model,
        int dimension,
        ILogger<OpenAICompatibleEmbeddingService> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dimension);
        ArgumentNullException.ThrowIfNull(logger);

        _model = model;
        _dimension = dimension;
        _logger = logger;
        _ownsHttpClient = true;

        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(endpoint.TrimEnd('/') + "/")
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        }
    }

    /// <summary>
    /// Creates an OpenAI-compatible embedding service for a well-known model without specifying dimension.
    /// The dimension is resolved automatically from <see cref="WellKnownOpenAIModels"/>.
    /// </summary>
    /// <param name="endpoint">Base API URL (e.g., "https://api.openai.com/v1").</param>
    /// <param name="apiKey">API key for authentication. Null for unauthenticated endpoints.</param>
    /// <param name="model">Embedding model name. Must be listed in <see cref="WellKnownOpenAIModels"/>.</param>
    /// <param name="logger">Logger instance.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="model"/> is not in the well-known list.
    /// Specify the dimension explicitly via the overload that accepts <c>int dimension</c>.</exception>
    public OpenAICompatibleEmbeddingService(
        string endpoint,
        string? apiKey,
        string model,
        ILogger<OpenAICompatibleEmbeddingService> logger)
        : this(endpoint, apiKey, model, ResolveWellKnownDimension(model), logger)
    {
    }

    /// <summary>
    /// Creates an OpenAI-compatible embedding service with a pre-configured HttpClient.
    /// Use this overload for testing or when custom handlers are required.
    /// </summary>
    public OpenAICompatibleEmbeddingService(
        HttpClient httpClient,
        string model,
        int dimension,
        ILogger<OpenAICompatibleEmbeddingService> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dimension);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClient = httpClient;
        _model = model;
        _dimension = dimension;
        _logger = logger;
        _ownsHttpClient = false;
    }

    /// <inheritdoc />
    protected override async Task<float[]> EmbedCoreAsync(string text, CancellationToken cancellationToken)
    {
        LogEmbedding(_logger, _model, text.Length);

        var data = await RequestAsync(text, cancellationToken);

        return data?.FirstOrDefault()?.Embedding
            ?? throw new InvalidOperationException(
                $"No embedding returned from model '{_model}'.");
    }

    /// <inheritdoc />
    /// <remarks>
    /// Sends up to <see cref="MaxBatchSize"/> texts in one request. An empty or whitespace text is not sent and comes back
    /// as an empty vector, as from <see cref="EmbeddingServiceBase.GenerateEmbeddingAsync"/>.
    /// </remarks>
    /// <exception cref="HttpRequestException">
    /// The server refused a request; <see cref="HttpRequestException.StatusCode"/> says how. One text the server does not
    /// take fails the request it is in.
    /// </exception>
    /// <exception cref="InvalidOperationException">The answer does not hold exactly one vector for each text sent.</exception>
    public override async Task<IEnumerable<float[]>> GenerateEmbeddingsBatchAsync(
        IEnumerable<string> texts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);

        var inputs = texts.ToList();
        var results = new float[inputs.Count][];
        Array.Fill(results, []);

        var positions = Enumerable.Range(0, inputs.Count).Where(i => !string.IsNullOrWhiteSpace(inputs[i]));
        foreach (var batch in positions.Chunk(_maxBatchSize))
        {
            if (batch.Length == 1)
            {
                results[batch[0]] = await EmbedCoreAsync(inputs[batch[0]], cancellationToken);
                continue;
            }

            LogEmbeddingBatch(_logger, _model, batch.Length);
            var data = await RequestAsync(Array.ConvertAll(batch, i => inputs[i]), cancellationToken);
            var vectors = InRequestOrder(data, batch.Length);
            for (var i = 0; i < batch.Length; i++)
                results[batch[i]] = vectors[i];
        }

        return results;
    }

    private async Task<List<EmbeddingDataDto>?> RequestAsync(object input, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "embeddings", new EmbeddingRequest { Model = _model, Input = input }, JsonOptions, cancellationToken);

        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<EmbeddingResponse>(JsonOptions, cancellationToken);
        return result?.Data;
    }

    /// <summary>
    /// Puts the vectors in the order of the texts by the index each one carries; a server that numbers none of them is
    /// read in the order it answered. Anything else would store a vector under another text, so it throws.
    /// </summary>
    private float[][] InRequestOrder(List<EmbeddingDataDto>? data, int count)
    {
        if (data is null || data.Count != count)
            throw new InvalidOperationException(
                $"Model '{_model}' returned {data?.Count ?? 0} embeddings for {count} texts.");

        var numbered = data.Exists(d => d.Index is not null);
        var vectors = new float[count][];
        for (var i = 0; i < count; i++)
        {
            var position = numbered ? data[i].Index ?? -1 : i;
            if (position < 0 || position >= count || vectors[position] is not null || data[i].Embedding is not { } vector)
                throw new InvalidOperationException(
                    $"Model '{_model}' did not return one embedding for each of the {count} texts.");
            vectors[position] = vector;
        }

        return vectors;
    }

    /// <inheritdoc />
    public override int GetEmbeddingDimension() => _dimension;

    /// <inheritdoc />
    public override string GetModelName() => _model;

    /// <inheritdoc />
    protected override string GetProviderName() => "OpenAI";

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    private static int ResolveWellKnownDimension(string model)
    {
        if (WellKnownOpenAIModels.TryGetEmbeddingDimension(model, out int dimension))
            return dimension;

        throw new ArgumentException(
            $"Embedding dimension for model '{model}' is not in the well-known list. " +
            $"Use the overload that accepts an explicit 'int dimension' parameter, " +
            $"or call WellKnownOpenAIModels.TryGetEmbeddingDimension() to check available models.",
            nameof(model));
    }

    #region LoggerMessage

    [LoggerMessage(Level = LogLevel.Debug, Message = "Embedding with {Model} (text: {Length} chars)")]
    private static partial void LogEmbedding(ILogger logger, string model, int length);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Embedding with {Model} ({Count} texts in one request)")]
    private static partial void LogEmbeddingBatch(ILogger logger, string model, int count);

    #endregion

    #region DTO Models

    internal sealed class EmbeddingRequest
    {
        public string Model { get; init; } = string.Empty;

        /// <summary>One text, or an array of texts.</summary>
        public object Input { get; init; } = string.Empty;
    }

    internal sealed class EmbeddingResponse
    {
        public List<EmbeddingDataDto>? Data { get; init; }
    }

    internal sealed class EmbeddingDataDto
    {
        public int? Index { get; init; }
        public float[]? Embedding { get; init; }
    }

    #endregion
}
