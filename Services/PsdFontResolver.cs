using System;
using System.Collections.Generic;
using System.Text;
using System.Windows.Media;

namespace YorteImpact.Services;

/// <summary>Maps a font name stored in a PSD onto a font installed on this machine.</summary>
public static class PsdFontResolver
{
    private const string Fallback = "Arial";

    private static readonly Lazy<List<KeyValuePair<string, string>>> Families = new(LoadFamilies);

    public static string Resolve(string? psdFontName)
    {
        string key = Normalize(psdFontName);
        if (key.Length < 3) return Fallback;

        string? best = null;
        int bestScore = 0;
        int bestLength = int.MaxValue;

        foreach (var pair in Families.Value)
        {
            int common = CommonPrefix(key, pair.Key);
            if (common < 3) continue;

            // One name must fully cover the other: "ArialMT" matches "Arial",
            // while unrelated families that merely start alike do not.
            if (common < Math.Min(key.Length, pair.Key.Length)) continue;

            if (common > bestScore || (common == bestScore && pair.Key.Length < bestLength))
            {
                best = pair.Value;
                bestScore = common;
                bestLength = pair.Key.Length;
            }
        }

        return best ?? Fallback;
    }

    public static bool LooksBold(string? name)
    {
        string key = Normalize(name);
        return key.Contains("bold", StringComparison.Ordinal) ||
               key.Contains("black", StringComparison.Ordinal) ||
               key.Contains("heavy", StringComparison.Ordinal);
    }

    public static bool LooksItalic(string? name)
    {
        string key = Normalize(name);
        return key.Contains("italic", StringComparison.Ordinal) ||
               key.Contains("oblique", StringComparison.Ordinal);
    }

    private static List<KeyValuePair<string, string>> LoadFamilies()
    {
        var families = new List<KeyValuePair<string, string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var family in Fonts.SystemFontFamilies)
        {
            string name = family.Source;
            if (string.IsNullOrWhiteSpace(name)) continue;

            if (seen.Add(Normalize(name)))
                families.Add(new KeyValuePair<string, string>(Normalize(name), name));

            foreach (string candidate in family.FamilyNames.Values)
            {
                string key = Normalize(candidate);
                if (key.Length == 0) continue;
                if (seen.Add(key)) families.Add(new KeyValuePair<string, string>(key, name));
            }
        }
        return families;
    }

    private static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c)) builder.Append(char.ToLowerInvariant(c));
        }
        return builder.ToString();
    }

    private static int CommonPrefix(string a, string b)
    {
        int length = Math.Min(a.Length, b.Length);
        int index = 0;
        while (index < length && a[index] == b[index]) index++;
        return index;
    }
}
