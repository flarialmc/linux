using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flarial.Runtime.Services;

namespace Flarial.Runtime.Versions;

public sealed class VersionRegistry : IEnumerable<VersionItem>
{
    public static string InstalledVersion => Platform.Platform.Game.InstalledVersion is { } version
        ? new GameVersion(version).ToString() : "0.0.0";

    const string SupportedVersionsUri = "https://cdn.flarial.xyz/launcher/Versions.json";

    readonly List<VersionItem> _versionItems;
    readonly HashSet<GameVersion> _gameVersions;

    VersionRegistry(HashSet<GameVersion> gameVersions, List<VersionItem> versionItems)
    {
        _gameVersions = gameVersions;
        _versionItems = versionItems;
        PreferredVersion = $"{_versionItems[0]}";
    }

    public string PreferredVersion { get; }

    public bool IsSupported => Platform.Platform.Game.InstalledVersion is { } version &&
        _gameVersions.Contains(new GameVersion(version).Truncate());

    public static async Task<VersionRegistry> GetAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var supported = HttpService.GetJsonAsync<List<string>>(SupportedVersionsUri, timeout.Token);
        var builds = Platform.Platform.Game.ListVersionsAsync(timeout.Token);
        await Task.WhenAll(supported, builds);
        HashSet<GameVersion> versions = [];
        foreach (var item in await supported ?? [])
            if (Version.TryParse(item, out var version) && version.Build >= 0)
                versions.Add(new GameVersion(item).Truncate());

        var items = (await builds).Where(item => versions.Contains(item._version.Truncate())).ToList();
        if (items.Count == 0) throw new InvalidDataException("No supported Minecraft builds are available.");
        return new VersionRegistry(versions, items);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public IEnumerator<VersionItem> GetEnumerator() => _versionItems.GetEnumerator();
}