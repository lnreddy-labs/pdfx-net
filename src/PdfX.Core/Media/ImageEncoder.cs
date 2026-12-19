using System.Buffers.Binary;
using System.IO.Compression;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Media;

public sealed record EmbeddedImage(PdfIndirectRef XObjectRef, string ResourceName, int Width, int Height);

public static class ImageEncoder
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static EmbeddedImage EmbedJpeg(PdfDocument doc, ReadOnlySpan<byte> jpegBytes, string resourceName = "Im1")
    {
        ArgumentNullException.ThrowIfNull(doc);
        var (w, h, components) = ReadJpegHeader(jpegBytes);
        var dict = new PdfDictionary();
        dict.SetName("Type", "XObject");
        dict.SetName("Subtype", "Image");
        dict.SetInt("Width", w);
        dict.SetInt("Height", h);
        dict.SetName("ColorSpace", components == 1 ? "DeviceGray" : components == 4 ? "DeviceCMYK" : "DeviceRGB");
        dict.SetInt("BitsPerComponent", 8);
        dict.SetName("Filter", "DCTDecode");
        dict.SetInt("Length", jpegBytes.Length);

        var stm = new PdfStream(dict, jpegBytes.ToArray());
        var objRef = doc.AddObject(stm);
        return new EmbeddedImage(objRef, resourceName, w, h);
    }

    public static EmbeddedImage EmbedPng(PdfDocument doc, ReadOnlySpan<byte> pngBytes, string resourceName = "Im1")
    {
        ArgumentNullException.ThrowIfNull(doc);

        if (pngBytes.Length < 33 || !pngBytes[..8].SequenceEqual(PngSignature))
            throw new InvalidDataException("Not a valid PNG stream (missing PNG signature).");

        bool hasIhdr = false;
        int width = 0;
        int height = 0;
        byte bitDepth = 0;
        byte colorType = 0;
        byte[]? palette = null;

        using var idatBuffer = new MemoryStream();
        int pos = 8;

        while (pos + 12 <= pngBytes.Length)
        {
            uint chunkLen = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos, 4));
            uint chunkType = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos + 4, 4));
            pos += 8;

            if ((long)pos + chunkLen + 4 > pngBytes.Length)
                throw new InvalidDataException("Truncated PNG chunk.");

            ReadOnlySpan<byte> chunkData = pngBytes.Slice(pos, (int)chunkLen);
            pos += (int)chunkLen + 4; // skip payload + CRC32

            switch (chunkType)
            {
                case 0x49484452: // IHDR
                {
                    if (chunkLen < 13)
                        throw new InvalidDataException("Invalid PNG IHDR chunk length.");

                    uint rawW = BinaryPrimitives.ReadUInt32BigEndian(chunkData.Slice(0, 4));
                    uint rawH = BinaryPrimitives.ReadUInt32BigEndian(chunkData.Slice(4, 4));
                    if (rawW == 0 || rawH == 0 || rawW > int.MaxValue || rawH > int.MaxValue)
                        throw new InvalidDataException($"Invalid PNG dimensions: {rawW}x{rawH}.");

                    width = (int)rawW;
                    height = (int)rawH;
                    bitDepth = chunkData[8];
                    colorType = chunkData[9];
                    byte compressionMethod = chunkData[10];
                    byte filterMethod = chunkData[11];
                    byte interlaceMethod = chunkData[12];

                    if (compressionMethod != 0)
                        throw new NotSupportedException($"Unsupported PNG compression method: {compressionMethod}.");
                    if (filterMethod != 0)
                        throw new NotSupportedException($"Unsupported PNG filter method: {filterMethod}.");
                    if (interlaceMethod == 1)
                        throw new NotSupportedException("Interlaced (Adam7) PNG images are not supported.");
                    if (interlaceMethod != 0)
                        throw new InvalidDataException($"Invalid PNG interlace method: {interlaceMethod}.");

                    ValidatePngColorTypeAndBitDepth(colorType, bitDepth);
                    hasIhdr = true;
                    break;
                }
                case 0x504C5445: // PLTE
                {
                    if (chunkLen == 0 || chunkLen % 3 != 0 || chunkLen > 768)
                        throw new InvalidDataException($"Invalid PNG PLTE chunk length: {chunkLen}.");
                    palette = chunkData.ToArray();
                    break;
                }
                case 0x49444154: // IDAT
                {
                    idatBuffer.Write(chunkData);
                    break;
                }
                case 0x49454E44: // IEND
                {
                    pos = pngBytes.Length;
                    break;
                }
            }
        }

        if (!hasIhdr)
            throw new InvalidDataException("PNG stream is missing required IHDR chunk.");
        if (idatBuffer.Length == 0)
            throw new InvalidDataException("PNG stream is missing required IDAT chunk(s).");
        if (colorType == 3 && palette is null)
            throw new InvalidDataException("Indexed-color PNG (color type 3) is missing required PLTE chunk.");

        byte[] decompressed = DecompressZlib(idatBuffer);
        int channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => throw new NotSupportedException($"Unsupported PNG color type: {colorType}.")
        };

        byte[] unfiltered = UnfilterPngScanlines(decompressed, width, height, channels, bitDepth);

        var imgDict = new PdfDictionary();
        imgDict.SetName("Type", "XObject");
        imgDict.SetName("Subtype", "Image");
        imgDict.SetInt("Width", width);
        imgDict.SetInt("Height", height);
        imgDict.SetInt("BitsPerComponent", bitDepth);

        byte[] colorSamples;
        if (colorType is 4 or 6)
        {
            int colorChannels = colorType == 4 ? 1 : 3;
            (colorSamples, byte[] alphaSamples) = SplitAlphaChannel(unfiltered, width, height, colorChannels, bitDepth);

            var smaskDict = new PdfDictionary();
            smaskDict.SetName("Type", "XObject");
            smaskDict.SetName("Subtype", "Image");
            smaskDict.SetInt("Width", width);
            smaskDict.SetInt("Height", height);
            smaskDict.SetName("ColorSpace", "DeviceGray");
            smaskDict.SetInt("BitsPerComponent", bitDepth);

            var smaskStream = new PdfStream(smaskDict, Array.Empty<byte>());
            smaskStream.SetUncompressedBytes(alphaSamples, compress: true);
            var smaskRef = doc.AddObject(smaskStream);

            imgDict.SetName("ColorSpace", colorType == 4 ? "DeviceGray" : "DeviceRGB");
            imgDict["SMask"] = smaskRef;
        }
        else if (colorType == 3)
        {
            int maxIdx = (palette!.Length / 3) - 1;
            imgDict["ColorSpace"] = new PdfArray(
                new PdfName("Indexed"),
                new PdfName("DeviceRGB"),
                new PdfInt(maxIdx),
                new PdfString(palette, isHex: true));
            colorSamples = unfiltered;
        }
        else
        {
            imgDict.SetName("ColorSpace", colorType == 0 ? "DeviceGray" : "DeviceRGB");
            colorSamples = unfiltered;
        }

        var imgStream = new PdfStream(imgDict, Array.Empty<byte>());
        imgStream.SetUncompressedBytes(colorSamples, compress: true);
        var imgRef = doc.AddObject(imgStream);
        return new EmbeddedImage(imgRef, resourceName, width, height);
    }

    public static EmbeddedImage EmbedRawRgb(PdfDocument doc, int width, int height, ReadOnlySpan<byte> rgbBytes, string resourceName = "Im1")
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive.");
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height), "Height must be positive.");

        long expectedLen = (long)width * height * 3;
        if (rgbBytes.Length != expectedLen)
            throw new ArgumentException($"Expected {expectedLen} RGB bytes for {width}x{height} image, got {rgbBytes.Length}.", nameof(rgbBytes));

        var dict = new PdfDictionary();
        dict.SetName("Type", "XObject");
        dict.SetName("Subtype", "Image");
        dict.SetInt("Width", width);
        dict.SetInt("Height", height);
        dict.SetName("ColorSpace", "DeviceRGB");
        dict.SetInt("BitsPerComponent", 8);

        var stm = new PdfStream(dict, Array.Empty<byte>());
        stm.SetUncompressedBytes(rgbBytes.ToArray(), compress: true);
        var objRef = doc.AddObject(stm);
        return new EmbeddedImage(objRef, resourceName, width, height);
    }

    private static void ValidatePngColorTypeAndBitDepth(byte colorType, byte bitDepth)
    {
        bool valid = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            4 => bitDepth is 8 or 16,
            6 => bitDepth is 8 or 16,
            _ => false
        };

        if (!valid)
            throw new NotSupportedException($"Unsupported PNG color type ({colorType}) / bit depth ({bitDepth}) combination.");
    }

    private static byte[] DecompressZlib(MemoryStream compressed)
    {
        compressed.Position = 0;
        try
        {
            using var zlib = new ZLibStream(compressed, CompressionMode.Decompress, leaveOpen: true);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new InvalidDataException($"Failed to decompress PNG IDAT stream: {ex.Message}", ex);
        }
    }

    private static byte[] UnfilterPngScanlines(byte[] data, int width, int height, int channels, int bitDepth)
    {
        long bitsPerRow = (long)width * channels * bitDepth;
        int rowBytes = checked((int)((bitsPerRow + 7) / 8));
        int stride = checked(rowBytes + 1);
        long expectedInput = (long)height * stride;
        if (data.Length < expectedInput)
            throw new InvalidDataException($"Decompressed PNG IDAT length ({data.Length}) is smaller than expected ({expectedInput}).");

        int bpp = Math.Max(1, (channels * bitDepth + 7) / 8);
        byte[] output = new byte[checked((long)height * rowBytes)];

        for (int r = 0; r < height; r++)
        {
            int srcRow = r * stride;
            int dstRow = r * rowBytes;
            int prevRow = (r - 1) * rowBytes;
            byte filterType = data[srcRow];

            switch (filterType)
            {
                case 0: // None
                    Buffer.BlockCopy(data, srcRow + 1, output, dstRow, rowBytes);
                    break;

                case 1: // Sub
                    for (int c = 0; c < rowBytes; c++)
                    {
                        byte raw = data[srcRow + 1 + c];
                        byte left = c >= bpp ? output[dstRow + c - bpp] : (byte)0;
                        output[dstRow + c] = (byte)(raw + left);
                    }
                    break;

                case 2: // Up
                    for (int c = 0; c < rowBytes; c++)
                    {
                        byte raw = data[srcRow + 1 + c];
                        byte up = r > 0 ? output[prevRow + c] : (byte)0;
                        output[dstRow + c] = (byte)(raw + up);
                    }
                    break;

                case 3: // Average
                    for (int c = 0; c < rowBytes; c++)
                    {
                        byte raw = data[srcRow + 1 + c];
                        byte left = c >= bpp ? output[dstRow + c - bpp] : (byte)0;
                        byte up = r > 0 ? output[prevRow + c] : (byte)0;
                        output[dstRow + c] = (byte)(raw + ((left + up) >> 1));
                    }
                    break;

                case 4: // Paeth
                    for (int c = 0; c < rowBytes; c++)
                    {
                        byte raw = data[srcRow + 1 + c];
                        byte left = c >= bpp ? output[dstRow + c - bpp] : (byte)0;
                        byte up = r > 0 ? output[prevRow + c] : (byte)0;
                        byte upLeft = (r > 0 && c >= bpp) ? output[prevRow + c - bpp] : (byte)0;
                        output[dstRow + c] = (byte)(raw + PaethPredictor(left, up, upLeft));
                    }
                    break;

                default:
                    throw new InvalidDataException($"Invalid PNG scanline filter type: {filterType}.");
            }
        }

        return output;
    }

    private static byte PaethPredictor(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static (byte[] ColorSamples, byte[] AlphaSamples) SplitAlphaChannel(
        byte[] interleaved,
        int width,
        int height,
        int colorChannels,
        int bitDepth)
    {
        int bytesPerSample = bitDepth / 8;
        int colorPixelBytes = colorChannels * bytesPerSample;
        int totalPixelBytes = (colorChannels + 1) * bytesPerSample;
        long totalPixels = (long)width * height;

        byte[] colorOut = new byte[checked(totalPixels * colorPixelBytes)];
        byte[] alphaOut = new byte[checked(totalPixels * bytesPerSample)];

        int srcPos = 0;
        int colorPos = 0;
        int alphaPos = 0;

        for (long i = 0; i < totalPixels; i++)
        {
            Buffer.BlockCopy(interleaved, srcPos, colorOut, colorPos, colorPixelBytes);
            Buffer.BlockCopy(interleaved, srcPos + colorPixelBytes, alphaOut, alphaPos, bytesPerSample);
            srcPos += totalPixelBytes;
            colorPos += colorPixelBytes;
            alphaPos += bytesPerSample;
        }

        return (colorOut, alphaOut);
    }

    private static (int Width, int Height, int Components) ReadJpegHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            throw new InvalidDataException("Not a valid JPEG SOI stream.");

        int pos = 2;
        while (pos + 4 < data.Length)
        {
            if (data[pos] != 0xFF) { pos++; continue; }
            byte marker = data[pos + 1];
            pos += 2;
            if (marker == 0xD9 || marker == 0xDA) break;
            if (pos + 2 > data.Length) break;

            int segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (marker is 0xC0 or 0xC1 or 0xC2 && pos + 7 < data.Length)
            {
                int height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 3, 2));
                int width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 5, 2));
                int comps = data[pos + 7];
                return (width, height, comps);
            }
            pos += segLen;
        }
        return (100, 100, 3);
    }
}
