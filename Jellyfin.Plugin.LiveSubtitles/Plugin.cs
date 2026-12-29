using Jellyfin.Plugin.LiveSubtitles.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.LiveSubtitles;

/// <summary>Makes subtitles from the sound while someone watches Live TV, a movie or a show.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginGuid = "bfe29317-be20-436d-9a17-09434667d7e1";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        DataFolder = Path.Combine(applicationPaths.PluginConfigurationsPath, "LiveSubtitles");
    }

    public static Plugin? Instance { get; private set; }

    /// <summary>Gets the folder for the speech model. It survives plugin updates.</summary>
    public static string DataFolder { get; private set; } = string.Empty;

    public override string Name => "Live Subtitles";

    public override string Description => "Makes subtitles from the sound while someone watches Live TV, a movie or a show.";

    public override Guid Id => Guid.Parse(PluginGuid);

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "Live Subtitles",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.configPage.html",
                EnableInMainMenu = true,
                MenuIcon = "hearing"
            }
        };
    }
}
