namespace ASync.Engine.Storage;

/// <summary>Normalizes and validates back-end paths so no caller can escape a back-end's root.</summary>
public static class StoragePath
{
    /// <summary>The longest file name common file systems take (ext4, Btrfs, XFS, ZFS: 255 bytes; NTFS and APFS count characters).</summary>
    public const int MaxNameBytes = 255;

    /// <summary>
    /// <c>stem + label + extension</c>, with the end of the stem cut off when the whole would be longer than
    /// <see cref="MaxNameBytes"/>. An "extension" too long to be one (a name with a dot early on) is cut with the stem.
    /// </summary>
    public static string FitName(string stem, string label, string extension)
    {
        if (Bytes(stem + label + extension) <= MaxNameBytes) return stem + label + extension;
        if (Bytes(extension) > 32) (stem, extension) = (stem + extension, "");
        var room = MaxNameBytes - Bytes(label + extension);
        var length = 0;
        foreach (var rune in stem.EnumerateRunes())
        {
            if ((room -= rune.Utf8SequenceLength) < 0) break;
            length += rune.Utf16SequenceLength;
        }
        return stem[..length].TrimEnd() + label + extension;

        static int Bytes(string s) => System.Text.Encoding.UTF8.GetByteCount(s);
    }

    /// <summary>
    /// <c>a\b//c/</c> → <c>a/b/c</c>. Rejects <c>.</c> and <c>..</c> segments and control characters.
    /// "" is the root.
    /// </summary>
    public static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var s in segments)
        {
            if (s is "." or "..") throw new ArgumentException($"Path '{path}' must not contain '.' or '..' segments.", nameof(path));
            if (s.Any(char.IsControl)) throw new ArgumentException($"Path '{path}' contains control characters.", nameof(path));
        }
        return string.Join('/', segments);
    }

    public static string Combine(string a, string b) =>
        a.Length == 0 ? Normalize(b) : b.Length == 0 ? Normalize(a) : Normalize(a + "/" + b);

    /// <summary>"a/b/c" → "a/b"; "c" → "".</summary>
    public static string Parent(string path)
    {
        var i = path.LastIndexOf('/');
        return i < 0 ? "" : path[..i];
    }
}
