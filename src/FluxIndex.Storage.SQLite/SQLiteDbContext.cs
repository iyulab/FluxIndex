using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Options;
using System.Text.Json;
using FluxIndex.Core.Application.Utilities;

namespace FluxIndex.Storage.SQLite;

/// <summary>
/// SQLite database context for FluxIndex
/// </summary>
public class SQLiteDbContext : DbContext
{
    private readonly SQLiteOptions _options;

    public SQLiteDbContext(DbContextOptions<SQLiteDbContext> options, IOptions<SQLiteOptions> sqliteOptions)
        : base(options)
    {
        _options = sqliteOptions.Value;
    }

    public DbSet<VectorEntity> Vectors { get; set; }

    /// <summary>The table every space of the store starts in: the vectors of the first recorded embedding identity.</summary>
    internal const string DefaultVectorTable = "vectors";

    /// <summary>
    /// The table <see cref="Vectors"/> maps to — one table per embedding space. Set right after the context is created and
    /// before it is first used; the model is cached per table name (<see cref="VectorTableModelCacheKeyFactory"/>).
    /// </summary>
    internal string VectorTableName { get; set; } = DefaultVectorTable;

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, VectorTableModelCacheKeyFactory>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Configure VectorEntity
        modelBuilder.Entity<VectorEntity>(entity =>
        {
            entity.ToTable(VectorTableName);

            entity.HasKey(e => e.Id);

            entity.Property(e => e.Id)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.DocumentId)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.Content)
                .IsRequired();

            // Store embedding as JSON in SQLite
            entity.Property(e => e.Embedding)
                .HasConversion(
                    new ValueConverter<float[]?, string?>(
                        v => v != null ? JsonSerializer.Serialize(v, (JsonSerializerOptions?)null) : null,
                        v => !string.IsNullOrEmpty(v) ? JsonSerializer.Deserialize<float[]>(v, (JsonSerializerOptions?)null) : null
                    ),
                    new ValueComparer<float[]?>(
                        (l, r) => (l == null && r == null) || (l != null && r != null && l.SequenceEqual(r)),
                        v => v == null ? 0 : v.Aggregate(0, (acc, x) => HashCode.Combine(acc, x.GetHashCode())),
                        v => v == null ? null : v.ToArray()
                    )
                );

            // Store metadata as JSON
            entity.Property(e => e.Metadata)
                .HasConversion(
                    new ValueConverter<Dictionary<string, object>, string>(
                        v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                        v => MetadataValues.Deserialize(v)
                    ),
                    new ValueComparer<Dictionary<string, object>>(
                        (l, r) => JsonSerializer.Serialize(l) == JsonSerializer.Serialize(r),
                        v => v == null ? 0 : JsonSerializer.Serialize(v).GetHashCode(),
                        v => new Dictionary<string, object>(v ?? new())
                    )
                );

            // Indexes for performance
            entity.HasIndex(e => e.DocumentId);
            entity.HasIndex(e => e.ChunkIndex);
        });
    }
}

/// <summary>
/// Keys the EF Core model cache on the vector table name as well as the context type.
/// </summary>
/// <remarks>
/// EF Core builds a context's model once per context type and reuses it for every later instance. The table
/// <see cref="SQLiteDbContext.Vectors"/> maps to differs per embedding space, so without this key the first space used in a
/// process would fix the table for all of them, and a context meant for another space would read and write the first one.
/// </remarks>
internal sealed class VectorTableModelCacheKeyFactory : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime)
        => context is SQLiteDbContext sqlite
            ? (context.GetType(), sqlite.VectorTableName, designTime)
            : (context.GetType(), designTime);
}
