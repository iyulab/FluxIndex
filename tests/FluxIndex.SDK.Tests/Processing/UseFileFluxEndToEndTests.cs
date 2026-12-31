using FluxIndex.Core.Application.Services.KeywordSearch;
using FluxIndex.Integrations.FileFlux;
using Flux.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using IDocumentAnalysisService = FileFlux.IDocumentAnalysisService;

namespace FluxIndex.SDK.Tests.Processing;

/// <summary>
/// <c>UseFileFlux()</c> on a builder with nothing else: a file is parsed, chunked, indexed and found. A completion service adds
/// the LLM steps and is not needed for the rest.
/// </summary>
public sealed class UseFileFluxEndToEndTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fluxindex-fileflux-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task WithoutACompletionService_AFileIsIndexedAndFound()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(_folder, "pump-manual.md");
        await File.WriteAllTextAsync(path, "# Pump manual\n\nHow to keep the pump running.\n\n## Bearings\n\nGrease the bearings every month.\n", ct);
        await using var context = FluxIndexContext.CreateBuilder().UseInMemoryEmbedding().SuppressStartupMessages().UseFileFlux().Build();
        using var scope = context.ServiceProvider.CreateScope();

        await scope.ServiceProvider.GetRequiredService<FileFluxIntegration>().ProcessAndIndexAsync(path, cancellationToken: ct);
        var hits = (await context.SearchAsync("grease the bearings", minScore: -1f, cancellationToken: ct)).ToList();

        var chunk = Assert.Single(hits, h => h.Content.Contains("Grease the bearings", StringComparison.Ordinal));
        Assert.Equal("pump-manual.md", chunk.Metadata![KeywordFieldOptions.FileNameKey].ToString());
        Assert.StartsWith("Pump manual", chunk.Metadata[KeywordFieldOptions.HeadingPathKey].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheAnalysisService_IsThereOnlyWithACompletionService()
    {
        static IDocumentAnalysisService? Resolve(Action<IServiceCollection> configure)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            configure(services);
            services.AddFileFluxIntegration();
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            return scope.ServiceProvider.GetService<IDocumentAnalysisService>();
        }

        Assert.Null(Resolve(_ => { }));
        Assert.IsType<FluxIndexTextCompletionAdapter>(Resolve(s => s.AddSingleton(Substitute.For<ITextCompletionService>())));
    }
}
