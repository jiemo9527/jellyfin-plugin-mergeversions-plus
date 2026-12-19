using MediaBrowser.Model.Plugins;
using System;

namespace Jellyfin.Plugin.MergeVersionsPlus.Configuration
{
    public sealed class ExcludedWork
    {
        public Guid Id { get; set; }
        public string Kind { get; set; }
        public string Name { get; set; }
        public int? Year { get; set; }
        public string Tmdb { get; set; }
        public string Path { get; set; }
    }

    public class PluginConfiguration : BasePluginConfiguration
    {

        public ExcludedWork[] ExcludedWorks { get; set; } = [];
        public String[] LocationsExcluded { get; set; }

        public PluginConfiguration()
        {
            LocationsExcluded = Array.Empty<String>();
        }
    }
}
