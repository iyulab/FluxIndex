namespace FluxIndex.SDK;

/// <summary>
/// Settings for <see cref="Indexer.SwitchEmbeddingAsync"/>.
/// </summary>
public sealed class EmbeddingSwitchOptions
{
    /// <summary>Chunks read from the active space and embedded with the next model per batch (default 64).</summary>
    public int BatchSize { get; set; } = 64;

    /// <summary>
    /// How many build passes a call runs before giving up with
    /// <see cref="FluxIndex.Core.Domain.Exceptions.EmbeddingSwitchIncompleteException"/> (default 5). A pass embeds every chunk
    /// the new space lacks and then tries to make it active; it needs another pass only when chunks were written to the
    /// active space after it finished building.
    /// </summary>
    public int MaxPasses { get; set; } = 5;
}

/// <summary>What <see cref="Indexer.SwitchEmbeddingAsync"/> did.</summary>
public enum EmbeddingSwitchOutcome
{
    /// <summary>The store's active embedding space was already the next model's; nothing was embedded or changed.</summary>
    AlreadyCurrent,

    /// <summary>The next model's space was built (or finished) and is now the active one.</summary>
    Switched,
}

/// <summary>
/// The outcome of an embedding switch. A switch that cannot finish throws instead; this only describes one that did.
/// </summary>
public sealed class EmbeddingSwitchResult
{
    /// <summary>Whether the space was already current or has been switched.</summary>
    public required EmbeddingSwitchOutcome Outcome { get; init; }

    /// <summary>Chunks this call embedded with the next model.</summary>
    public int Embedded { get; init; }

    /// <summary>
    /// Chunks of the new active space this call did not have to embed: an earlier, interrupted call had already written them.
    /// </summary>
    public int Skipped { get; init; }
}
