namespace FluxIndex.Core.Domain.Exceptions;

/// <summary>
/// Thrown when the keyword index cannot be used as the database stands and trying again will not change that: its
/// relations are missing while this process may not create them, or the connecting role lacks a privilege the operation
/// needs. The message names what is missing.
/// </summary>
/// <remarks>
/// Indexing reports it even when the chunks are stored in the vector store. Any other keyword failure is logged there
/// and the vector leg carries on, but this one would leave every document without its keyword leg, silently, for as long
/// as the deployment stays as it is.
/// </remarks>
public class KeywordIndexUnavailableException : InvalidOperationException
{
    /// <summary>Creates the exception with a message naming what is missing.</summary>
    public KeywordIndexUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the database failure behind it.</summary>
    public KeywordIndexUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
