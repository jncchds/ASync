using System.Security.Cryptography;
using System.Text;

namespace ASync.Engine.Open;

/// <summary>
/// Deterministic, authenticated encryption of one path segment (SIV built from BCL primitives):
/// <c>siv = HMAC-SHA256(mac key, name)[0..16]</c>, <c>ct = AES-256-CTR(enc key, iv = siv, name)</c>, stored as lowercase
/// Base32 of <c>siv ‖ ct</c>. The same name always encrypts the same way (a path is found without listing); no directory
/// context, so renaming a directory is one move. Base32 because many storages are case-insensitive.
/// </summary>
public sealed class NameCipher(OpenKeys keys)
{
    private const int SivSize = 16;

    /// <summary>Stored names longer than this are kept short (<see cref="ShortName"/>) with the full form in <c>.async/names/</c>.</summary>
    public const int MaxStoredLength = 200;

    /// <summary>The marker of a shortened stored name.</summary>
    public const char LongMarker = '~';

    public string Encrypt(string name)
    {
        var plain = Encoding.UTF8.GetBytes(name);
        var output = new byte[SivSize + plain.Length];
        HMACSHA256.HashData(keys.NameMac, plain).AsSpan(0, SivSize).CopyTo(output);
        Ctr(output.AsSpan(0, SivSize), plain, output.AsSpan(SivSize));
        return Base32.Encode(output);
    }

    /// <summary>Null when <paramref name="stored"/> is not a name this key encrypted (a foreign file).</summary>
    public string? TryDecrypt(string stored)
    {
        var bytes = Base32.TryDecode(stored);
        if (bytes is null || bytes.Length < SivSize) return null;
        var plain = new byte[bytes.Length - SivSize];
        Ctr(bytes.AsSpan(0, SivSize), bytes.AsSpan(SivSize), plain);
        var mac = HMACSHA256.HashData(keys.NameMac, plain);
        if (!CryptographicOperations.FixedTimeEquals(mac.AsSpan(0, SivSize), bytes.AsSpan(0, SivSize))) return null;
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(plain); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>The short stored form of a long encrypted name: the marker and the Base32 of its SIV.</summary>
    public static string ShortName(string encrypted) => LongMarker + encrypted[..26];

    private void Ctr(ReadOnlySpan<byte> iv, ReadOnlySpan<byte> input, Span<byte> output)
    {
        using var aes = Aes.Create();
        aes.Key = keys.NameEnc;
        Span<byte> counter = stackalloc byte[16];
        iv.CopyTo(counter);
        Span<byte> stream = stackalloc byte[16];
        for (var offset = 0; offset < input.Length; offset += 16)
        {
            aes.EncryptEcb(counter, stream, PaddingMode.None);
            var n = Math.Min(16, input.Length - offset);
            for (var i = 0; i < n; i++) output[offset + i] = (byte)(input[offset + i] ^ stream[i]);
            for (var i = 15; i >= 0 && ++counter[i] == 0; i--) { } // big-endian increment
        }
    }
}

/// <summary>RFC 4648 Base32 in lower case, without padding.</summary>
public static class Base32
{
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    /// <summary>Null when <paramref name="text"/> is not lower-case Base32 of whole bytes.</summary>
    public static byte[]? TryDecode(string text)
    {
        var bytes = new byte[text.Length * 5 / 8];
        int buffer = 0, bits = 0, n = 0;
        foreach (var c in text)
        {
            var v = c is >= 'a' and <= 'z' ? c - 'a' : c is >= '2' and <= '7' ? c - '2' + 26 : -1;
            if (v < 0) return null;
            buffer = (buffer << 5) | v;
            bits += 5;
            if (bits >= 8)
            {
                bytes[n++] = (byte)(buffer >> (bits - 8));
                bits -= 8;
            }
            buffer &= (1 << bits) - 1;
        }
        return bits >= 5 || buffer != 0 ? null : bytes; // leftover bits must be padding zeros
    }
}
