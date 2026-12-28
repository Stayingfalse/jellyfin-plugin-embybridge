using System;
using System.Linq;
using Jellyfin.Plugin.EmbyBridge.EmbyConnect;
using Jellyfin.Plugin.EmbyBridge.Playback;
using Jellyfin.Plugin.EmbyBridge.Sync;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.EmbyBridge;

/// <summary>
/// Registers the plugin's services with Jellyfin's DI container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient();

        // Transient + stateless: safe to inject into the per-request controller and
        // into the singleton scheduled task alike (no captive-scope problem).
        serviceCollection.AddTransient<ConnectClient>();

        // Singleton: its lock is what keeps token renewals to one at a time.
        serviceCollection.AddSingleton<EmbySession>();

        serviceCollection.AddSingleton<SyncStore>();
        serviceCollection.AddSingleton<LibraryUpdater>();
        serviceCollection.AddHttpContextAccessor();
        serviceCollection.AddSingleton<StreamRelay>();
        serviceCollection.AddSingleton<PlaybackNotices>();
        serviceCollection.AddSingleton<PlaybackDetails>();
        Wrap<IMediaSourceManager>(serviceCollection, (inner, sp) => new BridgeMediaSourceManager(
            inner, sp.GetRequiredService<PlaybackDetails>(), sp.GetRequiredService<PlaybackNotices>()));
        Wrap<ISubtitleEncoder>(serviceCollection, (inner, sp) => new BridgeSubtitleEncoder(
            inner, sp.GetRequiredService<PlaybackDetails>()));
        Wrap<IMediaSegmentManager>(serviceCollection, (inner, sp) => new BridgeSegmentManager(
            inner, sp.GetRequiredService<PlaybackDetails>(), sp.GetRequiredService<PlaybackNotices>()));
        Wrap<IUserDataManager>(serviceCollection, (inner, sp) => new BridgeUserDataManager(
            inner, sp.GetRequiredService<PlaybackNotices>()));
    }

    /// <summary>Puts a wrapper around a service that Jellyfin has already registered.</summary>
    private static void Wrap<T>(IServiceCollection services, Func<T, IServiceProvider, T> wrap)
        where T : class
    {
        var original = services.LastOrDefault(d => d.ServiceType == typeof(T));
        if (original?.ImplementationType is not { } type)
        {
            return; // registered some other way: leave it alone, playback then works as before 1.3
        }

        services.Remove(original);
        services.AddSingleton(sp => wrap((T)ActivatorUtilities.CreateInstance(sp, type), sp));
    }
}
