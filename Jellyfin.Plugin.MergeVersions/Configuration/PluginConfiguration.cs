using MediaBrowser.Model.Plugins;
using System;

namespace Jellyfin.Plugin.MergeVersionsPlus.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {

        public String[] LocationsExcluded { get; set; }

        public PluginConfiguration()
        {
            LocationsExcluded = Array.Empty<String>();
        }
    }
}
