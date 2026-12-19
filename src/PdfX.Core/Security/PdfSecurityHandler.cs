using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Security;

public enum PdfEncryptionAlgorithm
{
    Rc4_128,
    Aes128,
    Aes256
}

public sealed class PdfPermissions
{
    public int RawFlags { get; init; } = -1;
    public bool CanPrint { get; init; } = true;
    public bool CanModify { get; init; } = true;
    public bool CanCopy { get; init; } = true;
    public bool CanAnnotate { get; init; } = true;
    public bool CanFillForms { get; init; } = true;
    public bool CanExtractAccessibility { get; init; } = true;
    public bool CanAssemble { get; init; } = true;
    public bool CanPrintHighRes { get; init; } = true;

    public static PdfPermissions FromFlags(int p) => new()
    {
        RawFlags = p,
        CanPrint = (p & (1 << 2)) != 0,
        CanModify = (p & (1 << 3)) != 0,
        CanCopy = (p & (1 << 4)) != 0,
        CanAnnotate = (p & (1 << 5)) != 0,
        CanFillForms = (p & (1 << 8)) != 0,
        CanExtractAccessibility = (p & (1 << 9)) != 0,
        CanAssemble = (p & (1 << 10)) != 0,
        CanPrintHighRes = (p & (1 << 11)) != 0
    };
}

public sealed class PdfSecurityInfo
{
    public bool IsEncrypted { get; init; }
    public string Filter { get; init; } = "None";
    public int Version { get; init; }
    public int Revision { get; init; }
    public int KeyLengthBits { get; init; }
    public string CipherName { get; init; } = "Unencrypted";
    public bool EncryptMetadata { get; init; } = true;
    public PdfPermissions Permissions { get; init; } = new();
}

/// <summary>
/// Pure .NET PDF Standard Security Handler: inspects /Encrypt dictionaries, decodes permissions,
/// and supports RC4-40/128 (R=2,3), AES-128 (R=4), and AES-256 (R=5,6) stream/string decryption.
/// </summary>
public static class PdfSecurityHandler
{
    private static readonly byte[] StandardPadding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41,
        0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80,
        0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A
    ];

    public static PdfSecurityInfo InspectSecurity(PdfDocument doc)
    {
        var enc = doc.Resolve(doc.Trailer["Encrypt"]) as PdfDictionary;
        if (enc is null)
            return new PdfSecurityInfo();

        int v = (int)(enc.GetInt("V") ?? 0);
        int r = (int)(enc.GetInt("R") ?? 0);
        int lenBits = (int)(enc.GetInt("Length") ?? (v == 1 ? 40 : v == 5 ? 256 : 128));
        int p = (int)(enc.GetInt("P") ?? -1);
        bool encMeta = enc["EncryptMetadata"] is not PdfBool b || b.Value;

        string cipher = ResolveCipherName(enc, v, r, lenBits);
        return new PdfSecurityInfo
        {
            IsEncrypted = true,
            Filter = enc.GetName("Filter") ?? "Standard",
            Version = v,
            Revision = r,
            KeyLengthBits = lenBits,
            CipherName = cipher,
            EncryptMetadata = encMeta,
            Permissions = PdfPermissions.FromFlags(p)
        };
    }

    public static bool TryUnlock(PdfDocument doc, string password = "")
    {
        var enc = doc.Resolve(doc.Trailer["Encrypt"]) as PdfDictionary;
        if (enc is null) return true;

        var info = InspectSecurity(doc);
        byte[]? fileKey = DeriveFileEncryptionKey(doc, enc, info, password);
        if (fileKey is null) return false;

        int encObjNum = doc.Trailer["Encrypt"] is PdfIndirectRef er ? er.ObjectNumber : -1;
        int metaObjNum = doc.Catalog?["Metadata"] is PdfIndirectRef mr ? mr.ObjectNumber : -1;
        bool useAes = info.CipherName.StartsWith("AES", StringComparison.Ordinal);

        foreach (var (objNum, obj) in doc.Objects)
        {
            if (objNum == encObjNum) continue;
            if (!info.EncryptMetadata && IsUnencryptedMetadataObject(objNum, obj, metaObjNum)) continue;
            DecryptObjectGraph(obj, objNum, 0, fileKey, info.Revision, useAes, info.EncryptMetadata);
        }

        doc.Trailer.Remove("Encrypt");
        return true;
    }

    /// <summary>
    /// Encrypts document strings and streams using Standard RC4-128 (V=2, R=3) or AES-128 (V=4, R=4).
    /// Useful for securing output PDFs and round-trip security verification.
    /// </summary>
    public static void EncryptDocument(PdfDocument doc, string userPassword, string ownerPassword, bool useAes128 = true, int permissions = -4)
    {
        EncryptDocument(
            doc,
            userPassword,
            ownerPassword,
            useAes128 ? PdfEncryptionAlgorithm.Aes128 : PdfEncryptionAlgorithm.Rc4_128,
            permissions,
            encryptMetadata: true);
    }

    /// <summary>
    /// Encrypts document strings and streams using the specified Standard security handler algorithm:
    /// RC4-128 (V=2, R=3), AES-128 (V=4, R=4), or AES-256 (ISO 32000-2 V=5, R=6).
    /// </summary>
    public static void EncryptDocument(
        PdfDocument doc,
        string userPassword,
        string ownerPassword,
        PdfEncryptionAlgorithm algorithm,
        int permissions = -4,
        bool encryptMetadata = true)
    {
        ArgumentNullException.ThrowIfNull(doc);

        if (algorithm == PdfEncryptionAlgorithm.Aes256)
        {
            EncryptDocumentAes256(doc, userPassword, ownerPassword, permissions, encryptMetadata);
            return;
        }

        bool useAes128 = algorithm == PdfEncryptionAlgorithm.Aes128;
        int revision = useAes128 ? 4 : 3;

        byte[] docId = SHA256.HashData(Encoding.UTF8.GetBytes($"{doc.GetMetadata().Title ?? "PdfX"}|{doc.PageCount}|PdfX07"))[..16];
        doc.Trailer["ID"] = new PdfArray(new PdfString(docId, isHex: true), new PdfString(docId, isHex: true));

        byte[] ownerPad = PadPassword(string.IsNullOrEmpty(ownerPassword) ? userPassword : ownerPassword);
        byte[] ownerHash = MD5.HashData(ownerPad);
        for (int i = 0; i < 50; i++) ownerHash = MD5.HashData(ownerHash);
        byte[] oValue = Rc4(ownerHash, PadPassword(userPassword));
        for (int i = 1; i <= 19; i++)
        {
            byte[] iterKey = XorBytes(ownerHash, (byte)i);
            oValue = Rc4(iterKey, oValue);
        }

        byte[] fileKey = DeriveLegacyKey(userPassword, oValue, permissions, docId, 16, revision: revision, encryptMetadata: encryptMetadata);

        // Compute /U (Algorithm 5)
        byte[] uInput = new byte[StandardPadding.Length + docId.Length];
        StandardPadding.CopyTo(uInput, 0);
        docId.CopyTo(uInput, StandardPadding.Length);
        byte[] uHash = MD5.HashData(uInput);
        byte[] uEncrypted = Rc4(fileKey, uHash);
        for (int i = 1; i <= 19; i++)
            uEncrypted = Rc4(XorBytes(fileKey, (byte)i), uEncrypted);
        byte[] uValue = new byte[32];
        uEncrypted.CopyTo(uValue, 0);

        var encDict = new PdfDictionary();
        encDict.SetName("Filter", "Standard");
        encDict.SetInt("V", useAes128 ? 4 : 2);
        encDict.SetInt("R", revision);
        encDict.SetInt("Length", 128);
        encDict.SetInt("P", permissions);
        if (useAes128 && !encryptMetadata)
            encDict["EncryptMetadata"] = PdfBool.False;
        encDict["O"] = new PdfString(oValue, isHex: true);
        encDict["U"] = new PdfString(uValue, isHex: true);

        if (useAes128)
        {
            var stdCf = new PdfDictionary();
            stdCf.SetName("CFM", "AESV2");
            stdCf.SetName("AuthEvent", "DocOpen");
            stdCf.SetInt("Length", 16);
            var cf = new PdfDictionary();
            cf["StdCF"] = stdCf;
            encDict["CF"] = cf;
            encDict.SetName("StmF", "StdCF");
            encDict.SetName("StrF", "StdCF");
        }

        var encRef = doc.AddObject(encDict);
        doc.Trailer["Encrypt"] = encRef;

        int metaObjNum = doc.Catalog?["Metadata"] is PdfIndirectRef mr ? mr.ObjectNumber : -1;
        foreach (var (objNum, obj) in doc.Objects)
        {
            if (objNum == encRef.ObjectNumber) continue;
            if (!encryptMetadata && IsUnencryptedMetadataObject(objNum, obj, metaObjNum)) continue;
            EncryptObjectGraph(obj, objNum, 0, fileKey, revision, useAes128, encryptMetadata);
        }
    }

    /// <summary>
    /// Encrypts document strings and streams using ISO 32000-2 Standard AES-256 Revision 6 (V=5, R=6).
    /// </summary>
    public static void EncryptDocumentAes256(
        PdfDocument doc,
        string userPassword,
        string ownerPassword,
        int permissions = -4,
        bool encryptMetadata = true)
    {
        ArgumentNullException.ThrowIfNull(doc);

        string effectiveUserPwd = userPassword ?? "";
        string effectiveOwnerPwd = string.IsNullOrEmpty(ownerPassword) ? effectiveUserPwd : ownerPassword;

        byte[] uPwdBytes = TruncateUtf8Password(effectiveUserPwd);
        byte[] oPwdBytes = TruncateUtf8Password(effectiveOwnerPwd);

        byte[] fileKey = new byte[32];
        byte[] uValSalt = new byte[8];
        byte[] uKeySalt = new byte[8];
        byte[] oValSalt = new byte[8];
        byte[] oKeySalt = new byte[8];
        byte[] permsRandom = new byte[4];
        byte[] docId = new byte[16];

        RandomNumberGenerator.Fill(fileKey);
        RandomNumberGenerator.Fill(uValSalt);
        RandomNumberGenerator.Fill(uKeySalt);
        RandomNumberGenerator.Fill(oValSalt);
        RandomNumberGenerator.Fill(oKeySalt);
        RandomNumberGenerator.Fill(permsRandom);
        RandomNumberGenerator.Fill(docId);

        if (doc.Trailer["ID"] is null)
            doc.Trailer["ID"] = new PdfArray(new PdfString(docId, isHex: true), new PdfString(docId.ToArray(), isHex: true));

        // Algorithm 8: Compute /U (48 bytes) and /UE (32 bytes)
        byte[] uHash = ComputeAlgorithm2BHash(uPwdBytes, uValSalt);
        byte[] uValue = Concat(uHash, uValSalt, uKeySalt);
        byte[] uInterKey = ComputeAlgorithm2BHash(uPwdBytes, uKeySalt);
        byte[] ueValue = AesCbcEncryptNoPadding(fileKey, uInterKey, new byte[16]);

        // Algorithm 9: Compute /O (48 bytes) and /OE (32 bytes)
        byte[] oHash = ComputeAlgorithm2BHash(oPwdBytes, oValSalt, uValue);
        byte[] oValue = Concat(oHash, oValSalt, oKeySalt);
        byte[] oInterKey = ComputeAlgorithm2BHash(oPwdBytes, oKeySalt, uValue);
        byte[] oeValue = AesCbcEncryptNoPadding(fileKey, oInterKey, new byte[16]);

        // Algorithm 10: Compute /Perms (16 bytes, AES-256-ECB no padding)
        byte[] permsPlain = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(permsPlain.AsSpan(0, 4), permissions);
        permsPlain[4] = 0xFF;
        permsPlain[5] = 0xFF;
        permsPlain[6] = 0xFF;
        permsPlain[7] = 0xFF;
        permsPlain[8] = (byte)(encryptMetadata ? 'T' : 'F');
        permsPlain[9] = (byte)'a';
        permsPlain[10] = (byte)'d';
        permsPlain[11] = (byte)'b';
        permsRandom.CopyTo(permsPlain, 12);
        byte[] permsValue = AesEcbEncryptNoPadding(permsPlain, fileKey);

        var stdCf = new PdfDictionary();
        stdCf.SetName("CFM", "AESV3");
        stdCf.SetName("AuthEvent", "DocOpen");
        stdCf.SetInt("Length", 32);

        var cf = new PdfDictionary();
        cf["StdCF"] = stdCf;

        var encDict = new PdfDictionary();
        encDict.SetName("Filter", "Standard");
        encDict.SetInt("V", 5);
        encDict.SetInt("R", 6);
        encDict.SetInt("Length", 256);
        encDict.SetInt("P", permissions);
        encDict["EncryptMetadata"] = PdfBool.From(encryptMetadata);
        encDict["O"] = new PdfString(oValue, isHex: true);
        encDict["OE"] = new PdfString(oeValue, isHex: true);
        encDict["U"] = new PdfString(uValue, isHex: true);
        encDict["UE"] = new PdfString(ueValue, isHex: true);
        encDict["Perms"] = new PdfString(permsValue, isHex: true);
        encDict["CF"] = cf;
        encDict.SetName("StmF", "StdCF");
        encDict.SetName("StrF", "StdCF");

        var encRef = doc.AddObject(encDict);
        doc.Trailer["Encrypt"] = encRef;
        doc.Version = "2.0";

        int metaObjNum = doc.Catalog?["Metadata"] is PdfIndirectRef mr ? mr.ObjectNumber : -1;
        foreach (var (objNum, obj) in doc.Objects)
        {
            if (objNum == encRef.ObjectNumber) continue;
            if (!encryptMetadata && IsUnencryptedMetadataObject(objNum, obj, metaObjNum)) continue;
            EncryptObjectGraph(obj, objNum, 0, fileKey, revision: 6, useAes: true, encryptMetadata: encryptMetadata);
        }
    }

    /// <summary>
    /// Computes the ISO 32000-2 §7.6.4.3.4 Algorithm 2.B hardened hash used by Standard Security Handler Revision 6 (AES-256).
    /// </summary>
    public static byte[] ComputeAlgorithm2BHash(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> uData = default)
    {
        if (password.Length > 127)
            password = password[..127];

        byte[] k = SHA256.HashData(Concat(password, salt, uData));
        int round = 0;
        byte lastByteOfE;

        do
        {
            int unitLen = password.Length + k.Length + uData.Length;
            byte[] k1 = new byte[unitLen * 64];
            Span<byte> unit = k1.AsSpan(0, unitLen);
            password.CopyTo(unit);
            k.CopyTo(unit.Slice(password.Length));
            uData.CopyTo(unit.Slice(password.Length + k.Length));
            for (int i = 1; i < 64; i++)
                unit.CopyTo(k1.AsSpan(i * unitLen, unitLen));

            byte[] e = AesCbcEncryptNoPadding(k1, k[..16], k[16..32]);

            int mod3 = (int)(new BigInteger(e.AsSpan(0, 16), isUnsigned: true, isBigEndian: true) % 3);
            k = mod3 switch
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e)
            };

            lastByteOfE = e[^1];
            round++;
        }
        while (round < 64 || lastByteOfE > round - 32);

        return k[..32];
    }

    private static byte[]? DeriveFileEncryptionKey(PdfDocument doc, PdfDictionary enc, PdfSecurityInfo info, string password)
    {
        if (info.Revision >= 5)
            return DeriveAes256Key(enc, info, password);

        byte[] oBytes = (enc["O"] as PdfString)?.Bytes ?? Array.Empty<byte>();
        byte[] uBytes = (enc["U"] as PdfString)?.Bytes ?? Array.Empty<byte>();
        byte[] docId = Array.Empty<byte>();
        if (doc.Resolve(doc.Trailer["ID"]) is PdfArray idArr && idArr.Count > 0 && idArr[0] is PdfString idStr)
            docId = idStr.Bytes;

        int keyLenBytes = Math.Max(5, info.KeyLengthBits / 8);
        byte[] key = DeriveLegacyKey(password, oBytes, info.Permissions.RawFlags, docId, keyLenBytes, info.Revision, info.EncryptMetadata);

        // Validate /U for R >= 3
        if (uBytes.Length >= 16 && info.Revision >= 3)
        {
            byte[] uInput = new byte[StandardPadding.Length + docId.Length];
            StandardPadding.CopyTo(uInput, 0);
            docId.CopyTo(uInput, StandardPadding.Length);
            byte[] expected = Rc4(key, MD5.HashData(uInput));
            for (int i = 1; i <= 19; i++)
                expected = Rc4(XorBytes(key, (byte)i), expected);
            if (!expected.AsSpan(0, 16).SequenceEqual(uBytes.AsSpan(0, 16)))
                return null;
        }
        return key;
    }

    private static byte[]? DeriveAes256Key(PdfDictionary enc, PdfSecurityInfo info, string password)
    {
        byte[] u = (enc["U"] as PdfString)?.Bytes ?? Array.Empty<byte>();
        byte[] ue = (enc["UE"] as PdfString)?.Bytes ?? Array.Empty<byte>();
        byte[] o = (enc["O"] as PdfString)?.Bytes ?? Array.Empty<byte>();
        byte[] oe = (enc["OE"] as PdfString)?.Bytes ?? Array.Empty<byte>();
        byte[] perms = (enc["Perms"] as PdfString)?.Bytes ?? Array.Empty<byte>();

        byte[] pwdBytes = TruncateUtf8Password(password ?? "");
        byte[]? fileKey = null;

        // 1. Check user password against /U and decrypt /UE
        if (u.Length >= 48 && ue.Length >= 32)
        {
            byte[] uValHash = ComputeAes256Hash(pwdBytes, u.AsSpan(32, 8), ReadOnlySpan<byte>.Empty, info.Revision);
            if (CryptographicOperations.FixedTimeEquals(uValHash, u.AsSpan(0, 32)))
            {
                byte[] intermediateKey = ComputeAes256Hash(pwdBytes, u.AsSpan(40, 8), ReadOnlySpan<byte>.Empty, info.Revision);
                fileKey = AesCbcDecryptNoPadding(ue.AsSpan(0, 32), intermediateKey, new byte[16]);
            }
        }

        // 2. Check owner password against /O and decrypt /OE
        if (fileKey is null && o.Length >= 48 && oe.Length >= 32 && u.Length >= 48)
        {
            ReadOnlySpan<byte> u48 = u.AsSpan(0, 48);
            byte[] oValHash = ComputeAes256Hash(pwdBytes, o.AsSpan(32, 8), u48, info.Revision);
            if (CryptographicOperations.FixedTimeEquals(oValHash, o.AsSpan(0, 32)))
            {
                byte[] intermediateKey = ComputeAes256Hash(pwdBytes, o.AsSpan(40, 8), u48, info.Revision);
                fileKey = AesCbcDecryptNoPadding(oe.AsSpan(0, 32), intermediateKey, new byte[16]);
            }
        }

        if (fileKey is null)
            return null;

        // 3. Verify /Perms when present (ISO 32000-2 §7.6.4.3.3 Algorithm 2.A step 3)
        if (perms.Length > 0)
        {
            if (perms.Length < 16)
                return null;

            byte[] decPerms = AesEcbDecryptNoPadding(perms.AsSpan(0, 16), fileKey);
            if (decPerms[9] != (byte)'a' || decPerms[10] != (byte)'d' || decPerms[11] != (byte)'b')
                return null;

            int permsFlags = BinaryPrimitives.ReadInt32LittleEndian(decPerms.AsSpan(0, 4));
            if (permsFlags != info.Permissions.RawFlags)
                return null;

            byte encMetaFlag = decPerms[8];
            if (encMetaFlag != (byte)'T' && encMetaFlag != (byte)'F')
                return null;

            bool permsEncMeta = encMetaFlag == (byte)'T';
            if (permsEncMeta != info.EncryptMetadata)
                return null;
        }

        return fileKey;
    }

    private static byte[] ComputeAes256Hash(ReadOnlySpan<byte> pwdBytes, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> uData, int revision)
    {
        return revision >= 6
            ? ComputeAlgorithm2BHash(pwdBytes, salt, uData)
            : SHA256.HashData(Concat(pwdBytes, salt, uData));
    }

    private static byte[] DeriveLegacyKey(string password, byte[] oValue, int p, byte[] docId, int keyLenBytes, int revision, bool encryptMetadata)
    {
        using var ms = new MemoryStream();
        ms.Write(PadPassword(password));
        ms.Write(oValue);
        Span<byte> pBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(pBytes, p);
        ms.Write(pBytes);
        ms.Write(docId);
        if (revision >= 4 && !encryptMetadata)
            ms.Write([0xFF, 0xFF, 0xFF, 0xFF]);

        byte[] hash = MD5.HashData(ms.ToArray());
        if (revision >= 3)
        {
            for (int i = 0; i < 50; i++)
                hash = MD5.HashData(hash.AsSpan(0, keyLenBytes));
        }
        return hash[..keyLenBytes];
    }

    private static byte[] DeriveObjectKey(byte[] fileKey, int objNum, int gen, int revision, bool useAes)
    {
        if (revision >= 5) return fileKey;
        var buf = new List<byte>(fileKey.Length + 9);
        buf.AddRange(fileKey);
        buf.Add((byte)(objNum & 0xFF));
        buf.Add((byte)((objNum >> 8) & 0xFF));
        buf.Add((byte)((objNum >> 16) & 0xFF));
        buf.Add((byte)(gen & 0xFF));
        buf.Add((byte)((gen >> 8) & 0xFF));
        if (useAes) buf.AddRange("sAlT"u8.ToArray());

        byte[] hash = MD5.HashData(buf.ToArray());
        return hash[..Math.Min(16, fileKey.Length + 5)];
    }

    private static bool IsUnencryptedMetadataObject(int objNum, PdfObject obj, int catalogMetadataObjNum)
    {
        if (catalogMetadataObjNum > 0 && objNum == catalogMetadataObjNum)
            return true;
        return obj is PdfStream stm && string.Equals(stm.Dictionary.GetName("Type"), "Metadata", StringComparison.Ordinal);
    }

    private static void DecryptObjectGraph(PdfObject obj, int objNum, int gen, byte[] fileKey, int revision, bool useAes, bool encryptMetadata)
    {
        switch (obj)
        {
            case PdfString s:
                s.Bytes = DecryptBytes(s.Bytes, DeriveObjectKey(fileKey, objNum, gen, revision, useAes), useAes);
                break;
            case PdfStream stm:
                if (!encryptMetadata && string.Equals(stm.Dictionary.GetName("Type"), "Metadata", StringComparison.Ordinal))
                    break;
                stm.RawBytes = DecryptBytes(stm.RawBytes, DeriveObjectKey(fileKey, objNum, gen, revision, useAes), useAes);
                stm.Dictionary.SetInt("Length", stm.RawBytes.Length);
                DecryptObjectGraph(stm.Dictionary, objNum, gen, fileKey, revision, useAes, encryptMetadata);
                break;
            case PdfArray arr:
                foreach (var item in arr.Items) DecryptObjectGraph(item, objNum, gen, fileKey, revision, useAes, encryptMetadata);
                break;
            case PdfDictionary dict:
                foreach (var kv in dict.Entries) DecryptObjectGraph(kv.Value, objNum, gen, fileKey, revision, useAes, encryptMetadata);
                break;
        }
    }

    private static void EncryptObjectGraph(PdfObject obj, int objNum, int gen, byte[] fileKey, int revision, bool useAes, bool encryptMetadata)
    {
        switch (obj)
        {
            case PdfString s:
                s.Bytes = EncryptBytes(s.Bytes, DeriveObjectKey(fileKey, objNum, gen, revision, useAes), useAes);
                s.IsHex = true;
                break;
            case PdfStream stm:
                if (!encryptMetadata && string.Equals(stm.Dictionary.GetName("Type"), "Metadata", StringComparison.Ordinal))
                    break;
                stm.RawBytes = EncryptBytes(stm.RawBytes, DeriveObjectKey(fileKey, objNum, gen, revision, useAes), useAes);
                stm.Dictionary.SetInt("Length", stm.RawBytes.Length);
                EncryptObjectGraph(stm.Dictionary, objNum, gen, fileKey, revision, useAes, encryptMetadata);
                break;
            case PdfArray arr:
                foreach (var item in arr.Items) EncryptObjectGraph(item, objNum, gen, fileKey, revision, useAes, encryptMetadata);
                break;
            case PdfDictionary dict:
                foreach (var kv in dict.Entries) EncryptObjectGraph(kv.Value, objNum, gen, fileKey, revision, useAes, encryptMetadata);
                break;
        }
    }

    private static byte[] DecryptBytes(byte[] data, byte[] key, bool useAes)
    {
        if (data.Length == 0) return data;
        if (!useAes) return Rc4(key, data);
        if (data.Length <= 16) return Array.Empty<byte>();

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = data[..16];
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(data, 16, data.Length - 16);
    }

    private static byte[] EncryptBytes(byte[] data, byte[] key, bool useAes)
    {
        if (!useAes) return Rc4(key, data);

        byte[] iv = new byte[16];
        RandomNumberGenerator.Fill(iv);
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var enc = aes.CreateEncryptor();
        byte[] cipher = enc.TransformFinalBlock(data, 0, data.Length);
        return Combine(iv, cipher);
    }

    private static byte[] AesCbcEncryptNoPadding(byte[] plaintext, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(plaintext, 0, plaintext.Length);
    }

    private static byte[] AesCbcDecryptNoPadding(ReadOnlySpan<byte> ciphertext, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var dec = aes.CreateDecryptor();
        byte[] buf = ciphertext.ToArray();
        return dec.TransformFinalBlock(buf, 0, buf.Length);
    }

    private static byte[] AesEcbEncryptNoPadding(byte[] plaintext, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(plaintext, 0, plaintext.Length);
    }

    private static byte[] AesEcbDecryptNoPadding(ReadOnlySpan<byte> ciphertext, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var dec = aes.CreateDecryptor();
        byte[] buf = ciphertext.ToArray();
        return dec.TransformFinalBlock(buf, 0, buf.Length);
    }

    private static byte[] TruncateUtf8Password(string password)
    {
        byte[] raw = Encoding.UTF8.GetBytes(password);
        return raw.Length > 127 ? raw[..127] : raw;
    }

    private static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        byte[] result = new byte[a.Length + b.Length + c.Length];
        a.CopyTo(result);
        b.CopyTo(result.AsSpan(a.Length));
        c.CopyTo(result.AsSpan(a.Length + b.Length));
        return result;
    }

    private static byte[] Rc4(byte[] key, byte[] input)
    {
        var s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 255;
            (s[i], s[j]) = (s[j], s[i]);
        }

        var output = new byte[input.Length];
        int a = 0, b = 0;
        for (int k = 0; k < input.Length; k++)
        {
            a = (a + 1) & 255;
            b = (b + s[a]) & 255;
            (s[a], s[b]) = (s[b], s[a]);
            output[k] = (byte)(input[k] ^ s[(s[a] + s[b]) & 255]);
        }
        return output;
    }

    private static byte[] PadPassword(string password)
    {
        byte[] raw = Encoding.Latin1.GetBytes(password ?? "");
        byte[] result = new byte[32];
        int copyLen = Math.Min(32, raw.Length);
        Buffer.BlockCopy(raw, 0, result, 0, copyLen);
        if (copyLen < 32)
            Buffer.BlockCopy(StandardPadding, 0, result, copyLen, 32 - copyLen);
        return result;
    }

    private static byte[] XorBytes(byte[] src, byte mask)
    {
        var dst = new byte[src.Length];
        for (int i = 0; i < src.Length; i++) dst[i] = (byte)(src[i] ^ mask);
        return dst;
    }

    private static byte[] Combine(byte[] a, byte[] b)
    {
        var outBuf = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, outBuf, 0, a.Length);
        Buffer.BlockCopy(b, 0, outBuf, a.Length, b.Length);
        return outBuf;
    }

    private static string ResolveCipherName(PdfDictionary enc, int v, int r, int bits)
    {
        if (v == 5 || r >= 5) return "AES-256";
        if (v == 4)
        {
            var cf = enc.GetDictionary("CF");
            var stmf = enc.GetName("StmF") ?? "StdCF";
            var cfm = cf?.GetDictionary(stmf)?.GetName("CFM");
            if (cfm == "AESV2") return "AES-128";
            if (cfm == "AESV3") return "AES-256";
            return $"RC4-{bits}";
        }
        return $"RC4-{bits}";
    }
}
