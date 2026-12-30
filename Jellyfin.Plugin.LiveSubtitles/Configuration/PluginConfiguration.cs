using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.LiveSubtitles.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets a value indicating whether people can have them on Live TV.</summary>
    public bool LiveTv { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether people can have them on movies and shows.</summary>
    public bool Videos { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether movies and shows only have them when there are no subtitles in the person's language.</summary>
    public bool OnlyWhenMissing { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether only subtitles that Subtitle Fixer has synced count for that.</summary>
    public bool OnlySyncedCount { get; set; }

    /// <summary>Gets or sets a value indicating whether they're translated to the person's language when another one is spoken.</summary>
    public bool Translate { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether apps with a player of their own get them too, drawn into the picture.</summary>
    public bool Apps { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether those of movies and shows are kept for the next time.</summary>
    public bool Keep { get; set; } = true;

    /// <summary>Gets or sets how busy, in percent, the graphics card may be when someone asks for them.</summary>
    public int Limit { get; set; } = 85;

    /// <summary>Gets or sets the speech model: tiny, base, small, or auto (one that is there already, or else base).</summary>
    public string Model { get; set; } = "auto";

    /// <summary>Gets or sets where speech is turned into text: auto (the graphics card if there is one) or cpu.</summary>
    public string Processor { get; set; } = "auto";

    /// <summary>Gets or sets a value indicating whether the processor does it when the graphics card is too busy.</summary>
    public bool ProcessorWhenBusy { get; set; }

    /// <summary>Gets or sets a value indicating whether the processor helps the graphics card when a whole subtitle file is made.</summary>
    public bool ProcessorToo { get; set; }

    /// <summary>Gets or sets how many processor threads to use. 0 means half of them, at most 4.</summary>
    public int Threads { get; set; }
}
