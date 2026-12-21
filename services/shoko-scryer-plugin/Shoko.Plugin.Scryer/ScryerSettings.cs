using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Attributes;

namespace Shoko.Plugin.Scryer;

public sealed class ScryerSettings : IReleaseInfoProviderConfiguration, IVisibleConfiguration
{
    [Display(Name = "Scryer Base URL", Description = "Base HTTP(S) URL of the Scryer server (without /graphql).")]
    [EnvironmentVariable("SCRYER_URL", AllowOverride = true)]
    public string ScryerUrl { get; set; } = "http://scryer.download.svc.cluster.local:8080";

    [Display(Name = "Scryer API Key", Description = "Personal API key generated in Scryer Settings → API Keys.")]
    [PasswordPropertyText(true)]
    [EnvironmentVariable("SCRYER_API_KEY", AllowOverride = true)]
    public string ScryerApiKey { get; set; } = string.Empty;

    [Display(Name = "Shoko Anime Root", Description = "Root directory prefix as seen by Shoko.")]
    [EnvironmentVariable("SHOKO_SCRYER_SHOKO_ROOT", AllowOverride = true)]
    public string ShokoRootPath { get; set; } = "/mount/disk/media/anime";

    [Display(Name = "Scryer Anime Root", Description = "Corresponding root directory prefix as seen by Scryer.")]
    [EnvironmentVariable("SHOKO_SCRYER_SCRYER_ROOT", AllowOverride = true)]
    public string ScryerRootPath { get; set; } = "/mnt/disk/media/anime";

    [Display(Name = "Auto-Refresh Missing AniDB Metadata", Description = "Automatically queue non-forced AniDB refreshes (1h per-anime cooldown) when Scryer references an AniDB anime not yet cached in Shoko.")]
    public bool AutoRefreshMissingAnidb { get; set; } = true;

    [Display(Name = "Dry-Run Mode", Description = "Log resolved AniDB matches without returning ReleaseInfo to Shoko.")]
    public bool DryRun { get; set; } = false;

    [Display(Name = "Request Timeout (Seconds)", Description = "HTTP timeout for Scryer GraphQL requests.")]
    [Range(5, 120)]
    public int RequestTimeoutSeconds { get; set; } = 20;
}
