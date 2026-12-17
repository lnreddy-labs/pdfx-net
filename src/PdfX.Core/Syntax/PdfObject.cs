using System.IO.Compression;
using System.Text;

namespace PdfX.Core.Syntax;

public abstract class PdfObject
{
    public abstract PdfObject DeepClone();
}

public sealed class PdfNull : PdfObject
{
    public static readonly PdfNull Instance = new();
    private PdfNull() { }
    public override PdfObject DeepClone() => Instance;
}

public sealed class PdfBool : PdfObject
{
    public static readonly PdfBool True = new(true);
    public static readonly PdfBool False = new(false);
    public bool Value { get; }
    private PdfBool(bool value) => Value = value;
    public static PdfBool From(bool v) => v ? True : False;
    public override PdfObject DeepClone() => this;
}

public sealed class PdfInt : PdfObject
{
    public long Value { get; set; }
    public PdfInt(long value) => Value = value;
    public override PdfObject DeepClone() => new PdfInt(Value);
}

public sealed class PdfReal : PdfObject
{
    public double Value { get; set; }
    public PdfReal(double value) => Value = value;
    public override PdfObject DeepClone() => new PdfReal(Value);
}

public sealed class PdfName : PdfObject, IEquatable<PdfName>
{
    public string Value { get; }
    public PdfName(string value) => Value = value.StartsWith('/') ? value[1..] : value;
    public override PdfObject DeepClone() => new PdfName(Value);
    public bool Equals(PdfName? other) => other is not null && string.Equals(Value, other.Value, StringComparison.Ordinal);
    public override bool Equals(object? obj) => obj is PdfName n && Equals(n);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
    public override string ToString() => "/" + Value;
}

public sealed class PdfString : PdfObject
{
    public byte[] Bytes { get; set; }
    public bool IsHex { get; set; }

    public PdfString(byte[] bytes, bool isHex = false)
    {
        Bytes = bytes;
        IsHex = isHex;
    }

    public PdfString(string text, bool isHex = false)
    {
        Bytes = Encoding.Latin1.GetBytes(text);
        IsHex = isHex;
    }

    public string DecodeText()
    {
        if (Bytes.Length >= 2 && Bytes[0] == 0xFE && Bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(Bytes, 2, Bytes.Length - 2);
        if (Bytes.Length >= 3 && Bytes[0] == 0xEF && Bytes[1] == 0xBB && Bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(Bytes, 3, Bytes.Length - 3);
        return Encoding.Latin1.GetString(Bytes);
    }

    public override PdfObject DeepClone() => new PdfString(Bytes.ToArray(), IsHex);
}

public sealed class PdfIndirectRef : PdfObject, IEquatable<PdfIndirectRef>
{
    public int ObjectNumber { get; set; }
    public int Generation { get; set; }

    public PdfIndirectRef(int objectNumber, int generation = 0)
    {
        ObjectNumber = objectNumber;
        Generation = generation;
    }

    public override PdfObject DeepClone() => new PdfIndirectRef(ObjectNumber, Generation);
    public bool Equals(PdfIndirectRef? other) => other is not null && ObjectNumber == other.ObjectNumber && Generation == other.Generation;
    public override bool Equals(object? obj) => obj is PdfIndirectRef r && Equals(r);
    public override int GetHashCode() => HashCode.Combine(ObjectNumber, Generation);
    public override string ToString() => $"{ObjectNumber} {Generation} R";
}

public sealed class PdfArray : PdfObject
{
    public List<PdfObject> Items { get; } = [];

    public PdfArray() { }
    public PdfArray(params PdfObject[] items) => Items.AddRange(items);

    public int Count => Items.Count;
    public PdfObject this[int index]
    {
        get => Items[index];
        set => Items[index] = value;
    }

    public void Add(PdfObject item) => Items.Add(item);

    public double[] ToDoubleArray()
    {
        var result = new double[Items.Count];
        for (int i = 0; i < Items.Count; i++)
        {
            result[i] = Items[i] switch
            {
                PdfInt pi => pi.Value,
                PdfReal pr => pr.Value,
                _ => 0.0
            };
        }
        return result;
    }

    public override PdfObject DeepClone()
    {
        var clone = new PdfArray();
        foreach (var item in Items) clone.Add(item.DeepClone());
        return clone;
    }
}

public sealed class PdfDictionary : PdfObject
{
    private readonly Dictionary<string, PdfObject> _entries = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, PdfObject> Entries => _entries;
    public int Count => _entries.Count;

    public PdfObject? this[string key]
    {
        get => _entries.TryGetValue(NormalizeKey(key), out var val) ? val : null;
        set
        {
            var k = NormalizeKey(key);
            if (value is null) _entries.Remove(k);
            else _entries[k] = value;
        }
    }

    public bool ContainsKey(string key) => _entries.ContainsKey(NormalizeKey(key));
    public bool Remove(string key) => _entries.Remove(NormalizeKey(key));

    public string? GetName(string key) => this[key] is PdfName n ? n.Value : null;
    public long? GetInt(string key) => this[key] is PdfInt i ? i.Value : null;
    public double? GetNumber(string key) => this[key] switch
    {
        PdfInt i => i.Value,
        PdfReal r => r.Value,
        _ => null
    };
    public string? GetString(string key) => this[key] is PdfString s ? s.DecodeText() : null;
    public PdfArray? GetArray(string key) => this[key] as PdfArray;
    public PdfDictionary? GetDictionary(string key) => this[key] as PdfDictionary;
    public PdfIndirectRef? GetRef(string key) => this[key] as PdfIndirectRef;

    public void SetName(string key, string name) => this[key] = new PdfName(name);
    public void SetInt(string key, long val) => this[key] = new PdfInt(val);
    public void SetReal(string key, double val) => this[key] = new PdfReal(val);
    public void SetString(string key, string val) => this[key] = new PdfString(val);

    private static string NormalizeKey(string key) => key.StartsWith('/') ? key[1..] : key;

    public override PdfObject DeepClone()
    {
        var clone = new PdfDictionary();
        foreach (var kv in _entries)
            clone._entries[kv.Key] = kv.Value.DeepClone();
        return clone;
    }
}

public sealed class PdfStream : PdfObject
{
    public PdfDictionary Dictionary { get; }
    public byte[] RawBytes { get; set; }

    public PdfStream(PdfDictionary dictionary, byte[] rawBytes)
    {
        Dictionary = dictionary;
        RawBytes = rawBytes;
    }

    public byte[] GetDecodedBytes()
    {
        var filterObj = Dictionary["Filter"];
        if (filterObj is null) return RawBytes;

        var filters = new List<string>();
        if (filterObj is PdfName single) filters.Add(single.Value);
        else if (filterObj is PdfArray arr)
        {
            foreach (var item in arr.Items)
                if (item is PdfName n) filters.Add(n.Value);
        }

        byte[] current = RawBytes;
        for (int i = 0; i < filters.Count; i++)
        {
            if (filters[i] == "FlateDecode" || filters[i] == "Fl")
            {
                current = DecompressFlate(current);
                var decodeParms = GetDecodeParms(i);
                if (decodeParms is not null)
                    current = ApplyPredictor(current, decodeParms);
            }
            else if (filters[i] == "ASCIIHexDecode")
            {
                current = PdfLexer.DecodeHexString(current);
            }
        }
        return current;
    }

    public void SetUncompressedBytes(byte[] plainBytes, bool compress = true)
    {
        if (compress && plainBytes.Length > 64)
        {
            using var ms = new MemoryStream();
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(plainBytes, 0, plainBytes.Length);
            RawBytes = ms.ToArray();
            Dictionary.SetName("Filter", "FlateDecode");
            Dictionary.Remove("DecodeParms");
        }
        else
        {
            RawBytes = plainBytes;
            Dictionary.Remove("Filter");
            Dictionary.Remove("DecodeParms");
        }
        Dictionary.SetInt("Length", RawBytes.Length);
    }

    private PdfDictionary? GetDecodeParms(int index)
    {
        var parms = Dictionary["DecodeParms"];
        if (parms is PdfDictionary d) return d;
        if (parms is PdfArray a && index < a.Count && a[index] is PdfDictionary ad) return ad;
        return null;
    }

    private static byte[] DecompressFlate(byte[] data)
    {
        try
        {
            using var input = new MemoryStream(data);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch
        {
            using var input = new MemoryStream(data);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            deflate.CopyTo(output);
            return output.ToArray();
        }
    }

    private static byte[] ApplyPredictor(byte[] data, PdfDictionary parms)
    {
        int predictor = (int)(parms.GetInt("Predictor") ?? 1);
        if (predictor < 10) return data;

        int columns = (int)(parms.GetInt("Columns") ?? 1);
        int colors = (int)(parms.GetInt("Colors") ?? 1);
        int bpc = (int)(parms.GetInt("BitsPerComponent") ?? 8);
        int bytesPerPixel = Math.Max(1, (colors * bpc + 7) / 8);
        int rowBytes = (columns * colors * bpc + 7) / 8;
        int stride = rowBytes + 1;

        if (stride <= 1 || data.Length < stride) return data;

        int rows = data.Length / stride;
        var output = new byte[rows * rowBytes];
        var prevRow = new byte[rowBytes];

        for (int r = 0; r < rows; r++)
        {
            int srcOffset = r * stride;
            int dstOffset = r * rowBytes;
            byte filterType = data[srcOffset];

            for (int c = 0; c < rowBytes; c++)
            {
                byte raw = data[srcOffset + 1 + c];
                byte left = c >= bytesPerPixel ? output[dstOffset + c - bytesPerPixel] : (byte)0;
                byte up = prevRow[c];
                byte upLeft = c >= bytesPerPixel ? prevRow[c - bytesPerPixel] : (byte)0;

                byte decoded = filterType switch
                {
                    0 => raw,
                    1 => (byte)(raw + left),
                    2 => (byte)(raw + up),
                    3 => (byte)(raw + ((left + up) >> 1)),
                    4 => (byte)(raw + Paeth(left, up, upLeft)),
                    _ => raw
                };
                output[dstOffset + c] = decoded;
            }
            Buffer.BlockCopy(output, dstOffset, prevRow, 0, rowBytes);
        }
        return output;
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    public override PdfObject DeepClone() => new PdfStream((PdfDictionary)Dictionary.DeepClone(), RawBytes.ToArray());
}
