using Jellyfin.Plugin.BackupMigrator.Services;
using Xunit;

namespace Jellyfin.Plugin.BackupMigrator.Tests;

public class InstallLayoutTests
{
    [Theory]
    [InlineData("/config", "/config/config", "Linux", true, true, "Docker, official image (jellyfin/jellyfin)")]
    [InlineData("/config/data", "/config", "Linux", true, false, "Docker, linuxserver.io image")]
    [InlineData("/var/lib/jellyfin", "/etc/jellyfin", "Linux", false, true, "Debian/Ubuntu package")]
    [InlineData("/var/lib/jellyfin", "/etc/jellyfin", "Linux", false, false, "Linux package")]
    [InlineData(@"c:\programdata\jellyfin\server", @"C:\ProgramData\Jellyfin\Server\config", "Windows", false, false, "Windows installer")]
    [InlineData(@"D:\jf", @"D:\jf\config", "Windows", false, false, "Windows with custom directories")]
    [InlineData("/data", "/data/config", "Linux", true, true, "Container with custom directories")]
    [InlineData("/home/a/.local/share/jellyfin", "/home/a/.config/jellyfin", "Linux", false, true, "Linux with custom directories")]
    public void GuessesInstall(string data, string config, string system, bool isContainer, bool isDebian, string want)
    {
        Assert.Equal(want, InstallLayout.Guess(data, config, system, isContainer, isDebian));
    }
}
