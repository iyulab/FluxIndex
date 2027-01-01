using Flux.Abstractions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Constants;
using FluxIndex.Core.Application.Models;
using CoreServiceExtensions = FluxIndex.Core.Application.Services.MetadataAugmentationServiceExtensions;
using FluxIndex.SDK.Configuration;
using FluxIndex.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FluxIndex.SDK;

/// <summary>
/// FluxIndexContext 빌더 - Fluent API로 Retriever와 Indexer 구성
/// AI Provider-agnostic 설계: IEmbeddingService, ITextCompletionService, IReranker는 외부 주입 필요
/// 소비 앱에서 Core의 추상 클래스(EmbeddingServiceBase 등)를 확장하여 AI Provider 구현
///
/// Storage providers are NOT bundled. Consumers must reference FluxIndex.Storage.* packages
/// directly and call storage-specific extension methods (e.g., builder.AddSQLiteStorage()).
/// </summary>
public class FluxIndexContextBuilder
{
    private readonly IServiceCollection _services;
    private readonly FluxIndexOptions _options;
    private readonly RetrieverOptions _retrieverOptions;
    private readonly IndexerOptions _indexerOptions;
    private readonly List<Action<IServiceCollection>> _storageRegistrations = new();
    private bool _suppressStartupMessages;
    private bool _explicitInMemoryEmbedding;
    private bool _embedHeadings;

    /// <summary>
    /// The store/cache provider the caller explicitly selected through a <c>Use*</c> call, if any.
    /// <see cref="VectorStoreOptions.Provider"/> and <see cref="CacheOptions.CacheProvider"/> carry
    /// non-null defaults, so they cannot tell an explicit choice from an unconfigured builder — and
    /// that distinction is what lets <see cref="Build"/> reject a configured-but-unregistered store
    /// instead of silently substituting an in-memory one.
    /// </summary>
    private string? _explicitStoreProvider;
    private string? _explicitCacheProvider;

    /// <summary>
    /// The DI service collection. Storage packages use this to register their services
    /// via extension methods on FluxIndexContextBuilder.
    /// </summary>
    public IServiceCollection Services => _services;

    /// <summary>
    /// The FluxIndex options. Storage packages read these to configure their services.
    /// </summary>
    public FluxIndexOptions Options => _options;

    private void SelectStoreProvider(string provider)
    {
        _options.VectorStore.Provider = provider;
        _explicitStoreProvider = provider;
    }

    private void SelectCacheProvider(string provider)
    {
        _options.Cache.CacheProvider = provider;
        _explicitCacheProvider = provider;
    }

    /// <summary>
    /// Before 0.66.0 the SDK applied a registered FluxGuard <c>IRAGSecurityPipeline</c> itself. It no longer references
    /// FluxGuard: the pipeline takes effect through <c>FluxIndex.Integrations.FluxGuard</c>'s
    /// <c>AddFluxGuardRetrievalGuard()</c>. A container that still registers the pipeline without a retrieval guard would
    /// build and silently return unguarded results — a security regression a version bump must not cause quietly. The
    /// pipeline is recognized by name, since this assembly cannot reference its type.
    /// </summary>
    private void EnsureRetrievalGuardIsNotLostOnUpgrade()
    {
        const string pipelineType = "FluxGuard.Remote.RAG.IRAGSecurityPipeline";
        if (_services.Any(d => d.ServiceType.FullName == pipelineType)
            && !_services.Any(d => d.ServiceType == typeof(IRetrievalGuard)))
        {
            throw new InvalidOperationException(
                "A FluxGuard IRAGSecurityPipeline is registered, but no IRetrievalGuard: since 0.66.0 FluxIndex applies RAG " +
                "security only through an IRetrievalGuard, so search results would not be checked. Add the " +
                "FluxIndex.Integrations.FluxGuard package and call services.AddFluxGuardRetrievalGuard() in ConfigureServices.");
        }
    }

    /// <summary>
    /// Throws when the caller named a provider but its storage package never registered
    /// <paramref name="serviceType"/> — i.e. the <c>Use*</c> call set options and the matching
    /// <c>Add*Storage()</c> call is missing. Silence here is what makes the failure expensive: the
    /// app runs, and the loss only surfaces on the next restart.
    /// </summary>
    private void EnsureExplicitProviderIsRegistered(
        string? explicitProvider,
        Type serviceType,
        Func<string, string> hint)
    {
        if (explicitProvider is null)
            return;
        if (_services.Any(d => d.ServiceType == serviceType))
            return;

        throw new InvalidOperationException(
            $"{explicitProvider} was configured but its services are not registered, " +
            $"so {serviceType.Name} would silently fall back to an in-memory implementation. " +
            $"{hint(explicitProvider)}");
    }

    private static string StoreRegistrationHint(string provider) => provider switch
    {
        "PostgreSQL" => "Reference the FluxIndex.Storage.PostgreSQL package and call AddPostgreSQLStorage() on the builder.",
        "SQLite" => "Reference the FluxIndex.Storage.SQLite package and call AddSQLiteStorage() on the builder.",
        "Qdrant" => "Reference the FluxIndex.Storage.Qdrant package and call AddQdrantStorage() on the builder.",
        _ => $"Reference the FluxIndex.Storage.{provider} package and call Add{provider}Storage() on the builder."
    };

    private static string KeywordRegistrationHint(string provider) => provider switch
    {
        "PostgreSQL" => "Reference the FluxIndex.Storage.PostgreSQL package and call AddPostgreSQLStorage() on the builder, " +
            "or register the leg directly with services.AddPostgreSQLKeywordSearch(connectionString).",
        "SQLite" => "Reference the FluxIndex.Storage.SQLite package and call AddSQLiteStorage() on the builder.",
        _ => $"Reference the FluxIndex.Storage.{provider} package and call Add{provider}Storage() on the builder."
    };

    private static string CacheRegistrationHint(string provider) => provider switch
    {
        "Redis" => "Reference the FluxIndex.Cache.Redis package and call AddRedisStorage() on the builder.",
        _ => $"Reference the FluxIndex.Cache.{provider} package and call Add{provider}Storage() on the builder."
    };

    public FluxIndexContextBuilder()
    {
        _services = new ServiceCollection();
        _options = new FluxIndexOptions();
        _retrieverOptions = new RetrieverOptions();
        _indexerOptions = new IndexerOptions();

        // 기본 서비스 등록
        _services.AddLogging();
        _services.AddMemoryCache();

        // No embedding service by default: unless one is registered (UseEmbeddingService, ConfigureServices, a
        // provider package, or UseInMemoryEmbedding for tests) the context is keyword-only — see NoEmbeddingService.
        _options.Embedding.Provider = "None";
    }

    /// <summary>
    /// PostgreSQL 사용 - Fullstack RAG (Vector + Graph). The semantic cache stays off unless opted into with
    /// <c>WithSemanticCacheOptions(o => o.Provider = "PostgreSQL")</c>, which then uses this connection.
    /// 개별 구성요소는 이후 오버라이드 가능.
    /// NOTE: Requires FluxIndex.Storage.PostgreSQL package reference.
    /// </summary>
    public FluxIndexContextBuilder UsePostgreSQL(string connectionString)
    {
        // Vector Store
        SelectStoreProvider("PostgreSQL");
        _options.VectorStore.ConnectionString = connectionString;

        // Graph Store (동일 연결 사용)
        _options.GraphStore.Provider = "PostgreSQL";
        _options.GraphStore.UseVectorStoreConnection = true;

        return this;
    }

    /// <summary>
    /// SQLite 사용 - Fullstack RAG (Vector + Graph). The semantic cache stays off unless opted into with
    /// <c>WithSemanticCacheOptions(o => o.Provider = "SQLite")</c>, which then uses this database.
    /// 개별 구성요소는 이후 오버라이드 가능.
    /// NOTE: Requires FluxIndex.Storage.SQLite package reference.
    /// </summary>
    public FluxIndexContextBuilder UseSQLite(string databasePath = "fluxindex.db")
    {
        // Vector Store
        SelectStoreProvider("SQLite");
        _options.VectorStore.ConnectionString = $"Data Source={databasePath}";

        // Graph Store (동일 연결 사용)
        _options.GraphStore.Provider = "SQLite";
        _options.GraphStore.UseVectorStoreConnection = true;

        return this;
    }

    /// <summary>
    /// SQLite 인메모리 사용 - Fullstack RAG (테스트용, 모든 기능 활성화)
    /// 이 빌더가 만드는 컨텍스트는 자신만의 인메모리 DB 를 갖는다 — 한 프로세스 안에서 여러 컨텍스트를
    /// 세워도 서로의 데이터를 보지 않는다.
    /// NOTE: Requires FluxIndex.Storage.SQLite package reference.
    /// </summary>
    public FluxIndexContextBuilder UseSQLiteInMemory()
    {
        // Vector Store
        SelectStoreProvider("SQLite");
        // Cache=Shared lets this context's own connections reach one in-memory database; the unique
        // name is what keeps it *this* context's database. A bare ":memory:" with Cache=Shared names
        // one process-global database, so parallel contexts raced on EnsureCreated and, worse, read
        // each other's rows.
        _options.VectorStore.ConnectionString =
            $"Data Source=fluxindex-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

        // Graph Store (동일 연결 사용)
        _options.GraphStore.Provider = "SQLite";
        _options.GraphStore.UseVectorStoreConnection = true;

        return this;
    }

    /// <summary>
    /// Configures the indexer. Use this to reach options such as
    /// <see cref="IndexerOptions.IndexKeyword"/>, chunk size and embedding parallelism.
    /// </summary>
    /// <param name="configure">Mutates the indexer options this builder will hand to the indexer.</param>
    public FluxIndexContextBuilder WithIndexerOptions(Action<IndexerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_indexerOptions);
        return this;
    }

    /// <summary>
    /// 인메모리 임베딩 서비스 사용 (테스트용)
    /// </summary>
    public FluxIndexContextBuilder UseInMemoryEmbedding()
    {
        _options.Embedding.Provider = "InMemory";
        _explicitInMemoryEmbedding = true;
        return this;
    }

    /// <summary>
    /// DI 기반 임베딩 서비스 사용 (Interface Provider Pattern)
    /// 소비자가 제공한 IEmbeddingService 구현체를 직접 등록
    /// OpenAI, Azure, Anthropic 등 외부 AI 서비스 사용 시 이 메서드 사용
    /// </summary>
    /// <example>
    /// // OpenAI 사용 예시 (소비자 앱에서 구현)
    /// var openAIService = new MyOpenAIEmbeddingService(apiKey);
    /// builder.UseEmbeddingService(openAIService);
    /// </example>
    public FluxIndexContextBuilder UseEmbeddingService(FluxIndex.Core.Application.Interfaces.IEmbeddingService embeddingService)
    {
        ArgumentNullException.ThrowIfNull(embeddingService);

        // Provider를 "Custom"으로 설정하여 ConfigureEmbeddingService에서 자동 등록 방지
        _options.Embedding.Provider = "Custom";

        // 소비자가 제공한 IEmbeddingService 인스턴스를 직접 등록
        _services.AddSingleton<FluxIndex.Core.Application.Interfaces.IEmbeddingService>(embeddingService);

        return this;
    }

    /// <summary>
    /// DI 기반 임베딩 서비스 팩토리 등록
    /// 서비스 프로바이더를 통해 IEmbeddingService 인스턴스 생성
    /// </summary>
    public FluxIndexContextBuilder UseEmbeddingService(Func<IServiceProvider, FluxIndex.Core.Application.Interfaces.IEmbeddingService> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        _options.Embedding.Provider = "Custom";
        _services.AddSingleton(factory);

        return this;
    }

    /// <summary>
    /// Embeds each chunk together with its title and the headings it sits under (<see cref="HeadingEmbeddingService"/>); the stored
    /// and returned text stays the chunk alone. Off by default. It helps where many documents have one shape, so that their
    /// chunks read alike. Call it in any order with the method that selects the embedding service.
    /// </summary>
    /// <remarks>
    /// These vectors are another space than those of the bare chunks. An index built without it is refused or kept apart, as with
    /// another model: index the documents again, or call <see cref="Indexer.SwitchEmbeddingAsync"/> with a
    /// <see cref="HeadingEmbeddingService"/> over the same embedder on a context built without this setting.
    /// </remarks>
    public FluxIndexContextBuilder EmbedHeadings()
    {
        _embedHeadings = true;
        return this;
    }

    /// <summary>
    /// Uses <c>Microsoft.Extensions.AI</c> embedding generators — any <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c>
    /// (OpenAI, Azure OpenAI, Ollama, LMSupply, IronHive) — without writing an <see cref="IEmbeddingService"/>.
    /// </summary>
    /// <param name="documents">Embeds stored text.</param>
    /// <param name="queries">
    /// Embeds search queries — an asymmetric model's query side (E5 <c>query: </c>, BGE or Qwen3 query instruction).
    /// Null embeds queries with <paramref name="documents"/>.
    /// </param>
    /// <param name="configure">Dimension (when the generator does not report one) and revisions.</param>
    /// <exception cref="ArgumentException">The generator reports no model id, or no dimension is known.</exception>
    public FluxIndexContextBuilder UseEmbeddingGenerator(
        Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>> documents,
        Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>? queries = null,
        Action<EmbeddingGeneratorServiceOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var options = new EmbeddingGeneratorServiceOptions();
        configure?.Invoke(options);
        return UseEmbeddingService(new EmbeddingGeneratorEmbeddingService(documents, queries, options));
    }

    /// <summary>
    /// Redis 캐시 사용.
    /// NOTE: Requires FluxIndex.Cache.Redis package reference.
    /// </summary>
    public FluxIndexContextBuilder UseRedisCache(string connectionString)
    {
        SelectCacheProvider("Redis");
        _options.Cache.RedisConnectionString = connectionString;
        _options.Cache.EnableSearchCache = true;
        return this;
    }

    /// <summary>
    /// 메모리 캐시 사용
    /// </summary>
    public FluxIndexContextBuilder UseMemoryCache(int maxCacheSize = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCacheSize);
        SelectCacheProvider("Memory");
        _options.Cache.MaxCacheSize = maxCacheSize;
        _options.Cache.EnableSearchCache = true;
        return this;
    }

    #region Local/Full Storage Modes

    /// <summary>
    /// Local 모드: SQLite가 모든 역할 수행 (기본값).
    /// Vector + Graph + RDB 모두 SQLite에서 처리 (the semantic cache is opt-in: <c>WithSemanticCacheOptions(o => o.Provider = "SQLite")</c>).
    /// 개발/테스트 환경에 적합.
    /// NOTE: Requires FluxIndex.Storage.SQLite package reference.
    /// </summary>
    public FluxIndexContextBuilder UseLocalStorage(string databasePath = "fluxindex.db")
    {
        // Vector Store
        SelectStoreProvider("SQLite");
        _options.VectorStore.ConnectionString = $"Data Source={databasePath}";

        // Graph Store (동일 연결 사용)
        _options.GraphStore.Provider = "SQLite";
        _options.GraphStore.UseVectorStoreConnection = true;

        return this;
    }

    /// <summary>
    /// Best-in-class 프리셋: PostgreSQL(RDB) + Qdrant(Vector) + Neo4j(Graph). A PostgreSQL semantic cache on the same
    /// connection is opt-in: <c>WithSemanticCacheOptions(o => o.Provider = "PostgreSQL")</c>.
    /// 대규모 프로덕션 환경에 적합한 최고 성능 조합.
    /// NOTE: Requires FluxIndex.Storage.PostgreSQL, FluxIndex.Storage.Qdrant,
    /// and FluxIndex.Storage.Neo4j package references.
    /// Use ConfigureServices() to register the actual storage implementations.
    /// </summary>
    public FluxIndexContextBuilder UseBestInClass(
        string postgresConnectionString,
        string qdrantHost, int qdrantPort, string qdrantCollection, int vectorSize,
        string neo4jUri, string neo4jUsername, string neo4jPassword)
    {
        // PostgreSQL for RDB (and the semantic cache, when opted into)
        SelectStoreProvider("PostgreSQL");
        _options.VectorStore.ConnectionString = postgresConnectionString;

        // Qdrant for Vector (takes priority over PostgreSQL)
        SelectStoreProvider("Qdrant");
        _options.VectorStore.QdrantHost = qdrantHost;
        _options.VectorStore.QdrantGrpcPort = qdrantPort;
        _options.VectorStore.QdrantCollectionName = qdrantCollection;
        _options.VectorStore.QdrantVectorSize = vectorSize;
        _options.VectorStore.QdrantNamingStrategy = "Fixed";

        // Neo4j for Graph (specialized graph DB)
        _options.GraphStore.Provider = "Neo4j";
        _options.GraphStore.Neo4jUri = neo4jUri;
        _options.GraphStore.Neo4jUsername = neo4jUsername;
        _options.GraphStore.Neo4jPassword = neo4jPassword;

        return this;
    }

    #endregion

    #region Neo4j Graph Store

    /// <summary>
    /// Neo4j 그래프 저장소 추가.
    /// 기본 저장소(SQLite/PostgreSQL)의 Graph를 Neo4j로 대체.
    /// NOTE: Requires FluxIndex.Storage.Neo4j package reference.
    /// </summary>
    public FluxIndexContextBuilder UseNeo4j(string uri, string username, string password, string? database = null)
    {
        _options.GraphStore.Provider = "Neo4j";
        _options.GraphStore.Neo4jUri = uri;
        _options.GraphStore.Neo4jUsername = username;
        _options.GraphStore.Neo4jPassword = password;
        _options.GraphStore.Neo4jDatabase = database;
        return this;
    }

    #endregion

    #region Vector Store (Qdrant)

    /// <summary>
    /// Qdrant 벡터 저장소 사용 (동적 차원 적응, 권장)
    /// 고성능 벡터 DB로 대규모 임베딩 저장 및 검색
    /// 컬렉션 이름에 차원이 자동 추가됨 (예: "my_chunks" → "my_chunks_384")
    /// NOTE: Requires FluxIndex.Storage.Qdrant package reference.
    /// </summary>
    /// <remarks>
    /// This convenience overload only exposes host/port/collection. The full
    /// <c>QdrantOptions</c> surface (CreateCollectionOnStartup, DistanceMetric,
    /// HnswM, OnDiskPayload, TimeoutSeconds, ...) is configured via the
    /// <c>AddQdrantStorage(Action&lt;QdrantOptions&gt;)</c> extension instead:
    /// <code>
    /// builder.AddQdrantStorage(o =>
    /// {
    ///     o.Host = host; o.GrpcPort = grpcPort; o.BaseCollectionName = name;
    ///     o.CreateCollectionOnStartup = true; // default is already true
    /// });
    /// </code>
    /// Note: <c>QdrantOptions.CreateCollectionOnStartup</c> defaults to <c>true</c>,
    /// so this overload already auto-creates collections unless a separate registration
    /// overrides the option to false.
    /// </remarks>
    /// <param name="host">Qdrant 서버 호스트</param>
    /// <param name="grpcPort">gRPC 포트</param>
    /// <param name="baseCollectionName">기본 컬렉션 이름 (모델 fingerprint 자동 추가)</param>
    public FluxIndexContextBuilder UseQdrant(string host = "localhost", int grpcPort = 6334, string baseCollectionName = "fluxindex_chunks")
    {
        SelectStoreProvider("Qdrant");
        _options.VectorStore.QdrantHost = host;
        _options.VectorStore.QdrantGrpcPort = grpcPort;
        _options.VectorStore.QdrantCollectionName = baseCollectionName;
        _options.VectorStore.QdrantNamingStrategy = "ModelFingerprint";
        return this;
    }

    /// <summary>
    /// Qdrant 벡터 저장소 사용 (고정 차원, 레거시 호환)
    /// 명시적 벡터 차원 설정이 필요한 경우 사용
    /// NOTE: Requires FluxIndex.Storage.Qdrant package reference.
    /// </summary>
    /// <param name="host">Qdrant 서버 호스트</param>
    /// <param name="grpcPort">gRPC 포트</param>
    /// <param name="collectionName">컬렉션 이름 (고정)</param>
    /// <param name="vectorSize">벡터 차원 (고정)</param>
    public FluxIndexContextBuilder UseQdrantFixed(string host = "localhost", int grpcPort = 6334, string collectionName = "fluxindex_chunks", int vectorSize = EmbeddingDefaults.DefaultVectorDimension)
    {
        SelectStoreProvider("Qdrant");
        _options.VectorStore.QdrantHost = host;
        _options.VectorStore.QdrantGrpcPort = grpcPort;
        _options.VectorStore.QdrantCollectionName = collectionName;
        _options.VectorStore.QdrantVectorSize = vectorSize;
        _options.VectorStore.QdrantNamingStrategy = "Fixed";
        return this;
    }

    /// <summary>
    /// Qdrant Cloud 벡터 저장소 사용 (동적 차원 적응, 권장)
    /// NOTE: Requires FluxIndex.Storage.Qdrant package reference.
    /// </summary>
    public FluxIndexContextBuilder UseQdrantCloud(string cloudHost, string apiKey, string baseCollectionName = "fluxindex_chunks")
    {
        SelectStoreProvider("Qdrant");
        _options.VectorStore.QdrantHost = cloudHost;
        _options.VectorStore.QdrantApiKey = apiKey;
        _options.VectorStore.QdrantUseHttps = true;
        _options.VectorStore.QdrantCollectionName = baseCollectionName;
        _options.VectorStore.QdrantNamingStrategy = "ModelFingerprint";
        return this;
    }

    /// <summary>
    /// Qdrant Cloud 벡터 저장소 사용 (고정 차원, 레거시 호환)
    /// NOTE: Requires FluxIndex.Storage.Qdrant package reference.
    /// </summary>
    public FluxIndexContextBuilder UseQdrantCloudFixed(string cloudHost, string apiKey, string collectionName = "fluxindex_chunks", int vectorSize = EmbeddingDefaults.DefaultVectorDimension)
    {
        SelectStoreProvider("Qdrant");
        _options.VectorStore.QdrantHost = cloudHost;
        _options.VectorStore.QdrantApiKey = apiKey;
        _options.VectorStore.QdrantUseHttps = true;
        _options.VectorStore.QdrantCollectionName = collectionName;
        _options.VectorStore.QdrantVectorSize = vectorSize;
        _options.VectorStore.QdrantNamingStrategy = "Fixed";
        return this;
    }

    #endregion

    #region Semantic Cache Options

    /// <summary>
    /// Configures the semantic cache — and is how it is turned on: no storage selector enables it. Set
    /// <see cref="Configuration.SemanticCacheOptions.Provider"/> to "SQLite" or "PostgreSQL" (the storage package then
    /// registers its cache on the selected store's database) or "Redis" (with <c>AddRedisSemanticCache</c> registered
    /// through <see cref="ConfigureServices"/>).
    /// </summary>
    /// <remarks>
    /// The cache is approximate: a query whose embedding is at least <c>SimilarityThreshold</c> (0.95 by default)
    /// similar to an earlier one gets that query's results, so two different questions can share an answer.
    /// </remarks>
    public FluxIndexContextBuilder WithSemanticCacheOptions(Action<Configuration.SemanticCacheOptions> configure)
    {
        configure?.Invoke(_options.SemanticCache);
        return this;
    }

    #endregion

    /// <summary>
    /// 품질 모니터링 시스템 활성화
    /// </summary>
    public FluxIndexContextBuilder WithQualityMonitoring()
    {
        _services.AddSingleton<IQualityMonitoringService, QualityMonitoringService>();
        return this;
    }

    /// <summary>
    /// 청킹 옵션 설정 — <see cref="Indexer.IndexDocumentAsync(string, string, Dictionary{string, object}?, CancellationToken)"/> 가
    /// 문자열을 나누는 크기와 겹침(문자 수). SDK 의 분할기는 전략이 하나(자연 경계 고정 크기)뿐이다 — 문장·문단·의미 단위
    /// 분할은 FileFlux/FluxCurator 로 나눈 뒤 <c>Document</c> 로 넘긴다.
    /// </summary>
    public FluxIndexContextBuilder WithChunking(int chunkSize = 512, int chunkOverlap = 64)
    {
        _indexerOptions.ChunkSize = chunkSize;
        _indexerOptions.ChunkOverlap = chunkOverlap;

        return this;
    }

    /// <summary>
    /// 검색 옵션 설정. 넘긴 값만 바꾸고, 생략한 값은 <see cref="RetrieverOptions"/> 의 기본(10 / 0.2)을 그대로 둔다.
    /// </summary>
    /// <param name="defaultMaxResults">호출이 <c>maxResults</c> 를 생략할 때의 최대 결과 수. 생략하면 바꾸지 않는다.</param>
    /// <param name="defaultMinScore">호출이 <c>minScore</c> 를 생략할 때의 최소 유사도. 생략하면 바꾸지 않는다.</param>
    public FluxIndexContextBuilder WithSearchOptions(int? defaultMaxResults = null, float? defaultMinScore = null)
    {
        if (defaultMaxResults is { } maxResults)
            _retrieverOptions.DefaultMaxResults = maxResults;
        if (defaultMinScore is { } minScore)
            _retrieverOptions.DefaultMinScore = minScore;

        return this;
    }

    /// <summary>
    /// 캐시 기간 설정
    /// </summary>
    public FluxIndexContextBuilder WithCacheDuration(TimeSpan duration)
    {
        _retrieverOptions.CacheDuration = duration;
        return this;
    }

    /// <summary>
    /// 병렬 처리 옵션 설정
    /// </summary>
    public FluxIndexContextBuilder WithParallelProcessing(bool enabled = true, int maxParallelism = 4)
    {
        _indexerOptions.ParallelEmbedding = enabled;
        _indexerOptions.MaxParallelEmbedding = maxParallelism;
        return this;
    }

    /// <summary>
    /// 로깅 구성
    /// </summary>
    public FluxIndexContextBuilder WithLogging(Action<ILoggingBuilder> configure)
    {
        _services.AddLogging(configure);
        return this;
    }

    /// <summary>
    /// Contextual Embedding Pipeline activation (Anthropic's Contextual Retrieval approach).
    /// Prepends LLM-generated context to chunks before embedding, improving retrieval by up to 67%.
    /// Research shows combining with BM25 reduces retrieval failures by 49%.
    /// </summary>
    /// <param name="llmThreshold">LLM usage threshold based on ContextDependency (default 0.7)</param>
    /// <returns>Builder instance for chaining</returns>
    public FluxIndexContextBuilder WithContextualEmbedding(double llmThreshold = 0.7)
    {
        CoreServiceExtensions.AddContextualEmbedding(_services, options => options.LlmThreshold = llmThreshold);

        return this;
    }

    /// <summary>
    /// Contextual Embedding with advanced configuration.
    /// </summary>
    /// <param name="configure">Configuration action for ContextualEmbeddingOptions</param>
    /// <returns>Builder instance for chaining</returns>
    public FluxIndexContextBuilder WithContextualEmbedding(
        Action<FluxIndex.Core.Application.Services.ContextualEmbeddingOptions> configure)
    {
        CoreServiceExtensions.AddContextualEmbedding(_services, configure);
        return this;
    }


    /// <summary>
    /// Enable Late Chunking for contextual embeddings.
    /// Late Chunking generates embeddings considering surrounding context,
    /// improving retrieval quality for documents with high contextual dependencies.
    /// </summary>
    /// <param name="contextMode">How to integrate document context (default: SurroundingContext)</param>
    /// <param name="documentContextWeight">Weight for document context in weighted combination (default: 0.3)</param>
    /// <returns>Builder instance for chaining</returns>
    public FluxIndexContextBuilder UseLateChunking(
        FluxIndex.Core.Application.Services.ContextIntegrationMode contextMode = FluxIndex.Core.Application.Services.ContextIntegrationMode.SurroundingContext,
        double documentContextWeight = 0.3)
    {
        CoreServiceExtensions.AddLateChunking(_services, contextMode, documentContextWeight);
        return this;
    }

    /// <summary>
    /// Enable Late Chunking with advanced configuration.
    /// </summary>
    /// <param name="configure">Configuration action for LateChunkingOptions</param>
    /// <returns>Builder instance for chaining</returns>
    public FluxIndexContextBuilder UseLateChunking(
        Action<FluxIndex.Core.Application.Services.LateChunkingOptions> configure)
    {
        CoreServiceExtensions.AddLateChunking(_services, configure);
        return this;
    }

    /// <summary>
    /// 고급 서비스 구성 - 확장 패키지에서 사용
    /// </summary>
    public FluxIndexContextBuilder ConfigureServices(Action<IServiceCollection> configure)
    {
        configure?.Invoke(_services);
        return this;
    }

    /// <summary>
    /// Register storage services. Storage packages should call this to register their
    /// IVectorStore, IGraphStore, ISemanticCacheService, and ICacheService implementations.
    /// Multiple registrations are invoked in order during Build().
    /// </summary>
    /// <param name="registration">Action that registers storage services into the DI container.</param>
    /// <returns>Builder instance for chaining</returns>
    public FluxIndexContextBuilder RegisterStorageServices(Action<IServiceCollection> registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        _storageRegistrations.Add(registration);
        return this;
    }

    /// <summary>
    /// Suppress the startup report (which AI services are active, which LMSupply registrations would add the rest).
    /// The report is logged through the context's <c>ILogger</c> at Information level, never written to the console.
    /// </summary>
    public FluxIndexContextBuilder SuppressStartupMessages()
    {
        _suppressStartupMessages = true;
        return this;
    }

    /// <summary>
    /// FluxIndexContext 빌드
    /// </summary>
    public IFluxIndexContext Build()
    {
        // Invoke storage registrations from storage packages
        foreach (var registration in _storageRegistrations)
        {
            registration(_services);
        }

        // Configure embedding service
        ConfigureEmbeddingService();
        if (_embedHeadings)
            _services.AddHeadingEmbedding();

        // Configure chunking service
        ConfigureChunkingService();

        // A store the caller explicitly selected must actually be registered. Substituting InMemory
        // here would discard every write on restart without a word — the fallback is only for a
        // builder that never named a store.
        EnsureExplicitProviderIsRegistered(
            _explicitStoreProvider, typeof(IVectorStore), StoreRegistrationHint);

        EnsureRetrievalGuardIsNotLostOnUpgrade();

        EnsureOneSemanticCache();

        // Fallback: if no IVectorStore was registered by storage packages, use InMemory
        if (!_services.Any(d => d.ServiceType == typeof(IVectorStore)))
        {
            _services.AddSingleton<IVectorStore, InMemoryVectorStore>();
        }

        // Same rule for an explicitly selected cache — a silently disabled cache is a performance
        // cliff the caller never asked for. "Memory" is served by the fallback below, not a package.
        if (!string.Equals(_explicitCacheProvider, "Memory", StringComparison.OrdinalIgnoreCase))
        {
            EnsureExplicitProviderIsRegistered(
                _explicitCacheProvider, typeof(ICacheService), CacheRegistrationHint);
        }

        // Fallback: if no ICacheService was registered and Memory cache requested
        if (_options.Cache.CacheProvider?.Equals("Memory", StringComparison.OrdinalIgnoreCase) == true
            && !_services.Any(d => d.ServiceType == typeof(ICacheService)))
        {
            var maxCacheSize = _options.Cache.MaxCacheSize;
            _services.AddSingleton<ICacheService>(sp => new InMemoryCacheService(
                maxCacheSize, sp.GetRequiredService<ILogger<InMemoryCacheService>>()));
        }

        // Register core services
        // Every default below is TryAdd: Build() runs after ConfigureServices() and the storage registrations,
        // so an Add here would be the later registration and silently replace what the caller registered.
        _services.TryAddSingleton<IDocumentRepository, InMemoryDocumentRepository>();
        _services.AddSingleton(_retrieverOptions);
        _services.AddSingleton(_indexerOptions);

        // Register in-memory chunk hierarchy repository for SDK (fallback if storage didn't register one)
        if (!_services.Any(d => d.ServiceType == typeof(IChunkHierarchyRepository)))
        {
            _services.AddScoped<IChunkHierarchyRepository, InMemoryChunkHierarchyRepository>();
        }

        // Same rule for an explicitly named keyword provider. Unset means "follow the vector store",
        // which the storage packages resolve themselves; a named provider whose package never
        // registered would fall through to the in-memory fallback below and leave the sparse leg
        // process-local — hybrid search keeps returning results, so nothing fails and the leg is
        // simply empty after every restart.
        if (!string.IsNullOrWhiteSpace(_options.KeywordSearch.Provider))
        {
            EnsureExplicitProviderIsRegistered(
                _options.KeywordSearch.Provider, typeof(IKeywordSearchService), KeywordRegistrationHint);
        }

        // Register hybrid search services
        // TryAdd, because storage registrations already ran above: a storage package that registered a
        // persistent keyword backend must win over this in-memory fallback. AddSingleton here would be
        // the later registration and would silently discard it, leaving the leg process-local again.
        // Singleton, not scoped: this index lives in process memory, so a scoped lifetime would hand
        // each scope its own empty index — the indexer would fill one and the retriever read another.
        _services.TryAddSingleton<IKeywordSearchService, BM25SparseRetriever>();
        _services.TryAddScoped<IHybridSearchService, HybridSearchService>();
        // HybridSearchOptions.EnableDynamicAlphaTuning needs it; without it the option has nothing to run.
        CoreServiceExtensions.AddDynamicAlphaTuning(_services);

        // Register Small-to-Big services
        _services.TryAddScoped<ISmallToBigRetriever, SmallToBigRetriever>();
        _services.AddMemoryCache(); // For query complexity caching

        // Register Adaptive Search services
        _services.TryAddSingleton<IQueryComplexityAnalyzer, QueryComplexityAnalyzer>(); // stateless
        _services.TryAddScoped<IAdaptiveSearchService, AdaptiveSearchService>();

        // Register Graph Traversal service for local graph search support
        CoreServiceExtensions.AddGraphTraversal(_services);

        // Register Retriever and Indexer as services (needed for Extensions)
        _services.AddScoped<Retriever>(serviceProvider =>
        {
            var vectorStore = serviceProvider.GetRequiredService<IVectorStore>();
            var documentRepository = serviceProvider.GetRequiredService<IDocumentRepository>();
            var embeddingService = serviceProvider.GetRequiredService<IEmbeddingService>();
            // EnableSearchCache = false means the retriever caches nothing — neither search results nor documents.
            var cacheService = _options.Cache.EnableSearchCache ? serviceProvider.GetService<ICacheService>() : null;
            var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
            var vectorQuantizer = serviceProvider.GetService<IVectorQuantizer>();

            // Auto-detection services (optional - null if not registered)
            var hybridSearchService = serviceProvider.GetService<IHybridSearchService>();
            var graphRAGService = serviceProvider.GetService<IGraphRAGService>();

            // Same registration the indexer writes to — the keyword leg has one backend.
            var keywordSearchService = serviceProvider.GetService<IKeywordSearchService>();

            // Opt-in RAG poisoning / indirect-injection guard applied to retrieved documents.
            var retrievalGuard = serviceProvider.GetService<IRetrievalGuard>();

            return new Retriever(
                vectorStore,
                documentRepository,
                embeddingService,
                _retrieverOptions,
                cacheService,
                vectorQuantizer,
                loggerFactory.CreateLogger<Retriever>(),
                hybridSearchService,
                graphRAGService,
                keywordSearchService,
                retrievalGuard,
                serviceProvider.GetService<IReranker>()
            );
        });

        _services.AddScoped<Indexer>(serviceProvider =>
        {
            var vectorStore = serviceProvider.GetRequiredService<IVectorStore>();
            var documentRepository = serviceProvider.GetRequiredService<IDocumentRepository>();
            var embeddingService = serviceProvider.GetRequiredService<IEmbeddingService>();
            var chunkingService = serviceProvider.GetRequiredService<IChunkingService>();
            var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();

            // Get optional IMetadataExtractor if registered
            var metadataExtractor = serviceProvider.GetService<FluxIndex.Core.Application.Interfaces.IMetadataExtractor>();

            // Auto-detection services (optional - null if not registered)
            var graphRAGService = serviceProvider.GetService<IGraphRAGService>();
            var hybridSearchService = serviceProvider.GetService<IHybridSearchService>();

            // The keyword index the indexer writes must be the one the retriever reads, so this
            // resolves the registered service rather than constructing its own.
            var keywordSearchService = serviceProvider.GetService<IKeywordSearchService>();

            return new Indexer(
                vectorStore,
                documentRepository,
                embeddingService,
                chunkingService,
                _indexerOptions,
                loggerFactory.CreateLogger<Indexer>(),
                metadataExtractor,
                graphRAGService,
                hybridSearchService,
                keywordSearchService,
                // Every write invalidates what the retriever cached, whether or not this context's retriever caches.
                serviceProvider.GetService<ICacheService>(),
                // ...and empties the semantic cache SearchAsync reads (the same singleton the context gets).
                serviceProvider.GetService<ISemanticCacheService>()
            );
        });

        // Build service provider
        var serviceProvider = _services.BuildServiceProvider();

        // Initialize database if storage package registered an initializer
        var initializers = serviceProvider.GetServices<IStorageInitializer>();
        foreach (var initializer in initializers)
        {
            initializer.InitializeSync(serviceProvider);
        }

        // Display AI service guidance (shows LMSupply options for missing services)
        if (!_suppressStartupMessages)
        {
            // Describe the embedding service that was actually resolved: the provider name on the options
            // is only accurate when nothing else was registered through ConfigureServices().
            var embedder = serviceProvider.GetService<IEmbeddingService>();
            var effectiveEmbeddingProvider = (embedder is HeadingEmbeddingService headings ? headings.Inner : embedder) switch
            {
                NoEmbeddingService => "None (keyword-only)",
                InMemoryEmbeddingService => "InMemory",
                _ => _options.Embedding.Provider is { } p && !p.Equals("InMemory", StringComparison.OrdinalIgnoreCase) ? p : "Custom",
            };
            // Likewise the store: the options name a provider even when nothing registered it and the in-memory
            // fallback is what runs, which is exactly when the "data is lost on restart" warning matters.
            var effectiveStoreProvider = _services.LastOrDefault(d => d.ServiceType == typeof(IVectorStore))?.ImplementationType == typeof(InMemoryVectorStore)
                ? "InMemory"
                : _options.VectorStore.Provider;
            StartupMessageService.DisplayAIServiceGuidance(
                serviceProvider,
                effectiveEmbeddingProvider,
                effectiveStoreProvider);
        }

        // Get Retriever and Indexer from DI
        var retriever = serviceProvider.GetRequiredService<Retriever>();
        var indexer = serviceProvider.GetRequiredService<Indexer>();

        // Get additional services
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        var hybridSearchService = serviceProvider.GetService<IHybridSearchService>();
        var semanticCacheService = serviceProvider.GetService<ISemanticCacheService>();
        var smallToBigRetriever = serviceProvider.GetService<ISmallToBigRetriever>();
        var qualityMonitoringService = serviceProvider.GetService<IQualityMonitoringService>();
        var adaptiveSearchService = serviceProvider.GetService<IAdaptiveSearchService>();

        // Create and return context
        return new FluxIndexContext(
            retriever,
            indexer,
            serviceProvider,
            loggerFactory.CreateLogger<FluxIndexContext>(),
            semanticCacheService,
            hybridSearchService,
            smallToBigRetriever,
            qualityMonitoringService,
            adaptiveSearchService,
            _options.SemanticCache
        );
    }

    /// <summary>
    /// The semantic cache is opt-in (<see cref="Configuration.SemanticCacheOptions.Provider"/>), and the context consults
    /// one. An opted-in provider whose cache nobody registered would leave caching silently off; two registrations (a
    /// storage package's cache next to one added through <see cref="ConfigureServices"/>) would leave the choice to
    /// registration order. Build() refuses both. With "None", a cache registered through ConfigureServices is used.
    /// </summary>
    private void EnsureOneSemanticCache()
    {
        var provider = _options.SemanticCache.Provider;
        var caches = _services.Where(d => d.ServiceType == typeof(ISemanticCacheService) && !d.IsKeyedService).ToList();

        if (caches.Count == 0 && !string.IsNullOrWhiteSpace(provider)
            && !string.Equals(provider, "None", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"SemanticCacheOptions.Provider is '{provider}' but no ISemanticCacheService is registered, so search would " +
                $"run uncached. {SemanticCacheRegistrationHint(provider)}");
        }

        if (caches.Count <= 1)
            return;

        var names = string.Join(", ", caches.Select(DescribeImplementation));
        throw new InvalidOperationException(
            $"{caches.Count} ISemanticCacheService registrations were found ({names}), and the context consults one. " +
            $"SemanticCacheOptions.Provider is '{provider}'. A storage package registers its cache only when Provider names " +
            "it (\"SQLite\", \"PostgreSQL\"); to use a cache registered through ConfigureServices, set Provider to \"None\" " +
            "or \"Redis\" with WithSemanticCacheOptions(...), or remove the other registration.");
    }

    private static string SemanticCacheRegistrationHint(string provider) => provider.ToLowerInvariant() switch
    {
        "sqlite" => "Reference the FluxIndex.Storage.SQLite package and call AddSQLiteStorage() on the builder.",
        "postgresql" => "Reference the FluxIndex.Storage.PostgreSQL package and call AddPostgreSQLStorage() on the builder.",
        "redis" => "Reference the FluxIndex.Cache.Redis package and register it with ConfigureServices(s => s.AddRedisSemanticCache(...)).",
        _ => "Register an ISemanticCacheService through ConfigureServices, or set Provider to \"None\"."
    };

    private static string DescribeImplementation(ServiceDescriptor descriptor)
    {
        var type = descriptor.ImplementationType
            ?? descriptor.ImplementationInstance?.GetType()
            ?? descriptor.ImplementationFactory?.GetType().GenericTypeArguments.LastOrDefault();
        return type?.Name ?? "unknown";
    }

    private void ConfigureEmbeddingService()
    {
        switch (_options.Embedding.Provider?.ToLowerInvariant())
        {
            case "custom":
                // Registered by UseEmbeddingService().
                break;
            case "inmemory" when _explicitInMemoryEmbedding:
                // UseInMemoryEmbedding() is an explicit selection and wins over an earlier registration.
                _services.AddSingleton<IEmbeddingService, InMemoryEmbeddingService>();
                break;
            default:
                // Nothing selected: keyword-only unless a real service was registered through ConfigureServices()
                // (e.g. AddOpenAICompatibleEmbedding), which TryAdd lets win. Never a placeholder vector: the
                // random InMemory default this replaced filled stores with vectors that mean nothing.
                _services.TryAddSingleton<IEmbeddingService>(NoEmbeddingService.Instance);
                break;
        }
    }

    private void ConfigureChunkingService()
    {
        // The core splitter slices the original text at sentence/paragraph/word boundaries with a real
        // character overlap. (An SDK-local copy that normalised whitespace and overlapped by
        // `overlap / 10` words was removed in 0.38.0 — one implementation, in the layer that owns it.)
        _services.TryAddSingleton<IChunkingService>(sp =>
            new Core.Application.Services.SimpleChunkingService(
                _indexerOptions.ChunkSize,
                _indexerOptions.ChunkOverlap
            )
        );
    }
}
