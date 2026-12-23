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

    // Without indentation, like Serialize.
    private static readonly JsonWriterOptions _writerOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Changes a file that holds one array, such as a database table, item by item:
    /// a table can be far too large to hold in memory. <paramref name="edit"/> gets
    /// each item and returns how many changes it made, or null to remove the item.
    /// The file is replaced only when all of it was read and something changed.
    /// </summary>
    /// <returns>The number of changed values and removed items.</returns>
    public static int RewriteArray(string file, Func<JsonNode?, int?> edit, CancellationToken cancellationToken)
    {
        var temp = file + ".tmp";
        var modified = 0;
        try
        {
            using (var output = File.Create(temp))
            using (var writer = new Utf8JsonWriter(output, _writerOptions))
            {
                writer.WriteStartArray();
                foreach (var item in ReadArray<JsonNode?>(file, cancellationToken))
                {
                    if (edit(item) is not { } changes)
                    {
                        modified++;
                        continue;
                    }

                    modified += changes;
                    if (item is null)
                    {
                        writer.WriteNullValue();
                    }
                    else
                    {
                        item.WriteTo(writer);
                    }

                    // The writer keeps everything in memory until it is flushed.
                    if (writer.BytesPending > 64 * 1024)
                    {
                        writer.Flush();
                    }
                }

                writer.WriteEndArray();
            }

            if (modified > 0)
            {
                File.Move(temp, file, overwrite: true);
            }

            return modified;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Reads the items of a file that holds one array, one at a time.</summary>
    public static IEnumerable<T?> ReadArray<T>(string file, CancellationToken cancellationToken = default)
    {
        using var stream = File.OpenRead(file);
        foreach (var item in JsonSerializer.DeserializeAsyncEnumerable<T>(stream, cancellationToken: cancellationToken)
            .ToBlockingEnumerable(cancellationToken))
        {
            yield return item;
        }
    }

    /// <summary>Returns whether a file starts like a JSON array.</summary>
    public static bool IsArray(string file)
    {
        using var reader = new StreamReader(file);
        int c;
        do
        {
            c = reader.Read();
        }
        while (c >= 0 && char.IsWhiteSpace((char)c));

        return c == '[';
    }

    /// <summary>
    /// Reports whether a property or XML element holds a password or an access key. It
    /// is no path even if it starts like one, and must neither change nor be logged.
    /// </summary>
    public static bool IsSecret(string name)
        => name.Contains("Password", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Secret", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ApiKey", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Token", StringComparison.OrdinalIgnoreCase);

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
                    if (IsSecret(key))
                    {
                        continue;
                    }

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
