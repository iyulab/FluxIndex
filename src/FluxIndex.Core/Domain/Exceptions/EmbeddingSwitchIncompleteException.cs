using FluxIndex.Core.Domain.ValueObjects;

namespace FluxIndex.Core.Domain.Exceptions;

/// <summary>
/// Thrown when an embedding switch built the new embedding space but could not make it active within the bounded number
/// of passes, because chunks kept being written to the active space while it was being built. Nothing is lost: the
/// active space is unchanged and still answers, and the chunks already embedded stay in the new space, so calling the
/// switch again continues from there.
/// </summary>
public class EmbeddingSwitchIncompleteException : InvalidOperationException
{
    /// <summary>The identity of the space being switched to.</summary>
    public EmbeddingIdentity Target { get; }

    /// <summary>How many build passes ran before giving up.</summary>
    public int Passes { get; }

    /// <summary>Creates the exception for a switch to <paramref name="target"/> that stopped after <paramref name="passes"/> passes.</summary>
    public EmbeddingSwitchIncompleteException(EmbeddingIdentity target, int passes)
        : base($"Switching to embedding space {target} did not converge after {passes} pass(es): chunks kept arriving in the " +
               "active space while the new space was built. The active space is unchanged; call the switch again to continue.")
    {
        Target = target;
        Passes = passes;
    }
}
