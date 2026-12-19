using System.Security.Claims;
using Jellyfin.Plugin.MergeVersionsPlus.Api;
using Jellyfin.Plugin.MergeVersionsPlus.Configuration;
using Jellyfin.Plugin.MergeVersionsPlus.ScheduledTasks;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.MergeVersionsPlus.Tests;

public class MergeVersionsManagerTests
{
    [Fact]
    public void PlusUsesItsOwnConfigurationAndEmbeddedPage()
    {
        var paths = new Mock<IServerApplicationPaths>();
        paths.SetupGet(p => p.PluginsPath).Returns(AppContext.BaseDirectory);
        var plugin = new Plugin(paths.Object, Mock.Of<IXmlSerializer>());
        Assert.Equal("Merge Versions Plus", plugin.Name);
        Assert.Equal(new Guid("34ca32ce-3249-4da7-b6db-2fe45bc5dfc2"), plugin.Id);
        Assert.Equal("Jellyfin.Plugin.MergeVersionsPlus.xml", plugin.ConfigurationFileName);

        var page = Assert.Single(plugin.GetPages());
        Assert.Equal(plugin.Name, page.Name);
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var html = reader.ReadToEnd();
        Assert.Contains(plugin.Id.ToString(), html);
        var route = Assert.Single(typeof(MergeVersionsController)
            .GetCustomAttributes(typeof(RouteAttribute), true).Cast<RouteAttribute>());
        Assert.Equal("MergeVersionsPlus", route.Template);
        foreach (var action in new[] { "Preview", "Apply", "Exclusions", "ChangeExclusion", "Search" })
        {
            Assert.Contains($"'{action}'", html);
        }
        Assert.Contains("排除名单", html);
        Assert.DoesNotContain("innerHTML", html);
        // Jellyfin Web translates these tokens before running embedded JavaScript.
        Assert.DoesNotContain("${", html);
        Assert.DoesNotContain("SplitEpisodes'", html);
    }

    [Fact]
    public void PlusUsesIndependentScheduledTaskKeys()
    {
        using var manager = CreateManager(true, new Mock<IVideoVersions>());
        var logger = NullLogger<MergeVersionsManager>.Instance;
        Assert.Equal("MergeVersionsPlusMovies", new MergeMoviesTask(manager, logger).Key);
        Assert.Equal("MergeVersionsPlusEpisodes", new MergeEpisodesTask(manager, logger).Key);
    }

    [Theory]
    [InlineData("MergeMovies")]
    [InlineData("SplitMovies")]
    [InlineData("MergeEpisodes")]
    [InlineData("SplitEpisodes")]
    public async Task ManualActionsWaitAndForwardUser(string operation)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var user = new ClaimsPrincipal(new ClaimsIdentity());
        var versions = new Mock<IVideoVersions>(MockBehavior.Strict);
        using var cancellation = new CancellationTokenSource();
        versions.Setup(v => v.MergeAsync(It.IsAny<Guid[]>(), user, cancellation.Token)).Returns(completion.Task);
        versions.Setup(v => v.SplitAsync(It.IsAny<Guid>(), user, cancellation.Token)).Returns(completion.Task);
        using var manager = CreateManager(operation.Contains("Movies"), versions, linked: operation.StartsWith("Split"));
        var controller = new MergeVersionsController(manager, NullLogger<MergeVersionsManager>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user, RequestAborted = cancellation.Token }
            }
        };

        var task = operation switch
        {
            "MergeMovies" => controller.MergeMoviesRequestAsync(),
            "SplitMovies" => controller.SplitMoviesRequestAsync(),
            "MergeEpisodes" => controller.MergeEpisodesRequestAsync(),
            _ => controller.SplitEpisodesRequestAsync()
        };

        Assert.False(task.IsCompleted);
        Assert.Single(versions.Invocations);
        completion.SetResult();
        Assert.IsType<NoContentResult>(await task);
        Assert.Single(versions.Invocations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduledTasksWaitForNativeMerge(bool movies)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var versions = new Mock<IVideoVersions>(MockBehavior.Strict);
        versions.Setup(v => v.MergeAsync(It.IsAny<Guid[]>(), null, It.IsAny<CancellationToken>())).Returns(completion.Task);
        using var manager = CreateManager(movies, versions);
        var progress = new RecordedProgress();
        var task = movies
            ? new MergeMoviesTask(manager, NullLogger<MergeVersionsManager>.Instance).Execute(default, progress)
            : new MergeEpisodesTask(manager, NullLogger<MergeVersionsManager>.Instance).Execute(default, progress);

        Assert.False(task.IsCompleted);
        Assert.DoesNotContain(100d, progress.Values);
        var ids = Assert.IsType<Guid[]>(Assert.Single(versions.Invocations).Arguments[0]);
        Assert.Equal(2, ids.Length);

        completion.SetResult();
        await task;
        Assert.Equal(100d, progress.Values.Last());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationStopsBeforeNextGroup(bool movies)
    {
        using var cancellation = new CancellationTokenSource();
        var versions = new Mock<IVideoVersions>(MockBehavior.Strict);
        versions.Setup(v => v.MergeAsync(It.IsAny<Guid[]>(), null, cancellation.Token))
            .Callback(() => cancellation.Cancel()).Returns(Task.CompletedTask);
        using var manager = CreateManager(movies, versions, groups: 2);
        var progress = new RecordedProgress();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => movies
            ? manager.MergeMoviesAsync(progress, cancellationToken: cancellation.Token)
            : manager.MergeEpisodesAsync(progress, cancellationToken: cancellation.Token));

        Assert.Single(versions.Invocations);
        Assert.DoesNotContain(100d, progress.Values);
    }

    [Fact]
    public async Task FailureIsNotReportedAsSuccessfulCompletion()
    {
        var versions = new Mock<IVideoVersions>(MockBehavior.Strict);
        versions.Setup(v => v.MergeAsync(It.IsAny<Guid[]>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("native merge failed"));
        using var manager = CreateManager(true, versions);
        var progress = new RecordedProgress();

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.MergeMoviesAsync(progress));

        Assert.DoesNotContain(100d, progress.Values);
    }

    [Fact]
    public async Task TargetedSplitExcludesBothShowsBeforeWritingAndKeepsOtherGroups()
    {
        var a = new Series { Id = Guid.NewGuid(), Name = "同名", ProductionYear = 2020 };
        var b = new Series { Id = Guid.NewGuid(), Name = "同名", ProductionYear = 2025 };
        a.ProviderIds["Tmdb"] = "111";
        b.ProviderIds["Tmdb"] = "222";
        var primary = EpisodeOf(a, "primary");
        var alternate = EpisodeOf(b, "alternate");
        var other = EpisodeOf(a, "other");
        var second = EpisodeOf(b, "second");
        other.IndexNumber = second.IndexNumber = 2;
        Link(primary, alternate);
        Link(other, second);
        var versions = new Mock<IVideoVersions>(MockBehavior.Strict);
        using var manager = Library(versions, a, b, primary, alternate, other, second);
        Plugin.Instance.Configuration.LocationsExcluded = ["/offline/custom"];
        Assert.Equal(2, manager.Search("同名").Length);
        Assert.Equal(a.Id, Assert.Single(manager.Search("111")).Id);
        var preview = manager.Preview(false);
        Assert.All(preview.Linked, g => Assert.Equal("作品标识冲突", g.Warning));
        var key = preview.Linked.Single(g => g.PrimaryId == primary.Id).Key;
        var user = new ClaimsPrincipal();
        versions.Setup(v => v.SplitAsync(primary.Id, user, CancellationToken.None)).Callback(() =>
        {
            Assert.Equal(2, Plugin.Instance.Configuration.ExcludedWorks.Length);
            primary.LinkedAlternateVersions = [];
            alternate.PrimaryVersionId = null;
        }).Returns(Task.CompletedTask);
        Assert.Equal(1, await manager.ApplyAsync(new(false, true, true, [key]), user, default));
        Assert.Equal("/offline/custom", Assert.Single(Plugin.Instance.Configuration.LocationsExcluded));
        Assert.True(Assert.Single(manager.Preview(false).Linked).Excluded);
        await manager.SplitEpisodesAsync(null);
        Assert.Single(versions.Invocations);
        await Assert.ThrowsAsync<SelectionException>(() => manager.ApplyAsync(new(false, true, true, [key]), user, default));
    }

    [Fact]
    public async Task ExclusionChangesAreIncrementalAndSurviveXmlRoundTrip()
    {
        var versions = new Mock<IVideoVersions>();
        using var manager = CreateManager(false, versions);
        var work = Assert.Single(manager.Search("Test series"));
        var config = Plugin.Instance.Configuration;
        config.LocationsExcluded = ["/offline/custom"];
        await manager.ChangeExclusionAsync(new(work.Id, null, false), default);
        await manager.ChangeExclusionAsync(new(work.Id, null, false), default);
        var folder = Path.GetFullPath("custom");
        await manager.ChangeExclusionAsync(new(null, folder, false), default);
        var xml = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var stream = new MemoryStream();
        xml.Serialize(stream, Plugin.Instance.Configuration);
        stream.Position = 0;
        var saved = (PluginConfiguration)xml.Deserialize(stream);
        Assert.Equal(work.Id, Assert.Single(saved.ExcludedWorks).Id);
        Assert.Equal(new[] { "/offline/custom", folder }, saved.LocationsExcluded);
        await manager.MergeEpisodesAsync(null);
        Assert.Empty(versions.Invocations);
        await manager.ChangeExclusionAsync(new(null, folder, true), default);
        await manager.ChangeExclusionAsync(new(work.Id, null, true), default);
        Assert.Equal("/offline/custom", Assert.Single(Plugin.Instance.Configuration.LocationsExcluded));
        Assert.Single(manager.Preview(false).Candidates);
        await Assert.ThrowsAsync<SelectionException>(() => manager.ChangeExclusionAsync(new(null, "relative", false), default));
    }

    [Fact]
    public async Task FailedPersistenceDoesNotSplitOrPublishExclusions()
    {
        var versions = new Mock<IVideoVersions>();
        using var manager = CreateManager(false, versions, linked: true);
        var key = Assert.Single(manager.Preview(false).Linked).Key;
        ((TestPlugin)Plugin.Instance).FailSave = true;
        await Assert.ThrowsAsync<IOException>(() => manager.ApplyAsync(new(false, true, true, [key]), null, default));
        Assert.Empty(Plugin.Instance.Configuration.ExcludedWorks);
        Assert.Empty(versions.Invocations);
    }

    [Fact]
    public async Task StaleOrMixedSelectionCannotWriteEvenOneGroup()
    {
        var versions = new Mock<IVideoVersions>();
        using var manager = CreateManager(true, versions, groups: 2);
        var candidates = manager.Preview(true).Candidates;
        Assert.Equal(2, candidates.Length);
        var request = new VersionSelection(true, false, false, candidates.Select(x => x.Key).ToArray());
        await manager.ChangeExclusionAsync(new(candidates[1].Items[0].WorkId, null, false), default);
        await Assert.ThrowsAsync<SelectionException>(() => manager.ApplyAsync(request, null, default));
        Assert.Empty(versions.Invocations);
        await manager.ApplyAsync(request with { Groups = [candidates[0].Key] }, null, default);
        Assert.Single(versions.Invocations);
    }

    [Fact]
    public void PreviewAndExclusionActionsRequireAdminControllerRoutes()
    {
        var actions = typeof(MergeVersionsController).GetMethods()
            .SelectMany(x => x.GetCustomAttributes(false)).OfType<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>()
            .Select(x => x.Template).ToArray();
        foreach (var name in new[] { "Preview", "Apply", "Exclusions", "ChangeExclusion", "Search" })
            Assert.Contains(name, actions);
    }

    [Theory]
    [InlineData("imdb")]
    [InlineData("tvdb")]
    [InlineData("range")]
    [InlineData("unnumbered")]
    [InlineData("missing")]
    [InlineData("library")]
    [InlineData("inactive")]
    [InlineData("path")]
    [InlineData("work")]
    public async Task UnsafePairsAreExcludedFromPreviewAndExecution(string reason)
    {
        var versions = new Mock<IVideoVersions>();
        var a = new Series { Id = Guid.NewGuid(), Name = "Same" };
        var b = new Series { Id = Guid.NewGuid(), Name = "Same" };
        if (reason != "missing") a.ProviderIds["Tmdb"] = b.ProviderIds["Tmdb"] = "1";
        var x = EpisodeOf(a, "a/1");
        var y = EpisodeOf(b, "b/1");
        if (reason == "imdb") { a.ProviderIds["Imdb"] = "tt11"; b.ProviderIds["Imdb"] = "tt22"; }
        if (reason == "tvdb") { a.ProviderIds["Tvdb"] = "11"; b.ProviderIds["Tvdb"] = "22"; }
        if (reason == "range") x.IndexNumberEnd = 2;
        if (reason == "unnumbered") x.IndexNumber = y.IndexNumber = null;
        if (reason == "library") y.Path = "/other/b.mkv";
        if (reason == "inactive") y.Path = "/offline/b.mkv";
        using var manager = Library(versions, a, b, x, y);
        if (reason == "path") Plugin.Instance.Configuration.LocationsExcluded = ["/video/a"];
        if (reason == "work") Plugin.Instance.Configuration.ExcludedWorks = [new ExcludedWork { Id = a.Id }];
        Assert.Empty(manager.Preview(false).Candidates);
        await manager.MergeEpisodesAsync(null);
        Assert.Empty(versions.Invocations);
    }

    [Fact]
    public void PreviewUsesSeriesIdentityAndNeverWrites()
    {
        var versions = new Mock<IVideoVersions>(MockBehavior.Strict);
        var a = new Series { Id = Guid.NewGuid(), Name = "Alias A" };
        var b = new Series { Id = Guid.NewGuid(), Name = "Alias B" };
        a.ProviderIds["Imdb"] = b.ProviderIds["Imdb"] = "tt55";
        using var manager = Library(versions, a, b, EpisodeOf(a, "hd"), EpisodeOf(b, "uhd"));
        Assert.Equal(2, Assert.Single(manager.Preview(false).Candidates).Items.Length);
        Assert.Empty(versions.Invocations);
    }

    [Fact]
    public async Task MissingSeriesOnlySupportsPlainSplit()
    {
        var versions = new Mock<IVideoVersions>();
        var missing = new Series { Id = Guid.NewGuid() };
        var a = EpisodeOf(missing, "a");
        var b = EpisodeOf(missing, "b");
        Link(a, b);
        using var manager = Library(versions, a, b);
        var group = Assert.Single(manager.Preview(false).Linked);
        Assert.Contains("\"CanExclude\":false", System.Text.Json.JsonSerializer.Serialize(group));
        await Assert.ThrowsAsync<SelectionException>(() => manager.ApplyAsync(new(false, true, true, [group.Key]), null, default));
        Assert.Empty(versions.Invocations);
        Assert.Equal(1, await manager.ApplyAsync(new(false, true, false, [group.Key]), null, default));
    }

    [Fact]
    public async Task MidBatchChangeIsNotReportedAsAnUntouchedSelection()
    {
        var versions = new Mock<IVideoVersions>();
        var series = new Series { Id = Guid.NewGuid() };
        series.ProviderIds["Tmdb"] = "12";
        var a = EpisodeOf(series, "a");
        var b = EpisodeOf(series, "b");
        var c = EpisodeOf(series, "c");
        var d = EpisodeOf(series, "d");
        c.IndexNumber = d.IndexNumber = 2;
        Link(a, b);
        Link(c, d);
        using var manager = Library(versions, series, a, b, c, d);
        var keys = manager.Preview(false).Linked.Select(g => g.Key).ToArray();
        versions.Setup(v => v.SplitAsync(a.Id, null, CancellationToken.None))
            .Callback(() => d.IndexNumber = 3).Returns(Task.CompletedTask);
        var error = await Assert.ThrowsAsync<SelectionException>(() => manager.ApplyAsync(new(false, true, true, keys), null, default));
        Assert.Contains("已处理 1 组", error.Message);
        Assert.Single(Plugin.Instance.Configuration.ExcludedWorks);
        Assert.Single(versions.Invocations);
    }

    [Fact]
    public void RejectsCaseVariantsOfOneFile()
    {
        var series = new Series { Id = Guid.NewGuid() };
        series.ProviderIds["Tmdb"] = "101";
        using var manager = Library(new Mock<IVideoVersions>(), series, EpisodeOf(series, "Clip"), EpisodeOf(series, "clip"));
        Assert.Empty(manager.Preview(false).Candidates);
    }

    [Fact]
    public async Task NestedRootsMustAgreeOnOneLibrary()
    {
        var versions = new Mock<IVideoVersions>();
        var show = new Series { Id = Guid.NewGuid(), Name = "Overlapping roots" };
        show.ProviderIds["Tmdb"] = "101";
        var first = EpisodeOf(show, "shared/a");
        var second = EpisodeOf(show, "shared/b");
        using var manager = Library(versions, show, first, second);
        Assert.Empty(manager.Preview(false).Candidates);
        await manager.MergeEpisodesAsync(null);
        Assert.Empty(versions.Invocations);
        first.Path = "/video/same/a.mkv";
        second.Path = "/video/same/b.mkv";
        Assert.Single(manager.Preview(false).Candidates);
        await manager.MergeEpisodesAsync(null);
        Assert.Single(versions.Invocations);
    }

    [Fact]
    public async Task SameNameAndSharedTvdbCannotOverrideDifferentSeriesTmdb()
    {
        var versions = new Mock<IVideoVersions>();
        var a = new Series { Id = Guid.NewGuid(), Name = "同名", ProductionYear = 2022 };
        var b = new Series { Id = Guid.NewGuid(), Name = "同名", ProductionYear = 2022 };
        a.ProviderIds["Tmdb"] = "101";
        b.ProviderIds["Tmdb"] = "102";
        a.ProviderIds["Tvdb"] = b.ProviderIds["Tvdb"] = "77";
        using var manager = Library(versions, a, b, EpisodeOf(a, "a"), EpisodeOf(b, "b"));
        await manager.MergeEpisodesAsync(null);
        Assert.Empty(versions.Invocations);
    }

    private static Episode EpisodeOf(Series series, string file) => new()
    {
        Id = Guid.NewGuid(), SeriesId = series.Id, SeriesName = series.Name,
        ParentIndexNumber = 1, IndexNumber = 1, Path = $"/video/{file}.mkv"
    };

    private static MergeVersionsManager Library(Mock<IVideoVersions> versions, params BaseItem[] items)
    {
        var paths = new Mock<IServerApplicationPaths>();
        paths.SetupGet(p => p.PluginsPath).Returns(AppContext.BaseDirectory);
        _ = new TestPlugin(paths.Object);
        var library = new Mock<ILibraryManager>(MockBehavior.Strict);
        library.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new() { ItemId = "lib1", Locations = ["/video", "/video/same"] },
            new() { ItemId = "lib2", Locations = ["/other", "/video/shared"] }
        });
        library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery q) =>
            items.Where(x => q.IncludeItemTypes.Any(kind => kind.ToString() == x.GetType().Name)).ToList());
        library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => items.SingleOrDefault(x => x.Id == id));
        library.Setup(l => l.GetLinkedAlternateVersions(It.IsAny<Video>())).Returns((Video v) =>
            items.OfType<Video>().Where(x => v.LinkedAlternateVersions.Any(link => link.ItemId == x.Id)));
        library.Setup(l => l.GetLocalAlternateVersionIds(It.IsAny<Video>())).Returns(Array.Empty<Guid>());
        var fs = new Mock<IFileSystem>();
        fs.Setup(f => f.AreEqual(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
        fs.Setup(f => f.ContainsSubPath(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string parent, string path) => path.StartsWith(parent.TrimEnd('/') + "/", StringComparison.Ordinal));
        return new MergeVersionsManager(library.Object, NullLogger<MergeVersionsManager>.Instance, fs.Object, versions.Object);
    }

    [Fact]
    public async Task EpisodesWithDifferentNumbersDoNotMergeEvenWithSameProviderId()
    {
        var versions = new Mock<IVideoVersions>(MockBehavior.Strict);
        var series = new Series { Id = Guid.NewGuid(), Name = "Chumbak" };
        series.ProviderIds["Tmdb"] = "501";
        var ep1_hd = EpisodeOf(series, "1hd");
        var ep1_4k = EpisodeOf(series, "1uhd");
        var ep2_hd = EpisodeOf(series, "2hd");
        var ep2_4k = EpisodeOf(series, "2uhd");
        ep2_hd.IndexNumber = ep2_4k.IndexNumber = 2;
        foreach (var item in new[] { ep1_hd, ep1_4k, ep2_hd, ep2_4k }) item.ProviderIds["Tvdb"] = "473585";

        var mergedGroups = new List<Guid[]>();
        versions.Setup(v => v.MergeAsync(It.IsAny<Guid[]>(), null, It.IsAny<CancellationToken>()))
            .Callback<Guid[], ClaimsPrincipal, CancellationToken>((ids, u, ct) => mergedGroups.Add(ids))
            .Returns(Task.CompletedTask);

        using var manager = Library(versions, series, ep1_hd, ep1_4k, ep2_hd, ep2_4k);
        await manager.MergeEpisodesAsync(null);

        Assert.Equal(2, mergedGroups.Count);
        Assert.Contains(mergedGroups, g => g.Contains(ep1_hd.Id) && g.Contains(ep1_4k.Id) && g.Length == 2);
        Assert.Contains(mergedGroups, g => g.Contains(ep2_hd.Id) && g.Contains(ep2_4k.Id) && g.Length == 2);
    }

    [Fact]
    public async Task AlreadyMergedEpisodesAreNotReMerged()
    {
        var versions = new Mock<IVideoVersions>(MockBehavior.Strict);
        using var manager = CreateManager(false, versions, linked: true);
        Assert.Single(manager.Preview(false).Linked);
        await manager.MergeEpisodesAsync(null);

        // MergeAsync should never be called because all episodes in the group are already merged
        versions.Verify(v => v.MergeAsync(It.IsAny<Guid[]>(), It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ManualEntryPointsRequireElevation()
    {
        var authorization = Assert.Single(typeof(MergeVersionsController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>());
        Assert.Equal(Policies.RequiresElevation, authorization.Policy);
    }

    private static MergeVersionsManager CreateManager(bool movies, Mock<IVideoVersions> versions, int groups = 1, bool linked = false)
    {
        var items = new List<BaseItem>();
        for (int n = 1; n <= groups; ++n)
        {
            var series = new Series { Id = Guid.NewGuid(), Name = "Test series" };
            series.ProviderIds["Tmdb"] = n.ToString();
            if (!movies) items.Add(series);
            Video Create(string suffix)
            {
                if (!movies) return EpisodeOf(series, n + suffix);
                var movie = new Movie { Id = Guid.NewGuid(), Name = "Test movie", Path = $"/video/{n}{suffix}.mkv" };
                movie.ProviderIds["Tmdb"] = n.ToString();
                return movie;
            }
            var primary = Create("a");
            var secondary = Create("b");
            if (linked) Link(primary, secondary);
            items.Add(primary);
            items.Add(secondary);
        }
        return Library(versions, items.ToArray());
    }

    private static void Link(Video primary, Video secondary)
    {
        primary.LinkedAlternateVersions = [new LinkedChild { ItemId = secondary.Id }];
        secondary.PrimaryVersionId = primary.Id;
    }

    private sealed class RecordedProgress : IProgress<double>
    {
        public List<double> Values { get; } = new();

        public void Report(double value) => Values.Add(value);
    }

    private sealed class TestPlugin : Plugin
    {
        public bool FailSave { get; set; }

        public override void SaveConfiguration(PluginConfiguration config)
        {
            if (FailSave) throw new IOException("disk unavailable");
        }

        public TestPlugin(IServerApplicationPaths paths) : base(paths, Mock.Of<IXmlSerializer>())
        {
            Configuration = new PluginConfiguration();
        }
    }
}
