using Jellyfin.Plugin.LiveSubtitles.Apps;
using Jellyfin.Plugin.LiveSubtitles.Listening;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.LiveSubtitles;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ModelStore>();
        serviceCollection.AddSingleton<Translator>();
        serviceCollection.AddHostedService<GpuChoice>();
        serviceCollection.AddSingleton<AudioReader>();
        serviceCollection.AddSingleton<KeptStore>();
        serviceCollection.AddHostedService(services => services.GetRequiredService<KeptStore>());
        serviceCollection.AddSingleton<Conversions>();
        serviceCollection.AddSingleton<Listener>();
        serviceCollection.AddSingleton<Synced>();
        serviceCollection.AddSingleton<Wanted>();
        serviceCollection.AddSingleton<WebHook>();

        // For apps with a player of their own.
        serviceCollection.AddSingleton<AppText>();
        serviceCollection.AddSingleton<AppFile>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<AppProfile>());
        serviceCollection.AddSingleton<Pictures>();
        Wrapped<IMediaSourceManager>.Register(serviceCollection, AppTrack.Call);
        Wrapped<ITranscodeManager>.Register(serviceCollection, Pictures.Call);
        serviceCollection.AddHostedService<EarlyStart>();

        // Runs in front of Jellyfin's own request pipeline, so it sees /web/index.html before the static file handler.
        serviceCollection.AddTransient<IStartupFilter, WebHookStartupFilter>();
    }
}
