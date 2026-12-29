using Jellyfin.Plugin.LiveSubtitles.Listening;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.LiveSubtitles;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ModelStore>();
        serviceCollection.AddHostedService<GpuChoice>();
        serviceCollection.AddSingleton<AudioReader>();
        serviceCollection.AddSingleton<Listener>();
        serviceCollection.AddSingleton<WebHook>();

        // Runs in front of Jellyfin's own request pipeline, so it sees /web/index.html before the static file handler.
        serviceCollection.AddTransient<IStartupFilter, WebHookStartupFilter>();
    }
}
