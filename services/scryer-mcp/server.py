#!/usr/bin/env python3
"""Guarded Scryer anime/movie import tools over MCP stdio.

Supports both:
1. qBittorrent tracked downloads via Scryer native manual import GraphQL mutations.
2. Local NAS archives (/mnt/disk/anime) and other allowed NAS folders via
   deterministic ffprobe + Scryer-template naming, atomic rename/hardlink placement,
   and post-import scanTitleLibrary verification.

No shell execution, SSH, or Kubernetes access.
"""

from __future__ import annotations

import errno
import json
import os
import re
import shutil
import stat
import subprocess
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any, Literal, NotRequired, TypedDict

ALLOWED_FACETS = {"ANIME", "MOVIE", "SERIES"}
DEFAULT_SOURCE_ROOTS = (
    "/mnt/disk/anime",
    "/mnt/disk/torrent",
    "/mnt/disk/download",
    "/mnt/disk/agent-assets",
)
SUBTITLE_EXTENSIONS = {".ass", ".ssa", ".srt", ".vtt", ".sup", ".sub", ".idx"}
VIDEO_EXTENSIONS = {".mkv", ".mp4", ".m4v", ".avi", ".webm", ".ts", ".m2ts"}

MEDIA_SETTINGS_QUERY = """
query MediaSettings($scope: ContentScopeValue!) {
  mediaSettings(scope: $scope) {
    scope
    libraryPath
    useSeasonFolders
    folderTemplate
    seasonFolderTemplate
    specialsFolderTemplate
    renameEnabled
    renameTemplate
    importMode
  }
}
"""

LIBRARIES_QUERY = """
query Libraries {
  libraries {
    id
    name
    slug
    facet
    isDefault
    qualityProfileId
  }
}
"""

TITLES_SEARCH_QUERY = """
query Titles($facet: MediaFacetValue, $query: String, $limit: Int) {
  titles(facet: $facet, query: $query, limit: $limit) {
    totalCount
    items {
      id
      name
      year
      facet
      libraryId
      libraryName
      monitored
      rootFolderPath
      episodesOnDisk
      episodesTotal
      externalIds { source kind value }
    }
  }
}
"""

TITLES_BY_EXTERNAL_QUERY = """
query TitlesByExternalIds($source: String!, $values: [String!]!) {
  titlesByExternalIds(source: $source, values: $values) {
    id
    name
    year
    facet
    libraryId
    libraryName
    monitored
    rootFolderPath
    externalIds { source kind value }
  }
}
"""

SEARCH_METADATA_QUERY = """
query SearchMetadata($query: String!, $type: MediaFacetValue!, $limit: Int!, $language: String!, $year: Int) {
  searchMetadata(query: $query, type: $type, limit: $limit, language: $language, year: $year) {
    tvdbId
    tmdbId
    smgId
    imdbId
    name
    year
    type
    status
    existingTitleId
    presentInLibraryIds
  }
}
"""

TITLE_STATE_QUERY = """
query TitleState($id: ID!) {
  title(id: $id) {
    id
    name
    year
    facet
    libraryId
    libraryName
    monitored
    rootFolderPath
    externalIds { source kind value }
    mediaFiles {
      id
      episodeId
      filePath
      sizeBytes
      role
      qualityLabel
      releaseGroup
    }
    collections {
      id
      collectionType
      collectionIndex
      label
      episodes {
        id
        episodeType
        seasonNumber
        episodeNumber
        absoluteNumber
        title
        airDate
        monitored
        mediaFiles {
          id
          filePath
          sizeBytes
        }
      }
    }
  }
  externalSubtitles(titleId: $id) {
    id
    mediaFileId
    language
    filePath
  }
}
"""

DOWNLOAD_IMPORT_QUERY = """
query DownloadImport($limit: Int, $offset: Int, $filter: DownloadImportFilterValue) {
  downloadImport(limit: $limit, offset: $offset, filter: $filter) {
    totalCount
    hasMore
    items {
      id
      titleId
      titleName
      facet
      clientId
      clientName
      clientType
      downloadClientItemId
      downloadId
      state
      displayState
      progressPercent
      sizeBytes
      importStatus
      importErrorCode
      importErrorMessage
      trackedState
      trackedStatusMessages
      attentionRequired
      attentionReason
    }
  }
}
"""

ADD_TITLE_MUTATION = """
mutation AddTitle($input: AddTitleInput!) {
  addTitle(input: $input) {
    reusedExistingTitle
    metadataHydrationState
    title {
      id
      name
      year
      facet
      libraryId
      libraryName
      monitored
      rootFolderPath
      externalIds { source kind value }
    }
  }
}
"""

BEGIN_MANUAL_IMPORT_MUTATION = """
mutation BeginManualImport($input: BeginManualImportSelectionInput!) {
  beginManualImportSelection(input: $input) {
    selectionId
    archiveExtractionNeeded
    files {
      candidateId
      fileName
      sizeBytes
      quality
      parsedSeason
      parsedEpisodes
      suggestedEpisodeId
      suggestedEpisodeIds
      suggestedEpisodeLabel
      suggestedSeriesMovieLinkId
      videoFacts {
        containerFormat
        videoCodec
        audioCodec
        videoWidth
        videoHeight
        durationSeconds
      }
    }
    availableEpisodes {
      id
      seasonNumber
      episodeNumber
      title
    }
  }
}
"""

MANUAL_IMPORT_VERDICTS_QUERY = """
query ManualImportVerdicts($selectionId: ID!, $files: [ManualImportVerdictRequestInput!]!) {
  manualImportVerdicts(selectionId: $selectionId, files: $files) {
    candidateId
    episodeIds
    verdict
    estimatedScore
    currentFile {
      quality
      releaseGroup
      score
    }
  }
}
"""

QUEUE_MANUAL_IMPORT_MUTATION = """
mutation QueueManualImport($input: QueueManualImportInput!) {
  queueManualImport(input: $input) {
    kind
    downloadClientItemId
    clientId
    clientType
    importId
    commandId
    removed
  }
}
"""

SCAN_TITLE_MUTATION = """
mutation ScanTitle($titleId: ID!) {
  scanTitleLibrary(titleId: $titleId) {
    scanned
    matched
    imported
    skipped
    unmatched
  }
}
"""

PENDING_IMPORTS_QUERY = """
query PendingImports($facet: MediaFacetValue!, $status: PendingImportStatusValue!, $limit: Int!, $offset: Int!) {
  pendingImports(facet: $facet, status: $status, limit: $limit, offset: $offset) {
    totalCount
    items {
      id
      titleId
      titleName
      displayName
      path
      reason
      reasonClass
      sizeBytes
    }
  }
}
"""


class SubtitleInput(TypedDict):
    path: str
    language: NotRequired[str]
    forced: NotRequired[bool]
    default: NotRequired[bool]


class LocalImportItem(TypedDict):
    path: str
    episode_ids: NotRequired[list[str]]
    expected_size: NotRequired[int]
    mode: NotRequired[Literal["move", "hardlink"]]
    source_type: NotRequired[str]
    revision: NotRequired[str]
    release_group: NotRequired[str]
    edition: NotRequired[str]
    subtitles: NotRequired[list[SubtitleInput]]


class TorrentMappingItem(TypedDict):
    candidate_id: str
    episode_ids: list[str]
    series_movie_link_id: NotRequired[str]


def sanitize_component(value: str) -> str:
    """Match Scryer filesystem sanitization (disallow slashes, control chars, Windows specials)."""
    cleaned = re.sub(r"[\x00-\x1f<>:\"/\\|?*]", " ", value)
    cleaned = re.sub(r"\s+", " ", cleaned).strip(" .")
    return cleaned


def truncate_text(value: str, limit: int) -> str:
    value = value.strip()
    if len(value) <= limit:
        return value
    return value[:limit].rstrip(" .-")


def title_with_year(name: str, year: int | None) -> str:
    name = name.strip()
    if re.search(r"[\(\[]\d{4}[\)\]]$", name):
        return name
    if year:
        return f"{name} ({year})"
    return name


def parse_int(value: Any) -> int | None:
    if value is None:
        return None
    try:
        return int(str(value).strip())
    except (TypeError, ValueError):
        return None


def external_id(external_ids: list[dict[str, Any]], source: str) -> str | None:
    for item in external_ids or []:
        if str(item.get("source", "")).lower() == source.lower():
            val = str(item.get("value", "")).strip()
            if val:
                return val
    return None


def normalize_video_codec(codec_name: str | None) -> str:
    c = (codec_name or "").lower()
    mapping = {
        "h264": "H.264",
        "avc": "H.264",
        "hevc": "H.265",
        "h265": "H.265",
        "av1": "AV1",
        "vp9": "VP9",
        "mpeg4": "MPEG-4",
        "mpeg2video": "MPEG-2",
        "vc1": "VC-1",
    }
    return mapping.get(c, c.upper() if c else "")


def normalize_audio_codec(codec_name: str | None, profile: str | None = None) -> str:
    c = (codec_name or "").lower()
    p = (profile or "").lower()
    if c == "dts":
        if "dts-hd ma" in p or "ma" in p:
            return "DTS-HD MA"
        if "dts-hd hra" in p or "hra" in p:
            return "DTS-HD HRA"
        return "DTS"
    mapping = {
        "aac": "AAC",
        "eac3": "EAC3",
        "ac3": "AC3",
        "truehd": "TrueHD",
        "flac": "FLAC",
        "opus": "Opus",
        "vorbis": "Vorbis",
        "mp3": "MP3",
        "pcm_s16le": "PCM",
        "pcm_s24le": "PCM",
    }
    return mapping.get(c, c.upper() if c else "")


def normalize_channels(channels: int | None, layout: str | None = None) -> str:
    if layout:
        m = re.search(r"(\d+\.\d+)", layout)
        if m:
            return m.group(1)
        if layout.lower() == "stereo":
            return "2.0"
        if layout.lower() == "mono":
            return "1.0"
    if not channels:
        return ""
    table = {1: "1.0", 2: "2.0", 3: "2.1", 6: "5.1", 8: "7.1"}
    return table.get(channels, f"{channels}.0")


def infer_resolution(width: int | None, height: int | None) -> str:
    w = width or 0
    h = height or 0
    if w >= 3600 or h >= 2000:
        return "2160p"
    if w >= 1800 or h >= 1000:
        return "1080p"
    if w >= 1200 or h >= 680:
        return "720p"
    if w >= 900 or h >= 540:
        return "576p"
    if w > 0 or h > 0:
        return "480p"
    return ""


def infer_dynamic_range(vstream: dict[str, Any]) -> str:
    side_data = vstream.get("side_data_list") or []
    has_dovi = any("dovi" in str(sd.get("side_data_type", "")).lower() for sd in side_data)
    has_hdr10plus = any("hdr10+" in str(sd.get("side_data_type", "")).lower() or "2094-40" in str(sd.get("side_data_type", "")).lower() for sd in side_data)
    transfer = (vstream.get("color_transfer") or "").lower()
    has_pq = transfer == "smpte2084"
    has_hlg = transfer == "arib-std-b67"
    if has_dovi and has_hdr10plus:
        return "DV HDR10Plus"
    if has_dovi and has_pq:
        return "DV HDR10"
    if has_dovi:
        return "DV"
    if has_hdr10plus:
        return "HDR10Plus"
    if has_pq:
        return "HDR10"
    if has_hlg:
        return "HLG"
    return ""


def probe_media(path: Path, ffprobe_bin: str = "ffprobe") -> dict[str, Any]:
    cmd = [
        ffprobe_bin,
        "-v",
        "error",
        "-print_format",
        "json",
        "-show_format",
        "-show_streams",
        str(path),
    ]
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=25, check=False)
    except FileNotFoundError:
        raise RuntimeError(f"ffprobe binary not found: {ffprobe_bin}") from None
    except subprocess.TimeoutExpired:
        raise RuntimeError(f"ffprobe timed out on {path.name}") from None
    if proc.returncode != 0:
        raise ValueError(f"ffprobe could not read media container: {path.name}")
    data = json.loads(proc.stdout or "{}")
    streams = data.get("streams") or []
    video_streams = [s for s in streams if s.get("codec_type") == "video" and (s.get("disposition") or {}).get("attached_pic", 0) == 0]
    audio_streams = [s for s in streams if s.get("codec_type") == "audio"]
    if not video_streams:
        raise ValueError(f"File has no video stream: {path.name}")
    vs = video_streams[0]
    as0 = audio_streams[0] if audio_streams else None
    return {
        "quality": infer_resolution(parse_int(vs.get("width")), parse_int(vs.get("height"))),
        "video_codec": normalize_video_codec(vs.get("codec_name")),
        "dynamic_range": infer_dynamic_range(vs),
        "audio_codec": normalize_audio_codec(as0.get("codec_name"), as0.get("profile")) if as0 else "",
        "audio_channels": normalize_channels(parse_int(as0.get("channels")), as0.get("channel_layout")) if as0 else "",
        "audio_stream_count": len(audio_streams),
        "duration_seconds": float((data.get("format") or {}).get("duration") or 0.0),
    }


def parse_source_hints(path: Path) -> dict[str, str]:
    """Extract source type, revision, and release group from filename + immediate parent folder."""
    stem = path.stem
    parent = path.parent.name
    combined = f"{parent} {stem}"

    # Source type
    source = ""
    if re.search(r"(?i)\b(uhd[\s._-]*bluray|blu[\s._-]*ray|bdremux|bdrip|bdmv)\b|\(bd\b|\[bd\b", combined):
        source = "BluRay"
    elif re.search(r"(?i)\b(web[\s._-]*dl|webdl|amzn|nf|dsnp|crunchyroll|cr|b-global|bilibili)\b", combined):
        source = "WEB-DL"
    elif re.search(r"(?i)\bweb[\s._-]*rip\b|\bwebrip\b", combined):
        source = "WEBRip"
    elif re.search(r"(?i)\bhdtv\b", combined):
        source = "HDTV"
    elif re.search(r"(?i)\b(dvdrip|dvd|sdtv)\b", combined):
        source = "DVD"

    # Revision
    revision = ""
    if re.search(r"(?i)\bproper\b", stem):
        revision = "PROPER"
    elif re.search(r"(?i)\brepack\b", stem):
        revision = "REPACK"
    else:
        mv = re.search(r"(?i)(?:\b|\d)v([2-9])\b", stem)
        if mv:
            revision = f"v{mv.group(1)}"

    # Release group: 1) leading [Group], 2) trailing -Group, 3) parent fansub folder if short/clean
    group = ""
    m_lead = re.match(r"^\[([^\[\]]{2,40})\]", stem.strip())
    if m_lead:
        cand = m_lead.group(1).strip()
        if not re.fullmatch(r"[0-9A-Fa-f]{8}|\d{3,4}p|BD|HD|SD", cand, re.IGNORECASE):
            group = cand
    if not group:
        # Remove trailing CRC like [A1B2C3D4]
        trimmed = re.sub(r"[\s._-]*\[[0-9A-Fa-f]{8}\]$", "", stem.strip())
        m_trail = re.search(r"-([A-Za-z0-9][A-Za-z0-9_.&+]{1,35})$", trimmed)
        if m_trail:
            cand = m_trail.group(1)
            if not re.fullmatch(r"(?i)(1080p|720p|2160p|480p|x264|x265|h264|h265|hevc|avc|aac|flac|opus|web|dl|rip|bd|dvd|10bit|8bit)", cand):
                group = cand
    if not group and parent and not re.match(r"(?i)^(season\s*\d+|specials|sub|subtitles|s\d+|downloads?|anime|torrent|[a-z])$", parent):
        # Strip trailing tags like " (BD 1080p)" or " (BD)"
        cleaned_parent = re.sub(r"\s*\([^)]*\)\s*$", "", parent).strip()
        if 2 <= len(cleaned_parent) <= 35 and "/" not in cleaned_parent:
            group = cleaned_parent

    return {
        "source": source,
        "revision": revision,
        "group": sanitize_component(group),
    }


def format_number_span(nums: list[int], width: int) -> str:
    ordered = sorted(set(nums))
    if not ordered:
        return ""
    if len(ordered) == 1:
        return f"{ordered[0]:0{width}d}"
    if ordered == list(range(ordered[0], ordered[-1] + 1)):
        return f"{ordered[0]:0{width}d}-{ordered[-1]:0{width}d}"
    return "-".join(f"{n:0{width}d}" for n in ordered)


def format_episode_code(season: int, ep_numbers: list[int]) -> str:
    ordered = sorted(set(ep_numbers))
    if len(ordered) == 1:
        return f"S{season:02d}E{ordered[0]:02d}"
    return f"S{season:02d}E{ordered[0]:02d}-E{ordered[-1]:02d}"


def build_media_tags(source: str, quality: str, revision: str, audio_codec: str,
                     audio_channels: str, dynamic_range: str, video_codec: str, group: str) -> str:
    parts: list[str] = []
    q_inner = f"{source}-{quality}" if (source and quality) else (source or quality)
    if revision:
        q_inner = f"{q_inner} {revision}".strip()
    if q_inner:
        parts.append(f"[{q_inner}]")
    a_inner = " ".join(x for x in (audio_codec, audio_channels) if x).strip()
    if a_inner:
        parts.append(f"[{a_inner}]")
    if dynamic_range:
        parts.append(f"[{dynamic_range}]")
    if video_codec:
        parts.append(f"[{video_codec}]")
    tag_str = "".join(parts)
    if group:
        tag_str = f"{tag_str}-{group}" if tag_str else group
    return tag_str


def render_episode_filename(title_name: str, year: int | None, season: int,
                            ep_numbers: list[int], abs_numbers: list[int],
                            ep_titles: list[str], tags: str, ext: str) -> str:
    twy = sanitize_component(title_with_year(title_name, year))
    ep_code = format_episode_code(season, ep_numbers)
    segments = [twy, ep_code]
    if season > 0 and abs_numbers:
        segments.append(format_number_span(abs_numbers, 3))
    clean_titles = [sanitize_component(t) for t in ep_titles if t and t.strip()]
    if clean_titles:
        joined = " + ".join(dict.fromkeys(clean_titles))
        segments.append(truncate_text(joined, 64))
    stem = " - ".join(s for s in segments if s)
    if tags:
        stem = f"{stem} {tags}"
    return f"{stem}.{ext.lstrip('.')}"


def render_movie_filename(title_name: str, year: int | None, tmdb_id: str | None,
                          edition: str, tags: str, ext: str) -> str:
    twy = sanitize_component(title_with_year(title_name, year))
    head = twy
    if tmdb_id:
        head += f" [tmdbid-{tmdb_id}]"
    if edition:
        head += f" {{edition-{sanitize_component(edition)}}}"
    stem = f"{head} - {tags}" if tags else head
    return f"{stem}.{ext.lstrip('.')}"


def derive_series_folder(title_obj: dict[str, Any]) -> Path:
    root = Path(title_obj.get("rootFolderPath") or "/mnt/disk/media/anime")
    # Reuse existing folder on disk if title already has any mediaFiles under root.
    for mf in title_obj.get("mediaFiles") or []:
        fp = mf.get("filePath")
        if not fp:
            continue
        p = Path(fp)
        try:
            rel = p.relative_to(root)
        except ValueError:
            continue
        if len(rel.parts) >= 2:
            return root / rel.parts[0]
    twy = sanitize_component(title_with_year(title_obj["name"], title_obj.get("year")))
    ext_ids = title_obj.get("externalIds") or []
    facet = str(title_obj.get("facet", "")).upper()
    if facet == "MOVIE":
        tmdb = external_id(ext_ids, "tmdb")
        folder = f"{twy} [tmdbid-{tmdb}]" if tmdb else twy
    else:
        tvdb = external_id(ext_ids, "tvdb")
        folder = f"{twy} [tvdbid-{tvdb}]" if tvdb else twy
    return root / folder


def atomic_place(src: Path, dst: Path, mode: Literal["move", "hardlink"], staging_dir: Path) -> None:
    dst.parent.mkdir(parents=True, exist_ok=True)
    if dst.exists():
        raise ValueError(f"Destination already exists: {dst}")
    if mode == "hardlink":
        try:
            os.link(src, dst)
        except OSError as err:
            if err.errno == errno.EXDEV:
                raise RuntimeError(f"Cannot hardlink across filesystems: {src} -> {dst}") from None
            raise
        return
    # mode == "move"
    try:
        os.rename(src, dst)
    except OSError as err:
        if err.errno != errno.EXDEV:
            raise
        # Cross-device safe move: copy into staging (outside Shoko watch root), then atomic rename.
        staging_dir.mkdir(parents=True, exist_ok=True)
        tmp = staging_dir / f".import-{os.getpid()}-{dst.name}"
        try:
            shutil.copy2(src, tmp)
            if tmp.stat().st_size != src.stat().st_size:
                raise RuntimeError("Cross-device staged copy size mismatch")
            os.rename(tmp, dst)
            src.unlink()
        except Exception:
            if tmp.exists():
                tmp.unlink(missing_ok=True)
            raise


class ScryerClient:
    def __init__(
        self,
        url: str,
        key: str,
        source_roots: tuple[str, ...] = DEFAULT_SOURCE_ROOTS,
        archive_root: str = "/mnt/disk/anime",
        torrent_root: str = "/mnt/disk/torrent",
        staging_dir: str = "/mnt/disk/agent-assets/anime/.staging",
        required_owner: tuple[int, int] | None = (1000, 1000),
        ffprobe_bin: str = "ffprobe",
    ):
        parsed = urllib.parse.urlsplit(url)
        if (
            parsed.scheme not in {"http", "https"}
            or not parsed.hostname
            or parsed.username
            or parsed.password
            or parsed.query
            or parsed.fragment
        ):
            raise ValueError("SCRYER_URL must be an HTTP(S) base URL without credentials/query")
        if not key:
            raise ValueError("SCRYER_API_KEY is not configured")
        self.base = url.rstrip("/")
        self.graphql_url = self.base if self.base.endswith("/graphql") else f"{self.base}/graphql"
        self.key = key
        self.source_roots = [Path(r) for r in source_roots]
        self.archive_root = Path(archive_root)
        self.torrent_root = Path(torrent_root)
        self.staging_dir = Path(staging_dir)
        self.required_owner = required_owner
        self.ffprobe_bin = ffprobe_bin

    def gql(self, query: str, variables: dict[str, Any] | None = None, timeout: int = 45) -> dict[str, Any]:
        payload = json.dumps({"query": query, "variables": variables or {}}).encode("utf-8")
        req = urllib.request.Request(
            self.graphql_url,
            data=payload,
            method="POST",
            headers={
                "Authorization": f"Bearer {self.key}",
                "Content-Type": "application/json",
                "Accept": "application/json",
            },
        )
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                raw = resp.read(16 * 1024 * 1024 + 1)
        except urllib.error.HTTPError as err:
            raise RuntimeError(f"Scryer HTTP {err.code} on GraphQL request") from None
        except (urllib.error.URLError, TimeoutError):
            raise RuntimeError("Scryer is unreachable at its configured application URL") from None
        if len(raw) > 16 * 1024 * 1024:
            raise RuntimeError("Scryer GraphQL response exceeded size limit")
        body = json.loads(raw.decode("utf-8"))
        if body.get("errors"):
            msg = "; ".join(str(e.get("message", "GraphQL error")) for e in body["errors"][:3])
            raise RuntimeError(f"Scryer GraphQL error: {msg}")
        return body.get("data") or {}

    def status(self) -> dict[str, Any]:
        libs = self.gql(LIBRARIES_QUERY).get("libraries") or []
        anime_cfg = self.gql(MEDIA_SETTINGS_QUERY, {"scope": "ANIME"}).get("mediaSettings")
        movie_cfg = self.gql(MEDIA_SETTINGS_QUERY, {"scope": "MOVIE"}).get("mediaSettings")
        return {
            "ok": True,
            "libraries": libs,
            "animeSettings": anime_cfg,
            "movieSettings": movie_cfg,
            "allowedSourceRoots": [str(r) for r in self.source_roots],
        }

    def find_title(self, query: str, facet: str = "ANIME", lookup: bool = False, year: int | None = None) -> dict[str, Any]:
        facet = facet.upper()
        if facet not in ALLOWED_FACETS:
            raise ValueError(f"Unsupported facet: {facet}")
        q = query.strip()
        if not q or len(q) > 150:
            raise ValueError("Provide a nonempty query (max 150 chars)")
        if lookup:
            items = self.gql(
                SEARCH_METADATA_QUERY,
                {"query": q, "type": facet, "limit": 20, "language": "eng", "year": year},
            ).get("searchMetadata") or []
            return {"lookup": True, "matches": items, "total": len(items)}
        m_ext = re.fullmatch(r"(tvdb|anidb|tmdb|imdb|mal|anilist):([A-Za-z0-9_-]+)", q, re.IGNORECASE)
        if m_ext:
            src, val = m_ext.group(1).lower(), m_ext.group(2)
            rows = self.gql(TITLES_BY_EXTERNAL_QUERY, {"source": src, "values": [val]}).get("titlesByExternalIds") or []
            rows = [r for r in rows if str(r.get("facet", "")).upper() == facet]
            return {"lookup": False, "matches": rows[:20], "total": len(rows)}
        res = self.gql(TITLES_SEARCH_QUERY, {"facet": facet, "query": q, "limit": 20}).get("titles") or {}
        items = res.get("items") or []
        return {"lookup": False, "matches": items, "total": res.get("totalCount", len(items))}

    def _raw_title_state(self, title_id: str) -> tuple[dict[str, Any], list[dict[str, Any]]]:
        data = self.gql(TITLE_STATE_QUERY, {"id": title_id})
        title_obj = data.get("title")
        if not title_obj:
            raise ValueError(f"Title not found in Scryer: {title_id}")
        return title_obj, data.get("externalSubtitles") or []

    def title_state(self, title_id: str, season: int | None = None) -> dict[str, Any]:
        t, ext_subs = self._raw_title_state(title_id)
        eps: list[dict[str, Any]] = []
        for col in t.get("collections") or []:
            for ep in col.get("episodes") or []:
                snum = parse_int(ep.get("seasonNumber"))
                if season is not None and snum != season:
                    continue
                mfs = ep.get("mediaFiles") or []
                eps.append(
                    {
                        "id": ep["id"],
                        "seasonNumber": snum,
                        "episodeNumber": parse_int(ep.get("episodeNumber")),
                        "absoluteNumber": parse_int(ep.get("absoluteNumber")),
                        "episodeType": ep.get("episodeType"),
                        "title": ep.get("title"),
                        "airDate": ep.get("airDate"),
                        "hasFile": len(mfs) > 0,
                        "mediaFileIds": [m["id"] for m in mfs],
                    }
                )
        eps.sort(key=lambda e: (e["seasonNumber"] if e["seasonNumber"] is not None else 9999, e["episodeNumber"] if e["episodeNumber"] is not None else 9999))
        selected = eps[:500]
        return {
            "title": {
                "id": t["id"],
                "name": t["name"],
                "year": t.get("year"),
                "facet": t["facet"],
                "libraryId": t.get("libraryId"),
                "libraryName": t.get("libraryName"),
                "monitored": t.get("monitored"),
                "rootFolderPath": t.get("rootFolderPath"),
                "seriesFolder": str(derive_series_folder(t)),
                "externalIds": t.get("externalIds") or [],
            },
            "episodes": selected,
            "mediaFiles": [
                {
                    "id": mf["id"],
                    "episodeId": mf.get("episodeId"),
                    "filePath": mf["filePath"],
                    "sizeBytes": mf.get("sizeBytes"),
                    "qualityLabel": mf.get("qualityLabel"),
                    "releaseGroup": mf.get("releaseGroup"),
                }
                for mf in (t.get("mediaFiles") or [])
            ],
            "externalSubtitles": ext_subs,
            "totalEpisodes": len(eps),
            "truncated": len(eps) > 500,
        }

    def download_queue(self, facet: str | None = None, filter_mode: str = "ALL",
                       download_id: str | None = None, limit: int = 50) -> dict[str, Any]:
        limit = max(1, min(limit, 200))
        res = self.gql(DOWNLOAD_IMPORT_QUERY, {"limit": limit, "offset": 0, "filter": filter_mode}).get("downloadImport") or {}
        items = res.get("items") or []
        if facet:
            f_up = facet.upper()
            items = [i for i in items if (i.get("facet") or "").upper() == f_up or i.get("facet") is None]
        if download_id:
            target = download_id.lower()
            items = [i for i in items if target in {str(i.get("downloadId") or "").lower(), str(i.get("downloadClientItemId") or "").lower()}]
        return {"items": items, "totalCount": res.get("totalCount", len(items)), "hasMore": res.get("hasMore", False)}

    def add_title(self, name: str, facet: str = "ANIME", tvdb_id: str | None = None,
                  tmdb_id: int | None = None, library_id: str | None = None, year: int | None = None) -> dict[str, Any]:
        facet = facet.upper()
        if facet not in ALLOWED_FACETS:
            raise ValueError(f"Unsupported facet: {facet}")
        if not name.strip():
            raise ValueError("Title name is required")
        # Check existing first
        if tvdb_id:
            existing = self.find_title(f"tvdb:{tvdb_id}", facet=facet)["matches"]
            if existing:
                return {"alreadyExists": True, "title": existing[0]}
        if tmdb_id:
            existing = self.find_title(f"tmdb:{tmdb_id}", facet=facet)["matches"]
            if existing:
                return {"alreadyExists": True, "title": existing[0]}
        if not library_id:
            libs = self.gql(LIBRARIES_QUERY).get("libraries") or []
            if facet == "ANIME":
                lib = next((l for l in libs if l["facet"] == "ANIME"), None)
            elif facet == "MOVIE":
                lib = next((l for l in libs if l["slug"] == "anime-movies"), None) or next((l for l in libs if l["facet"] == "MOVIE"), None)
            else:
                lib = next((l for l in libs if l["facet"] == "SERIES"), None)
            if not lib:
                raise ValueError(f"No Scryer library found for facet {facet}")
            library_id = lib["id"]
        inp: dict[str, Any] = {
            "name": name.strip(),
            "facet": facet,
            "libraryId": library_id,
            "monitored": False,
            "tags": [],
            "options": {"monitorType": "NONE", "useSeasonFolders": True},
        }
        if tvdb_id:
            inp["tvdbId"] = str(tvdb_id)
        if tmdb_id is not None:
            inp["tmdbId"] = int(tmdb_id)
        if year is not None:
            inp["year"] = int(year)
        res = self.gql(ADD_TITLE_MUTATION, {"input": inp}).get("addTitle") or {}
        return {
            "alreadyExists": bool(res.get("reusedExistingTitle")),
            "metadataHydrationState": res.get("metadataHydrationState"),
            "title": res.get("title"),
        }

    def inspect_torrent_import(self, client_id: str, client_type: str, download_client_item_id: str,
                               title_id: str, extract_archives: bool = False) -> dict[str, Any]:
        res = self.gql(
            BEGIN_MANUAL_IMPORT_MUTATION,
            {
                "input": {
                    "clientId": client_id,
                    "clientType": client_type,
                    "downloadClientItemId": download_client_item_id,
                    "titleId": title_id,
                    "extractArchives": bool(extract_archives),
                }
            },
        ).get("beginManualImportSelection") or {}
        eps = res.get("availableEpisodes") or []
        return {
            "selectionId": res.get("selectionId"),
            "archiveExtractionNeeded": res.get("archiveExtractionNeeded"),
            "files": res.get("files") or [],
            "availableEpisodesCount": len(eps),
            "availableEpisodes": eps[:200],
            "episodesTruncated": len(eps) > 200,
        }

    def manual_import_torrent(self, selection_id: str, files: list[TorrentMappingItem],
                              allow_replace: bool = False) -> dict[str, Any]:
        if not 1 <= len(files) <= 50:
            raise ValueError("Provide 1–50 mapped torrent files per call")
        seen_cands: set[str] = set()
        seen_eps: set[str] = set()
        verdict_req = []
        queue_files = []
        for item in files:
            cid = item["candidate_id"]
            ep_ids = item["episode_ids"]
            if not cid or cid in seen_cands:
                raise ValueError(f"Invalid or duplicate candidate_id: {cid}")
            if not ep_ids and not item.get("series_movie_link_id"):
                raise ValueError(f"Candidate {cid} requires episode_ids or series_movie_link_id")
            if len(set(ep_ids)) != len(ep_ids) or seen_eps.intersection(ep_ids):
                raise ValueError(f"Duplicate episode_ids in mapping for candidate {cid}")
            seen_cands.add(cid)
            seen_eps.update(ep_ids)
            verdict_req.append({"candidateId": cid, "episodeIds": ep_ids})
            entry: dict[str, Any] = {"candidateId": cid, "episodeIds": ep_ids}
            if item.get("series_movie_link_id"):
                entry["seriesMovieLinkId"] = item["series_movie_link_id"]
            queue_files.append(entry)

        verdicts = self.gql(
            MANUAL_IMPORT_VERDICTS_QUERY,
            {"selectionId": selection_id, "files": verdict_req},
        ).get("manualImportVerdicts") or []
        if not allow_replace:
            blocked = [v for v in verdicts if v.get("verdict") != "NO_CURRENT_FILE" or v.get("currentFile") is not None]
            if blocked:
                raise ValueError(
                    "Refusing to overwrite existing episode file(s) without allow_replace=true: "
                    + ", ".join(f"{b['candidateId']}({b.get('verdict')})" for b in blocked[:5])
                )
        action = self.gql(
            QUEUE_MANUAL_IMPORT_MUTATION,
            {"input": {"selectionId": selection_id, "files": queue_files}},
        ).get("queueManualImport") or {}
        return {
            "queued": True,
            "files": len(queue_files),
            "verdicts": verdicts,
            "action": action,
            "next": "Re-read title_state and download_queue to confirm completion; queueing is not proof of import.",
        }

    def _validate_source_path(self, raw_path: str) -> tuple[Path, os.stat_result]:
        p = Path(raw_path)
        if not p.is_absolute():
            raise ValueError(f"Source path must be absolute: {raw_path}")
        try:
            resolved = p.resolve(strict=True)
        except FileNotFoundError:
            raise ValueError(f"Source file does not exist: {raw_path}") from None
        if resolved != p:
            raise ValueError(f"Source path must be canonical (no symlinks or '..'): {raw_path}")
        if not any(resolved.is_relative_to(r.resolve()) for r in self.source_roots):
            raise ValueError(f"Source path is outside allowed roots: {raw_path}")
        st = p.lstat()
        if not stat.S_ISREG(st.st_mode) or st.st_size <= 0:
            raise ValueError(f"Source must be a non-empty regular file: {raw_path}")
        if self.required_owner is not None and (st.st_uid, st.st_gid) != self.required_owner:
            raise ValueError(
                f"Source ownership is {st.st_uid}:{st.st_gid}, expected "
                f"{self.required_owner[0]}:{self.required_owner[1]}: {raw_path}"
            )
        return p, st

    def _resolve_mode(self, src: Path, requested: str | None, default_mode: str | None) -> Literal["move", "hardlink"]:
        in_torrent = src.is_relative_to(self.torrent_root.resolve())
        in_archive = src.is_relative_to(self.archive_root.resolve())
        if in_torrent:
            if requested == "move":
                raise ValueError(f"Refusing mode=move on torrent source (seeding protection): {src}")
            return "hardlink"
        chosen = requested or default_mode or ("move" if in_archive else "hardlink")
        if chosen not in {"move", "hardlink"}:
            raise ValueError(f"Unsupported local import mode: {chosen}")
        return chosen  # type: ignore[return-value]

    def plan_local_import(
        self,
        title_id: str,
        files: list[LocalImportItem],
        default_mode: Literal["move", "hardlink"] | None = None,
        allow_silent: bool = False,
    ) -> dict[str, Any]:
        if not 1 <= len(files) <= 50:
            raise ValueError("Provide 1–50 local files per batch")
        t, _ = self._raw_title_state(title_id)
        facet = str(t["facet"]).upper()
        series_folder = derive_series_folder(t)

        # Build episode lookup for ANIME/SERIES
        ep_by_id: dict[str, dict[str, Any]] = {}
        for col in t.get("collections") or []:
            for ep in col.get("episodes") or []:
                ep_by_id[ep["id"]] = ep

        seen_sources: set[Path] = set()
        seen_dests: set[Path] = set()
        seen_ep_ids: set[str] = set()
        planned: list[dict[str, Any]] = []

        for item in files:
            src, st = self._validate_source_path(item["path"])
            if src.suffix.lower() not in VIDEO_EXTENSIONS:
                raise ValueError(f"Unsupported video extension: {src.name}")
            if item.get("expected_size") is not None and st.st_size != item["expected_size"]:
                raise ValueError(f"Source size changed ({st.st_size} != {item['expected_size']}): {src.name}")
            if src in seen_sources:
                raise ValueError(f"Duplicate source path in batch: {src}")
            seen_sources.add(src)

            mode = self._resolve_mode(src, item.get("mode"), default_mode)
            probed = probe_media(src, self.ffprobe_bin)
            if probed["audio_stream_count"] == 0 and not allow_silent:
                raise ValueError(f"File has no audio streams (held by default; pass allow_silent=true if explicitly authorized): {src.name}")

            hints = parse_source_hints(src)
            source_type = item.get("source_type") if item.get("source_type") is not None else hints["source"]
            revision = item.get("revision") if item.get("revision") is not None else hints["revision"]
            group = sanitize_component(item.get("release_group") if item.get("release_group") is not None else hints["group"])
            tags = build_media_tags(
                source=source_type,
                quality=probed["quality"],
                revision=revision,
                audio_codec=probed["audio_codec"],
                audio_channels=probed["audio_channels"],
                dynamic_range=probed["dynamic_range"],
                video_codec=probed["video_codec"],
                group=group,
            )

            ep_ids = list(item.get("episode_ids") or [])
            if facet == "MOVIE":
                if ep_ids:
                    raise ValueError("MOVIE imports must not specify episode_ids")
                if t.get("mediaFiles"):
                    raise ValueError(f"Movie already has a library file; refusing overwrite: {t['name']}")
                if len(files) > 1:
                    raise ValueError("MOVIE import expects 1 primary video file per call")
                fname = render_movie_filename(
                    title_name=t["name"],
                    year=t.get("year"),
                    tmdb_id=external_id(t.get("externalIds") or [], "tmdb"),
                    edition=item.get("edition") or "",
                    tags=tags,
                    ext=src.suffix,
                )
                dst = series_folder / fname
                season_num = None
                ep_nums: list[int] = []
            else:
                if not ep_ids or len(set(ep_ids)) != len(ep_ids) or seen_ep_ids.intersection(ep_ids):
                    raise ValueError(f"Empty or duplicate episode_ids for {src.name}")
                target_eps = []
                for eid in ep_ids:
                    ep = ep_by_id.get(eid)
                    if ep is None:
                        raise ValueError(f"Episode {eid} does not belong to title {title_id}")
                    if ep.get("mediaFiles"):
                        raise ValueError(f"Episode S{ep.get('seasonNumber')}E{ep.get('episodeNumber')} ({eid}) already has a file; refusing overwrite")
                    target_eps.append(ep)
                seasons = {parse_int(ep.get("seasonNumber")) for ep in target_eps}
                if len(seasons) != 1 or None in seasons:
                    raise ValueError(f"Mapped episodes must share one valid season number: {src.name}")
                season_num = next(iter(seasons))
                assert season_num is not None
                target_eps.sort(key=lambda e: parse_int(e.get("episodeNumber")) or 0)
                ep_nums = [parse_int(ep.get("episodeNumber")) for ep in target_eps]
                if any(n is None for n in ep_nums):
                    raise ValueError(f"Mapped episode is missing episodeNumber: {src.name}")
                ep_nums_int = [n for n in ep_nums if n is not None]
                abs_nums = [n for n in (parse_int(ep.get("absoluteNumber")) for ep in target_eps) if n is not None]
                ep_titles = [str(ep.get("title") or "") for ep in target_eps]
                season_dir = series_folder / ("Specials" if season_num == 0 else f"Season {season_num:02d}")
                fname = render_episode_filename(
                    title_name=t["name"],
                    year=t.get("year"),
                    season=season_num,
                    ep_numbers=ep_nums_int,
                    abs_numbers=abs_nums,
                    ep_titles=ep_titles,
                    tags=tags,
                    ext=src.suffix,
                )
                dst = season_dir / fname
                seen_ep_ids.update(ep_ids)

            if dst in seen_dests or dst.exists():
                raise ValueError(f"Destination path collision or already exists: {dst}")
            seen_dests.add(dst)

            # Optional companion subtitles
            planned_subs: list[dict[str, Any]] = []
            for sub in item.get("subtitles") or []:
                s_src, s_st = self._validate_source_path(sub["path"])
                if s_src.suffix.lower() not in SUBTITLE_EXTENSIONS:
                    raise ValueError(f"Unsupported subtitle extension: {s_src.name}")
                if s_src in seen_sources:
                    raise ValueError(f"Duplicate subtitle source path: {s_src}")
                seen_sources.add(s_src)
                lang = re.sub(r"[^a-zA-Z0-9_-]", "", (sub.get("language") or "vi")).lower() or "vi"
                suffix_flags = ""
                if sub.get("default"):
                    suffix_flags += ".default"
                if sub.get("forced"):
                    suffix_flags += ".forced"
                s_dst = dst.with_name(f"{dst.stem}.{lang}{suffix_flags}{s_src.suffix.lower()}")
                if s_dst in seen_dests or s_dst.exists():
                    raise ValueError(f"Subtitle destination collision: {s_dst}")
                seen_dests.add(s_dst)
                s_mode = self._resolve_mode(s_src, item.get("mode"), default_mode)
                planned_subs.append(
                    {
                        "source": str(s_src),
                        "destination": str(s_dst),
                        "mode": s_mode,
                        "language": lang,
                        "size": s_st.st_size,
                        "mtime_ns": s_st.st_mtime_ns,
                    }
                )

            planned.append(
                {
                    "source": str(src),
                    "destination": str(dst),
                    "mode": mode,
                    "episode_ids": ep_ids,
                    "season": season_num,
                    "episodes": ep_nums,
                    "size": st.st_size,
                    "mtime_ns": st.st_mtime_ns,
                    "probed": probed,
                    "parsed": {"source": source_type, "revision": revision, "group": group},
                    "subtitles": planned_subs,
                }
            )

        return {
            "dryRun": True,
            "ready": True,
            "title": {"id": t["id"], "name": t["name"], "facet": facet, "seriesFolder": str(series_folder)},
            "count": len(planned),
            "items": planned,
        }

    def import_local_files(
        self,
        title_id: str,
        files: list[LocalImportItem],
        default_mode: Literal["move", "hardlink"] | None = None,
        allow_silent: bool = False,
        scan_after: bool = True,
    ) -> dict[str, Any]:
        plan = self.plan_local_import(title_id, files, default_mode=default_mode, allow_silent=allow_silent)
        # Recheck source signatures immediately before mutating filesystem.
        for row in plan["items"]:
            st = Path(row["source"]).lstat()
            if (st.st_size, st.st_mtime_ns) != (row["size"], row["mtime_ns"]):
                raise ValueError(f"Source changed during validation: {row['source']}")
            for sub in row["subtitles"]:
                sst = Path(sub["source"]).lstat()
                if (sst.st_size, sst.st_mtime_ns) != (sub["size"], sub["mtime_ns"]):
                    raise ValueError(f"Subtitle changed during validation: {sub['source']}")

        placed: list[dict[str, Any]] = []
        for row in plan["items"]:
            atomic_place(Path(row["source"]), Path(row["destination"]), row["mode"], self.staging_dir)
            for sub in row["subtitles"]:
                atomic_place(Path(sub["source"]), Path(sub["destination"]), sub["mode"], self.staging_dir)
            placed.append(row)

        scan_summary = None
        if scan_after:
            scan_summary = self.gql(SCAN_TITLE_MUTATION, {"titleId": title_id}).get("scanTitleLibrary")

        # Post-import verification against live Scryer + disk
        t_after, subs_after = self._raw_title_state(title_id)
        mf_by_path = {mf["filePath"]: mf for mf in (t_after.get("mediaFiles") or [])}
        ep_after: dict[str, dict[str, Any]] = {}
        for col in t_after.get("collections") or []:
            for ep in col.get("episodes") or []:
                ep_after[ep["id"]] = ep
        sub_paths_after = {s["filePath"] for s in subs_after}

        verified_rows = []
        issues: list[str] = []
        for row in placed:
            dst = Path(row["destination"])
            dst_st = dst.lstat() if dst.exists() else None
            src_exists = Path(row["source"]).exists()
            mf = mf_by_path.get(row["destination"])
            row_ok = True
            if dst_st is None or dst_st.st_size != row["size"]:
                row_ok = False
                issues.append(f"Destination missing or size mismatch: {dst.name}")
            if row["mode"] == "move" and src_exists:
                row_ok = False
                issues.append(f"Move source still exists: {row['source']}")
            if row["mode"] == "hardlink" and not src_exists:
                row_ok = False
                issues.append(f"Hardlink source missing: {row['source']}")
            if scan_after:
                if mf is None:
                    row_ok = False
                    issues.append(f"Scryer did not register mediaFile at {dst.name}")
                else:
                    for eid in row["episode_ids"]:
                        ep_mfs = [m["id"] for m in (ep_after.get(eid, {}).get("mediaFiles") or [])]
                        if mf["id"] not in ep_mfs:
                            row_ok = False
                            issues.append(f"Scryer did not link {dst.name} to episode {eid}")
            subs_verified = []
            for sub in row["subtitles"]:
                s_dst = Path(sub["destination"])
                s_ok = s_dst.exists() and s_dst.lstat().st_size == sub["size"]
                in_scryer = sub["destination"] in sub_paths_after
                if not s_ok:
                    row_ok = False
                    issues.append(f"Subtitle placement verification failed: {s_dst.name}")
                subs_verified.append({"destination": sub["destination"], "onDisk": s_ok, "inScryer": in_scryer})
            verified_rows.append(
                {
                    "source": row["source"],
                    "destination": row["destination"],
                    "mode": row["mode"],
                    "episode_ids": row["episode_ids"],
                    "size": row["size"],
                    "mediaFileId": mf["id"] if mf else None,
                    "sourceRetained": src_exists,
                    "subtitles": subs_verified,
                    "verified": row_ok,
                }
            )

        pending_matches = []
        if issues and scan_after:
            facet = str(t_after["facet"]).upper()
            p_res = self.gql(PENDING_IMPORTS_QUERY, {"facet": facet, "status": "PENDING", "limit": 50, "offset": 0}).get("pendingImports") or {}
            placed_dests = {r["destination"] for r in placed}
            pending_matches = [p for p in (p_res.get("items") or []) if p.get("path") in placed_dests or p.get("titleId") == title_id]

        return {
            "imported": len(issues) == 0,
            "titleId": title_id,
            "scan": scan_summary,
            "items": verified_rows,
            "issues": issues,
            "pendingImports": pending_matches,
        }

    def verify_manifest(self, manifest_path: str) -> dict[str, Any]:
        p = Path(manifest_path)
        if not p.is_absolute() or p.resolve() != p:
            raise ValueError("manifest_path must be canonical absolute")
        allowed_manifest_roots = [Path("/opt/data"), Path("/mnt/disk/agent-assets")]
        if not any(p.is_relative_to(r) for r in allowed_manifest_roots):
            raise ValueError("manifest_path must be under /opt/data or /mnt/disk/agent-assets")
        manifest = json.loads(p.read_text(encoding="utf-8"))
        rows = manifest.get("rows") or manifest.get("items") or []
        by_title: dict[str, tuple[dict[str, Any], list[dict[str, Any]]]] = {}
        results = []
        failures = 0
        for row in rows:
            tid = row.get("title_id") or manifest.get("title_id")
            if not tid:
                raise ValueError("Manifest row missing title_id")
            if tid not in by_title:
                by_title[tid] = self._raw_title_state(tid)
            t, ext_subs = by_title[tid]
            ep_map = {ep["id"]: ep for col in (t.get("collections") or []) for ep in (col.get("episodes") or [])}
            mf_by_path = {mf["filePath"]: mf for mf in (t.get("mediaFiles") or [])}
            dst_path = row.get("destination")
            err_list: list[str] = []
            if not dst_path:
                err_list.append("missing destination")
            else:
                dst = Path(dst_path)
                if not dst.exists() or not stat.S_ISREG(dst.lstat().st_mode):
                    err_list.append("destination missing on disk")
                else:
                    st = dst.lstat()
                    if row.get("size") is not None and st.st_size != row["size"]:
                        err_list.append("destination size mismatch")
                    if self.required_owner and (st.st_uid, st.st_gid) != self.required_owner:
                        err_list.append("destination ownership mismatch")
                mf = mf_by_path.get(dst_path)
                if not mf:
                    err_list.append("not registered in Scryer mediaFiles")
                else:
                    for eid in row.get("episode_ids") or []:
                        ep_mfs = [m["id"] for m in (ep_map.get(eid, {}).get("mediaFiles") or [])]
                        if mf["id"] not in ep_mfs:
                            err_list.append(f"episode {eid} not linked to mediaFile")
            src_path = row.get("source") or row.get("source_path")
            mode = row.get("mode")
            if src_path and mode == "move" and Path(src_path).exists():
                err_list.append("move source still exists")
            if src_path and mode in {"hardlink", "copy"}:
                if not Path(src_path).exists():
                    err_list.append("hardlink/copy source missing")
                elif row.get("size") is not None and Path(src_path).lstat().st_size != row["size"]:
                    err_list.append("hardlink/copy source size changed")
            if err_list:
                failures += 1
            results.append({"source": src_path, "destination": dst_path, "ok": not err_list, "errors": err_list})
        return {"ok": failures == 0, "checked": len(results), "failures": failures, "rows": results}


def build_server(client: ScryerClient):
    from mcp.server.mcpserver import MCPServer
    from mcp.server.mcpserver.exceptions import ToolError
    from mcp.types import ToolAnnotations

    server = MCPServer(
        "scryer",
        version="0.1.0",
        instructions=(
            "Guarded Scryer anime/movie import tools. Compact JSON responses; no SSH, shell, or cluster access. "
            "Use manual_import_torrent for qBittorrent items and plan_local_import + import_local_files for NAS archives/folders."
        ),
    )
    read = ToolAnnotations(readOnlyHint=True, destructiveHint=False)
    write = ToolAnnotations(readOnlyHint=False, destructiveHint=True)

    def compact(value: Any) -> str:
        return json.dumps(value, ensure_ascii=False, separators=(",", ":"))

    def invoke(fn, *args, **kwargs) -> str:
        try:
            return compact(fn(*args, **kwargs))
        except (ValueError, RuntimeError, OSError) as err:
            raise ToolError(str(err)[:500]) from None

    @server.tool(annotations=read, structured_output=False)
    def status() -> str:
        """Check Scryer connection, libraries, allowed source roots, and live naming settings."""
        return invoke(client.status)

    @server.tool(annotations=read, structured_output=False)
    def find_title(query: str, facet: Literal["ANIME", "MOVIE", "SERIES"] = "ANIME",
                   lookup: bool = False, year: int | None = None) -> str:
        """Find existing titles in Scryer (supports tvdb:ID, anidb:ID, tmdb:ID) or search metadata with lookup=true."""
        return invoke(client.find_title, query, facet, lookup, year)

    @server.tool(annotations=read, structured_output=False)
    def title_state(title_id: str, season: int | None = None) -> str:
        """Get exact episode IDs, absolute numbers, mediaFiles, seriesFolder, and externalSubtitles."""
        return invoke(client.title_state, title_id, season)

    @server.tool(annotations=read, structured_output=False)
    def download_queue(facet: Literal["ANIME", "MOVIE", "SERIES"] | None = None,
                       filter_mode: Literal["ALL", "ATTENTION", "IMPORTING", "PENDING", "BLOCKED", "FAILED", "DISMISSED"] = "ALL",
                       download_id: str | None = None, limit: int = 50) -> str:
        """List qBittorrent/downloader items tracked by Scryer for manual import or reconciliation."""
        return invoke(client.download_queue, facet, filter_mode, download_id, limit)

    @server.tool(annotations=write, structured_output=False)
    def add_title(name: str, facet: Literal["ANIME", "MOVIE", "SERIES"] = "ANIME",
                  tvdb_id: str | None = None, tmdb_id: int | None = None,
                  library_id: str | None = None, year: int | None = None) -> str:
        """Add an anime/movie title unmonitored without searches; returns existing title if already present."""
        return invoke(client.add_title, name, facet, tvdb_id, tmdb_id, library_id, year)

    @server.tool(annotations=read, structured_output=False)
    def inspect_torrent_import(client_id: str, client_type: str, download_client_item_id: str,
                               title_id: str, extract_archives: bool = False) -> str:
        """Start a Scryer manual import preview for a tracked qBittorrent download (read-only)."""
        return invoke(client.inspect_torrent_import, client_id, client_type, download_client_item_id, title_id, extract_archives)

    @server.tool(annotations=write, structured_output=False)
    def manual_import_torrent(selection_id: str, files: list[TorrentMappingItem], allow_replace: bool = False) -> str:
        """Queue Scryer native manual import for a tracked qBittorrent selection. Refuses replacing existing files unless allow_replace=true."""
        return invoke(client.manual_import_torrent, selection_id, files, allow_replace)

    @server.tool(annotations=read, structured_output=False)
    def plan_local_import(title_id: str, files: list[LocalImportItem],
                          default_mode: Literal["move", "hardlink"] | None = None,
                          allow_silent: bool = False) -> str:
        """Dry-run local NAS import: probes media with ffprobe, deterministically renders Scryer-standard paths, and validates all guardrails."""
        return invoke(client.plan_local_import, title_id, files, default_mode, allow_silent)

    @server.tool(annotations=write, structured_output=False)
    def import_local_files(title_id: str, files: list[LocalImportItem],
                           default_mode: Literal["move", "hardlink"] | None = None,
                           allow_silent: bool = False, scan_after: bool = True) -> str:
        """Atomically move/hardlink mapped NAS files (plus optional sidecar subtitles) using deterministic Scryer naming, then trigger scanTitleLibrary and verify."""
        return invoke(client.import_local_files, title_id, files, default_mode, allow_silent, scan_after)

    @server.tool(annotations=read, structured_output=False)
    def verify_manifest(manifest_path: str) -> str:
        """Verify all rows of a saved manifest.json against live Scryer state and disk lstat."""
        return invoke(client.verify_manifest, manifest_path)

    return server


if __name__ == "__main__":
    build_server(
        ScryerClient(
            os.environ.get("SCRYER_URL", ""),
            os.environ.get("SCRYER_API_KEY", ""),
        )
    ).run(transport="stdio")
