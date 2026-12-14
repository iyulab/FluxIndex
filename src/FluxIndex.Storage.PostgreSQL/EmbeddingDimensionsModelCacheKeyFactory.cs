using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>
/// A context whose model depends on the configured embedding dimension (the <c>vector(N)</c> column type).
/// </summary>
internal interface IEmbeddingDimensionsModel
{
    int EmbeddingDimensions { get; }
}

/// <summary>
/// A context whose model maps its vectors to a table chosen at run time (one table per embedding space).
/// </summary>
internal interface IVectorTableModel
{
    string VectorTableName { get; }
}

/// <summary>
/// Keys the EF Core model cache on the embedding dimension and the vector table as well as the context type.
/// </summary>
/// <remarks>
/// EF Core builds a context's model once per context type and reuses it for every later instance. The vector column type
/// comes from <c>EmbeddingDimensions</c>, so without this key the first store configured in a process fixed the
/// dimension for all of them: a second store with a different dimension created its table as <c>vector(first)</c> and
/// every write to it failed with a dimension mismatch. The table is part of the key for the same reason: each embedding
/// space is its own table, and a context opened for one must not get the model built for another.
/// </remarks>
internal sealed class EmbeddingDimensionsModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime)
        => (context.GetType(),
            (context as IEmbeddingDimensionsModel)?.EmbeddingDimensions,
            (context as IVectorTableModel)?.VectorTableName,
            designTime);
}
