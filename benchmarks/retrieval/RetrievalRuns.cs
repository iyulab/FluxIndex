// Indexes a retrieval test with the published FluxIndex packages and writes what each search returns as TREC run files.
//
//   dotnet run RetrievalRuns.cs -- --data data/miracl-ko --out runs                        keyword search only (no model)
//   dotnet run RetrievalRuns.cs -- --data data/miracl-ko --out runs --model default       vector and hybrid search too
//
// --data holds corpus.jsonl and queries.jsonl ({"id": …, "text": …} per line), written by retrieval_eval.py. The index is
// kept in --out and used again. --model is an LMSupply embedder: an alias or a Hugging Face id; "gguf:<repo>" runs on
// llama-server, which is the practical way to embed 43,293 passages on a GPU.
#:package FluxIndex.SDK@0.120.0
#:package FluxIndex.Storage.SQLite@0.120.0
#:package FluxIndex.Providers.LMSupply@0.120.0
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property NoWarn=$(NoWarn);IL2026;IL3050

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.KeywordSearch;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Providers.LMSupply.Services;
using FluxIndex.SDK;
using FluxIndex.Storage.SQLite;
using LMSupply.Embedder;
using Microsoft.Extensions.DependencyInjection;

const int Depth = 100;
string? data = null, output = null, model = null;
for (var i = 0; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--data": data = args[i + 1]; break;
        case "--out": output = args[i + 1]; break;
        case "--model": model = args[i + 1]; break;
        default: throw new ArgumentException($"Unknown argument {args[i]}.");
    }
}

if (data is null || output is null)
{
    Console.Error.WriteLine("RetrievalRuns: --data <dir> and --out <dir> are required.");
    return 2;
}

var set = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(data)));
Directory.CreateDirectory(output);
var corpus = Read("corpus.jsonl");
var queries = Read("queries.jsonl");
Console.WriteLine($"{set}: {corpus.Count} passages, {queries.Count} queries");

await using var embedder = model is null ? null : await LocalEmbedder.LoadAsync(model);
var name = model is null ? "keyword" : string.Concat(model.Select(c => char.IsLetterOrDigit(c) ? c : '-'));
var database = Path.Combine(output, $"{set}.{name}.db");
var done = Path.Combine(output, $"{set}.{name}.done");
if (!File.Exists(done))
{
    // What an interrupted run left is not a measurement: start over.
    foreach (var leftover in Directory.GetFiles(output, $"{set}.{name}*.db*"))
        File.Delete(leftover);
}

await using var context = FluxIndexContext.CreateBuilder()
    .UseSQLite(database)
    .ConfigureServices(s =>
    {
        // Pairs of characters for Korean, Chinese and Japanese; other scripts are split into words as usual.
        s.AddSingleton<ITextAnalyzer>(CjkBigramTextAnalyzer.Instance);
        if (embedder is not null)
            s.AddSingleton<IEmbeddingService>(new LMSupplyEmbeddingService(embedder));
    })
    .AddSQLiteStorage()
    .Build();

if (!File.Exists(done))
{
    var clock = Stopwatch.StartNew();
    var indexed = 0;
    foreach (var slice in corpus.Chunk(256))
    {
        await context.Indexer.IndexBatchAsync([.. slice.Select(ToDocument)], 4);
        indexed += slice.Length;
        if (indexed % 5120 == 0 || indexed == corpus.Count)
            Console.WriteLine($"  {indexed}/{corpus.Count}, {indexed / clock.Elapsed.TotalSeconds:F0} passages/s");
    }
    File.WriteAllText(done, corpus.Count.ToString(CultureInfo.InvariantCulture));
}

// An index an earlier version made is brought to this one's terms in the background; until then a search finds only part of it.
await context.ServiceProvider.GetRequiredService<IKeywordSearchService>().WaitForMaintenanceAsync();

await RunAsync("keyword", async q => (await context.Retriever.KeywordSearchAsync(q, maxResults: Depth))
    .Select(r => (r.DocumentChunk.Id, (double)r.Score)));
if (embedder is not null)
{
    await RunAsync("vector", async q => (await context.Retriever.SearchAsync(
        q, new SearchOptions { TopK = Depth, UseHybridSearch = false, MinSimilarity = 0f })).Results.Select(r => (r.Id, (double)r.Score)));
    await RunAsync("hybrid", async q => (await context.Retriever.SearchAsync(
        q, new SearchOptions { TopK = Depth, UseHybridSearch = true })).Results.Select(r => (r.Id, (double)r.Score)));
}

return 0;

List<(string Id, string Text)> Read(string file) => [.. File.ReadLines(Path.Combine(data, file)).Where(l => l.Length > 0).Select(l =>
{
    var row = JsonElement.Parse(l);
    return (row.GetProperty("id").GetString()!, row.GetProperty("text").GetString()!);
})];

// One passage is one document of one chunk, so what is measured is the search and not the chunking.
static Document ToDocument((string Id, string Text) passage)
{
    var document = Document.Create(passage.Id);
    document.Content = passage.Text;
    document.AddChunk(new DocumentChunk { Id = passage.Id, DocumentId = passage.Id, Content = passage.Text, ChunkIndex = 0, TotalChunks = 1 });
    return document;
}

async Task RunAsync(string search, Func<string, Task<IEnumerable<(string Id, double Score)>>> find)
{
    var clock = Stopwatch.StartNew();
    var file = Path.Combine(output, $"{set}.{(search == "keyword" ? "" : name + ".")}{search}.trec");
    await using var writer = new StreamWriter(file) { NewLine = "\n" };
    foreach (var (id, text) in queries)
    {
        var rank = 0;
        foreach (var (hit, score) in (await find(text)).DistinctBy(r => r.Id).Take(Depth))
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{id} Q0 {hit} {++rank} {score:R} {search}"));
    }
    Console.WriteLine($"{file}: {clock.Elapsed.TotalMilliseconds / queries.Count:F0} ms a query");
}
