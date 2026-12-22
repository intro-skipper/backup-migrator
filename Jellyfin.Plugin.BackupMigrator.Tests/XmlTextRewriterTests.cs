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

    [Fact]
    public void RefusesMalformedXml()
    {
        Assert.Null(XmlTextRewriter.Rewrite("<a>D:\\Media\\x</a><!-- open", _rewriter, out _));
    }
}
