using System.Text;
using System.Text.RegularExpressions;

namespace NanoScribe.Polish;

/// <summary>
/// Fast (&lt;1 ms), zero-memory deterministic post-processor used when Enhanced Intelligent Processing
/// is enabled without an imported GGUF neural model (or as a safe fallback).
/// </summary>
public static class RuleBasedCleaner
{
    private static readonly Regex FillerRegex = new(
        @"(?i)(?:^|(?<=[ \t\n,.!?;:]))(?:u+m+|u+h+|e+r+m*|a+h+|h+m+)(?=$|[ \t\n,.!?;:])[,]?[ \t]*",
        RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedDoubles = new(StringComparer.OrdinalIgnoreCase)
    {
        "had", "that", "very", "really", "bye", "no", "so", "ha"
    };

    private static readonly Regex StutterRegex = new(
        @"(?i)\b([a-z']+)\s+\1\b",
        RegexOptions.Compiled);

    private static readonly Regex ListTokenRegex = new(
        @"(?i)(?:^|[,;.]\s+|\s+)\b(one|two|three|four|five|six|seven|eight|nine|ten|[1-9]|10)\.?(?=\s+[a-z0-9])",
        RegexOptions.Compiled);

    private static readonly Dictionary<string, int> SpokenNumMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["one"] = 1, ["1"] = 1,
        ["two"] = 2, ["2"] = 2,
        ["three"] = 3, ["3"] = 3,
        ["four"] = 4, ["4"] = 4,
        ["five"] = 5, ["5"] = 5,
        ["six"] = 6, ["6"] = 6,
        ["seven"] = 7, ["7"] = 7,
        ["eight"] = 8, ["8"] = 8,
        ["nine"] = 9, ["9"] = 9,
        ["ten"] = 10, ["10"] = 10
    };

    public static string Clean(string raw, bool allowMultiLineLists = true)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;

        string text = FillerRegex.Replace(raw, " ");
        text = Regex.Replace(text, @"[ \t]+([,.!?;:])", "$1");
        text = Regex.Replace(text, @"([.!?])[ \t]*,+[ \t]*", "$1 ");
        text = Regex.Replace(text, @"^[,;:]+[ \t]*", "");
        text = Regex.Replace(text, @"[ \t]{2,}", " ");
        text = Regex.Replace(text, @"[ \t]*\r?\n[ \t]*", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();

        text = StutterRegex.Replace(text, m =>
        {
            string word = m.Groups[1].Value;
            return AllowedDoubles.Contains(word) ? m.Value : word;
        });

        if (allowMultiLineLists)
        {
            text = TryFormatSpokenList(text);
        }

        return RepairSentenceCapitalization(text).Trim();
    }

    public static bool HasListCues(string raw)
    {
        string lower = raw.ToLowerInvariant();
        bool has123 = Regex.IsMatch(lower, @"\b(one|1)\b") &&
                      Regex.IsMatch(lower, @"\b(two|2)\b") &&
                      Regex.IsMatch(lower, @"\b(three|3)\b");
        bool hasOrd = Regex.IsMatch(lower, @"\bfirst\b") &&
                      Regex.IsMatch(lower, @"\bsecond\b") &&
                      Regex.IsMatch(lower, @"\bthird\b");
        bool hasKw = Regex.IsMatch(lower, @"\b(bullet points?|numbered list|make a list)\b");
        return has123 || hasOrd || hasKw;
    }

    private static string TryFormatSpokenList(string input)
    {
        var matches = ListTokenRegex.Matches(input);
        if (matches.Count < 3) return input;

        int startIdx = -1;
        for (int i = 0; i <= matches.Count - 3; i++)
        {
            if (SpokenNumMap.TryGetValue(matches[i].Groups[1].Value, out int n1) &&
                SpokenNumMap.TryGetValue(matches[i + 1].Groups[1].Value, out int n2) &&
                SpokenNumMap.TryGetValue(matches[i + 2].Groups[1].Value, out int n3) &&
                n1 == 1 && n2 == 2 && n3 == 3)
            {
                startIdx = i;
                break;
            }
        }
        if (startIdx < 0) return input;

        var seq = new List<Match>();
        int expected = 1;
        for (int i = startIdx; i < matches.Count; i++)
        {
            if (!SpokenNumMap.TryGetValue(matches[i].Groups[1].Value, out int num)) break;
            if (num == expected)
            {
                seq.Add(matches[i]);
                expected++;
            }
            else if (num > expected)
            {
                break;
            }
        }
        if (seq.Count < 3) return input;

        string prefix = input[..seq[0].Index].Trim().TrimEnd(',', ':', ';', '.');
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(prefix))
        {
            sb.Append(prefix).Append(":\r\n");
        }

        for (int i = 0; i < seq.Count; i++)
        {
            int itemStart = seq[i].Index + seq[i].Length;
            int itemEnd = i + 1 < seq.Count ? seq[i + 1].Index : input.Length;
            string item = input[itemStart..itemEnd].Trim().Trim(',', ';');
            if (i + 1 < seq.Count)
            {
                item = item.TrimEnd('.');
                item = Regex.Replace(item, @"(?i)\s+\band\s*$", "");
            }
            if (!string.IsNullOrEmpty(item))
            {
                item = char.ToUpper(item[0]) + item[1..];
                if (i > 0) sb.Append("\r\n");
                sb.Append($"{i + 1}. ").Append(item);
            }
        }
        return sb.ToString();
    }

    private static string RepairSentenceCapitalization(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var chars = text.ToCharArray();
        bool capNext = true;
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (capNext && char.IsLetter(c))
            {
                chars[i] = char.ToUpper(c);
                capNext = false;
            }
            else if (c is '.' or '!' or '?')
            {
                capNext = true;
            }
            else if (!char.IsWhiteSpace(c) && c is not '"' and not '\'' and not '(')
            {
                capNext = false;
            }
        }
        return new string(chars);
    }
}
