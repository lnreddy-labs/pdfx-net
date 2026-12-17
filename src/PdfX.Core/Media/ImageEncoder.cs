using System.Buffers.Binary;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Media;

public sealed record EmbeddedImage(PdfIndirectRef XObjectRef, string ResourceName, int Width, int Height);

public static class ImageEncoder
{
    public static EmbeddedImage EmbedJpeg(PdfDocument doc, ReadOnlySpan<byte> jpegBytes, string resourceName = "Im1")
    {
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
