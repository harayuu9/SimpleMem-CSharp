using System.Text.Json;
using System.Text.RegularExpressions;

namespace SimpleMem.Services;

/// <summary>
/// LLM応答からのロバストなJSON抽出。
/// 対応形式: 純粋JSON、```jsonブロック、汎用コードブロック、埋め込みJSON。
/// </summary>
public static 
#if NET7_0_OR_GREATER
    partial 
#endif
class JsonExtractor
{
    private static readonly string[] CommonPrefixes =
    [
        "Here's the JSON:",
        "Here is the JSON:",
        "The JSON is:",
        "JSON:",
        "Result:",
        "Output:",
        "Answer:",
    ];

    public static JsonElement Extract(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("Empty response received");

        text = text.Trim();

        // よくあるLLMプレフィックスを除去
        foreach (var prefix in CommonPrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[prefix.Length..].Trim();
                break;
            }
        }

        // 直接パースを試行
        if (TryParseJson(text, out var result))
            return result;

        // ```json ... ``` ブロックを試行
        if (text.Contains("```json", StringComparison.OrdinalIgnoreCase))
        {
            var startIdx = text.IndexOf("```json", StringComparison.OrdinalIgnoreCase);
            if (startIdx != -1)
            {
                var start = startIdx + 7; // "```json".Length
                var end = text.IndexOf("```", start, StringComparison.Ordinal);
                if (end != -1)
                {
                    var jsonStr = text[start..end].Trim();
                    if (TryParseJson(jsonStr, out result))
                        return result;
                    jsonStr = CleanJsonString(jsonStr);
                    if (TryParseJson(jsonStr, out result))
                        return result;
                }
            }
        }

        // 汎用 ``` ... ``` ブロックを試行
        if (text.Contains("```"))
        {
            var start = text.IndexOf("```", StringComparison.Ordinal) + 3;
            var newline = text.IndexOf('\n', start);
            if (newline != -1 && newline - start < 20)
                start = newline + 1;
            var end = text.IndexOf("```", start, StringComparison.Ordinal);
            if (end != -1)
            {
                var jsonStr = text[start..end].Trim();
                if (TryParseJson(jsonStr, out result))
                    return result;
                jsonStr = CleanJsonString(jsonStr);
                if (TryParseJson(jsonStr, out result))
                    return result;
            }
        }

        // バランスの取れたJSON構造を検出
        foreach (var startChar in new[] { '{', '[' })
        {
            if (TryExtractBalancedJson(text, startChar, out result))
                return result;
        }

        // 最終手段: JSON風の構造を検索
        foreach (var startChar in new[] { '{', '[' })
        {
            var startIdx = text.IndexOf(startChar);
            if (startIdx != -1)
            {
                var chunk = text[startIdx..];
                var cleaned = CleanJsonString(chunk);
                if (TryParseJson(cleaned, out result))
                    return result;
            }
        }

        throw new InvalidOperationException(
            $"Failed to extract valid JSON from response. First 300 chars: {text[..Math.Min(300, text.Length)]}...");
    }

    public static T Extract<T>(string text)
    {
        var element = Extract(text);
        return element.Deserialize<T>(SerializerOptions)
               ?? throw new InvalidOperationException($"Failed to deserialize JSON to {typeof(T).Name}");
    }

    private static bool TryParseJson(string text, out JsonElement result)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            result = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            result = default;
            return false;
        }
    }

    private static string CleanJsonString(string json)
    {
        // } または ] の前の末尾カンマを除去
        json = TrailingCommaRegex().Replace(json, "$1");
        // 単一行コメントを除去
        json = SingleLineCommentRegex().Replace(json, "");
        // 複数行コメントを除去
        json = MultiLineCommentRegex().Replace(json, "");
        return json.Trim();
    }

    private static bool TryExtractBalancedJson(string text, char startChar, out JsonElement result)
    {
        result = default;
        var endChar = startChar == '{' ? '}' : ']';
        var startIdx = text.IndexOf(startChar);
        if (startIdx == -1)
            return false;

        var depth = 0;
        var inString = false;
        var escapeNext = false;

        for (var i = startIdx; i < text.Length; i++)
        {
            var ch = text[i];

            if (escapeNext)
            {
                escapeNext = false;
                continue;
            }

            if (ch == '\\')
            {
                escapeNext = true;
                continue;
            }

            if (ch == '"')
            {
                inString = !inString;
                continue;
            }

            if (inString)
                continue;

            if (ch == startChar)
                depth++;
            else if (ch == endChar)
            {
                depth--;
                if (depth == 0)
                {
                    var jsonStr = text[startIdx..(i + 1)];
                    if (TryParseJson(jsonStr, out result))
                        return true;
                    var cleaned = CleanJsonString(jsonStr);
                    if (TryParseJson(cleaned, out result))
                        return true;
                    break;
                }
            }
        }

        return false;
    }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

#if NET7_0_OR_GREATER
    [GeneratedRegex(@",(\s*[}\]])")]
    private static partial Regex TrailingCommaRegex();

    [GeneratedRegex(@"//.*?$", RegexOptions.Multiline)]
    private static partial Regex SingleLineCommentRegex();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex MultiLineCommentRegex();
#else
    private static readonly Regex TrailingCommaRegexCache = new(@",(\s*[}\]])", RegexOptions.Compiled);
    private static Regex TrailingCommaRegex() => TrailingCommaRegexCache;
    
    private static readonly Regex SingleLineCommentRegexCache = new(@"//.*?$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static Regex SingleLineCommentRegex() => SingleLineCommentRegexCache;
    
    private static readonly Regex MultiLineCommentRegexCache = new(@"//.*?\*/", RegexOptions.Compiled);
    private static Regex MultiLineCommentRegex() => MultiLineCommentRegexCache;
#endif
}