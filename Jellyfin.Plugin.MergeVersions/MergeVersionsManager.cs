using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MergeVersionsPlus
{
    public partial class MergeVersionsManager : IDisposable
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger<MergeVersionsManager> _logger;
        private readonly IFileSystem _fileSystem;
        private readonly IVideoVersions _videoVersions;

        public MergeVersionsManager(
            ILibraryManager libraryManager,
            ILogger<MergeVersionsManager> logger,
            IFileSystem fileSystem,
            IVideoVersions videoVersions
        )
        {
            _libraryManager = libraryManager;
            _logger = logger;
            _fileSystem = fileSystem;
            _videoVersions = videoVersions;
        }

        private readonly SemaphoreSlim _gate = new(1, 1);

        private VersionPlanner Planner(bool movies) =>
            new(_libraryManager, _fileSystem, Plugin.Instance.PluginConfiguration, movies);

        public VersionReport Preview(bool movies, CancellationToken token = default) => Planner(movies).Scan(token);

        public Task MergeMoviesAsync(IProgress<double> progress, ClaimsPrincipal user = null, CancellationToken cancellationToken = default)
            => ExecuteAsync(true, false, progress, user, cancellationToken);

        public Task MergeEpisodesAsync(IProgress<double> progress, ClaimsPrincipal user = null, CancellationToken cancellationToken = default)
            => ExecuteAsync(false, false, progress, user, cancellationToken);

        public Task SplitMoviesAsync(IProgress<double> progress, ClaimsPrincipal user = null, CancellationToken cancellationToken = default)
            => ExecuteAsync(true, true, progress, user, cancellationToken);

        public Task SplitEpisodesAsync(IProgress<double> progress, ClaimsPrincipal user = null, CancellationToken cancellationToken = default)
            => ExecuteAsync(false, true, progress, user, cancellationToken);

        private async Task ExecuteAsync(bool movies, bool split, IProgress<double> progress, ClaimsPrincipal user, CancellationToken token)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var report = Preview(movies, token);
                var groups = split ? report.Linked.Where(x => !x.Excluded).ToArray() : report.Candidates;
                _logger.LogInformation("Processing {Count} version groups, split={Split}, movies={Movies}", groups.Length, split, movies);
                var current = 0;
                foreach (var group in groups)
                {
                    token.ThrowIfCancellationRequested();
                    await DispatchAsync(group, movies, split, user, token).ConfigureAwait(false);
                    progress?.Report(++current / (double)groups.Length * 100);
                }
                token.ThrowIfCancellationRequested();
                progress?.Report(100);
            }
            finally
            {
                _gate.Release();
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _gate.Dispose();
            }
        }
    }
}
