using Jellyfin.Plugin.BackupMigrator.Migration;
using Xunit;

namespace Jellyfin.Plugin.BackupMigrator.Tests;

public class SecretTests
{
    [Fact]
    public void SecretsAreNeitherChangedNorReported()
    {
        var reported = new List<string>();
        var rewriter = new RootPathRewriter([new("/a", "/b")], "/", reported.Add);

        const string Xml = "<c><CertificatePassword>/a/pw</CertificatePassword><Password>/pw</Password><Path>/a/x</Path><Other>/y</Other></c>";
        Assert.Equal(Xml.Replace("/a/x", "/b/x", StringComparison.Ordinal), XmlTextRewriter.Rewrite(Xml, rewriter, out var changed));
        Assert.Equal(1, changed);

        var row = JsonText.Parse("""{"Password":"/a/pw","AccessToken":"/t","Data":"{\"ApiKey\":\"/k\",\"Path\":\"/a/x\"}","Path":"/z"}""");
        Assert.Equal(1, JsonText.Rewrite(row, rewriter));
        Assert.Contains("/a/pw", row!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(["/y", "/z"], reported);
    }
}
