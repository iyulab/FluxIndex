using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Models;
using FluxIndex.Core.Application.Services.Base;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using DocumentChunkEntity = FluxIndex.Core.Domain.Entities.DocumentChunk;
using DocumentChunkModel = FluxIndex.Core.Domain.Models.CacheDocumentChunk;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FluxIndex.SDK;

public partial class Retriever
{

    [LoggerMessage(Level = LogLevel.Information, Message = "Searching for: {Query}")]
    private static partial void LogSearching(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Cache hit for query: {Query}")]
    private static partial void LogCacheHit(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Embedding cache hit for query: {Query}")]
    private static partial void LogEmbeddingCacheHit(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Cached embedding for query: {Query}")]
    private static partial void LogCachedEmbedding(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Information, Message = "Found {Count} results for query: {Query}")]
    private static partial void LogFoundResults(ILogger logger, int count, string query);

    /// <summary>
    /// Says why a hybrid answer is ranked without the keyword leg. An empty index is a state to fix, so it is a warning; words
    /// that are in no document are an ordinary answer. A failed leg has been logged where it failed.
    /// </summary>
    private void LogIfKeywordLegContributedNothing(Core.Domain.Models.HybridSearchResponse response, string query)
    {
        var keyword = response.Legs.FirstOrDefault(leg => leg.Leg == HybridLeg.Keyword);
        if (keyword is null || keyword.Count > 0)
            return;

        if (keyword.Status == HybridLegStatus.IndexEmpty)
            LogKeywordIndexEmpty(_logger, query);
        else if (keyword.Status == HybridLegStatus.Completed)
            LogKeywordLegFoundNothing(_logger, query);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The keyword index holds no documents, so hybrid search ranked query '{Query}' without its keyword leg. An in-process keyword index starts empty in every process, and documents indexed with IndexKeyword off are not in it: index the documents again, or use a storage that keeps the keyword index.")]
    private static partial void LogKeywordIndexEmpty(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The keyword leg of hybrid search found no match for query '{Query}'.")]
    private static partial void LogKeywordLegFoundNothing(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Information, Message = "Hybrid search activated for query: {Query}")]
    private static partial void LogHybridSearchActivated(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Information, Message = "Hybrid search - keyword: {Keyword}, query: {Query}")]
    private static partial void LogHybridSearch(ILogger logger, string keyword, string query);

    [LoggerMessage(Level = LogLevel.Information, Message = "Keyword search: {Keyword}")]
    private static partial void LogKeywordSearch(ILogger logger, string keyword);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Getting document: {DocumentId}")]
    private static partial void LogGettingDocument(ILogger logger, string documentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Getting chunk: {ChunkId}")]
    private static partial void LogGettingChunk(ILogger logger, string chunkId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Finding similar documents to: {DocumentId}")]
    private static partial void LogFindingSimilarDocuments(ILogger logger, string documentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Quantized search for: {Query}")]
    private static partial void LogQuantizedSearch(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Information, Message = "Quantized search with rerank for: {Query}")]
    private static partial void LogQuantizedSearchWithRerank(ILogger logger, string query);


}
