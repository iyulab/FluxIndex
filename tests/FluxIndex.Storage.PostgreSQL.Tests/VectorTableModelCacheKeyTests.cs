using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>
/// Each embedding space is its own table with its own <c>vector(N)</c> column, so the EF model is cached per table and
/// dimension: a context opened for one space must not get the model built for another in the same process.
/// </summary>
public sealed class VectorTableModelCacheKeyTests
{
    [Fact]
    public void ContextsForTablesOfDifferentDimensionsInOneProcess_EachMapTheirOwnTableAndColumn()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSQLVectorStore("Host=localhost;Database=model_only", 4, autoMigrate: false);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<FluxIndexDbContext>>();

        using (var first = factory.CreateDbContext())
            Describe(first).Should().Be(("vectors", "vector(4)"));

        using (var second = factory.CreateDbContext())
        {
            second.VectorTableName = "vectors_space2_8";
            second.VectorDimensions = 8;
            Describe(second).Should().Be(("vectors_space2_8", "vector(8)"), "the model is cached per table and dimension");
        }

        using (var third = factory.CreateDbContext())
        {
            third.VectorTableName = "vectors_space3_4";
            Describe(third).Should().Be(("vectors_space3_4", "vector(4)"), "same dimension, other table");
        }

        using var fourth = factory.CreateDbContext();
        Describe(fourth).Should().Be(("vectors", "vector(4)"));
    }

    private static (string? Table, string? Column) Describe(FluxIndexDbContext context)
    {
        var entity = context.Model.FindEntityType(typeof(VectorEntity))!;
        return (entity.GetTableName(), entity.FindProperty(nameof(VectorEntity.Embedding))!.GetColumnType());
    }
}
