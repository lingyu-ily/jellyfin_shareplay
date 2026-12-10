using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Model.Updates;
using Xunit;

namespace Jellyfin.Plugin.SharePlay.Tests;

public sealed class PluginRepositoryManifestTests
{
    private static readonly JsonSerializerOptions JellyfinManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public void MetaJson_AndManifestJson_MatchPluginGuidTargetAbiAndZipChecksum()
    {
        var repoRoot = ResolveRepoRoot();
        var metaPath = Path.Combine(repoRoot, "src", "Jellyfin.Plugin.SharePlay", "meta.json");
        var manifestPath = Path.Combine(repoRoot, "manifest.json");

        Assert.True(File.Exists(metaPath), $"meta.json not found at {metaPath}");
        Assert.True(File.Exists(manifestPath), $"manifest.json not found at {manifestPath}");

        using var metaDoc = JsonDocument.Parse(File.ReadAllText(metaPath));
        var meta = metaDoc.RootElement;

        var version = meta.GetProperty("version").GetString();
        Assert.Equal(Plugin.PluginId.ToString(), meta.GetProperty("guid").GetString());
        Assert.Equal("SharePlay", meta.GetProperty("name").GetString());
        Assert.Equal("12.4.0.0", meta.GetProperty("targetAbi").GetString());
        Assert.Contains("Jellyfin.Plugin.SharePlay.dll", meta.GetProperty("assemblies").EnumerateArray().Select(e => e.GetString()));

        using var manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var pluginEntry = manifestDoc.RootElement[0];
        Assert.Equal(Plugin.PluginId.ToString(), pluginEntry.GetProperty("guid").GetString());
        Assert.Equal("SharePlay", pluginEntry.GetProperty("name").GetString());

        var latestVersion = pluginEntry.GetProperty("versions")[0];
        Assert.Equal(version, latestVersion.GetProperty("version").GetString());
        Assert.Equal("12.4.0.0", latestVersion.GetProperty("targetAbi").GetString());

        var zipPath = Path.Combine(repoRoot, "releases", $"jellyfin-shareplay_{version}.zip");
        Assert.True(File.Exists(zipPath), $"Release zip not found at {zipPath}");

        using (var md5 = MD5.Create())
        using (var stream = File.OpenRead(zipPath))
        {
            var actualMd5 = Convert.ToHexString(md5.ComputeHash(stream)).ToLowerInvariant();
            Assert.Equal(actualMd5, latestVersion.GetProperty("checksum").GetString());
        }

        using var archive = ZipFile.OpenRead(zipPath);
        var entryNames = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Jellyfin.Plugin.SharePlay.dll", entryNames);
        Assert.Contains("meta.json", entryNames);
    }

    [Fact]
    public void ManifestJson_DeserializesIntoJellyfinPackageInfoAndMatchesGitHubRawUrl()
    {
        var repoRoot = ResolveRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "manifest.json");
        var manifestJson = File.ReadAllText(manifestPath);

        var packages = JsonSerializer.Deserialize<PackageInfo[]>(manifestJson, JellyfinManifestJsonOptions);

        Assert.NotNull(packages);
        Assert.Single(packages);

        var pkg = packages[0];
        Assert.Equal(Plugin.PluginId, pkg.Id);
        Assert.Equal("SharePlay", pkg.Name);
        Assert.Equal("lingyu-ily", pkg.Owner);
        Assert.Equal("General", pkg.Category);
        Assert.NotEmpty(pkg.Versions);

        var metaPath = Path.Combine(repoRoot, "src", "Jellyfin.Plugin.SharePlay", "meta.json");
        using var metaDoc = JsonDocument.Parse(File.ReadAllText(metaPath));
        var expectedVersion = metaDoc.RootElement.GetProperty("version").GetString();

        var latest = pkg.Versions[0];
        Assert.Equal(expectedVersion, latest.Version);
        Assert.True(Version.TryParse(latest.TargetAbi, out var parsedAbi));
        Assert.True(new Version(12, 4, 0, 0) >= parsedAbi);
        Assert.Equal(
            $"https://raw.githubusercontent.com/lingyu-ily/jellyfin_shareplay/main/releases/jellyfin-shareplay_{expectedVersion}.zip",
            latest.SourceUrl);
        Assert.False(string.IsNullOrWhiteSpace(latest.Checksum));
        Assert.Equal(32, latest.Checksum.Length);
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Jellyfin.Plugin.SharePlay.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Jellyfin.Plugin.SharePlay.sln from test output directory.");
    }
}
