using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MergeVersionsPlus.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.MergeVersionsPlus;

public sealed record ExclusionChange(Guid? WorkId, string Path, bool Remove);
public sealed record VersionSelection(bool Movies, bool Split, bool Exclude, string[] Groups);
public sealed class SelectionException(string message) : Exception(message);

public partial class MergeVersionsManager
{
    private static ExcludedWork ToWork(BaseItem work) => new()
    {
        Id = work.Id, Name = work.Name, Year = work.ProductionYear, Path = work.Path,
        Kind = work is Movie ? "Movie" : "Series", Tmdb = VersionPlanner.Provider(work, "Tmdb")
    };

    public ExcludedWork[] Search(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        query = query.Trim();
        return new[] { BaseItemKind.Series, BaseItemKind.Movie }
            .SelectMany(kind => _libraryManager.GetItemList(VersionPlanner.Query(kind)))
            .Where(x => x is Series or Movie && !x.IsVirtualItem && x.Id != Guid.Empty && !x.ExtraType.HasValue
                && x.OwnerId == Guid.Empty && (x.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                    || VersionPlanner.Provider(x, "Tmdb") == query || x.Id.ToString("N").Equals(query, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(x => x.Id).OrderBy(x => x.Name).ThenBy(x => x.ProductionYear).Select(ToWork).ToArray();
    }

    private ExcludedWork Resolve(Guid id)
    {
        var work = _libraryManager.GetItemById(id);
        if (id == Guid.Empty || work is not (Movie or Series) || work.IsVirtualItem || work.ExtraType.HasValue || work.OwnerId != Guid.Empty)
            throw new SelectionException("无法确认作品，请重新搜索。");
        return ToWork(work);
    }

    public async Task ChangeExclusionAsync(ExclusionChange request, CancellationToken token)
    {
        if (request == null || request.WorkId.HasValue == (request.Path != null))
            throw new SelectionException("请指定一部作品或一个目录。");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var config = Plugin.Instance.Configuration;
            var paths = (config.LocationsExcluded ?? []).ToList();
            var works = (config.ExcludedWorks ?? []).ToList();
            if (request.WorkId is Guid id)
            {
                if (request.Remove) works.RemoveAll(x => x.Id == id);
                else if (works.All(x => x.Id != id)) works.Add(Resolve(id));
            }
            else if (request.Remove)
            {
                // Even an offline or legacy directory must remain removable, by exact value.
                paths.RemoveAll(x => x == request.Path);
            }
            else
            {
                var path = request.Path;
                if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !System.IO.Path.IsPathFullyQualified(path)
                    || path.Split('/', '\\').Any(x => x is "." or ".."))
                    throw new SelectionException("请填写 Jellyfin 服务器上的绝对目录，不含 . 或 .. 路径段。");
                if (!paths.Contains(path)) paths.Add(path);
            }
            token.ThrowIfCancellationRequested();
            Plugin.Instance.SaveExclusions(new PluginConfiguration { LocationsExcluded = paths.ToArray(), ExcludedWorks = works.ToArray() });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> ApplyAsync(VersionSelection selection, ClaimsPrincipal user, CancellationToken token)
    {
        if (selection?.Groups is not { Length: > 0 } || selection.Exclude && !selection.Split
            || selection.Groups.Any(string.IsNullOrEmpty) || selection.Groups.Distinct().Count() != selection.Groups.Length)
            throw new SelectionException("请指定不重复的预览组。");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var report = Preview(selection.Movies, token);
            var selected = selection.Groups.ToHashSet(StringComparer.Ordinal);
            var groups = (selection.Split ? report.Linked : report.Candidates).Where(x => selected.Contains(x.Key)).ToArray();
            if (groups.Length != selected.Count) throw Stale();
            token.ThrowIfCancellationRequested();
            if (selection.Exclude)
            {
                if (groups.Any(group => !group.CanExclude)) throw new SelectionException("无法确认所属作品，请仅分离版本。");
                var config = Plugin.Instance.Configuration;
                var works = groups.SelectMany(x => x.Items).Select(x => x.WorkId).Distinct().Select(Resolve).ToArray();
                // Exclude both sides before the first native call, even if a later split fails.
                Plugin.Instance.SaveExclusions(new PluginConfiguration
                {
                    LocationsExcluded = config.LocationsExcluded ?? [],
                    ExcludedWorks = (config.ExcludedWorks ?? []).Concat(works).DistinctBy(x => x.Id).ToArray()
                });
            }
            var completed = 0;
            try
            {
                foreach (var group in groups)
                {
                    token.ThrowIfCancellationRequested();
                    await DispatchAsync(group, selection.Movies, selection.Split, user, token).ConfigureAwait(false);
                    completed++;
                }
            }
            catch (SelectionException) when (completed > 0 || selection.Exclude)
            {
                var saved = selection.Exclude ? "排除项已保存。" : string.Empty;
                throw new SelectionException($"已处理 {completed} 组，后续版本有变化。{saved}请刷新名单并重新扫描。");
            }
            return completed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static SelectionException Stale() => new("版本关系或作品信息已变化，请重新扫描并核对排除名单。");

    private async Task DispatchAsync(VersionGroup group, bool movies, bool split, ClaimsPrincipal user, CancellationToken token)
    {
        var planner = Planner(movies);
        var videos = new List<Video>();
        foreach (var expected in group.Items)
        {
            if (_libraryManager.GetItemById(expected.Id) is not Video current || current.IsVirtualItem
                || current.OwnerId != Guid.Empty || current.ExtraType.HasValue || (movies ? current is not Movie : current is not Episode)
                || planner.Describe(current) != expected) throw Stale();
            if (!split && (planner.IsExcluded(expected) || current.IsStacked || !planner.IsStandalone(current))) throw Stale();
            videos.Add(current);
        }
        if (split)
        {
            var primary = videos[0];
            var linked = _libraryManager.GetLinkedAlternateVersions(primary).ToArray();
            if (primary.Id != group.PrimaryId || !planner.CompleteLink(primary, linked)
                || !linked.Select(v => v.Id).ToHashSet().SetEquals(videos.Skip(1).Select(v => v.Id))) throw Stale();
            await _videoVersions.SplitAsync(primary.Id, user, token).ConfigureAwait(false);
        }
        else
        {
            await _videoVersions.MergeAsync(videos.Select(x => x.Id).ToArray(), user, token).ConfigureAwait(false);
        }
    }
}
