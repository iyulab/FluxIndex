using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using FluxIndex.Core.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.Qdrant;
using Xunit;

namespace FluxIndex.Storage.Qdrant.Tests;

/// <summary>
/// Hybrid search over Qdrant, as <c>AddQdrantWithHybridSearch</c> registers it: the same service, and so the same meaning of
/// every option, as over any other store. The service Qdrant had of its own ignored the time limit and the document priors.
/// </summary>
public class QdrantHybridRegistrationTests
{
    [Fact]
    public void The_registered_service_is_the_shared_one()
    {
        var services = new ServiceCollection();
        services.AddQdrantWithHybridSearch(options => options.VectorSize = 4);

        var registration = Assert.Single(services, d => d.ServiceType == typeof(IHybridSearchService));
        Assert.Equal(typeof(HybridSearchService), registration.ImplementationType);
        Assert.Equal(ServiceLifetime.Scoped, registration.Lifetime);
    }
}

[Collection("Qdrant")]
[Trait("Category", "Integration")]
public sealed class QdrantHybridSearchTests : IAsyncLifetime
{
    private readonly QdrantContainer _container = new QdrantBuilder("qdrant/qdrant:latest").Build();
    private readonly QueryEmbedding _embedding = new();
    private ServiceProvider _provider = null!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEmbeddingService>(_embedding);
        services.AddQdrantWithHybridSearch(options =>
        {
            options.Host = _container.Hostname;
            options.GrpcPort = _container.GetMappedPublicPort(6334);
            options.BaseCollectionName = "hybrid";
            options.VectorSize = 4;
            options.NamingStrategy = CollectionNamingStrategy.Fixed;
            options.CreateCollectionOnStartup = true;
        });
        _provider = services.BuildServiceProvider();

        DocumentChunk[] chunks =
        [
            Chunk("meaning", "holidays and time away from work", [1f, 0f, 0f, 0f]),
            Chunk("word", "vacation policy", [0f, 1f, 0f, 0f]),
            Chunk("neither", "network settings", [0.1f, 0f, 1f, 0f]),
        ];
        await _provider.GetRequiredService<IVectorStore>().StoreBatchAsync(chunks);
        await _provider.GetRequiredService<IKeywordSearchService>().IndexChunksAsync(chunks);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _container.DisposeAsync();
    }

    [Fact]
    public async Task Both_legs_answer_and_a_document_prior_moves_its_document_up()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = _provider.CreateAsyncScope();
        var search = scope.ServiceProvider.GetRequiredService<IHybridSearchService>();

        var plain = await search.SearchAsync("vacation", cancellationToken: ct);
        var preferred = await search.SearchAsync("vacation", new HybridSearchOptions
        {
            DocumentPriors = new Dictionary<string, double> { ["neither"] = 1 },
            PriorWeight = 3,
        }, ct);

        Assert.False(plain.IsDegraded);
        Assert.Equal(1, plain.Results.Single(r => r.Chunk.DocumentId == "meaning").VectorScore, 3);
        Assert.True(plain.Results.Single(r => r.Chunk.DocumentId == "word").SparseScore > 0);
        Assert.NotEqual("neither", plain.Results[0].Chunk.DocumentId);
        Assert.Equal("neither", preferred.Results[0].Chunk.DocumentId);
    }

    [Fact]
    public async Task The_time_limit_applies()
    {
        _embedding.Delay = TimeSpan.FromSeconds(30);
        await using var scope = _provider.CreateAsyncScope();
        var search = scope.ServiceProvider.GetRequiredService<IHybridSearchService>();

        await Assert.ThrowsAsync<TimeoutException>(() => search.SearchAsync(
            "vacation", new HybridSearchOptions { TimeoutMs = 200 }, TestContext.Current.CancellationToken));
    }

    private static DocumentChunk Chunk(string id, string content, float[] embedding) => new()
    {
        Id = id,
        DocumentId = id,
        Content = content,
        Embedding = embedding,
        Metadata = [],
    };

    private sealed class QueryEmbedding : IEmbeddingService
    {
        public TimeSpan Delay { get; set; }

        public async Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Delay, cancellationToken);
            return [1f, 0f, 0f, 0f];
        }

        public async Task<IEnumerable<float[]>> GenerateEmbeddingsBatchAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default)
            => await Task.WhenAll(texts.Select(t => GenerateEmbeddingAsync(t, cancellationToken)));

        public int GetEmbeddingDimension() => 4;
        public string GetModelName() => "test";
        public EmbeddingIdentity GetIdentity() => new() { Provider = "Test", Model = "test", Dimension = 4 };
    }
}
