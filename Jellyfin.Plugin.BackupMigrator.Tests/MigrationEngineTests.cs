using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml.Linq;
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
            ["Config/encoding.xml"] = "<EncodingOptions><EncodingThreadCount>3</EncodingThreadCount></EncodingOptions>",
            ["Config/network.xml"] = "<NetworkConfiguration><InternalHttpPort>1234</InternalHttpPort></NetworkConfiguration>",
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

        // Reset by overwriting: a restore would keep a file that is only left out.
        var encoding = XDocument.Parse(files["Config/encoding.xml"]).Root!;
        Assert.Equal("EncodingOptions", encoding.Name.LocalName);
        Assert.Empty(encoding.Elements());
        Assert.Contains("1234", files["Config/network.xml"], StringComparison.Ordinal); // not selected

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
    public void MigratesCustomMetadataFolderAndJsonConfig()
    {
        const string Person = "MediaBrowser.Controller.Entities.Person";
        var dir = Directory.CreateTempSubdirectory().FullName;
        var oldId = ItemIds.JellyfinItemId(Person, "/meta/People/A/Al", "/config", false);
        var newId = ItemIds.JellyfinItemId(Person, "/newmeta/People/A/Al", "/config", false);
        WriteFile(
            Path.Combine(dir, "database", "BaseItems.json"),
            $"[{{\"Id\":\"{GuidAggregateRoot}\",\"Type\":\"{TypeAggregate}\",\"Path\":\"/config/root\"}},"
            + $"{{\"Id\":\"{oldId}\",\"Type\":\"{Person}\",\"Path\":\"%MetadataPath%/People/A/Al\"}}]");
        WriteFile(Path.Combine(dir, "database", "UserData.json"), $"[{{\"ItemId\":\"{oldId}\"}}]");
        WriteFile(Path.Combine(dir, "config", "system.xml"), "<ServerConfiguration><MetadataPath>/meta</MetadataPath></ServerConfiguration>");
        WriteFile(Path.Combine(dir, "config", "logging.json"), "{\n  \"path\": \"/logs/x.log\"\n}");

        var settings = new MigrationSettings { Mappings = [new("/meta", "/newmeta"), new("/logs", "/newlogs")] };
        new MigrationEngine(settings, NullMigrationLog.Instance).MigrateFolder(dir, CancellationToken.None);

        Assert.Equal($"[{{\"ItemId\":\"{newId}\"}}]", File.ReadAllText(Path.Combine(dir, "database", "UserData.json")));
        Assert.Contains(newId.ToString(), File.ReadAllText(Path.Combine(dir, "database", "BaseItems.json")), StringComparison.Ordinal);
        Assert.Contains("<MetadataPath>/newmeta</MetadataPath>", File.ReadAllText(Path.Combine(dir, "config", "system.xml")), StringComparison.Ordinal);
        var logging = File.ReadAllText(Path.Combine(dir, "config", "logging.json"));
        Assert.Contains("/newlogs/x.log", logging, StringComparison.Ordinal);
        Assert.Contains('\n', logging);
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

    [Fact]
    public void ReplacesLeftoverFilesAndWarnsAboutExcludedData()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var oldId = ItemIds.JellyfinItemId(TypeMovie, "/mnt/b/Up.mkv", string.Empty, false);
        var o = oldId.ToString("N");
        var n = ItemIds.JellyfinItemId(TypeMovie, "/mnt/a/Up.mkv", string.Empty, false).ToString("N");
        WriteFile(Path.Combine(dir, "database", "BaseItems.json"), $"[{{\"Id\":\"{oldId}\",\"Type\":\"{TypeMovie}\",\"Path\":\"/mnt/b/Up.mkv\"}}]");
        WriteFile(Path.Combine(dir, "metadata", "library", o[..2], o, "poster.jpg"), "current");
        WriteFile(Path.Combine(dir, "metadata", "library", n[..2], n, "poster.jpg"), "leftover");

        var log = new ListLog();
        var settings = new MigrationSettings { Mappings = [new("/mnt/b", "/mnt/a")], ExcludedItemData = ["trickplay images"] };
        new MigrationEngine(settings, log).MigrateFolder(dir, CancellationToken.None);

        Assert.Equal("current", File.ReadAllText(Path.Combine(dir, "metadata", "library", n[..2], n, "poster.jpg")));
        Assert.Contains(log.Lines, l => l.Contains("trickplay images", StringComparison.Ordinal));
    }

    [Fact]
    public void MovesLibraryOutOfTheDataDirectory()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var oldId = ItemIds.JellyfinItemId(TypeMovie, "/config/data/rec/a.ts", "/config", false);
        var newId = ItemIds.JellyfinItemId(TypeMovie, "/media/rec/a.ts", "/config", false);
        WriteFile(
            Path.Combine(dir, "database", "BaseItems.json"),
            $"[{{\"Id\":\"{GuidAggregateRoot}\",\"Type\":\"{TypeAggregate}\",\"Path\":\"/config/root\"}},"
            + $"{{\"Id\":\"{oldId}\",\"Type\":\"{TypeMovie}\",\"Path\":\"%AppDataPath%/rec/a.ts\"}}]");
        WriteFile(Path.Combine(dir, "root", "default", "Rec", "rec.mblink"), "%AppDataPath%/rec");

        var settings = new MigrationSettings { Mappings = [new("/config", "/config"), new("/config/data/rec", "/media/rec")] };
        new MigrationEngine(settings, NullMigrationLog.Instance).MigrateFolder(dir, CancellationToken.None);

        var items = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "database", "BaseItems.json")))!.AsArray();
        Assert.Equal("/media/rec/a.ts", (string?)items[1]!["Path"]);
        Assert.Equal(newId.ToString(), (string?)items[1]!["Id"]);
        Assert.Equal("/media/rec", File.ReadAllText(Path.Combine(dir, "root", "default", "Rec", "rec.mblink")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OutdatedMetadataItemsGiveWay(bool staleFirst)
    {
        // The metadata folder was /meta0 once and is moved back there.
        const string Person = "MediaBrowser.Controller.Entities.Person";
        var dir = Directory.CreateTempSubdirectory().FullName;
        var staleId = ItemIds.JellyfinItemId(Person, "/meta0/People/A/Al", "/config", true);
        var currentId = ItemIds.JellyfinItemId(Person, "/meta1/People/A/Al", "/config", true);
        string Item(Guid id, string name) => $"{{\"Id\":\"{id}\",\"Type\":\"{Person}\",\"Path\":\"%MetadataPath%/People/A/Al\",\"Name\":\"{name}\"}}";
        var (first, second) = staleFirst ? (Item(staleId, "stale"), Item(currentId, "current")) : (Item(currentId, "current"), Item(staleId, "stale"));
        WriteFile(
            Path.Combine(dir, "database", "BaseItems.json"),
            $"[{{\"Id\":\"{GuidAggregateRoot}\",\"Type\":\"{TypeAggregate}\",\"Path\":\"/config/root\"}},{first},{second}]");
        WriteFile(Path.Combine(dir, "database", "UserData.json"), $"[{{\"ItemId\":\"{staleId}\",\"N\":0}},{{\"ItemId\":\"{currentId}\",\"N\":1}}]");
        WriteFile(Path.Combine(dir, "config", "system.xml"), "<ServerConfiguration><MetadataPath>/meta1</MetadataPath></ServerConfiguration>");

        var settings = new MigrationSettings { Mappings = [new("/meta1", "/meta0")] };
        new MigrationEngine(settings, NullMigrationLog.Instance).MigrateFolder(dir, CancellationToken.None);

        var items = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "database", "BaseItems.json")))!.AsArray();
        Assert.Equal(2, items.Count);
        Assert.Equal("current", (string?)items[1]!["Name"]);
        Assert.Equal(staleId.ToString(), (string?)items[1]!["Id"]);
        Assert.Equal($"[{{\"ItemId\":\"{staleId}\",\"N\":1}}]", File.ReadAllText(Path.Combine(dir, "database", "UserData.json")));
    }

    [Fact]
    public void ReadOnlyFilesAndBackslashNamesSurviveOnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix permissions and file names
        }

        var dir = Directory.CreateTempSubdirectory().FullName;
        var input = Path.Combine(dir, "in.zip");
        var output = Path.Combine(dir, "out.zip");
        var id = ItemIds.JellyfinItemId(TypeMovie, "/old/Up.mkv", string.Empty, false);
        var o = id.ToString("N");
        var n = ItemIds.JellyfinItemId(TypeMovie, "/new/Up.mkv", string.Empty, false).ToString("N");
        WriteZip(input, new()
        {
            ["manifest.json"] = "{}",
            ["Database/BaseItems.json"] = $"[{{\"Id\":\"{id}\",\"Type\":\"{TypeMovie}\",\"Path\":\"/old/Up.mkv\"}}]",
            [$"Data/metadata/library/{o[..2]}/{o}/a\\b.nfo"] = "<p>/old/x</p>",
        });
        using (var zip = ZipFile.Open(input, ZipArchiveMode.Update))
        {
            foreach (var entry in zip.Entries)
            {
                entry.ExternalAttributes = Convert.ToInt32("100444", 8) << 16;
            }
        }

        var settings = new MigrationSettings { Mappings = [new("/old", "/new")] };
        new MigrationEngine(settings, NullMigrationLog.Instance).Run(input, Path.Combine(dir, "work"), output, CancellationToken.None);

        Assert.Equal("<p>/new/x</p>", ReadZip(output)[$"Data/metadata/library/{n[..2]}/{n}/a\\b.nfo"]);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(dir, "work")));
    }

    private sealed class ListLog : IMigrationLog
    {
        public List<string> Lines { get; } = [];

        public void Info(string message) => Lines.Add(message);

        public void Warn(string message) => Lines.Add(message);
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
