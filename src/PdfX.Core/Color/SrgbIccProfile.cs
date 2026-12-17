using System.Buffers.Binary;
using System.Text;

namespace PdfX.Core.Color;

/// <summary>
/// Programmatically generates a deterministic, spec-compliant ICC v2.1 sRGB display profile
/// (IEC 61966-2-1, Bradford D50-adapted primaries, 256-entry sRGB EOTF transfer curve)
/// with zero external file dependencies and full AOT/trim compatibility.
/// </summary>
public static class SrgbIccProfile
{
    private static readonly byte[] CachedProfile = BuildProfile();

    /// <summary>
    /// Returns a fresh copy of the sRGB ICC v2.1 profile bytes.
    /// </summary>
    public static byte[] CreateBytes() => CachedProfile.ToArray();

    /// <summary>
    /// Returns a read-only view of the cached sRGB ICC v2.1 profile bytes.
    /// </summary>
    public static ReadOnlySpan<byte> AsSpan() => CachedProfile;

    /// <summary>
    /// Performs structural sanity validation on an ICC profile (header size, length match,
    /// <c>acsp</c> signature, color space component count, and tag table bounds).
    /// </summary>
    public static bool TryValidateHeader(ReadOnlySpan<byte> data, out int componentCount, out string? error)
    {
        componentCount = 0;
        error = null;

        if (data.Length < 132)
        {
            error = $"ICC profile is too short ({data.Length} bytes; minimum 132).";
            return false;
        }

        uint declaredSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0, 4));
        if (declaredSize != (uint)data.Length)
        {
            error = $"ICC profile declared size ({declaredSize}) does not match actual length ({data.Length}).";
            return false;
        }

        // Signature at bytes 36..39 must be "acsp"
        if (data[36] != (byte)'a' || data[37] != (byte)'c' || data[38] != (byte)'s' || data[39] != (byte)'p')
        {
            error = "ICC profile is missing required 'acsp' signature at offset 36.";
            return false;
        }

        // Major version (PDF/A-2 allows ICC up to v4.2, i.e. major 2 or 4)
        byte majorVersion = data[8];
        if (majorVersion != 2 && majorVersion != 4)
        {
            error = $"Unsupported ICC major version {majorVersion} (expected 2 or 4).";
            return false;
        }

        // Data color space at bytes 16..19
        string colorSpace = Encoding.ASCII.GetString(data.Slice(16, 4));
        componentCount = colorSpace switch
        {
            "GRAY" => 1,
            "RGB " => 3,
            "CMYK" => 4,
            _ => 0
        };

        if (componentCount == 0)
        {
            error = $"Unsupported ICC data color space '{colorSpace}'.";
            return false;
        }

        uint tagCount = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(128, 4));
        long tableEnd = 132L + tagCount * 12L;
        if (tagCount == 0 || tableEnd > data.Length)
        {
            error = $"Invalid ICC tag count ({tagCount}) for profile length {data.Length}.";
            return false;
        }

        for (uint i = 0; i < tagCount; i++)
        {
            int entryOff = 132 + (int)(i * 12);
            uint tagOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryOff + 4, 4));
            uint tagSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryOff + 8, 4));
            if ((long)tagOffset + tagSize > data.Length || tagOffset < tableEnd)
            {
                error = $"ICC tag #{i} has out-of-bounds offset/size ({tagOffset}+{tagSize} > {data.Length}).";
                return false;
            }
        }

        return true;
    }

    private static byte[] BuildProfile()
    {
        // Build tag payloads
        byte[] descData = BuildDescTag("sRGB IEC61966-2.1");
        byte[] cprtData = BuildTextTag("Public Domain (PdfX sRGB v2)");
        byte[] wtptData = BuildXyzTag(0.96420288, 1.00000000, 0.82490540); // D50 illuminant
        byte[] rXyzData = BuildXyzTag(0.43606567, 0.22248840, 0.01391602); // Bradford-adapted sRGB Red
        byte[] gXyzData = BuildXyzTag(0.38514709, 0.71687317, 0.09707642); // Bradford-adapted sRGB Green
        byte[] bXyzData = BuildXyzTag(0.14306641, 0.06060791, 0.71409607); // Bradford-adapted sRGB Blue
        byte[] trcData = BuildSrgbCurveTag(256);

        // 9 required tags for an ICC v2 RGB matrix/TRC display profile.
        // rTRC, gTRC, bTRC share the same curve payload offset per ICC.1.
        const int tagCount = 9;
        const int headerSize = 128;
        int tagTableSize = 4 + tagCount * 12; // 112 bytes -> data starts at 240 (4-byte aligned)
        int cursor = headerSize + tagTableSize;

        int descOff = cursor; cursor += Align4(descData.Length);
        int cprtOff = cursor; cursor += Align4(cprtData.Length);
        int wtptOff = cursor; cursor += Align4(wtptData.Length);
        int rXyzOff = cursor; cursor += Align4(rXyzData.Length);
        int gXyzOff = cursor; cursor += Align4(gXyzData.Length);
        int bXyzOff = cursor; cursor += Align4(bXyzData.Length);
        int trcOff = cursor; cursor += Align4(trcData.Length);

        int totalSize = cursor;
        byte[] profile = new byte[totalSize];
        Span<byte> buf = profile;

        // --- 128-byte ICC v2.1.0 Header ---
        BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(0, 4), (uint)totalSize); // Profile size
        // 4..7: Preferred CMM = 0
        buf[8] = 0x02; buf[9] = 0x10; buf[10] = 0x00; buf[11] = 0x00;            // Version 2.1.0.0
        WriteFourCC(buf, 12, "mntr");                                            // Display device class
        WriteFourCC(buf, 16, "RGB ");                                            // Data color space (3 components)
        WriteFourCC(buf, 20, "XYZ ");                                            // PCS
        // 24..35: Creation date/time (deterministic: 2026-01-01 00:00:00 UTC)
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(24, 2), 2026);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(26, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(28, 2), 1);
        // 30..35: hour, minute, second = 0
        WriteFourCC(buf, 36, "acsp");                                            // Required file signature
        // 40..63: platform, flags, manufacturer, model, attributes = 0
        // 64..67: rendering intent = 0 (Perceptual)
        // 68..79: PCS illuminant D50 (s15Fixed16Number)
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(68, 4), ToS15Fixed16(0.96420288));
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(72, 4), ToS15Fixed16(1.00000000));
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(76, 4), ToS15Fixed16(0.82490540));
        WriteFourCC(buf, 80, "PDFX");                                            // Profile creator
        // 84..127: Profile ID + reserved = 0

        // --- Tag Table ---
        BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(128, 4), tagCount);
        int t = 132;
        WriteTagEntry(buf, ref t, "desc", descOff, descData.Length);
        WriteTagEntry(buf, ref t, "cprt", cprtOff, cprtData.Length);
        WriteTagEntry(buf, ref t, "wtpt", wtptOff, wtptData.Length);
        WriteTagEntry(buf, ref t, "rXYZ", rXyzOff, rXyzData.Length);
        WriteTagEntry(buf, ref t, "gXYZ", gXyzOff, gXyzData.Length);
        WriteTagEntry(buf, ref t, "bXYZ", bXyzOff, bXyzData.Length);
        WriteTagEntry(buf, ref t, "rTRC", trcOff, trcData.Length);
        WriteTagEntry(buf, ref t, "gTRC", trcOff, trcData.Length);
        WriteTagEntry(buf, ref t, "bTRC", trcOff, trcData.Length);

        // --- Tag Payloads ---
        descData.CopyTo(profile, descOff);
        cprtData.CopyTo(profile, cprtOff);
        wtptData.CopyTo(profile, wtptOff);
        rXyzData.CopyTo(profile, rXyzOff);
        gXyzData.CopyTo(profile, gXyzOff);
        bXyzData.CopyTo(profile, bXyzOff);
        trcData.CopyTo(profile, trcOff);

        return profile;
    }

    private static byte[] BuildDescTag(string asciiDescription)
    {
        byte[] ascii = Encoding.ASCII.GetBytes(asciiDescription);
        int asciiCountWithNull = ascii.Length + 1;
        // 'desc' (4) + reserved (4) + asciiCount (4) + ascii+NUL + unicodeLang (4) + unicodeCount (4) + scriptCode (2) + scriptCount (1) + macDesc (67)
        byte[] tag = new byte[12 + asciiCountWithNull + 4 + 4 + 2 + 1 + 67];
        Span<byte> s = tag;
        WriteFourCC(s, 0, "desc");
        BinaryPrimitives.WriteUInt32BigEndian(s.Slice(8, 4), (uint)asciiCountWithNull);
        ascii.CopyTo(s.Slice(12));
        // Remaining bytes are zero (null terminator, empty Unicode, empty Macintosh ScriptCode)
        return tag;
    }

    private static byte[] BuildTextTag(string asciiText)
    {
        byte[] ascii = Encoding.ASCII.GetBytes(asciiText);
        byte[] tag = new byte[8 + ascii.Length + 1];
        Span<byte> s = tag;
        WriteFourCC(s, 0, "text");
        ascii.CopyTo(s.Slice(8));
        return tag;
    }

    private static byte[] BuildXyzTag(double x, double y, double z)
    {
        byte[] tag = new byte[20];
        Span<byte> s = tag;
        WriteFourCC(s, 0, "XYZ ");
        BinaryPrimitives.WriteInt32BigEndian(s.Slice(8, 4), ToS15Fixed16(x));
        BinaryPrimitives.WriteInt32BigEndian(s.Slice(12, 4), ToS15Fixed16(y));
        BinaryPrimitives.WriteInt32BigEndian(s.Slice(16, 4), ToS15Fixed16(z));
        return tag;
    }

    private static byte[] BuildSrgbCurveTag(int entryCount)
    {
        byte[] tag = new byte[12 + entryCount * 2];
        Span<byte> s = tag;
        WriteFourCC(s, 0, "curv");
        BinaryPrimitives.WriteUInt32BigEndian(s.Slice(8, 4), (uint)entryCount);

        for (int i = 0; i < entryCount; i++)
        {
            double v = (double)i / (entryCount - 1);
            double linear = v <= 0.04045
                ? v / 12.92
                : Math.Pow((v + 0.055) / 1.055, 2.4);
            ushort sample = (ushort)Math.Clamp((int)Math.Round(linear * 65535.0), 0, 65535);
            BinaryPrimitives.WriteUInt16BigEndian(s.Slice(12 + i * 2, 2), sample);
        }

        return tag;
    }

    private static void WriteTagEntry(Span<byte> buf, ref int offset, string sig, int dataOffset, int dataSize)
    {
        WriteFourCC(buf, offset, sig);
        BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(offset + 4, 4), (uint)dataOffset);
        BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(offset + 8, 4), (uint)dataSize);
        offset += 12;
    }

    private static void WriteFourCC(Span<byte> buf, int offset, string fourCC)
    {
        buf[offset] = (byte)fourCC[0];
        buf[offset + 1] = (byte)fourCC[1];
        buf[offset + 2] = (byte)fourCC[2];
        buf[offset + 3] = (byte)fourCC[3];
    }

    private static int ToS15Fixed16(double value) => (int)Math.Round(value * 65536.0);

    private static int Align4(int length) => (length + 3) & ~3;
}
