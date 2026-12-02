using System;
using System.Collections.Generic;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio.Posing;

/// <summary>The POSE panel's "MMD files" choices that persist (config section <c>photostudio</c>): which list the panel
/// shows (Game | MMD files) and the ★ pose files, by path relative to the poses folder. Which file a person wears is NOT
/// saved — like a game pose, it belongs to the scene. Toggles save at once.</summary>
internal sealed class MmdPoseSettings
{
    private const string SourceKey = "pose.source", FavouritesKey = "pose.mmdFavourites";
    private const char Sep = '|';   // can't appear in a Windows file name

    private readonly IConfigSection _cfg;
    private readonly HashSet<string> _favourites = new(StringComparer.OrdinalIgnoreCase);

    public MmdPoseSettings(IConfigSection cfg)
    {
        _cfg = cfg;
        MmdSource = cfg.Get(SourceKey, 0) == 1;
        foreach (var p in (cfg.Get(FavouritesKey, "") ?? "").Split(Sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            _favourites.Add(p);
    }

    /// <summary>True = the panel lists the pose files; false = the game's poses.</summary>
    public bool MmdSource { get; private set; }

    public void SetMmdSource(bool mmd)
    {
        if (mmd == MmdSource) return;
        MmdSource = mmd;
        Store(SourceKey, mmd ? 1 : 0);
    }

    public bool IsFavourite(string rel) => _favourites.Contains(rel);

    public void ToggleFavourite(string rel)
    {
        if (!_favourites.Remove(rel)) _favourites.Add(rel);
        Store(FavouritesKey, string.Join(Sep, _favourites));
    }

    private void Store<T>(string key, T value)
    {
        _cfg.Set(key, value);
        _cfg.SaveQuiet();
    }
}
