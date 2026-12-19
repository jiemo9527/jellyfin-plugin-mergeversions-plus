using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MergeVersionsPlus.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.IO;

namespace Jellyfin.Plugin.MergeVersionsPlus;

public sealed record VersionItem(Guid Id, Guid WorkId, string Name, int? Year, string Path,
    string Tmdb, string Imdb, string Tvdb, int? Season, int? Number, int? End, string Library);

public sealed record VersionGroup(Guid PrimaryId, VersionItem[] Items, string Warning, bool Excluded)
{
    public bool CanExclude => Items.All(item => item.WorkId != Guid.Empty);

    // A preview fingerprint, not authorization. Apply rebuilds the groups on the server.
    public string Key => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { PrimaryId, Items, Excluded })));
}
public sealed record VersionReport(VersionGroup[] Candidates, VersionGroup[] Linked, int Skipped);

// One snapshot per scan. Never match a series by title, year, or an episode's provider ID.
internal sealed class VersionPlanner
{
    private readonly ILibraryManager _library;
    private readonly IFileSystem _fileSystem;
    private readonly (string Path, string Id)[] _roots;
    private readonly HashSet<Guid> _excluded;
    private readonly string[] _paths;
    private readonly Dictionary<Guid, Series> _shows = new();
    private readonly bool _movies;

    internal VersionPlanner(ILibraryManager library, IFileSystem fileSystem, PluginConfiguration config, bool movies)
    {
        _library = library;
        _fileSystem = fileSystem;
        _movies = movies;
        _paths = config.LocationsExcluded ?? [];
        _excluded = (config.ExcludedWorks ?? []).Select(x => x.Id).ToHashSet();
        _roots = library.GetVirtualFolders()
            .SelectMany(f => (f.Locations ?? []).Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => (Path: s, Id: f.ItemId))).ToArray();
    }

    internal static InternalItemsQuery Query(BaseItemKind kind) => new()
    {
        IncludeItemTypes = [kind], Recursive = true, IsVirtualItem = false,
        GroupByPresentationUniqueKey = false, IncludeAlternateVersions = true
    };

    private string LibraryFor(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string library = null;
        foreach (var root in _roots)
        {
            if (!_fileSystem.ContainsSubPath(root.Path, path)) continue;
            if (string.IsNullOrWhiteSpace(root.Id) || (library != null && library != root.Id)) return null;
            library = root.Id;
        }
        return library;
    }

    internal static string Provider(BaseItem item, string name)
    {
        if (item == null || !item.ProviderIds.TryGetValue(name, out var value)) return null;
        value = value?.Trim().ToLowerInvariant();
        var digits = value;
        if (name == "Imdb")
        {
            if (value?.StartsWith("tt", StringComparison.Ordinal) != true) return null;
            digits = value[2..];
        }
        return !string.IsNullOrEmpty(digits) && digits.All(char.IsAsciiDigit) && digits.Any(c => c != '0') ? value : null;
    }

    private BaseItem Work(Video video)
    {
        if (video is not Episode episode) return video;
        if (episode.SeriesId == Guid.Empty) return null;
        if (!_shows.TryGetValue(episode.SeriesId, out var show))
        {
            show = _library.GetItemById(episode.SeriesId) as Series;
            if (show != null && (show.IsVirtualItem || show.OwnerId != Guid.Empty || show.ExtraType.HasValue)) show = null;
            _shows.Add(episode.SeriesId, show);
        }
        return show;
    }

    internal VersionItem Describe(Video video)
    {
        var episode = video as Episode;
        var work = Work(video);
        return new VersionItem(video.Id, work?.Id ?? Guid.Empty,
            work?.Name ?? episode?.SeriesName ?? video.Name, work?.ProductionYear, video.Path,
            Provider(work, "Tmdb"), Provider(work, "Imdb"), Provider(work, "Tvdb"),
            episode?.ParentIndexNumber, episode?.IndexNumber, episode?.IndexNumberEnd, LibraryFor(video.Path));
    }

    internal bool IsExcluded(VersionItem item) => _excluded.Contains(item.WorkId) ||
        _paths.Any(path => !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(item.Path)
            && _fileSystem.ContainsSubPath(path, item.Path));

    private static string Identity(VersionItem item) => item.Tmdb != null ? "tmdb:" + item.Tmdb
        : item.Imdb != null ? "imdb:" + item.Imdb : item.Tvdb != null ? "tvdb:" + item.Tvdb : null;

    private bool Eligible(VersionItem item) => item.WorkId != Guid.Empty && item.Library != null &&
        (_movies ? item.Tmdb != null : Identity(item) != null && item.Season >= 0 && item.Number >= 0
            && (item.End == null || item.End >= item.Number));

    private static bool Conflict(IEnumerable<string> ids) => ids.Where(x => x != null).Distinct().Skip(1).Any();

    private string Warning(VersionItem[] items)
    {
        if (Conflict(items.Select(v => v.Tmdb)) || Conflict(items.Select(v => v.Imdb)) || Conflict(items.Select(v => v.Tvdb)))
            return "作品标识冲突";
        if (items.Any(v => !Eligible(v))) return "缺少可靠作品标识、媒体库或集号";
        if (items.Select(v => v.Library).Distinct().Count() != 1) return "跨媒体库";
        if (items.Select(Identity).Distinct().Count() != 1) return "作品身份不一致";
        if (items.Select(v => (v.Season, v.Number, v.End ?? v.Number)).Distinct().Count() != 1) return "季集范围不同";
        for (var i = 0; i < items.Length; i++)
            for (var j = 0; j < i; j++)
                if (_fileSystem.AreEqual(items[i].Path, items[j].Path)) return "重复文件路径";
        return null;
    }

    internal VersionReport Scan(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var query = Query(_movies ? BaseItemKind.Movie : BaseItemKind.Episode);
        var videos = _library.GetItemList(query).OfType<Video>()
            .Where(x => x.Id != Guid.Empty && !x.IsVirtualItem && x.OwnerId == Guid.Empty && !x.ExtraType.HasValue)
            .DistinctBy(x => x.Id).ToArray();
        var children = videos.Where(x => x.PrimaryVersionId.HasValue).ToLookup(x => x.PrimaryVersionId.Value);
        var reserved = videos.SelectMany(x => x.LinkedAlternateVersions).Where(x => x.ItemId.HasValue)
            .Select(x => x.ItemId.Value).ToHashSet();
        var singles = new List<VersionItem>();
        var linked = new List<VersionGroup>();
        int skipped = 0;
        foreach (var video in videos)
        {
            token.ThrowIfCancellationRequested();
            if (video.PrimaryVersionId.HasValue || reserved.Contains(video.Id)) continue;
            var item = Describe(video);
            if (children.Contains(video.Id) || video.LinkedAlternateVersions.Length > 0)
            {
                var versions = _library.GetLinkedAlternateVersions(video).ToArray();
                if (!CompleteLink(video, versions) || !versions.Select(x => x.Id).ToHashSet().SetEquals(children[video.Id].Select(x => x.Id)))
                {
                    skipped++;
                    continue;
                }
                var members = versions.OrderBy(x => x.Id).Select(Describe).Prepend(item).ToArray();
                linked.Add(new VersionGroup(video.Id, members, Warning(members), members.Any(IsExcluded)));
                continue;
            }
            if (!Eligible(item) || IsExcluded(item) || video.LocalAlternateVersions.Length != 0 || video.IsStacked)
            {
                skipped++;
                continue;
            }
            singles.Add(item);
        }

        var candidates = new List<VersionGroup>();
        foreach (var group in singles.GroupBy(x => (x.Library, Id: Identity(x), x.Season, x.Number, End: x.End ?? x.Number)))
        {
            if (group.Count() < 2) continue;
            token.ThrowIfCancellationRequested();
            var members = group.OrderBy(x => x.Id).ToArray();
            if (Warning(members) != null || members.Any(x => _library.GetItemById(x.Id) is not Video v || !IsStandalone(v)))
            {
                skipped += members.Length;
                continue;
            }
            candidates.Add(new VersionGroup(Guid.Empty, members, null, false));
        }
        return new VersionReport(candidates.ToArray(), linked.ToArray(), skipped);
    }

    internal bool IsStandalone(Video v) => !v.PrimaryVersionId.HasValue && v.LinkedAlternateVersions.Length == 0
        && v.LocalAlternateVersions.Length == 0 && !_library.GetLocalAlternateVersionIds(v).Any()
        && !_library.GetLinkedAlternateVersions(v).Any();

    internal bool CompleteLink(Video primary, Video[] versions) => !primary.PrimaryVersionId.HasValue
        && versions.Length > 0 && versions.All(x => x.PrimaryVersionId == primary.Id
            && x.GetType() == primary.GetType() && x.LinkedAlternateVersions.Length == 0
            && !x.IsVirtualItem && x.OwnerId == Guid.Empty && !x.ExtraType.HasValue)
        && primary.LinkedAlternateVersions.All(l => l.ItemId.HasValue && versions.Any(v => v.Id == l.ItemId))
        && versions.Prepend(primary).All(x => x.LocalAlternateVersions.Length == 0 && !_library.GetLocalAlternateVersionIds(x).Any());
}
