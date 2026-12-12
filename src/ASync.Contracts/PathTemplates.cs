using System.Globalization;
using System.Text;

namespace ASync.Contracts;

/// <summary>What a path template is filled in with: one photo or video.</summary>
/// <param name="FileName">The original file name (made safe here).</param>
/// <param name="When">Taken, else modified: Unix milliseconds, UTC.</param>
public record PathTemplateInput(string FileName, long When, bool Video, string? Album, string? Device);

/// <summary>
/// Where a phone puts each photo in an open-layout Photos folder's tree (<c>docs/design/open-layout.md</c>, section 7):
/// <c>{yyyy}/{MM}/{name}</c> by default, or for a Nextcloud instant-upload folder <c>InstantUpload/Camera/{yyyy}/{MM}/{name}</c>.
/// Tokens: <c>{name} {stem} {ext} {yyyy} {yy} {MM} {dd} {type} {album} {device}</c>.
/// </summary>
public static class PathTemplates
{
    public const string Default = "{yyyy}/{MM}/{name}";
    public const int MaxLength = 200;
    private static readonly string[] Tokens = ["name", "stem", "ext", "yyyy", "yy", "MM", "dd", "type", "album", "device"];

    /// <summary>Why a template cannot be used, for people; null when it can (null and empty mean the default).</summary>
    public static string? Problem(string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        template = template.Trim();
        if (template.Length > MaxLength) return $"A path template has at most {MaxLength} characters.";
        if (template.StartsWith('/') || template.Contains('\\')) return "A path template is relative, with / between folders.";
        if (!template.EndsWith("{name}", StringComparison.Ordinal) && !template.Contains("{stem}", StringComparison.Ordinal))
            return "A path template ends with {name} (or has {stem} in its last part), so each photo keeps its own name.";
        foreach (var segment in template.Split('/'))
            if (segment.Length == 0 || segment is "." or ".." || segment.Equals(".async", StringComparison.OrdinalIgnoreCase))
                return $"\"{segment}\" cannot be a folder in a path template.";
        for (var i = template.IndexOf('{'); i >= 0; i = template.IndexOf('{', i + 1))
        {
            var end = template.IndexOf('}', i);
            if (end < 0 || !Tokens.Contains(template[(i + 1)..end]))
                return $"Unknown part {template[i..(end < 0 ? template.Length : end + 1)]}; use {string.Join(", ", Tokens.Select(t => "{" + t + "}"))}.";
        }
        return null;
    }

    /// <summary>The path of one photo or video (a valid template, see <see cref="Problem"/>).</summary>
    public static string Render(string? template, PathTemplateInput input)
    {
        template = string.IsNullOrWhiteSpace(template) ? Default : template.Trim();
        var when = DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(input.When, 0, 253402300799999)).UtcDateTime;
        var name = Safe(input.FileName, 120, "photo");
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var ext = dot > 0 ? name[(dot + 1)..].ToLowerInvariant() : "";
        var result = new StringBuilder();
        for (var i = 0; i < template.Length; i++)
        {
            var end = template[i] == '{' ? template.IndexOf('}', i) : -1;
            if (end < 0)
            {
                result.Append(template[i]);
                continue;
            }
            result.Append(template[(i + 1)..end] switch
            {
                "name" => name,
                "stem" => stem,
                "ext" => ext,
                "yyyy" => when.ToString("yyyy", CultureInfo.InvariantCulture),
                "yy" => when.ToString("yy", CultureInfo.InvariantCulture),
                "MM" => when.ToString("MM", CultureInfo.InvariantCulture),
                "dd" => when.ToString("dd", CultureInfo.InvariantCulture),
                "type" => input.Video ? "Videos" : "Photos",
                "album" => Safe(input.Album, 80, "Unsorted"),
                "device" => Safe(input.Device, 80, "Phone"),
                _ => "",
            });
            i = end;
        }
        return result.ToString();
    }

    /// <summary>The path with a clash suffix: <c>IMG_0001 (2).jpg</c>.</summary>
    public static string WithSuffix(string path, int n)
    {
        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        return dot > slash + 1 ? $"{path[..dot]} ({n}){path[dot..]}" : $"{path} ({n})";
    }

    /// <summary>A name every file system takes: no separators or reserved characters, no trailing dots or spaces.</summary>
    private static string Safe(string? text, int max, string fallback)
    {
        var sb = new StringBuilder();
        foreach (var c in text ?? "")
            sb.Append(c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c) ? '_' : c);
        var safe = sb.ToString().Trim().TrimEnd('.', ' ');
        if (safe.Length > max) safe = safe[..max].TrimEnd('.', ' ');
        return safe.Length == 0 || safe is "." or ".." ? fallback : safe;
    }
}
