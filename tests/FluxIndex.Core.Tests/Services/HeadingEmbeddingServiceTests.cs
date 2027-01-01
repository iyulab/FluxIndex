using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxIndex.Core.Tests.Services;

/// <summary>A chunk is embedded with its title and headings; the identity says so.</summary>
public class HeadingEmbeddingServiceTests
{
    [Theory]
    [InlineData("Aspirin", "aspirin.pdf", "Dosage > Adults", "one tablet", "Aspirin > Dosage > Adults\n\none tablet")]
    [InlineData("Aspirin", "leaflet.pdf", null, "one tablet", "Aspirin\n\none tablet")]
    [InlineData("leaflet.pdf", "leaflet.pdf", "Dosage", "one tablet", "Dosage\n\none tablet")]
    [InlineData("leaflet.pdf", "leaflet.pdf", null, "one tablet", "one tablet")]
    [InlineData("Dosage", null, "Dosage > Adults", "one tablet", "Dosage > Adults\n\none tablet")]
    [InlineData("Leaflet 7", null, "Dosage", "# Leaflet 7\n\n## Dosage\none tablet", "# Leaflet 7\n\n## Dosage\none tablet")]
    [InlineData(null, null, null, "one tablet", "one tablet")]
    public void Compose_AddsWhatTheContentDoesNotHold(string? title, string? fileName, string? path, string content, string expected)
    {
        var metadata = new Dictionary<string, object>();
        if (title is not null)
            metadata["title"] = title;
        if (fileName is not null)
            metadata["file_name"] = fileName;
        if (path is not null)
            metadata["heading_path"] = path;

        Assert.Equal(expected, HeadingEmbeddingService.Compose(content, metadata));
        Assert.Equal(content, HeadingEmbeddingService.Compose(content, null));
    }

    [Fact]
    public void GetChunkText_IsTheContent_UnlessTheServiceEmbedsHeadings()
    {
        var metadata = new Dictionary<string, object> { ["title"] = "Aspirin" };
        var inner = new Embedder();

        Assert.Equal("one tablet", inner.GetChunkText("one tablet", metadata));
        Assert.Equal("Aspirin\n\none tablet", new HeadingEmbeddingService(inner).GetChunkText("one tablet", metadata));
    }

    [Fact]
    public async Task OnlyTheIdentityDiffers_AndQueriesPassUnchanged()
    {
        var inner = new Embedder();
        var service = new HeadingEmbeddingService(inner);

        await service.GenerateQueryEmbeddingAsync("how many tablets", TestContext.Current.CancellationToken);

        Assert.Equal(["how many tablets"], inner.Texts);
        Assert.Equal(inner.GetModelName(), service.GetModelName());
        Assert.Equal(inner.GetEmbeddingDimension(), service.GetEmbeddingDimension());
        Assert.Equal(inner.GetIdentity() with { Revision = "r1+headings-1" }, service.GetIdentity());
        Assert.NotEqual(inner.GetIdentity().Fingerprint, service.GetIdentity().Fingerprint);
    }

    [Fact]
    public void WrappingTwice_OrWrappingThePlaceholder_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => new HeadingEmbeddingService(new HeadingEmbeddingService(new Embedder())));
        Assert.Throws<ArgumentException>(() => new HeadingEmbeddingService(NoEmbeddingService.Instance));
    }

    [Fact]
    public async Task AddHeadingEmbedding_WrapsWhatIsRegistered_AndDisposesOnlyWhatTheContainerMade()
    {
        using var given = new Embedder();
        Embedder made;
        await using (var provider = new ServiceCollection().AddSingleton<IEmbeddingService, Embedder>()
            .AddHeadingEmbedding().AddHeadingEmbedding().BuildServiceProvider())
        {
            var service = Assert.IsType<HeadingEmbeddingService>(Assert.Single(provider.GetServices<IEmbeddingService>()));
            made = Assert.IsType<Embedder>(service.Inner);
        }
        using (var provider = new ServiceCollection().AddSingleton<IEmbeddingService>(given).AddHeadingEmbedding().BuildServiceProvider())
            Assert.Same(given, Assert.IsType<HeadingEmbeddingService>(provider.GetRequiredService<IEmbeddingService>()).Inner);

        Assert.Equal(1, made.Disposals);
        Assert.Equal(0, given.Disposals);
    }

    [Fact]
    public void AddHeadingEmbedding_LeavesThePlaceholder_AndNeedsARegistration()
    {
        using var provider = new ServiceCollection().AddSingleton<IEmbeddingService>(NoEmbeddingService.Instance).AddHeadingEmbedding().BuildServiceProvider();

        Assert.IsType<NoEmbeddingService>(provider.GetRequiredService<IEmbeddingService>());
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddHeadingEmbedding());
    }

    private sealed class Embedder : IEmbeddingService, IDisposable
    {
        public List<string> Texts { get; } = [];
        public int Disposals { get; private set; }

        public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
        {
            Texts.Add(text);
            return Task.FromResult(new float[] { 1, 0 });
        }

        public async Task<IEnumerable<float[]>> GenerateEmbeddingsBatchAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default) =>
            await Task.WhenAll(texts.Select(t => GenerateEmbeddingAsync(t, cancellationToken)));

        public int GetEmbeddingDimension() => 2;
        public string GetModelName() => "model";
        public EmbeddingIdentity GetIdentity() => new() { Provider = "test", Model = "model", Dimension = 2, Revision = "r1" };
        public void Dispose() => Disposals++;
    }
}
