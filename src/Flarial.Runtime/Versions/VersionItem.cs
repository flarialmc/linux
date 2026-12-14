using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Flarial.Runtime.Exceptions;

namespace Flarial.Runtime.Versions;

public sealed class VersionItem
{
    internal VersionItem(GameVersion version, string[] downloadUris)
    {
        _version = version;
        _string = version.ToString();

        _downloadUris = downloadUris;
    }

    readonly string _string;
    readonly string[] _downloadUris;

    internal readonly GameVersion _version;
    public override string ToString() => _string;

    /// <summary>Canonical "major.minor.build" string.</summary>
    public string Version => $"{_version._major}.{_version._minor}.{_version._build}";
    public IReadOnlyList<string> DownloadUris => _downloadUris;
    public async Task<bool> InstallAsync(IProgress<(int, bool)> progress)
    {
        var game = Platform.Platform.Game;

        if (!game.IsGamingServicesInstalled)
            throw new GamingServicesNotInstalledException();

        if (game.RequiresInstalledGame && !game.IsInstalled)
            throw new MinecraftNotInstalledException();

        if (game.IsSideloaded)
            throw new MinecraftSideloadedException();

        if (_downloadUris.Length == 0) return false;
        await game.InstallAsync(this, (percentage, installing) => progress.Report((percentage, installing)));
        return true;
    }
}
