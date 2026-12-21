#!/usr/bin/env python3
"""Unit tests for services/scryer-mcp without requiring a live Scryer instance."""

from __future__ import annotations

import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import server as sm


def fake_title(
    title_id="tid-1",
    name="Puella Magi Madoka Magica",
    year=2011,
    facet="ANIME",
    root="/mnt/disk/media/anime",
    tvdb="242741",
    tmdb=None,
    existing_files=None,
    episodes=None,
):
    ext_ids = []
    if tvdb:
        ext_ids.append({"source": "tvdb", "kind": "series", "value": tvdb})
    if tmdb:
        ext_ids.append({"source": "tmdb", "kind": "movie" if facet == "MOVIE" else "series", "value": tmdb})
    return {
        "id": title_id,
        "name": name,
        "year": year,
        "facet": facet,
        "libraryId": "anime_default_library",
        "libraryName": "Anime",
        "monitored": False,
        "rootFolderPath": root,
        "externalIds": ext_ids,
        "mediaFiles": existing_files or [],
        "collections": [
            {
                "id": "col-1",
                "collectionType": "SEASON",
                "collectionIndex": "1",
                "label": "",
                "episodes": episodes or [],
            }
        ],
    }


class NamingAndParsingTests(unittest.TestCase):
    def test_parse_source_hints_fansub_archive(self):
        p = Path("/mnt/disk/anime/M/Mahou Shoujo Madoka★Magica/Clip-sub x A4VF (BD)/[Clip-sub_A4VF][Puella_Magi_Madoka_Magica][01][1080p].mkv")
        hints = sm.parse_source_hints(p)
        self.assertEqual(hints["source"], "BluRay")
        self.assertEqual(hints["group"], "Clip-sub_A4VF")
        self.assertEqual(hints["revision"], "")

    def test_parse_source_hints_trailing_group_and_v2(self):
        p = Path("/mnt/disk/torrent/Show.S01E05.1080p.CR.WEB-DL.v2.H.264-Kitsune[1A2B3C4D].mkv")
        hints = sm.parse_source_hints(p)
        self.assertEqual(hints["source"], "WEB-DL")
        self.assertEqual(hints["group"], "Kitsune")
        self.assertEqual(hints["revision"], "v2")

    def test_render_episode_filename_single_and_multi(self):
        tags = sm.build_media_tags("BluRay", "1080p", "", "FLAC", "2.0", "", "H.264", "Clip-sub_A4VF")
        single = sm.render_episode_filename(
            "Puella Magi Madoka Magica", 2011, 1, [1], [1], ["As If I Met Her in a Dream..."], tags, ".mkv"
        )
        self.assertEqual(
            single,
            "Puella Magi Madoka Magica (2011) - S01E01 - 001 - As If I Met Her in a Dream [BluRay-1080p][FLAC 2.0][H.264]-Clip-sub_A4VF.mkv",
        )
        multi = sm.render_episode_filename(
            "Puella Magi Madoka Magica", 2011, 1, [1, 2], [1, 2], ["Ep 1", "Ep 2"], tags, ".mkv"
        )
        self.assertIn("S01E01-E02 - 001-002 - Ep 1 + Ep 2", multi)

    def test_render_special_omits_absolute(self):
        tags = sm.build_media_tags("BluRay", "1080p", "", "AAC", "2.0", "", "H.264", "Yurei")
        sp = sm.render_episode_filename("Another World (2019)", 2019, 0, [1], [1], ["Hello World"], tags, ".mkv")
        self.assertEqual(sp, "Another World (2019) - S00E01 - Hello World [BluRay-1080p][AAC 2.0][H.264]-Yurei.mkv")

    def test_render_movie_filename(self):
        tags = sm.build_media_tags("BluRay", "1080p", "", "DTS-HD MA", "5.1", "", "H.264", "YamiSora")
        mv = sm.render_movie_filename("A Silent Voice", 2016, "378064", "", tags, ".mkv")
        self.assertEqual(mv, "A Silent Voice (2016) [tmdbid-378064] - [BluRay-1080p][DTS-HD MA 5.1][H.264]-YamiSora.mkv")


class LocalImportGuardrailTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.archive = self.root / "anime"
        self.torrent = self.root / "torrent"
        self.download = self.root / "download"
        self.library = self.root / "media" / "anime"
        self.staging = self.root / "staging"
        for d in (self.archive, self.torrent, self.download, self.library, self.staging):
            d.mkdir(parents=True)
        self.client = sm.ScryerClient(
            url="http://scryer.test:8080",
            key="test-key",
            source_roots=(str(self.archive), str(self.torrent), str(self.download)),
            archive_root=str(self.archive),
            torrent_root=str(self.torrent),
            staging_dir=str(self.staging),
            required_owner=None,  # test runner UID may differ from 1000
        )

    def tearDown(self):
        self.tmp.cleanup()

    def _probe_ok(self, *_args, **_kwargs):
        return {
            "quality": "1080p",
            "video_codec": "H.264",
            "dynamic_range": "",
            "audio_codec": "FLAC",
            "audio_channels": "2.0",
            "audio_stream_count": 1,
            "duration_seconds": 1440.0,
        }

    def test_archive_move_with_subtitle_and_verify(self):
        src_dir = self.archive / "Madoka" / "Clip-sub (BD)"
        src_dir.mkdir(parents=True)
        src_vid = src_dir / "[Clip-sub][Madoka][01][1080p].mkv"
        src_sub = src_dir / "[Clip-sub][Madoka][01].ass"
        src_vid.write_bytes(b"video-bytes-12345")
        src_sub.write_text("[Script Info]\n", encoding="utf-8")

        ep1 = {"id": "ep-1", "seasonNumber": "1", "episodeNumber": "1", "absoluteNumber": "1", "title": "Dream", "mediaFiles": []}
        t_before = fake_title(root=str(self.library), episodes=[ep1])
        expected_dst = (
            self.library
            / "Puella Magi Madoka Magica (2011) [tvdbid-242741]"
            / "Season 01"
            / "Puella Magi Madoka Magica (2011) - S01E01 - 001 - Dream [BluRay-1080p][FLAC 2.0][H.264]-Clip-sub.mkv"
        )
        expected_sub_dst = expected_dst.with_name(expected_dst.stem + ".vi.ass")
        t_after = fake_title(
            root=str(self.library),
            existing_files=[{"id": "mf-1", "episodeId": "ep-1", "filePath": str(expected_dst), "sizeBytes": 17}],
            episodes=[{**ep1, "mediaFiles": [{"id": "mf-1", "filePath": str(expected_dst), "sizeBytes": 17}]}],
        )

        gql_calls = []

        def fake_gql(query, variables=None, timeout=45):
            gql_calls.append(query)
            if "ScanTitle" in query:
                return {"scanTitleLibrary": {"scanned": 1, "matched": 1, "imported": 1, "skipped": 0, "unmatched": 0}}
            if len([c for c in gql_calls if "TitleState" in c]) == 1:
                return {"title": t_before, "externalSubtitles": []}
            return {"title": t_after, "externalSubtitles": [{"id": "sub-1", "mediaFileId": "mf-1", "language": "vie", "filePath": str(expected_sub_dst)}]}

        with mock.patch.object(self.client, "gql", side_effect=fake_gql), mock.patch.object(sm, "probe_media", side_effect=self._probe_ok):
            res = self.client.import_local_files(
                "tid-1",
                [{"path": str(src_vid), "episode_ids": ["ep-1"], "expected_size": 17, "subtitles": [{"path": str(src_sub), "language": "vi"}]}],
            )
        self.assertTrue(res["imported"], res)
        self.assertFalse(src_vid.exists())
        self.assertFalse(src_sub.exists())
        self.assertTrue(expected_dst.exists())
        self.assertTrue(expected_sub_dst.exists())
        self.assertEqual(res["items"][0]["mediaFileId"], "mf-1")
        self.assertTrue(res["items"][0]["subtitles"][0]["inScryer"])

    def test_torrent_source_forbids_move_and_uses_hardlink(self):
        src = self.torrent / "Show.S01E02.1080p.WEB-DL-Kitsune.mkv"
        src.write_bytes(b"torrent-bytes")
        ep2 = {"id": "ep-2", "seasonNumber": "1", "episodeNumber": "2", "absoluteNumber": "2", "title": "Ep2", "mediaFiles": []}
        t_before = fake_title(root=str(self.library), episodes=[ep2])

        with mock.patch.object(self.client, "gql", return_value={"title": t_before, "externalSubtitles": []}), mock.patch.object(sm, "probe_media", side_effect=self._probe_ok):
            with self.assertRaisesRegex(ValueError, "Refusing mode=move on torrent source"):
                self.client.plan_local_import("tid-1", [{"path": str(src), "episode_ids": ["ep-2"], "mode": "move"}])
            plan = self.client.plan_local_import("tid-1", [{"path": str(src), "episode_ids": ["ep-2"]}])
            self.assertEqual(plan["items"][0]["mode"], "hardlink")

    def test_refuses_existing_episode_slot_and_silent_file(self):
        src = self.download / "Show.S01E01.1080p.mkv"
        src.write_bytes(b"abc")
        ep_filled = {"id": "ep-1", "seasonNumber": "1", "episodeNumber": "1", "absoluteNumber": "1", "title": "Filled", "mediaFiles": [{"id": "mf-old", "filePath": "/x", "sizeBytes": 10}]}
        t_filled = fake_title(root=str(self.library), episodes=[ep_filled])
        with mock.patch.object(self.client, "gql", return_value={"title": t_filled, "externalSubtitles": []}), mock.patch.object(sm, "probe_media", side_effect=self._probe_ok):
            with self.assertRaisesRegex(ValueError, "already has a file"):
                self.client.plan_local_import("tid-1", [{"path": str(src), "episode_ids": ["ep-1"]}])

        ep_empty = {"id": "ep-1", "seasonNumber": "1", "episodeNumber": "1", "absoluteNumber": "1", "title": "Empty", "mediaFiles": []}
        t_empty = fake_title(root=str(self.library), episodes=[ep_empty])
        silent_probe = {**self._probe_ok(), "audio_stream_count": 0, "audio_codec": "", "audio_channels": ""}
        with mock.patch.object(self.client, "gql", return_value={"title": t_empty, "externalSubtitles": []}), mock.patch.object(sm, "probe_media", return_value=silent_probe):
            with self.assertRaisesRegex(ValueError, "no audio streams"):
                self.client.plan_local_import("tid-1", [{"path": str(src), "episode_ids": ["ep-1"]}])
            ok_plan = self.client.plan_local_import("tid-1", [{"path": str(src), "episode_ids": ["ep-1"]}], allow_silent=True)
            self.assertTrue(ok_plan["ready"])

    def test_manual_import_torrent_blocks_overwrite_by_default(self):
        def fake_gql(query, variables=None, timeout=45):
            if "ManualImportVerdicts" in query:
                return {"manualImportVerdicts": [{"candidateId": "c1", "episodeIds": ["ep-1"], "verdict": "UPGRADE", "currentFile": {"quality": "720p"}}]}
            return {"queueManualImport": {"importId": "imp-1"}}

        with mock.patch.object(self.client, "gql", side_effect=fake_gql):
            with self.assertRaisesRegex(ValueError, "Refusing to overwrite"):
                self.client.manual_import_torrent("sel-1", [{"candidate_id": "c1", "episode_ids": ["ep-1"]}])
            res = self.client.manual_import_torrent("sel-1", [{"candidate_id": "c1", "episode_ids": ["ep-1"]}], allow_replace=True)
            self.assertTrue(res["queued"])


if __name__ == "__main__":
    unittest.main()
