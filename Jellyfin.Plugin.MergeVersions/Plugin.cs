using System;
using System.Collections.Generic;
using Jellyfin.Plugin.MergeVersionsPlus.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Common.Plugins;

namespace Jellyfin.Plugin.MergeVersionsPlus
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages 
    {
        public Plugin(IServerApplicationPaths appPaths, IXmlSerializer xmlSerializer)
            : base(appPaths, xmlSerializer)
        {
            Instance = this;
        }

        public override string Name => "Merge Versions Plus";

        public static Plugin Instance { get; private set; }

        public override string Description
            => "Manage multiple versions of movies and episodes in Jellyfin.";

        public PluginConfiguration PluginConfiguration => Configuration;

        // Publish a new snapshot only after the serializer has accepted it. A failed
        // exclusion write must never let a subsequent split go ahead.
        internal void SaveExclusions(PluginConfiguration next)
        {
            SaveConfiguration(next);
            Configuration = next;
            ConfigurationChanged?.Invoke(this, next);
        }

        private readonly Guid _id = new Guid("34ca32ce-3249-4da7-b6db-2fe45bc5dfc2");
        public override Guid Id => _id;

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = Name,
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configurationpage.html"
                }
            };
        }
    }
}
