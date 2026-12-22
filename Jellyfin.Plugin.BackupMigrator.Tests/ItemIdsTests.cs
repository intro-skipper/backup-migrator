using Jellyfin.Plugin.BackupMigrator.Migration;
using Xunit;

namespace Jellyfin.Plugin.BackupMigrator.Tests;

public class ItemIdsTests
{
    // Reference GUIDs computed with .NET:
    // new Guid(MD5.HashData(Encoding.Unicode.GetBytes(type + key))).ToString()
    internal const string GuidAggregateRoot = "f27caa37-e514-2225-cced-ed48f6553502"; // AggregateFolder + `root`
    internal const string GuidCollectionRoot = "f137a2dd-21bb-c1b9-9aa5-c0f6bf02a805"; // CollectionFolder + `root\default\Movies`
    internal const string GuidMovieWin = "da307343-2bc3-d6c4-36fe-c62eeb7ed7ce"; // Movie + `D:\Media\Movies\Up (2009)\Up.mkv`
    internal const string GuidMovieLinux = "c7826854-64c7-18a0-f7bc-ac2dfe9b2d63"; // Movie + `/data/movies/Up (2009)/Up.mkv`
    internal const string GuidMovieWinLower = "d94b89d4-1632-4a7d-254d-aebdd6d5d235";
    internal const string GuidMovieLinuxLower = "a9a84881-beae-82e7-4cae-484695f894aa";

    internal const string TypeAggregate = "MediaBrowser.Controller.Entities.AggregateFolder";
    internal const string TypeCollection = "MediaBrowser.Controller.Entities.CollectionFolder";
    internal const string TypeMovie = "MediaBrowser.Controller.Entities.Movies.Movie";
    internal const string TypeSeason = "MediaBrowser.Controller.Entities.TV.Season";

    private const string Pdp = @"C:\ProgramData\Jellyfin\Server";

    [Theory]
    [InlineData(TypeAggregate, Pdp + @"\root", Pdp, false, GuidAggregateRoot)]
    [InlineData(TypeAggregate, "/config/root", "/config", false, GuidAggregateRoot)]
    [InlineData(TypeCollection, Pdp + @"\root\default\Movies", Pdp, false, GuidCollectionRoot)]
    [InlineData(TypeCollection, "/config/root/default/Movies", "/config", false, GuidCollectionRoot)]
    [InlineData(TypeMovie, @"D:\Media\Movies\Up (2009)\Up.mkv", Pdp, false, GuidMovieWin)]
    [InlineData(TypeMovie, @"D:\Media\Movies\Up (2009)\Up.mkv", Pdp, true, GuidMovieWinLower)]
    [InlineData(TypeMovie, "/data/movies/Up (2009)/Up.mkv", "", false, GuidMovieLinux)]
    public void JellyfinItemIdMatchesServer(string type, string key, string pdp, bool lower, string want)
    {
        Assert.Equal(want, ItemIds.JellyfinItemId(type, key, pdp, lower).ToString());
    }

    [Fact]
    public void ComputeIdMapsRemapsOnlyPathDerivedIds()
    {
        BaseItemRow[] oldRows =
        [
            new(GuidAggregateRoot, TypeAggregate, Pdp + @"\root"),
            new(GuidCollectionRoot, TypeCollection, Pdp + @"\root\default\Movies"),
            new(GuidMovieWin, TypeMovie, @"D:\Media\Movies\Up (2009)\Up.mkv"),
            // Not derived from the path (series ID + season number).
            new("11111111-2222-3333-4444-555555555555", TypeSeason, @"D:\Media\Shows\X\Season 1"),
            // Virtual paths are never remapped.
            new("66666666-7777-8888-9999-000000000000", TypeMovie, "%MetadataPath%/People/A"),
            new("not-a-guid", TypeMovie, @"D:\Media\Movies\Broken.mkv"),
        ];
        BaseItemRow[] newRows =
        [
            new(GuidAggregateRoot, TypeAggregate, "/config/root"),
            new(GuidCollectionRoot, TypeCollection, "/config/root/default/Movies"),
            new(GuidMovieWin, TypeMovie, "/data/movies/Up (2009)/Up.mkv"),
            new("11111111-2222-3333-4444-555555555555", TypeSeason, "/data/shows/X/Season 1"),
            new("66666666-7777-8888-9999-000000000000", TypeMovie, "%MetadataPath%/People/A"),
            new("not-a-guid", TypeMovie, "/data/movies/Broken.mkv"),
        ];

        var maps = ItemIds.ComputeIdMaps(oldRows, newRows, NullMigrationLog.Instance);

        Assert.Equal(new Dictionary<string, string> { [GuidMovieWin] = GuidMovieLinux }, maps.GuidDashed);
        Assert.Equal(GuidMovieLinux.Replace("-", string.Empty), maps.GuidPlain[GuidMovieWin.Replace("-", string.Empty)]);
    }

    [Fact]
    public void ComputeIdMapsKeepsCaseInsensitiveIds()
    {
        BaseItemRow[] oldRows = [new(GuidMovieWinLower, TypeMovie, @"D:\Media\Movies\Up (2009)\Up.mkv")];
        BaseItemRow[] newRows = [new(GuidMovieWinLower, TypeMovie, "/data/movies/Up (2009)/Up.mkv")];

        var maps = ItemIds.ComputeIdMaps(oldRows, newRows, NullMigrationLog.Instance);

        Assert.Equal(GuidMovieLinuxLower, maps.GuidDashed[GuidMovieWinLower]);
    }

    [Fact]
    public void ComputeIdMapsRejectsCollisions()
    {
        // Two movies mapped onto one target path would share an ID.
        BaseItemRow[] oldRows =
        [
            new(GuidMovieWin, TypeMovie, @"D:\Media\Movies\Up (2009)\Up.mkv"),
            new(GuidMovieLinux, TypeMovie, "/data/movies/Up (2009)/Up.mkv"),
        ];
        BaseItemRow[] newRows =
        [
            new(GuidMovieWin, TypeMovie, "/data/movies/Up (2009)/Up.mkv"),
            new(GuidMovieLinux, TypeMovie, "/data/movies/Up (2009)/Up.mkv"),
        ];

        var e = Assert.Throws<InvalidOperationException>(() => ItemIds.ComputeIdMaps(oldRows, newRows, NullMigrationLog.Instance));
        Assert.Contains("same ID", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    // A metadata folder outside the data directory takes part in the ID.
    [InlineData("/meta", "/newmeta", "%MetadataPath%/People/A/Al", "%MetadataPath%/People/A/Al", "/meta/People/A/Al", "/newmeta/People/A/Al")]
    [InlineData("/meta", @"E:\Meta", "%MetadataPath%/People/A/Al", @"%MetadataPath%\People\A\Al", "/meta/People/A/Al", @"E:\Meta\People\A\Al")]
    // A trailing separator in the setting ends up in the placeholder.
    [InlineData("/meta/", "/newmeta/", "%MetadataPath%People/A/Al", "%MetadataPath%People/A/Al", "/meta/People/A/Al", "/newmeta/People/A/Al")]
    // The default folder lies in the data directory: moving that changes nothing.
    [InlineData("", "", "%MetadataPath%/People/A/Al", "%MetadataPath%/People/A/Al", "/config/metadata/People/A/Al", "/new/metadata/People/A/Al")]
    [InlineData("", "/newmeta", "%MetadataPath%/People/A/Al", "%MetadataPath%/People/A/Al", "/config/metadata/People/A/Al", "/newmeta/People/A/Al")]
    public void MetadataItemIdsFollowTheMetadataFolder(
        string oldMeta, string newMeta, string oldStored, string newStored, string oldFull, string newFull)
    {
        const string Person = "MediaBrowser.Controller.Entities.Person";
        var oldId = ItemIds.JellyfinItemId(Person, oldFull, "/config", true);
        var newId = ItemIds.JellyfinItemId(Person, newFull, "/new", true);

        var maps = ItemIds.ComputeIdMaps(
            [new(GuidAggregateRoot, TypeAggregate, "/config/root"), new(oldId.ToString(), Person, oldStored)],
            [new(GuidAggregateRoot, TypeAggregate, "/new/root"), new(oldId.ToString(), Person, newStored)],
            NullMigrationLog.Instance,
            oldMeta,
            newMeta);

        Assert.Equal(newId, maps.GuidDashed.TryGetValue(oldId.ToString(), out var mapped) ? Guid.Parse(mapped) : oldId);
    }

    [Theory]
    [InlineData("_namedview_livetv")]
    [InlineData("_namedview_Live TV")]
    public void NamedViewIdsFollowTheMetadataFolder(string suffix)
    {
        var oldId = ItemIds.JellyfinItemId(ItemIds.UserViewType, "/meta/views/livetv" + suffix, "/config", false);
        var newId = ItemIds.JellyfinItemId(ItemIds.UserViewType, "/newmeta/views/livetv" + suffix, "/config", false);
        BaseItemRow[] rows = [new(oldId.ToString(), ItemIds.UserViewType, "%MetadataPath%/views/livetv", "Live TV")];

        var maps = ItemIds.ComputeIdMaps(rows, rows, NullMigrationLog.Instance, "/meta", "/newmeta");

        Assert.Equal(newId.ToString(), maps.GuidDashed[oldId.ToString()]);
    }

    [Fact]
    public void LowerCasePathsKeepCaseSensitiveIds()
    {
        // Both key variants match a lower-case path; the case-sensitive one wins.
        var oldId = ItemIds.JellyfinItemId(TypeMovie, "/old/up.mkv", string.Empty, false);
        var newId = ItemIds.JellyfinItemId(TypeMovie, "/New/up.mkv", string.Empty, false);

        var maps = ItemIds.ComputeIdMaps(
            [new(oldId.ToString(), TypeMovie, "/old/up.mkv")],
            [new(oldId.ToString(), TypeMovie, "/New/up.mkv")],
            NullMigrationLog.Instance);

        Assert.Equal(newId.ToString(), maps.GuidDashed[oldId.ToString()]);
    }

    [Theory]
    [InlineData(TypeMovie, "/old/up.mkv", "/New/up.mkv", true, false)]
    [InlineData(TypeMovie, "/old/up.mkv", "/New/up.mkv", false, true)]
    // People use case-insensitive IDs even when other items do not.
    [InlineData("MediaBrowser.Controller.Entities.Person", "%MetadataPath%/people/a", "%MetadataPath%/people/a", true, true)]
    public void SettingsDecideTheIdVariantOfLowerCasePaths(string type, string oldPath, string newPath, bool caseSensitive, bool wantLower)
    {
        static string Full(string p, string meta) => p.Replace("%MetadataPath%", meta, StringComparison.Ordinal);
        var oldId = ItemIds.JellyfinItemId(type, Full(oldPath, "/meta"), string.Empty, false);
        var newId = ItemIds.JellyfinItemId(type, Full(newPath, "/NewMeta"), string.Empty, wantLower);

        var maps = ItemIds.ComputeIdMaps(
            [new(oldId.ToString(), type, oldPath)],
            [new(oldId.ToString(), type, newPath)],
            NullMigrationLog.Instance,
            "/meta",
            "/NewMeta",
            caseSensitive);

        Assert.Equal(newId.ToString(), maps.GuidDashed[oldId.ToString()]);
    }

    [Theory]
    [InlineData(@"C:\ProgramData\Jellyfin\Server\root", @"C:\ProgramData\Jellyfin\Server")]
    [InlineData("/config/root", "/config")]
    [InlineData("/config/root/", "/config")]
    [InlineData("/config/other", "")]
    public void FindProgramDataPath(string rootPath, string want)
    {
        Assert.Equal(want, ItemIds.FindProgramDataPath([new BaseItemRow(string.Empty, TypeAggregate, rootPath)]));
    }
}
