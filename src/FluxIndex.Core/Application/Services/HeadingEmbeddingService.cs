using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.KeywordSearch;
using FluxIndex.Core.Application.Services.Reranking;
using FluxIndex.Core.Domain.ValueObjects;

namespace FluxIndex.Core.Application.Services;

/// <summary>
/// Embeds a chunk together with the title and the headings it sits under; the stored text stays the chunk alone.
/// </summary>
/// <remarks>
/// <para>
/// Chunking leaves what a document is about in its first chunk. Where many documents have one shape (a leaflet for each
/// product, a report for each week) the later chunks read alike, and so do their vectors.
/// </para>
/// <para>
/// Vectors computed this way do not compare with vectors of the bare chunks, so <see cref="GetIdentity"/> carries a revision of its
/// own: a store refuses or separates the two as it does two models, and <c>Indexer.SwitchEmbeddingAsync</c> moves an existing
/// index from one to the other. A writer that embeds chunks itself asks
/// <see cref="EmbeddingServiceChunkTextExtensions.GetChunkText(IEmbeddingService, string, IReadOnlyDictionary{string, object})"/> for the text. Wrap the embedder last: a service that wraps
/// this one hides it from that call.
/// </para>
/// </remarks>
public sealed class HeadingEmbeddingService : IEmbeddingService, IAsyncDisposable, IDisposable
{
    // Raise the number when Compose gives another text for the same chunk.
    private const string RevisionToken = "headings-1";

    private readonly bool _ownsInner;

    /// <summary>Wraps <paramref name="inner"/>, which stays the caller's to dispose.</summary>
    public HeadingEmbeddingService(IEmbeddingService inner)
        : this(inner, ownsInner: false)
    {
    }

    internal HeadingEmbeddingService(IEmbeddingService inner, bool ownsInner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (NoEmbeddingService.IsKeywordOnly(inner))
            throw new ArgumentException("The keyword-only placeholder computes no vectors, so there is nothing to add headings to.", nameof(inner));
        if (inner is HeadingEmbeddingService)
            throw new ArgumentException("The embedding service already embeds headings.", nameof(inner));

        Inner = inner;
        _ownsInner = ownsInner;
    }

    /// <summary>The service that computes the vectors.</summary>
    public IEmbeddingService Inner { get; }

    /// <summary>
    /// The text that is embedded for a chunk: the title and the heading path from <paramref name="metadata"/>
    /// (<see cref="KeywordFieldOptions.TitleKey"/>, <see cref="KeywordFieldOptions.HeadingPathKey"/>), then
    /// <paramref name="content"/>. What the content already holds is left out, and so is a title that is the file name, extension included.
    /// </summary>
    public static string Compose(string content, IReadOnlyDictionary<string, object>? metadata)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (metadata is null)
            return content;

        var headings = RankText.Headings(metadata);
        if (Text(metadata, KeywordFieldOptions.TitleKey) is { } title
            && !title.Equals(Text(metadata, KeywordFieldOptions.FileNameKey), StringComparison.OrdinalIgnoreCase)
            && !headings.Contains(title, StringComparer.OrdinalIgnoreCase))
        {
            headings = [title, .. headings];
        }

        return RankText.Prepend(headings, content);
    }

    /// <inheritdoc />
    public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default) =>
        Inner.GenerateEmbeddingAsync(text, cancellationToken);

    /// <inheritdoc />
    public Task<IEnumerable<float[]>> GenerateEmbeddingsBatchAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default) =>
        Inner.GenerateEmbeddingsBatchAsync(texts, cancellationToken);

    /// <inheritdoc />
    public Task<float[]> GenerateQueryEmbeddingAsync(string query, CancellationToken cancellationToken = default) =>
        Inner.GenerateQueryEmbeddingAsync(query, cancellationToken);

    /// <inheritdoc />
    public int GetEmbeddingDimension() => Inner.GetEmbeddingDimension();

    /// <inheritdoc />
    public string GetModelName() => Inner.GetModelName();

    /// <summary>The identity of <see cref="Inner"/> with a revision that says headings are embedded.</summary>
    public EmbeddingIdentity GetIdentity()
    {
        var identity = Inner.GetIdentity();
        return identity with { Revision = identity.Revision is { } revision ? $"{revision}+{RevisionToken}" : RevisionToken };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_ownsInner)
            return;
        if (Inner is IDisposable disposable)
            disposable.Dispose();
        else if (Inner is IAsyncDisposable asyncDisposable)
            asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!_ownsInner)
            return;
        if (Inner is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync();
        else if (Inner is IDisposable disposable)
            disposable.Dispose();
    }

    private static string? Text(IReadOnlyDictionary<string, object> metadata, string key) =>
        metadata.TryGetValue(key, out var value) && value?.ToString()?.Trim() is { Length: > 0 } text ? text : null;
}
