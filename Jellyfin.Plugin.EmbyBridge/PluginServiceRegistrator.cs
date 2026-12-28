using Jellyfin.Plugin.EmbyBridge.EmbyConnect;
using MediaBrowser.Controller;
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
    }
}
