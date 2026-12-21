# Scryer MCP for Hermes

A guarded stdio MCP server for Hermes exposing Scryer anime and anime-movie
import workflows. It runs inside `hermes-0` with `/opt/hermes/.venv/bin/python`
(`mcp==2.3.0`) and requires no extra Kubernetes Deployment or PVC.

## Why a custom MCP instead of Scryer's built-in `/mcp`

Scryer ships an official built-in MCP server (`SCRYER_MCP_ENABLED=true`, `/mcp`),
which is a generic GraphQL operation proxy (`list_operations`, `run_operation`,
etc.). It does not support:

- Local NAS folder / archive imports (`/mnt/disk/anime`, `/mnt/disk/download`)
- Deterministic `ffprobe` + Scryer-template renaming before moving into Shoko's
  watched directory (avoiding double-hashing)
- Guarded atomic `move`/`hardlink` placement with sidecar `.vi.ass`/`.vi.srt`
  subtitles, `1000:1000` ownership validation, silent-file holds, and
  no-overwrite checks

`services/scryer-mcp` implements those exact guardrails (mirroring
`services/sonarr-mcp`) while talking directly to Scryer's GraphQL API.

## Tools

- **Read/inspect:** `status`, `find_title`, `title_state`, `download_queue`,
  `inspect_torrent_import`, `plan_local_import`, `verify_manifest`
- **Guarded writes:** `add_title`, `manual_import_torrent`, `import_local_files`

## Configuration in Hermes

1. Store `SCRYER_API_KEY` in `/opt/data/.env` on `hermes-0`.
2. Install `server.py` at `/opt/data/tools/scryer-mcp/0.1.0/server.py`.
3. Register `scryer` under `mcp_servers` in `/opt/data/config.yaml` pointing to
   `SCRYER_URL=http://scryer.download.svc.cluster.local:8080` and
   `SCRYER_API_KEY=${SCRYER_API_KEY}`.

## Tests

```sh
python3 -m unittest discover -s services/scryer-mcp -p 'test_*.py' -v
```
