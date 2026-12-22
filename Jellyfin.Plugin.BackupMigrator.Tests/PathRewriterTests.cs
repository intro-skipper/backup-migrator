using Jellyfin.Plugin.BackupMigrator.Migration;
using Xunit;

namespace Jellyfin.Plugin.BackupMigrator.Tests;

public class PathRewriterTests
{
    private static readonly RootPathRewriter _rewriter = new(
        [
            new(@"C:\ProgramData\Jellyfin\Server\config", "/config/config"),
            new(@"C:\ProgramData\Jellyfin\Server", "/config"),
            new(@"D:\Media", "/data/media/"),
            new(@"\\nas\share\Movies", "/data/movies"),
            new("/mnt/tv", "/data/tv"),
        ],
        "/");

    [Theory]
    // Windows paths match on every host OS.
    [InlineData(@"D:\Media\Movies\Up (2009)\Up.mkv", "/data/media/Movies/Up (2009)/Up.mkv")]
    [InlineData("D:/Media/Movies/Up.mkv", "/data/media/Movies/Up.mkv")]
    [InlineData(@"D:\Media", "/data/media/")]
    // Windows paths are case-insensitive; the remainder keeps its case.
    [InlineData(@"d:\media\Movies\Up.mkv", "/data/media/Movies/Up.mkv")]
    // Longest source wins regardless of the order given.
    [InlineData(@"C:\ProgramData\Jellyfin\Server\config\system.xml", "/config/config/system.xml")]
    [InlineData(@"C:\ProgramData\Jellyfin\Server\root\default", "/config/root/default")]
    [InlineData(@"\\nas\share\Movies\A.mkv", "/data/movies/A.mkv")]
    // A sibling with a common string prefix must not match.
    [InlineData(@"D:\Media2\x.mkv", @"D:\Media2\x.mkv")]
    // Linux paths stay case-sensitive.
    [InlineData("/mnt/tv/Show/S01E01.mkv", "/data/tv/Show/S01E01.mkv")]
    [InlineData("/mnt/TV/Show/S01E01.mkv", "/mnt/TV/Show/S01E01.mkv")]
    // Non-paths are left alone.
    [InlineData("Up (2009)", "Up (2009)")]
    public void RewritesPathPrefixes(string input, string want)
    {
        _rewriter.TryRewrite(input, out var got);
        Assert.Equal(want, got);
    }

    [Fact]
    public void UsesTargetSeparator()
    {
        var rewriter = new RootPathRewriter([new("/mnt/media", @"E:\Media")], @"\");
        Assert.True(rewriter.TryRewrite("/mnt/media/Movies/Up.mkv", out var got));
        Assert.Equal(@"E:\Media\Movies\Up.mkv", got);
    }

    [Theory]
    [InlineData("%AppDataPath%/playlists/x")]
    [InlineData("/config/root/default")]
    [InlineData("{\"a\":\"/config/x\"}")]
    public void IgnoresIdentityMappings(string input)
    {
        var rewriter = new RootPathRewriter([new("/config", "/config")], "/");
        Assert.False(rewriter.TryRewrite(input, out var got));
        Assert.Equal(input, got);
    }

    [Theory]
    [InlineData("/a/b", "/", "a/b", true)]
    [InlineData("C:/a", "C:", "a", true)]
    [InlineData("/a", "/a", ".", true)]
    [InlineData("/ab", "/a", "", false)]
    [InlineData("//nas/share/x", "//NAS/share", "x", true)]
    // "." is not a wildcard.
    [InlineData("Up (2009)", ".", "", false)]
    public void CutPathPrefix(string p, string baseDir, string wantRel, bool wantOk)
    {
        Assert.Equal(wantOk, PathUtil.CutPathPrefix(p, baseDir, out var rel));
        Assert.Equal(wantRel, rel);
    }

    [Theory]
    [InlineData("/config/metadata/library/83/833addde992893e93d0572907f8b4cad/poster.jpg", "/",
        "/config/metadata/library/c7/c7826854642018a0f7bcac2dfe9b2d63/poster.jpg")]
    [InlineData(@"C:\jf\metadata\library\83\833addde992893e93d0572907f8b4cad\poster.jpg", @"\",
        @"C:\jf\metadata\library\c7\c7826854642018a0f7bcac2dfe9b2d63\poster.jpg")]
    [InlineData("/config/data/833addde992893e93d0572907f8b4cad.json", "/",
        "/config/data/c7826854642018a0f7bcac2dfe9b2d63.json")]
    public void ReplacesIdInPath(string input, string separator, string want)
    {
        var rewriter = new IdPathRewriter(
            new Dictionary<string, string> { ["833addde992893e93d0572907f8b4cad"] = "c7826854642018a0f7bcac2dfe9b2d63" },
            separator);
        Assert.True(rewriter.TryReplaceIdInPath(input, out var got));
        Assert.Equal(want, got);
    }

    [Fact]
    public void IdRewriterUpdatesEmbeddedJson()
    {
        const string OldId = "833addde-9928-93e9-3d05-72907f8b4cad";
        const string NewId = "c7826854-6420-18a0-f7bc-ac2dfe9b2d63";
        var row = JsonText.Parse(
            "{\"Id\":\"11111111-2222-3333-4444-555555555555\",\"Data\":\"{\\\"PhysicalFolderIds\\\":[\\\"" + OldId + "\\\"],\\\"Ticks\\\":638000000000000001}\"}");
        var rewriter = new IdPathRewriter(new Dictionary<string, string> { [OldId] = NewId }, "/");

        Assert.Equal(1, JsonText.Rewrite(row, rewriter));
        Assert.Equal("{\"PhysicalFolderIds\":[\"" + NewId + "\"],\"Ticks\":638000000000000001}", (string?)row!["Data"]);
    }

    [Fact]
    public void JsonRoundTripKeepsOrderNumbersAndText()
    {
        const string Input = "{\"Ticks\":638000000000000001,\"Name\":\"<b>Tom & Jerry</b>\",\"Ratio\":1.50}";
        Assert.Equal(Input, JsonText.Serialize(JsonText.Parse(Input)));
    }

    [Theory]
    [InlineData(".", false)]
    [InlineData("Movies", false)]
    [InlineData("/mnt/media", true)]
    [InlineData(@"C:\Media", true)]
    [InlineData(@"\\nas\share", true)]
    [InlineData("%MetadataPath%", true)]
    public void SettingsRequireAbsoluteSources(string from, bool valid)
    {
        var settings = new MigrationSettings { Mappings = [new(from, "/data")] };
        Assert.Equal(valid, settings.Validate() is null);
    }
}
