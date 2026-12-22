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

    [Theory]
    // Odd numbers, escapes and null rows stay as they are; -1 removes a row.
    [InlineData("[ {\"a\":1.50,\"b\":638000000000000001},null,\"\\u00fc\",-1,[] ]", "[{\"a\":1.50,\"b\":638000000000000001},null,\"\u00fc\",[]]", 1)]
    // Nothing to change: not even the layout.
    [InlineData("[ 1, 2 ]", "[ 1, 2 ]", 0)]
    [InlineData("[]", "[]", 0)]
    // Damaged after a row that would change: the file must stay whole.
    [InlineData("[-1,{\"a\":1},{\"a\"", null, 0)]
    public void RewritesTablesRowByRow(string input, string? want, int changes)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var file = Path.Combine(dir, "t.json");
            File.WriteAllText(file, input);
            Assert.True(JsonText.IsArray(file));
            int Run() => JsonText.RewriteArray(file, row => row?.ToJsonString() == "-1" ? null : 0, CancellationToken.None);
            if (want is null)
            {
                Assert.ThrowsAny<System.Text.Json.JsonException>(() => Run());
            }
            else
            {
                Assert.Equal(changes, Run());
            }

            Assert.Equal(want ?? input, File.ReadAllText(file));
            Assert.Equal([file], Directory.GetFiles(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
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

    [Theory]
    [InlineData("833addde-9928-93e9-3d05-72907f8b4cad001005", "c7826854-6420-18a0-f7bc-ac2dfe9b2d63001005")]
    [InlineData("833addde-9928-93e9-3d05-72907f8b4cad001", "c7826854-6420-18a0-f7bc-ac2dfe9b2d63001")]
    [InlineData("833addde992893e93d0572907f8b4cad-001", "c7826854642018a0f7bcac2dfe9b2d63-001")]
    // Anything else after the ID is not one of Jellyfin's keys.
    [InlineData("833addde-9928-93e9-3d05-72907f8b4cad-extra", "833addde-9928-93e9-3d05-72907f8b4cad-extra")]
    [InlineData("833addde992893e93d0572907f8b4cad001", "833addde992893e93d0572907f8b4cad001")]
    public void ReplacesIdInSeriesKeys(string input, string want)
    {
        var rewriter = new IdPathRewriter(
            new Dictionary<string, string>
            {
                ["833addde-9928-93e9-3d05-72907f8b4cad"] = "c7826854-6420-18a0-f7bc-ac2dfe9b2d63",
                ["833addde992893e93d0572907f8b4cad"] = "c7826854642018a0f7bcac2dfe9b2d63",
            },
            "/");
        rewriter.TryRewrite(input, out var got);
        Assert.Equal(want, got);
    }

    [Theory]
    // Official Docker image to Debian package: config lies inside data.
    [InlineData("/config/config/users/a/profile.png", "/etc/jellyfin/users/a/profile.png")]
    [InlineData("/config/log/x.log", "/var/log/jellyfin/x.log")]
    [InlineData("/config/root/default", "/var/lib/jellyfin/root/default")]
    [InlineData("/cache", "/var/cache/jellyfin")]
    public void SplitsNestedServerDirectories(string input, string want)
    {
        var rewriter = new RootPathRewriter(
            [
                new("/config", "/var/lib/jellyfin"),
                new("/config/config", "/etc/jellyfin"),
                new("/cache", "/var/cache/jellyfin"),
                new("/config/log", "/var/log/jellyfin"),
            ],
            "/");
        Assert.True(rewriter.TryRewrite(input, out var got));
        Assert.Equal(want, got);
    }

    [Theory]
    // The library in the data directory has a mapping of its own.
    [InlineData("%AppDataPath%/livetv/recordings/a.ts", "/media/recordings/a.ts")]
    [InlineData("%AppDataPath%/livetv/recordings", "/media/recordings")]
    // Everything else moves with the placeholder.
    [InlineData("%AppDataPath%/livetv/x", "%AppDataPath%/livetv/x")]
    [InlineData("%AppDataPath%/kept/a.mkv", "%AppDataPath%/kept/a.mkv")]
    [InlineData("%MetadataPath%/People/A/Al", "%MetadataPath%/People/A/Al")]
    // Jellyfin replaces plain text, so siblings get the placeholder too.
    [InlineData("%AppDataPath%2/movies/a.mkv", "/media/movies/a.mkv")]
    [InlineData("%AppDataPath%3/a.mkv", "%AppDataPath%3/a.mkv")]
    public void MapsFoldersInsideTheDataDirectory(string input, string want)
    {
        var rewriter = new RootPathRewriter(
            [
                new("/config", "/srv/jf"),
                new("/config/data/livetv/recordings", "/media/recordings"),
                new("/config/data/kept", "/srv/jf/data/kept"),
                new("/config/data2/movies", "/media/movies"),
            ],
            "/",
            source: new("/config", string.Empty));
        rewriter.TryRewrite(input, out var got);
        Assert.Equal(want, got);
    }

    [Theory]
    [InlineData("/meta", "%MetadataPath%/People/A/Al", "%MetadataPath%/People/A/Al")]
    [InlineData("/meta/", "%MetadataPath%People/A/Al", "%MetadataPath%People/A/Al")]
    [InlineData("/meta", "%MetadataPath%/library/x.jpg", "/elsewhere/x.jpg")]
    public void KeepsCustomMetadataPlaceholder(string metadata, string input, string want)
    {
        var rewriter = new RootPathRewriter(
            [new("/config", "/config"), new("/meta", "/newmeta"), new("/meta/library", "/elsewhere")],
            "/",
            source: new("/config", metadata));
        rewriter.TryRewrite(input, out var got);
        Assert.Equal(want, got);
    }

    [Fact]
    public void VirtualPathsFromWindowsUseTheTargetSeparator()
    {
        var rewriter = new RootPathRewriter([new(@"C:\jf", "/config"), new(@"C:\jf\data\rec", "/rec")], "/", source: new(@"C:\jf", string.Empty));
        Assert.True(rewriter.TryRewrite(@"%AppDataPath%\playlists\x", out var got));
        Assert.Equal("%AppDataPath%/playlists/x", got);
        Assert.True(rewriter.TryRewrite(@"%AppDataPath%\rec\x.ts", out got));
        Assert.Equal("/rec/x.ts", got);
    }

    [Theory]
    [InlineData("/media/AC\\DC/Back.flac", "/data/AC\\DC/Back.flac")]
    [InlineData("/same/AC\\DC/Back.flac", "/same/AC\\DC/Back.flac")]
    public void KeepsBackslashesInLinuxNames(string input, string want)
    {
        var rewriter = new RootPathRewriter([new("/media", "/data"), new("/same", "/same")], "/", source: new("/config", string.Empty));
        rewriter.TryRewrite(input, out var got);
        Assert.Equal(want, got);
    }

    [Theory]
    [InlineData("833addde-9928-93e9-3d05-72907f8b4cad,11111111-2222-3333-4444-555555555555", "c7826854-6420-18a0-f7bc-ac2dfe9b2d63,11111111-2222-3333-4444-555555555555")]
    [InlineData("11111111-2222-3333-4444-555555555555,833addde-9928-93e9-3d05-72907f8b4cad", "11111111-2222-3333-4444-555555555555,c7826854-6420-18a0-f7bc-ac2dfe9b2d63")]
    [InlineData("833addde-9928-93e9-3d05-72907f8b4cad,Movies", "833addde-9928-93e9-3d05-72907f8b4cad,Movies")]
    public void ReplacesIdsInLists(string input, string want)
    {
        var rewriter = new IdPathRewriter(
            new Dictionary<string, string> { ["833addde-9928-93e9-3d05-72907f8b4cad"] = "c7826854-6420-18a0-f7bc-ac2dfe9b2d63" },
            "/");
        rewriter.TryRewrite(input, out var got);
        Assert.Equal(want, got);
    }

    [Fact]
    public void RepeatedPropertyNamesAreLeftAlone()
    {
        const string Input = "{\"p\":\"/mnt/tv\",\"p\":\"/mnt/tv\"}";
        Assert.False(_rewriter.TryRewrite(Input, out var got));
        Assert.Equal(Input, got);
    }

    [Fact]
    public void KeepsTrailingSeparator()
    {
        Assert.True(_rewriter.TryRewrite("/mnt/tv/", out var got));
        Assert.Equal("/data/tv/", got);
    }

    [Fact]
    public void ReportsUnmatchedPathsButNotTheLogPlaceholder()
    {
        var unmatched = new List<string>();
        var rewriter = new RootPathRewriter([new("/a", "/b")], "/", unmatched.Add);
        rewriter.TryRewrite("%JELLYFIN_LOG_DIR%//log_.log", out _);
        rewriter.TryRewrite("/var/log/x.log", out _);
        Assert.Equal(["/var/log/x.log"], unmatched);
    }

    [Fact]
    public void UncoveredSkipsFoldersInsideOthers()
    {
        Assert.Equal(
            ["/etc/jellyfin", "/var/cache/jellyfin"],
            PathUtil.Uncovered(
                ["/etc/jellyfin", "/var/lib/jellyfin/metadata", null, "", "/var/cache/jellyfin", "/etc/jellyfin/x", "/media/tv"],
                ["/var/lib/jellyfin", "/media/tv"]));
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
    [InlineData("/data", "/", true)]
    [InlineData("%AppDataPath%/x", "/", true)]
    [InlineData("data/movies", "/", false)]
    [InlineData(@"D:\Media", "/", false)]
    [InlineData(@"D:\Media", "\\", true)]
    [InlineData("D:/Media", "\\", true)]
    [InlineData("D:", "\\", true)]
    [InlineData(@"\\nas\share", "\\", true)]
    [InlineData("D:Media", "\\", false)]
    [InlineData("/media/movies", "\\", false)]
    public void SettingsRequireTargetsInTheChosenStyle(string to, string separator, bool valid)
    {
        var settings = new MigrationSettings { Mappings = [new("/a", to)], TargetPathSeparator = separator };
        Assert.Equal(valid, settings.Validate() is null);
    }

    [Theory]
    [InlineData(@"D:\Media", @"d:\media\", "/a", "/b", false)]
    [InlineData(@"D:\Media", @"d:\media", "/a", "/a/", true)]
    [InlineData("/media", "/media/", "/a", "/b", false)]
    [InlineData("/media", "/Media", "/a", "/b", true)]
    public void SettingsRejectConflictingSpellings(string from1, string from2, string to1, string to2, bool valid)
    {
        var settings = new MigrationSettings { Mappings = [new(from1, to1), new(from2, to2)] };
        Assert.Equal(valid, settings.Validate() is null);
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
