using System.Text;
using Jellyfin.Plugin.BackupMigrator.Migration;
using Xunit;

namespace Jellyfin.Plugin.BackupMigrator.Tests;

public class XmlTextRewriterTests
{
    private static readonly RootPathRewriter _rewriter = new([new(@"D:\Media", "/data/A&B")], "/");

    [Fact]
    public void KeepsEverythingButChangedText()
    {
        const string Input =
            "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n"
            + "<ServerConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\r\n"
            + "  <!-- keep <me> -->\r\n"
            + "  <MetadataPath>D:\\Media\\meta</MetadataPath>\r\n"
            + "  <Other><![CDATA[D:\\Media\\x]]></Other>\r\n"
            + "  <CachePath xsi:nil=\"true\" />\r\n"
            + "  <Attr value=\"a>b\">D:\\Media\\y</Attr>\r\n"
            + "  <biography>D:\\Media\\skipped</biography>\r\n"
            + "</ServerConfiguration>\r\n";
        const string Want =
            "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n"
            + "<ServerConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\r\n"
            + "  <!-- keep <me> -->\r\n"
            + "  <MetadataPath>/data/A&amp;B/meta</MetadataPath>\r\n"
            + "  <Other>/data/A&amp;B/x</Other>\r\n"
            + "  <CachePath xsi:nil=\"true\" />\r\n"
            + "  <Attr value=\"a>b\">/data/A&amp;B/y</Attr>\r\n"
            + "  <biography>D:\\Media\\skipped</biography>\r\n"
            + "</ServerConfiguration>\r\n";

        var file = Path.Combine(Directory.CreateTempSubdirectory().FullName, "system.xml");
        File.WriteAllText(file, Input, new UTF8Encoding(false));

        Assert.Equal(3, XmlTextRewriter.RewriteFile(file, _rewriter));
        // GetString keeps the BOM as \uFEFF, so this also checks it was preserved.
        Assert.Equal(Want, Encoding.UTF8.GetString(File.ReadAllBytes(file)));
    }

    [Fact]
    public void DecodesEntitiesBeforeMatching()
    {
        var output = XmlTextRewriter.Rewrite("<p>D:\\Media\\Tom &amp; Jerry</p>", _rewriter, out var changed);
        Assert.Equal(1, changed);
        Assert.Equal("<p>/data/A&amp;B/Tom &amp; Jerry</p>", output);
    }

    [Fact]
    public void LeavesUnchangedFileUntouched()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory().FullName, "movie.nfo");
        File.WriteAllText(file, "<movie>\n  <title>Up</title>\n</movie>");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            // Any write attempt would throw on the read-only file.
            Assert.Equal(0, XmlTextRewriter.RewriteFile(file, _rewriter));
        }
        finally
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [Theory]
    [InlineData("iso-8859-1")]
    [InlineData("windows-1252")]
    public void KeepsTheDeclaredEncoding(string name)
    {
        var rewriter = new RootPathRewriter([new("/old", "/ne\u0142")], "/");
        var file = Path.Combine(Directory.CreateTempSubdirectory().FullName, "movie.nfo");
        File.WriteAllBytes(file, Encoding.Latin1.GetBytes($"<?xml version=\"1.0\" encoding=\"{name}\"?><m><t>Am\u00e9lie</t><p>/old/\u00e9</p></m>"));

        Assert.Equal(1, XmlTextRewriter.RewriteFile(file, rewriter));

        // The new path has a character that the encoding lacks.
        Assert.Equal(
            $"<?xml version=\"1.0\" encoding=\"{name}\"?><m><t>Am\u00e9lie</t><p>/ne&#322;/\u00e9</p></m>",
            Encoding.Latin1.GetString(File.ReadAllBytes(file)));
    }

    [Theory]
    [InlineData("/old/x", -1)]
    [InlineData("/other/x", 0)]
    public void LeavesFilesInAnotherEncodingUnchanged(string path, int want)
    {
        var rewriter = new RootPathRewriter([new("/old", "/new")], "/");
        var file = Path.Combine(Directory.CreateTempSubdirectory().FullName, "movie.nfo");
        var bytes = Encoding.Latin1.GetBytes($"<m><t>Am\u00e9lie</t><p>{path}</p></m>");
        File.WriteAllBytes(file, bytes);

        Assert.Equal(want, XmlTextRewriter.RewriteFile(file, rewriter));
        Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    [Fact]
    public void IgnoresAWrongUtf16Declaration()
    {
        var rewriter = new RootPathRewriter([new("/old", "/new")], "/");
        var file = Path.Combine(Directory.CreateTempSubdirectory().FullName, "movie.nfo");
        File.WriteAllText(file, "<?xml version=\"1.0\" encoding=\"utf-16\"?><p>/old/\u00e9</p>");

        Assert.Equal(1, XmlTextRewriter.RewriteFile(file, rewriter));
        Assert.Contains("<p>/new/\u00e9</p>", File.ReadAllText(file), StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesMalformedXml()
    {
        Assert.Null(XmlTextRewriter.Rewrite("<a>D:\\Media\\x</a><!-- open", _rewriter, out _));
    }
}
