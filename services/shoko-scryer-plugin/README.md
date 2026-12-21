# Shoko.Plugin.Scryer

A native **Shoko Server v6 (`Shoko.Abstractions` 6.0.1 / .NET 10)** `IReleaseInfoProvider` plugin that resolves unrecognized anime files (when AniDB ED2K hash lookup misses) using **Scryer's live Multi-ID metadata** (`AniDB`, `TMDB`, `TVDB`, episode title & air date).

## How it works

1. Shoko runs its built-in **AniDB** release provider first (`ParallelMode: false`).
2. Only when AniDB has no ED2K hash match does Shoko invoke **`ScryerReleaseProvider`**.
3. The plugin translates Shoko's path (`/mount/disk/media/anime/...` → `/mnt/disk/media/anime/...`), queries Scryer GraphQL (`titlesByExternalIds` / `titles` + `title(id)` + `metadataSeries`), and verifies exact path + byte size.
4. Resolves exact `(AnidbAnimeID, AnidbEpisodeID)` in-process via Shoko's `IMetadataService`:
   - **Tier 1 (Primary):** Shoko v6 live `TMDB Episode → AniDB Episode` cross-reference, corroborated against Scryer's `externalIds.anidb` set and TVDB non-conflict check.
   - **Tier 2 (Live AniDB scan):** Scans Scryer's live `externalIds.anidb` series in Shoko (matching TMDB ID → TVDB ID → unique normalized Title + AirDate → single-AniDB S1 corroborated episode number). If an AniDB series isn't cached yet, queues a non-forced refresh via `IMetadataRefreshService` (1-hour per-anime cooldown) and throws `MetadataProviderUnavailableException` so Shoko's queue retries automatically.
5. Returns a native `ReleaseInfo` carrying `anidb://episode/{id}` + `anidb://series/{id}` cross-references (with percentage splits for multi-episode files).

## Configuration

Editable in **Shoko Web UI → Settings → Plugins → Scryer** or via environment variables:

- `SCRYER_URL` (default `http://scryer.download.svc.cluster.local:8080`)
- `SCRYER_API_KEY` (Scryer personal API key)
- `SHOKO_SCRYER_SHOKO_ROOT` (default `/mount/disk/media/anime`)
- `SHOKO_SCRYER_SCRYER_ROOT` (default `/mnt/disk/media/anime`)

## Build & Test

Requires `Shoko.Abstractions.6.0.1.nupkg` in a local NuGet source directory (copied from `/usr/src/app/build/Shoko.Abstractions.6.0.1.nupkg` inside `shoko-0`):

```sh
podman run --rm \
  -v "$PWD/services/shoko-scryer-plugin:/src" \
  -v "/tmp/shoko-sdk:/sdk:ro" \
  -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  sh -c 'dotnet nuget add source /sdk -n shoko-local && dotnet test -c Release && dotnet publish Shoko.Plugin.Scryer -c Release -o /src/dist'
```
