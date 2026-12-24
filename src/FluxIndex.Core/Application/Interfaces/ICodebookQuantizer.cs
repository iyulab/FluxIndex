namespace FluxIndex.Core.Application.Interfaces;

/// <summary>
/// A quantizer whose codes mean something only together with what it learned in training. A store keeps the codebook beside
/// the copies made with it, so an app can restart without training again.
/// </summary>
public interface ICodebookQuantizer : IVectorQuantizer
{
    /// <summary>The learned codebook, or null before training.</summary>
    QuantizerCodebook? ExportCodebook();

    /// <summary>
    /// Takes a codebook another instance exported. Returns false, and changes nothing, when it does not fit the configured
    /// options (another dimension, number of subvectors or codebook size): the quantizer then needs training.
    /// </summary>
    bool TryLoadCodebook(byte[] data);
}

/// <summary>What a quantizer learned, as bytes to keep.</summary>
/// <param name="Id">Names the codebook by its content; the vectors made with it carry the same id (<see cref="QuantizationMetadata.CodebookId"/>).</param>
/// <param name="Data">The codebook itself, for <see cref="ICodebookQuantizer.TryLoadCodebook"/>.</param>
public sealed record QuantizerCodebook(string Id, byte[] Data);
