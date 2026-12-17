namespace PdfX.Core.Filters;

/// <summary>
/// Exception thrown when a PDF stream filter is unknown or encounters malformed encoded data.
/// </summary>
public sealed class PdfFilterException : Exception
{
    public string FilterName { get; }

    public PdfFilterException(string filterName, string message) : base(message)
    {
        FilterName = filterName;
    }

    public PdfFilterException(string filterName, string message, Exception innerException)
        : base(message, innerException)
    {
        FilterName = filterName;
    }
}

/// <summary>
/// Result of running a PDF stream through its filter pipeline.
/// </summary>
public sealed class PdfFilterDecodeResult
{
    public byte[] Bytes { get; init; } = Array.Empty<byte>();

    /// <summary>
    /// Non-null when decoding stopped at a pass-through image codec
    /// (DCTDecode, JPXDecode, CCITTFaxDecode, JBIG2Decode).
    /// </summary>
    public string? HaltedAtFilter { get; init; }

    public bool IsFullyDecoded => HaltedAtFilter is null;
}
