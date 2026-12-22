using System.IO.Compression;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.BackupMigrator.Migration;
using Xunit;
using static Jellyfin.Plugin.BackupMigrator.Tests.ItemIdsTests;

namespace Jellyfin.Plugin.BackupMigrator.Tests;

public class MigrationEngineTests
{
    private const string Pdp = @"C:\ProgramData\Jellyfin\Server";

    [Fact]
    public void MigratesWholeBackup()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var input = Path.Combine(dir, "backup.zip");
        var output = Path.Combine(dir, "backup-migrated.zip");
        var oldN = Guid.Parse(GuidMovieWin).ToString("N");
        var newN = Guid.Parse(GuidMovieLinux).ToString("N");

        // Trickplay and subtitle folders are named after the ID in "D" format,
        // below a folder named after its first two characters.
        var oldD = Guid.Parse(GuidMovieWin).ToString("D");
        var newD = Guid.Parse(GuidMovieLinux).ToString("D");

        WriteZip(input, new()
        {
            ["manifest.json"] = "{\"ServerVersion\":\"12.4.0\",\"BackupEngineVersion\":\"0.2.0\",\"DateCreated\":\"2026-01-01T00:00:00Z\",\"DatabaseTables\":[\"BaseItems\"]}",
            ["Database/BaseItems.json"] =
                "[{\"Id\":\"" + GuidAggregateRoot + "\",\"Type\":\"" + TypeAggregate + "\",\"Path\":" + Json(Pdp + @"\root") + "},"
                + "{\"Id\":\"" + GuidMovieWin + "\",\"Type\":\"" + TypeMovie + "\",\"Path\":" + Json(@"D:\Media\Movies\Up (2009)\Up.mkv")
                + ",\"RunTimeTicks\":638000000000000001}]",
            ["Root/default/Movies/Movies.mblink"] = @"D:\Media\Movies",
            ["Config/encoding.xml"] = "<EncodingOptions />",
            [$"Data/metadata/library/{oldN[..2]}/{oldN}/movie.nfo"] = "<movie><path>D:\\Media\\Movies\\Up (2009)\\Up.mkv</path></movie>",
            [$"Data/metadata/library/{oldN[..2]}/{oldN}/poster.jpg"] = "jpg",
            [$"Data/trickplay/{oldD[..2]}/{oldD}/320 - 10x10/0.jpg"] = "tile",
            [$"Data/subtitles/{oldD[..2]}/{oldD}/2.srt"] = "srt",
        });

        var settings = new MigrationSettings
        {
            Mappings = [new(Pdp, "/config"), new(@"D:\Media\Movies", "/data/movies")],
        };
        new MigrationEngine(settings, NullMigrationLog.Instance).Run(input, Path.Combine(dir, "work"), output, CancellationToken.None);

        var files = ReadZip(output);
        Assert.Equal("12.4.0", (string?)JsonNode.Parse(files["manifest.json"])!["ServerVersion"]);
        Assert.Equal("/data/movies", files["Root/default/Movies/Movies.mblink"]);
        Assert.DoesNotContain("Config/encoding.xml", files.Keys);

        var items = JsonNode.Parse(files["Database/BaseItems.json"])!.AsArray();
        Assert.Equal("/config/root", (string?)items[0]!["Path"]);
        Assert.Equal(GuidAggregateRoot, (string?)items[0]!["Id"]); // under the data directory: unchanged
        Assert.Equal(GuidMovieLinux, (string?)items[1]!["Id"]);
        Assert.Equal("/data/movies/Up (2009)/Up.mkv", (string?)items[1]!["Path"]);
        Assert.Contains("\"RunTimeTicks\":638000000000000001", files["Database/BaseItems.json"], StringComparison.Ordinal);

        var folder = $"Data/metadata/library/{newN[..2]}/{newN}/";
        Assert.Equal("jpg", files[folder + "poster.jpg"]);
        Assert.Equal("<movie><path>/data/movies/Up (2009)/Up.mkv</path></movie>", files[folder + "movie.nfo"]);
        Assert.Equal("tile", files[$"Data/trickplay/{newD[..2]}/{newD}/320 - 10x10/0.jpg"]);
        Assert.Equal("srt", files[$"Data/subtitles/{newD[..2]}/{newD}/2.srt"]);
        Assert.DoesNotContain(files.Keys, k => k.Contains(oldN, StringComparison.Ordinal));
        Assert.DoesNotContain(files.Keys, k => k.Contains(oldD, StringComparison.Ordinal));
    }

    [Fact]
    public void SwappedLibrariesKeepTheirFiles()
    {
        // Each movie's new path is the other's old path, so each new ID is the
        // other's old ID; renaming one file at a time would overwrite the other.
        var dir = Directory.CreateTempSubdirectory().FullName;
        const string PathA = "/mnt/a/Up.mkv";
        const string PathB = "/mnt/b/Up.mkv";
        var idA = ItemIds.JellyfinItemId(TypeMovie, PathA, string.Empty, false);
        var idB = ItemIds.JellyfinItemId(TypeMovie, PathB, string.Empty, false);
        var a = idA.ToString("N");
        var b = idB.ToString("N");

        Directory.CreateDirectory(Path.Combine(dir, "database"));
        File.WriteAllText(
            Path.Combine(dir, "database", "BaseItems.json"),
            $"[{{\"Id\":\"{idA}\",\"Type\":\"{TypeMovie}\",\"Path\":\"{PathA}\"}},{{\"Id\":\"{idB}\",\"Type\":\"{TypeMovie}\",\"Path\":\"{PathB}\"}}]");
        WriteFile(Path.Combine(dir, "metadata", "library", a[..2], a, "poster.jpg"), "A");
        WriteFile(Path.Combine(dir, "metadata", "library", b[..2], b, "poster.jpg"), "B");

        var settings = new MigrationSettings { Mappings = [new("/mnt/a", "/mnt/b"), new("/mnt/b", "/mnt/a")] };
        new MigrationEngine(settings, NullMigrationLog.Instance).MigrateFolder(dir, CancellationToken.None);

        // Movie A now lives at B's old path, so it has B's old ID, and its poster moved with it.
        Assert.Equal("A", File.ReadAllText(Path.Combine(dir, "metadata", "library", b[..2], b, "poster.jpg")));
        Assert.Equal("B", File.ReadAllText(Path.Combine(dir, "metadata", "library", a[..2], a, "poster.jpg")));
    }

    private static string Json(string s) => JsonValue.Create(s).ToJsonString();

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void WriteZip(string path, Dictionary<string, string> files)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(content);
        }
    }

    private static Dictionary<string, string> ReadZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }
}
