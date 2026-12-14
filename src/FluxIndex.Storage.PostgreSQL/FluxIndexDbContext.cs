using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pgvector.EntityFrameworkCore;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>
/// PostgreSQL database context for FluxIndex
/// </summary>
public class FluxIndexDbContext : DbContext, IEmbeddingDimensionsModel, IVectorTableModel
{
    private readonly PostgreSQLOptions _options;

    public FluxIndexDbContext(DbContextOptions<FluxIndexDbContext> options, IOptions<PostgreSQLOptions> postgresOptions)
        : base(options)
    {
        _options = postgresOptions.Value;
    }

    /// <summary>The table of the original embedding space; a database written before embedding spaces has only this one.</summary>
    internal const string DefaultVectorTable = "vectors";

    public DbSet<VectorEntity> Vectors { get; set; }

    /// <summary>The table <see cref="Vectors"/> maps to: the embedding space this context was opened for.</summary>
    internal string VectorTableName { get; set; } = DefaultVectorTable;

    /// <summary>The size of that table's <c>vector(N)</c> column; <c>EmbeddingDimensions</c> when not set.</summary>
    internal int? VectorDimensions { get; set; }

    int IEmbeddingDimensionsModel.EmbeddingDimensions => VectorDimensions ?? _options.EmbeddingDimensions;

    string IVectorTableModel.VectorTableName => VectorTableName;

    /// <inheritdoc />
    /// <remarks>The model depends on the vector table and its dimension, so the model cache is keyed on both.</remarks>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, EmbeddingDimensionsModelCacheKeyFactory>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Enable pgvector extension
        modelBuilder.HasPostgresExtension("vector");

        // Configure VectorEntity
        modelBuilder.Entity<VectorEntity>(entity =>
        {
            entity.ToTable(VectorTableName);

            entity.HasKey(e => e.Id);

            // Unbounded: a document id is the caller's key, and a bound here only failed inside the store (22001).
            entity.Property(e => e.DocumentId)
                .IsRequired();

            entity.Property(e => e.Content)
                .IsRequired();

            entity.Property(e => e.Embedding)
                .HasColumnType($"vector({VectorDimensions ?? _options.EmbeddingDimensions})");

            entity.Property(e => e.Metadata)
                .HasColumnType("jsonb");

            // Indexes for performance
            entity.HasIndex(e => e.DocumentId);
            entity.HasIndex(e => e.ChunkIndex);

            // Vector similarity index. HNSW (not ivfflat): ivfflat trains centroids at CREATE
            // INDEX time, so an index created on an empty table (EnsureCreated) silently loses
            // recall for data inserted afterwards. HNSW builds incrementally and has no such
            // training requirement (requires pgvector >= 0.5).
            entity.HasIndex(e => e.Embedding)
                .HasMethod("hnsw")
                .HasOperators("vector_cosine_ops");
        });
    }
}