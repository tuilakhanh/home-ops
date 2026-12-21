using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Plugin;

namespace Shoko.Plugin.Scryer;

public sealed class ScryerPlugin : IPlugin, IPluginServiceRegistration
{
    public static readonly Guid PluginId = new("8c9e4f2a-5b3d-4a1e-9c7b-2d6f8a1e4c30");

    public Guid ID => PluginId;

    public string Name => "Scryer";

    public string Description =>
        "Fallback release info provider for unrecognized anime files using Scryer GraphQL Multi-ID metadata (live AniDB, TMDB, and TVDB IDs).";

    public static void RegisterServices(IServiceCollection serviceCollection, IApplicationPaths applicationPaths)
    {
        serviceCollection.AddSingleton<ScryerGraphQlClient>();
        serviceCollection.AddSingleton<ScryerReleaseResolver>();
    }
}
