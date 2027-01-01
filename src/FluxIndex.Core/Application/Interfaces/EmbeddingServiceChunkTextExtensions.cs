using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.Entities;

namespace FluxIndex.Core.Application.Interfaces;

/// <summary>
/// The text a writer of vectors embeds for a chunk - the step every writer takes, not only the indexer.
/// </summary>
public static class EmbeddingServiceChunkTextExtensions
{
    /// <summary>
    /// The text to embed for a chunk: the title and headings with it when <paramref name="embeddingService"/> is a
    /// <see cref="HeadingEmbeddingService"/>, else <paramref name="content"/> itself.
    /// </summary>
    public static string GetChunkText(
        this IEmbeddingService embeddingService, string content, IReadOnlyDictionary<string, object>? metadata)
    {
        ArgumentNullException.ThrowIfNull(embeddingService);
        ArgumentNullException.ThrowIfNull(content);
        return embeddingService is HeadingEmbeddingService ? HeadingEmbeddingService.Compose(content, metadata) : content;
    }

    /// <summary>The text to embed for <paramref name="chunk"/>.</summary>
    public static string GetChunkText(this IEmbeddingService embeddingService, DocumentChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        return embeddingService.GetChunkText(chunk.Content, chunk.Metadata);
    }
}
