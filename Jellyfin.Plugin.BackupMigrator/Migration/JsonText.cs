using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>Rewrites one string value; returns false when it is left unchanged.</summary>
internal interface IStringRewriter
{
    bool TryRewrite(string value, out string result);
}

/// <summary>
/// JSON helpers. <see cref="JsonNode"/> keeps property order and the exact text
/// of numbers (int64 ticks beyond 2^53, "1.50"), so untouched values survive a
/// round trip unchanged.
/// </summary>
internal static class JsonText
{
    private static readonly JsonSerializerOptions _writeOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions _indentedOptions = new(_writeOptions) { WriteIndented = true };

    public static JsonNode? Parse(string text) => JsonNode.Parse(text);

    public static string Serialize(JsonNode? node, bool indented = false)
        => node?.ToJsonString(indented ? _indentedOptions : _writeOptions) ?? "null";

    /// <summary>
    /// Applies <paramref name="rewriter"/> to every string value in the tree and
    /// returns how many were changed.
    /// </summary>
    public static int Rewrite(JsonNode? node, IStringRewriter rewriter)
    {
        var modified = 0;
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (TryRewriteString(obj[key], rewriter, out var replacement))
                    {
                        obj[key] = replacement;
                        modified++;
                    }
                    else
                    {
                        modified += Rewrite(obj[key], rewriter);
                    }
                }

                break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    if (TryRewriteString(arr[i], rewriter, out var replacement))
                    {
                        arr[i] = replacement;
                        modified++;
                    }
                    else
                    {
                        modified += Rewrite(arr[i], rewriter);
                    }
                }

                break;
        }

        return modified;
    }

    /// <summary>
    /// Rewrites a string that itself holds JSON, such as Jellyfin's "Data" column.
    /// Returns false when <paramref name="s"/> is not JSON; then the caller treats
    /// it as a plain value.
    /// </summary>
    public static bool TryRewriteEmbedded(string s, IStringRewriter rewriter, out string result, out int modified)
    {
        result = s;
        modified = 0;
        var t = s.Trim();
        if (t.Length < 2 || !LooksLikeJson(t))
        {
            return false;
        }

        JsonNode? inner;
        try
        {
            inner = Parse(t);

            // Repeated property names only surface when an object is first read.
            modified = Rewrite(inner, rewriter);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            modified = 0;
            return false;
        }

        if (modified > 0)
        {
            result = Serialize(inner);
        }

        return true;
    }

    private static bool TryRewriteString(JsonNode? node, IStringRewriter rewriter, out JsonNode? replacement)
    {
        replacement = null;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }

        if (!rewriter.TryRewrite(value.GetValue<string>(), out var rewritten))
        {
            return false;
        }

        replacement = JsonValue.Create(rewritten);
        return true;
    }

    // A cheap second-character check that skips titles such as "[REC]" or
    // "{Title}" without a full parse.
    private static bool LooksLikeJson(string t)
    {
        var c = t[1];
        return t[0] switch
        {
            '{' => c is '"' or '}',
            '[' => c is '"' or '{' or '[' or ']' or '-' or 't' or 'f' or 'n' || char.IsAsciiDigit(c),
            _ => false,
        };
    }
}
