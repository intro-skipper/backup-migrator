using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>
/// Rewrites the text content of XML and NFO files.
/// </summary>
/// <remarks>
/// Only the changed text nodes are spliced into the original text; the
/// declaration, BOM, namespaces, comments and formatting stay byte for byte.
/// A full XML round trip would reformat files and choke on the not-quite-XML
/// that NFO files from other tools often contain.
/// </remarks>
internal static class XmlTextRewriter
{
    // Elements holding long free-form text, which only produce false warnings.
    private static readonly HashSet<string> _skipElements = new(StringComparer.Ordinal) { "biography", "outline" };

    /// <summary>
    /// Rewrites <paramref name="file"/> in place. Returns the number of text
    /// nodes changed, or -1 when the file is not well-formed enough to edit or
    /// does not match its declared encoding (it is then left unchanged).
    /// </summary>
    public static int RewriteFile(string file, IStringRewriter rewriter)
    {
        var bytes = File.ReadAllBytes(file);
        var encoding = DetectEncoding(bytes, out var preambleLength);
        string text;
        try
        {
            text = encoding.GetString(bytes, preambleLength, bytes.Length - preambleLength);
        }
        catch (DecoderFallbackException)
        {
            // Writing this file back would destroy the bytes that do not decode;
            // that only matters when there is something to change.
            text = Encoding.Latin1.GetString(bytes);
            return Rewrite(text, rewriter, out var wanted) is null || wanted > 0 ? -1 : 0;
        }

        var output = Rewrite(text, rewriter, out var changed);
        if (output is null)
        {
            return -1;
        }

        if (changed > 0)
        {
            using var stream = new MemoryStream();
            stream.Write(bytes, 0, preambleLength);
            var body = encoding.GetBytes(EscapeUnencodable(output, encoding));
            stream.Write(body);
            File.WriteAllBytes(file, stream.ToArray());
        }

        return changed;
    }

    /// <summary>Returns the rewritten text, or null when <paramref name="text"/> is malformed.</summary>
    public static string? Rewrite(string text, IStringRewriter rewriter, out int changed)
    {
        changed = 0;
        var output = new StringBuilder(text.Length);
        var skipDepth = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] != '<')
            {
                var end = text.IndexOf('<', i);
                if (end < 0)
                {
                    end = text.Length;
                }

                var raw = text[i..end];
                output.Append(skipDepth > 0 ? raw : RewriteText(raw, DecodeEntities(raw), rewriter, ref changed));
                i = end;
                continue;
            }

            if (Starts(text, i, "<![CDATA["))
            {
                var close = text.IndexOf("]]>", i, StringComparison.Ordinal);
                if (close < 0)
                {
                    return null;
                }

                var raw = text[i..(close + 3)];
                var content = text[(i + 9)..close];
                output.Append(skipDepth > 0 ? raw : RewriteText(raw, content, rewriter, ref changed));
                i = close + 3;
                continue;
            }

            int markupEnd;
            if (Starts(text, i, "<!--"))
            {
                markupEnd = EndOf(text, i, "-->");
            }
            else if (Starts(text, i, "<?"))
            {
                markupEnd = EndOf(text, i, "?>");
            }
            else if (Starts(text, i, "<!"))
            {
                markupEnd = DoctypeEnd(text, i);
            }
            else
            {
                markupEnd = TagEnd(text, i);
                if (markupEnd > 0)
                {
                    var tag = text[i..markupEnd];
                    var closing = tag.StartsWith("</", StringComparison.Ordinal);
                    var selfClosing = tag.EndsWith("/>", StringComparison.Ordinal);
                    if (!selfClosing && LocalName(tag) is var name && (_skipElements.Contains(name) || JsonText.IsSecret(name)))
                    {
                        if (closing)
                        {
                            skipDepth = Math.Max(0, skipDepth - 1);
                        }
                        else
                        {
                            skipDepth++;
                        }
                    }
                }
            }

            if (markupEnd < 0)
            {
                return null;
            }

            output.Append(text, i, markupEnd - i);
            i = markupEnd;
        }

        return output.ToString();
    }

    private static string RewriteText(string raw, string decoded, IStringRewriter rewriter, ref int changed)
    {
        if (string.IsNullOrWhiteSpace(decoded) || !rewriter.TryRewrite(decoded, out var rewritten) || rewritten == decoded)
        {
            return raw;
        }

        changed++;
        return rewritten.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }

    // Decodes the predefined XML entities and character references; anything
    // else (an HTML entity in a sloppy NFO) is left as written.
    private static string DecodeEntities(string raw)
    {
        if (!raw.Contains('&', StringComparison.Ordinal))
        {
            return raw;
        }

        var sb = new StringBuilder(raw.Length);
        var i = 0;
        while (i < raw.Length)
        {
            var semi = raw[i] == '&' ? raw.IndexOf(';', i) : -1;
            if (semi > i && semi - i <= 10)
            {
                var entity = raw[i..(semi + 1)];
                var decoded = entity is "&lt;" or "&gt;" or "&amp;" or "&quot;" or "&apos;" || entity.StartsWith("&#", StringComparison.Ordinal)
                    ? WebUtility.HtmlDecode(entity)
                    : entity;
                sb.Append(decoded);
                i = semi + 1;
                continue;
            }

            sb.Append(raw[i]);
            i++;
        }

        return sb.ToString();
    }

    private static string LocalName(string tag)
    {
        var start = tag.StartsWith("</", StringComparison.Ordinal) ? 2 : 1;
        var end = start;
        while (end < tag.Length && !char.IsWhiteSpace(tag[end]) && tag[end] is not ('/' or '>'))
        {
            end++;
        }

        var name = tag[start..end];
        var colon = name.LastIndexOf(':');
        return colon >= 0 ? name[(colon + 1)..] : name;
    }

    private static bool Starts(string text, int i, string token)
        => string.CompareOrdinal(text, i, token, 0, token.Length) == 0;

    private static int EndOf(string text, int i, string terminator)
    {
        var at = text.IndexOf(terminator, i, StringComparison.Ordinal);
        return at < 0 ? -1 : at + terminator.Length;
    }

    // A tag ends at the first '>' outside a quoted attribute value.
    private static int TagEnd(string text, int i)
    {
        char quote = '\0';
        for (var j = i + 1; j < text.Length; j++)
        {
            var c = text[j];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '>')
            {
                return j + 1;
            }
            else if (c == '<')
            {
                return -1;
            }
        }

        return -1;
    }

    // <!DOCTYPE ...> may carry an internal subset in brackets.
    private static int DoctypeEnd(string text, int i)
    {
        var depth = 0;
        for (var j = i + 2; j < text.Length; j++)
        {
            switch (text[j])
            {
                case '[':
                    depth++;
                    break;
                case ']':
                    depth--;
                    break;
                case '>' when depth <= 0:
                    return j + 1;
            }
        }

        return -1;
    }

    // A new path may hold characters that the file's encoding lacks; everything
    // else came from the file itself.
    private static string EscapeUnencodable(string text, Encoding encoding)
    {
        try
        {
            encoding.GetByteCount(text);
            return text;
        }
        catch (EncoderFallbackException)
        {
            var sb = new StringBuilder(text.Length);
            foreach (var rune in text.EnumerateRunes())
            {
                var s = rune.ToString();
                try
                {
                    encoding.GetByteCount(s);
                    sb.Append(s);
                }
                catch (EncoderFallbackException)
                {
                    sb.Append("&#").Append(rune.Value).Append(';');
                }
            }

            return sb.ToString();
        }
    }

    // The encoding named in the XML declaration of a file without a BOM.
    private static Encoding DeclaredEncoding(byte[] bytes)
    {
        var head = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 200));
        var match = Regex.Match(head, "^\\s*<\\?xml[^>]*?\\sencoding\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.CultureInvariant);
        if (match.Success)
        {
            var name = match.Groups[1].Value;
            try
            {
                var declared = CodePagesEncodingProvider.Instance.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                    ?? Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

                // The declaration was readable as single bytes, so "utf-16" is wrong.
                if (declared.GetByteCount("<") == 1)
                {
                    return declared;
                }
            }
            catch (ArgumentException)
            {
                // Unknown name: assume the default.
            }
        }

        return new UTF8Encoding(false, throwOnInvalidBytes: true);
    }

    private static Encoding DetectEncoding(byte[] bytes, out int preambleLength)
    {
        if (bytes is [0xEF, 0xBB, 0xBF, ..])
        {
            preambleLength = 3;
            return new UTF8Encoding(false, throwOnInvalidBytes: true);
        }

        if (bytes is [0xFF, 0xFE, ..])
        {
            preambleLength = 2;
            return new UnicodeEncoding(false, false, throwOnInvalidBytes: true);
        }

        if (bytes is [0xFE, 0xFF, ..])
        {
            preambleLength = 2;
            return new UnicodeEncoding(true, false, throwOnInvalidBytes: true);
        }

        preambleLength = 0;
        return DeclaredEncoding(bytes);
    }
}
