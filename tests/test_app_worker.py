from __future__ import annotations

import hashlib
import io
import json
import shutil
import struct
import sys
import tempfile
import threading
import time
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import call, patch

from PIL import Image

from ffxi_texture_lab import app_worker, upscale
from ffxi_texture_lab.app_worker import (
    _atomic_temporary_path,
    _representative_preview_candidates,
    analyze_job,
    analyze_jobs,
    build_job,
    build_jobs,
    compact_build_output_root,
    preview_appearances,
    process_job,
    process_jobs,
)
from ffxi_texture_lab.m2_pack import _resize_rgba_preserving_hidden_rgb
from ffxi_texture_lab.texture_encode import DdsImage


def make_dxt1_texture_block(texture_name: bytes) -> bytes:
    raw = bytearray(96)
    raw[:4] = b"tex\0"
    struct.pack_into("<I", raw, 4, 0x20 | ((len(raw) // 16) << 7))
    start = 16
    raw[start] = 0xA1
    raw[start + 1 : start + 1 + len(texture_name)] = texture_name
    struct.pack_into("<ii", raw, start + 21, 4, 4)
    struct.pack_into("<HH", raw, start + 29, 1, 4)
    raw[start + 57 : start + 61] = b"1TXD"
    struct.pack_into("<II", raw, start + 61, 8, 16)
    return bytes(raw)


def make_indexed_texture_block(texture_name: bytes) -> bytes:
    raw = bytearray(1120)
    raw[:4] = b"idx\0"
    struct.pack_into("<I", raw, 4, 0x20 | ((len(raw) // 16) << 7))
    start = 16
    raw[start] = 0x01
    raw[start + 1 : start + 1 + len(texture_name)] = texture_name
    struct.pack_into("<ii", raw, start + 21, 4, 4)
    struct.pack_into("<H", raw, start + 31, 8)
    struct.pack_into("<I", raw, start + 53, 32)
    return bytes(raw)


def make_reviewed_pal32_texture_block(texture_name: bytes) -> bytes:
    raw = bytearray(make_indexed_texture_block(texture_name))
    raw[16] = 0x91
    return bytes(raw)


class AppWorkerTests(unittest.TestCase):
    def test_cleaner_cache_identity_isolated_by_gpu_backend(self) -> None:
        common = ("a" * 64, "b" * 64, 16)
        cuda = app_worker._cleaner_cache_key(
            *common,
            backend_identity="cuda-pytorch-test",
        )
        directml = app_worker._cleaner_cache_key(
            *common,
            backend_identity="directml-onnxruntime-test",
        )

        self.assertNotEqual(cuda, directml)
        self.assertEqual(
            cuda,
            app_worker._cleaner_cache_key(
                *common,
                backend_identity="cuda-pytorch-test",
            ),
        )

    def test_valid_png_opens_the_image_once(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "valid.png"
            Image.new("RGBA", (4, 4), (12, 34, 56, 255)).save(path)
            original_open = app_worker.Image.open

            with patch.object(app_worker.Image, "open", side_effect=original_open) as open_image:
                self.assertTrue(app_worker._valid_png(path, (4, 4)))

            open_image.assert_called_once_with(path)

    def test_process_report_checkpoint_cadence(self) -> None:
        should_checkpoint = app_worker._should_checkpoint_process_report

        self.assertFalse(should_checkpoint(1, 25, 0.1))
        self.assertFalse(should_checkpoint(9, 25, 29.9))
        self.assertTrue(should_checkpoint(10, 25, 0.1))
        self.assertTrue(should_checkpoint(11, 25, 30.0))
        self.assertTrue(should_checkpoint(25, 25, 0.1))

    def test_analyze_scans_texture_blocks_once_and_reuses_the_result(self) -> None:
        original = make_dxt1_texture_block(b"model wall")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Single scan",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                    }
                ),
                encoding="utf-8",
            )
            original_scan = app_worker.scan_texture_blocks

            with patch.object(
                app_worker,
                "scan_texture_blocks",
                wraps=original_scan,
            ) as scan:
                analyze_job(job_path)

            scan.assert_called_once()

    def test_process_refuses_analysis_from_an_older_texture_policy(self) -> None:
        original = make_dxt1_texture_block(b"model wall")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Stale policy",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                    }
                ),
                encoding="utf-8",
            )
            analyze_job(job_path)
            analysis_path = workspace / "artifacts" / "analysis-report.json"
            analysis = json.loads(analysis_path.read_text(encoding="utf-8"))
            analysis["policy_routing"]["profile_set_sha256"] = "0" * 64
            analysis_path.write_text(json.dumps(analysis), encoding="utf-8")
            model = root / "model.safetensors"
            model.write_bytes(b"unused")

            with self.assertRaisesRegex(RuntimeError, "older texture policy"):
                process_job(job_path, model_path=model)

    def test_appearance_preview_prefers_curated_blocks_and_useful_fill(self) -> None:
        def candidate(
            job: str,
            block: int,
            name: str,
            *,
            priority: int,
            preferred: int | None = None,
            size: int = 128,
        ) -> dict[str, object]:
            metadata = {
                "texture_name": name,
                "texture_format": "DXT3",
                "width": size,
                "height": size,
            }
            return {
                "job_path": job,
                "block_index": block,
                "metadata": metadata,
                "eligible": metadata,
                "preview_priority": priority,
                "preferred_order": preferred,
            }

        selected = _representative_preview_candidates(
            [
                candidate("face", 0, "dummy", priority=0, size=512),
                candidate("face", 5, "tim hm_hed11", priority=0, preferred=0),
                candidate("effect", 8, "cho_kem smkc", priority=1, preferred=0),
                candidate("material", 0, "dummy", priority=2, size=512),
                candidate("material", 1, "model stone wall", priority=2),
            ],
            3,
        )

        self.assertEqual(
            [(row["job_path"], row["block_index"]) for row in selected],
            [("face", 5), ("effect", 8), ("material", 1)],
        )

    def test_appearance_preview_builds_all_choices_and_seeds_cache(self) -> None:
        original = b"".join(
            [
                make_dxt1_texture_block(b"model   2ba05_a"),
                make_dxt1_texture_block(b"effect glow"),
            ]
        )

        class FakeCleaner:
            calls = 0

            def __init__(self, _model_path: Path) -> None:
                pass

            def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
                self.__class__.calls += 1
                return source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "62.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Synthetic preview",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/62.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                        "isWorldArea": True,
                        "isFurnitureOrWorldObject": False,
                    }
                ),
                encoding="utf-8",
            )
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            analyze_job(job_path)
            cache = root / "cache"

            preview = preview_appearances(
                [job_path],
                root / "preview",
                model_path=model,
                limit=10,
                cleaner_factory=FakeCleaner,
                cache_root=cache,
            )

            self.assertEqual(preview["sample_count"], 2)
            self.assertEqual(preview["new_clean_count"], 2)
            self.assertEqual(FakeCleaner.calls, 2)
            preview_manifest = json.loads(
                (root / "preview" / "original" / "manifest.json").read_text(encoding="utf-8")
            )
            self.assertEqual(
                [row["texture_treatment"] for row in preview_manifest["textures"]],
                ["pbrify-v4", "hdcube3-texturedat2-blend50"],
            )
            self.assertEqual(
                [row["texture_treatment_reason"] for row in preview_manifest["textures"]],
                ["world-furniture-material-default", "effect-prefix"],
            )
            review = json.loads(Path(str(preview["review_report"])).read_text(encoding="utf-8"))
            row = review["textures"][0]
            self.assertIn("palette_locked_3x", row)
            self.assertNotIn("color_pop_4x", row)

            selected = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=cache,
                selected_variant="color-pop",
            )
            self.assertEqual(selected["cache_hit_count"], 2)
            self.assertEqual(FakeCleaner.calls, 2)
            self.assertEqual(
                [row["texture_treatment"] for row in selected["textures"]],
                [row["texture_treatment"] for row in preview_manifest["textures"]],
            )
            self.assertEqual(
                [row["texture_treatment_reason"] for row in selected["textures"]],
                [row["texture_treatment_reason"] for row in preview_manifest["textures"]],
            )

    def test_appearance_preview_matches_grouped_enhance_for_both_routes(self) -> None:
        def distinct_texture(name: bytes, marker: int) -> bytes:
            block = bytearray(make_dxt1_texture_block(name))
            block[85] = marker
            return bytes(block)

        original = b"".join(
            [
                distinct_texture(b"model   wall", 1),
                distinct_texture(b"model   floor", 2),
                distinct_texture(b"effect  glow", 3),
                distinct_texture(b"effect  smoke", 4),
            ]
        )

        class BatchSensitiveCleaner:
            single_calls = 0
            grouped_calls: list[int] = []

            def __init__(self, _model_path: Path) -> None:
                pass

            def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
                type(self).single_calls += 1
                return self._upscale(source, 1)

            def upscale_images(
                self, sources: list[Image.Image], wrap_padding: int = 0
            ) -> list[Image.Image]:
                type(self).grouped_calls.append(len(sources))
                return [self._upscale(source, len(sources)) for source in sources]

            @staticmethod
            def _upscale(source: Image.Image, batch_size: int) -> Image.Image:
                output = source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )
                if batch_size == 1:
                    red, green, blue, alpha = output.getpixel((0, 0))
                    output.putpixel((0, 0), (min(255, red + 1), green, blue, alpha))
                return output

        def create_job(root: Path) -> Path:
            source = root / "game" / "ROM" / "1" / "62.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Grouped parity",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/62.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                        "isWorldArea": True,
                    }
                ),
                encoding="utf-8",
            )
            analyze_job(job_path)
            return job_path

        def process_kwargs(model: Path, cache: Path) -> dict[str, object]:
            return {
                "model_path": model,
                "cleaner_factory": BatchSensitiveCleaner,
                "blend_cleaner_factory": BatchSensitiveCleaner,
                "cache_root": cache,
                "selected_variant": None,
            }

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            job_path = create_job(root / "with-preview")
            cache_after_preview = root / "cache-after-preview"

            preview = preview_appearances(
                [job_path],
                root / "with-preview" / "preview",
                model_path=model,
                limit=10,
                cleaner_factory=BatchSensitiveCleaner,
                blend_cleaner_factory=BatchSensitiveCleaner,
                cache_root=cache_after_preview,
            )
            self.assertEqual(BatchSensitiveCleaner.single_calls, 0)
            self.assertEqual(BatchSensitiveCleaner.grouped_calls, [2, 2])

            enhanced_after_preview = process_job(
                job_path, **process_kwargs(model, cache_after_preview)
            )
            self.assertEqual(enhanced_after_preview["cache_hit_count"], 4)
            self.assertEqual(enhanced_after_preview["refine_cache_hit_count"], 0)
            self.assertEqual(BatchSensitiveCleaner.single_calls, 0)
            self.assertEqual(BatchSensitiveCleaner.grouped_calls, [2, 2, 2, 2])

            preview_root = root / "with-preview" / "preview"
            preview_manifest = json.loads(
                (preview_root / "original" / "manifest.json").read_text(encoding="utf-8")
            )
            for preview_row, enhanced_row in zip(
                preview_manifest["textures"], enhanced_after_preview["textures"], strict=True
            ):
                preview_name = Path(str(preview_row["output_file"])).name
                for preview_path, enhanced_key in (
                    (preview_root / "current-4x-single" / preview_name, "cleaned_4x"),
                    (preview_root / "current-2x" / "textures" / preview_name, "prepared_2x"),
                    (preview_root / "current-3x" / preview_name, "prepared_3x"),
                ):
                    self.assertEqual(
                        preview_path.read_bytes(),
                        Path(str(enhanced_row[enhanced_key])).read_bytes(),
                    )

            fresh_root = root / "fresh-enhance"
            fresh_job = create_job(fresh_root)
            cache_fresh = root / "cache-fresh"
            fresh_enhance = process_job(fresh_job, **process_kwargs(model, cache_fresh))
            self.assertEqual(BatchSensitiveCleaner.single_calls, 0)
            self.assertEqual(BatchSensitiveCleaner.grouped_calls, [2, 2, 2, 2, 2, 2, 2, 2])
            for first, second in zip(
                enhanced_after_preview["textures"], fresh_enhance["textures"], strict=True
            ):
                for key in ("cleaned_4x", "refined_4x", "prepared_2x", "prepared_3x"):
                    self.assertEqual(
                        Path(str(first[key])).read_bytes(), Path(str(second[key])).read_bytes()
                    )

    def test_selected_process_materializes_only_the_chosen_output(self) -> None:
        original = make_dxt1_texture_block(b"model wall")

        class FakeCleaner:
            calls = 0

            def __init__(self, _model_path: Path) -> None:
                pass

            def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
                self.__class__.calls += 1
                return source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Synthetic selected output",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                    }
                ),
                encoding="utf-8",
            )
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            analyze_job(job_path)

            report = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=root / "cache",
                selected_variant="palette-4x",
            )

            process_root = workspace / "artifacts" / "process"
            review = json.loads(Path(str(report["review_report"])).read_text(encoding="utf-8"))
            row = review["textures"][0]
            self.assertEqual(report["selected_variant"], "palette-4x")
            self.assertEqual(
                report["restoration_recipe"],
                "routed-pbrify-v4-hdcube3-texturedat2-50-50-v1",
            )
            self.assertEqual(report["new_refine_count"], 1)
            self.assertEqual(FakeCleaner.calls, 2)
            self.assertEqual(review["selected_variant"], "palette-4x")
            self.assertEqual(row["actual_scale"], 4)
            self.assertTrue(Path(row["palette_locked_4x"]).is_file())
            self.assertNotIn("color_pop_4x", row)
            self.assertNotIn("palette_locked_3x", row)
            self.assertFalse((process_root / "prepared-2x").exists())
            self.assertFalse((process_root / "prepared-3x").exists())
            refined_path = Path(report["textures"][0]["refined_4x"])
            self.assertTrue(refined_path.is_file())
            self.assertEqual(
                report["textures"][0]["refined_4x_sha256"],
                hashlib.sha256(refined_path.read_bytes()).hexdigest(),
            )
            self.assertEqual(
                report["textures"][0]["selected_output_sha256"],
                hashlib.sha256(Path(row["selected_output"]).read_bytes()).hexdigest(),
            )
            self.assertEqual(report["gallery"], report["review_report"])
            self.assertFalse((process_root / "review" / "index.html").exists())
            self.assertFalse((workspace / "artifacts" / "extracted" / "contact-sheet.png").exists())

            # Refined 4x resume is workspace-durable. Clearing the disposable shared cache must not
            # force either cleaner pass to run again or discard the valid refined workspace output.
            shutil.rmtree(root / "cache")
            FakeCleaner.calls = 0
            resumed = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=root / "cache",
                selected_variant="palette-4x",
            )
            self.assertEqual(FakeCleaner.calls, 0)
            self.assertEqual(resumed["resume_count"], 1)
            self.assertEqual(resumed["refine_resume_count"], 1)
            self.assertEqual(
                resumed["textures"][0]["refined_4x_sha256"],
                report["textures"][0]["refined_4x_sha256"],
            )

            decisions_path = workspace / "artifacts" / "review-decisions.json"
            decisions_path.write_text(
                json.dumps(
                    {
                        "included_texture_count": 1,
                        "excluded_texture_count": 0,
                        "textures": [
                            {
                                "block_index": 0,
                                "texture_name": "model wall",
                                "included": True,
                            }
                        ],
                    }
                ),
                encoding="utf-8",
            )
            texconv = root / "texconv.exe"
            texconv.write_bytes(b"test")

            def fake_encoder(
                _texconv: Path,
                source_png: Path,
                output_dir: Path,
                _texture_format: str,
                *,
                mipmaps: int,
            ) -> tuple[Path, DdsImage]:
                self.assertEqual(mipmaps, 1)
                output_dir.mkdir(parents=True, exist_ok=True)
                dds_path = output_dir / f"{source_png.stem}.DDS"
                dds_path.write_bytes(b"test")
                with Image.open(source_png) as image:
                    width, height = image.size
                payload = struct.pack("<HHI", 0xF800, 0x0000, 0)
                payload *= ((width + 3) // 4) * ((height + 3) // 4)
                return dds_path, DdsImage(width, height, 1, "DXT1", payload)

            built = build_job(
                job_path,
                variant="palette-4x",
                texconv_path=texconv,
                encoder=fake_encoder,
            )
            self.assertEqual(built["variant"], "palette-4x")
            self.assertTrue(built["validation_passed"])
            self.assertEqual(built["policy_mode"], resumed["policy_routing"]["selection_policy"])
            self.assertEqual(built["policy_profile_sha256"], resumed["policy_routing"]["profile_set_sha256"])
            self.assertTrue(Path(str(built["output_dat"])).is_file())
            self.assertEqual(source.read_bytes(), original)

            # Regular 4x has a distinct recipe identity but reuses the durable first-pass master.
            FakeCleaner.calls = 0
            single = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=root / "cache",
                selected_variant="palette-4x-single",
            )
            single_review = json.loads(
                Path(str(single["review_report"])).read_text(encoding="utf-8")
            )
            self.assertEqual(FakeCleaner.calls, 0)
            self.assertEqual(
                single["restoration_recipe"],
                "routed-pbrify-v4-hdcube3-texturedat2-50-50-v1",
            )
            self.assertEqual(single["new_refine_count"], 0)
            self.assertNotIn("refined_4x", single["textures"][0])
            self.assertTrue(
                Path(single_review["textures"][0]["palette_locked_4x_single"]).is_file()
            )

            single_built = build_job(
                job_path,
                variant="palette-4x-single",
                texconv_path=texconv,
                encoder=fake_encoder,
            )
            self.assertEqual(single_built["variant"], "palette-4x-single")
            self.assertTrue(single_built["validation_passed"])
            self.assertEqual(source.read_bytes(), original)

    def test_cumulative_direct_flow_skips_review_artifacts_and_builds_selected_output(self) -> None:
        original = make_dxt1_texture_block(b"model wall")

        class FakeCleaner:
            def __init__(self, _model_path: Path) -> None:
                pass

            def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
                return source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Synthetic cumulative direct flow",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                    }
                ),
                encoding="utf-8",
            )
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            analyze_job(job_path)

            processed = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=root / "cache",
                selected_variant="palette-4x",
                direct_build=True,
            )

            selected = processed["textures"][0]
            self.assertIsNone(processed["gallery"])
            self.assertIsNone(processed["review_report"])
            self.assertEqual(selected["selected_variant"], "palette-4x")
            self.assertTrue(Path(selected["selected_output"]).is_file())
            self.assertFalse((workspace / "artifacts" / "process" / "review").exists())
            self.assertFalse((workspace / "artifacts" / "review-decisions.json").exists())

            texconv = root / "texconv.exe"
            texconv.write_bytes(b"fixed texconv")
            texconv_sha256 = hashlib.sha256(texconv.read_bytes()).hexdigest()

            def fake_encoder(
                _texconv: Path,
                source_png: Path,
                output_dir: Path,
                _texture_format: str,
                *,
                mipmaps: int,
            ) -> tuple[Path, DdsImage]:
                self.assertEqual(mipmaps, 1)
                output_dir.mkdir(parents=True, exist_ok=True)
                dds_path = output_dir / f"{source_png.stem}.DDS"
                dds_path.write_bytes(b"test")
                with Image.open(source_png) as image:
                    width, height = image.size
                payload = struct.pack("<HHI", 0xF800, 0x0000, 0)
                payload *= ((width + 3) // 4) * ((height + 3) // 4)
                return dds_path, DdsImage(width, height, 1, "DXT1", payload)

            built = build_job(
                job_path,
                variant="palette-4x",
                texconv_path=texconv,
                encoder=fake_encoder,
                direct_build=True,
                texconv_sha256=texconv_sha256,
            )

            self.assertTrue(built["validation_passed"])
            full_report = json.loads(Path(built["full_report"]).read_text(encoding="utf-8"))
            self.assertEqual(full_report["texconv_sha256"], texconv_sha256)
            self.assertTrue(Path(str(built["output_dat"])).is_file())
            self.assertEqual(
                full_report["packs"]["palette-4x"]["post_write_verification"],
                "in-memory-sha256",
            )
            self.assertFalse((workspace / "artifacts" / "review-decisions.json").exists())
            self.assertEqual(source.read_bytes(), original)

    def test_analyze_many_keeps_unrelated_dats_independently_resumable(self) -> None:
        data = make_dxt1_texture_block(b"batch scan")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(data)
            workspace = root / "job-35"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Synthetic 35",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": hashlib.sha256(data).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                        "currentStage": "Analyze",
                        "stages": [
                            {"name": "Setup", "status": "Completed", "summary": ""},
                            {"name": "Analyze", "status": "Ready", "summary": ""},
                            {"name": "Process", "status": "NotStarted", "summary": ""},
                            {"name": "Review", "status": "NotStarted", "summary": ""},
                            {"name": "Build", "status": "NotStarted", "summary": ""},
                        ],
                    }
                ),
                encoding="utf-8",
            )

            output = io.StringIO()
            with redirect_stdout(output):
                results = analyze_jobs([root / "missing-job.json", job_path])

            self.assertEqual([row["status"] for row in results], ["failed", "completed"])
            self.assertIsNone(results[0]["status_summary"])
            self.assertFalse(results[0]["process_allowed"])
            self.assertTrue(results[1]["process_allowed"])
            self.assertIn("ready for broad empirical enhancement", results[1]["status_summary"])
            self.assertTrue((workspace / "artifacts" / "analysis-report.json").is_file())
            checkpoint = json.loads(job_path.read_text(encoding="utf-8"))
            self.assertEqual(
                next(stage for stage in checkpoint["stages"] if stage["name"] == "Analyze")["status"],
                "Completed",
            )
            self.assertEqual(checkpoint["currentStage"], "Process")
            events = [
                json.loads(line)
                for line in output.getvalue().splitlines()
                if json.loads(line).get("type") == "batch-progress"
            ]
            self.assertEqual(
                [event["phase"] for event in events],
                ["dat-failed", "dat-start", "dat-complete"],
            )

    def test_build_many_checkpoints_independent_jobs_in_one_worker(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "workspacePath": str(workspace),
                        "currentStage": "Build",
                        "stages": [
                            {"name": "Setup", "status": "Completed", "summary": ""},
                            {"name": "Analyze", "status": "Completed", "summary": ""},
                            {"name": "Process", "status": "Completed", "summary": ""},
                            {"name": "Review", "status": "Completed", "summary": ""},
                            {"name": "Build", "status": "Ready", "summary": ""},
                        ],
                    }
                ),
                encoding="utf-8",
            )

            texconv = root / "texconv.exe"
            texconv.write_bytes(b"fixed texconv")

            def fake_build(
                path: Path,
                *,
                variant: str,
                texconv_path: Path | None = None,
                direct_build: bool = False,
                texconv_sha256: str | None = None,
            ):
                self.assertEqual(path, job_path)
                self.assertEqual(variant, "color-pop-4x")
                self.assertFalse(direct_build)
                self.assertEqual(
                    texconv_sha256,
                    hashlib.sha256(b"fixed texconv").hexdigest(),
                )
                pack_root = workspace / "pack"
                pack_root.mkdir()
                return {
                    "variant": variant,
                    "pack_root": str(pack_root),
                    "status_summary": "Synthetic build passed.",
                }

            output = io.StringIO()
            with patch("ffxi_texture_lab.app_worker.build_job", side_effect=fake_build), redirect_stdout(output):
                results = build_jobs(
                    [root / "missing-job.json", job_path],
                    variant="color-pop-4x",
                    texconv_path=texconv,
                )

            self.assertEqual([row["status"] for row in results], ["failed", "completed"])
            self.assertEqual(results[1]["variant"], "color-pop-4x")
            checkpoint = json.loads(job_path.read_text(encoding="utf-8"))
            build = next(stage for stage in checkpoint["stages"] if stage["name"] == "Build")
            self.assertEqual(build["status"], "Completed")
            self.assertEqual(checkpoint["builtVariant"], "color-pop-4x")
            events = [
                json.loads(line)
                for line in output.getvalue().splitlines()
                if json.loads(line).get("type") == "batch-progress"
            ]
            self.assertEqual(
                [event["phase"] for event in events],
                ["dat-failed", "dat-start", "dat-complete"],
            )
            self.assertEqual(events[0]["current"], 1)
            self.assertNotIn("current", events[1])
            self.assertEqual(events[2]["current"], 2)

    def test_build_many_bounds_parallelism_and_preserves_result_order(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            job_paths: list[Path] = []
            for index in range(3):
                workspace = root / f"job-{index}"
                workspace.mkdir()
                job_path = workspace / "job.json"
                job_path.write_text(
                    json.dumps(
                        {
                            "sourceRelativePath": f"ROM/1/{index}.DAT",
                            "workspacePath": str(workspace),
                        }
                    ),
                    encoding="utf-8",
                )
                job_paths.append(job_path)

            lock = threading.Lock()
            active = 0
            maximum_active = 0
            texconv = root / "texconv.exe"
            texconv.write_bytes(b"fixed texconv")

            def fake_build(
                path: Path,
                *,
                variant: str,
                texconv_path: Path | None = None,
                direct_build: bool = False,
                texconv_sha256: str | None = None,
            ):
                nonlocal active, maximum_active
                self.assertFalse(direct_build)
                self.assertEqual(
                    texconv_sha256,
                    hashlib.sha256(b"fixed texconv").hexdigest(),
                )
                with lock:
                    active += 1
                    maximum_active = max(maximum_active, active)
                time.sleep(0.05)
                with lock:
                    active -= 1
                workspace = path.parent
                report_path = workspace / "artifacts" / "build" / "build-report.json"
                report_path.parent.mkdir(parents=True)
                report_path.write_text("{}", encoding="utf-8")
                pack_root = workspace / "pack"
                pack_root.mkdir()
                return {
                    "variant": variant,
                    "pack_root": str(pack_root),
                    "status_summary": "Synthetic build passed.",
                }

            texconv_hash_calls = 0

            def hash_once(path: Path) -> str:
                nonlocal texconv_hash_calls
                self.assertEqual(path, texconv)
                texconv_hash_calls += 1
                return hashlib.sha256(path.read_bytes()).hexdigest()

            with (
                patch("ffxi_texture_lab.app_worker.build_job", side_effect=fake_build),
                patch("ffxi_texture_lab.app_worker._sha256", side_effect=hash_once),
            ):
                results = build_jobs(
                    job_paths,
                    variant="color-pop-4x",
                    texconv_path=texconv,
                    max_workers=2,
                )

            self.assertEqual(texconv_hash_calls, 1)
            self.assertEqual(maximum_active, 2)
            self.assertEqual(
                [Path(str(row["job_path"])).parent.name for row in results],
                ["job-0", "job-1", "job-2"],
            )
            self.assertTrue(all(row["status"] == "completed" for row in results))

    def test_atomic_temporary_path_stays_inside_legacy_windows_budget(self) -> None:
        target = Path(
            "D:/Projects/FFXI Upscaler/work/app-projects/"
            "20260822-140843-my-texture-pack-49b2774ee91f4f9eb33474516cd9ae04/"
            "entries/entry-20260822-140857-78ecb9bed8344fb7ab6b6921d2/"
            "artifacts/process/prepared-2x/0004_model_b_w01c_128x128.png"
        )
        old_temporary = target.with_name(f".{target.name}.{'0' * 32}.tmp")
        temporary = _atomic_temporary_path(target)

        self.assertLess(len(str(target)), 260)
        self.assertGreaterEqual(len(str(old_temporary)), 260)
        self.assertLess(len(str(temporary)), 260)
        self.assertEqual(target.parent, temporary.parent)
        self.assertRegex(temporary.name, r"^\.[0-9a-f]{32}\.tmp$")
        self.assertNotIn(target.name, temporary.name)

    def test_compact_4x_build_path_stays_inside_legacy_windows_budget(self) -> None:
        workspace = Path(
            r"D:\Projects\FFXI Upscaler\work\app-projects\20260822-140843-my-texture-pack-"
            r"49b2774ee91f4f9eb33474516cd9ae04\entries\entry-20260822-140857-"
            r"78ecb9bed8344fb7ab6b6921d2"
        )
        output = compact_build_output_root(workspace, "color-pop-4x")
        longest_observed = (
            output
            / "verification"
            / "color-pop-4x"
            / "textures"
            / "0005_model_ron_w01c_1024x1024.png"
        )
        self.assertLess(len(str(longest_observed)), 260)
        three_x = compact_build_output_root(workspace, "color-pop-3x")
        self.assertEqual(three_x, workspace / "b" / "e3")
        self.assertLess(
            len(str(three_x / "verification" / "color-pop-3x" / "textures" / "0005.png")),
            260,
        )

    def test_process_many_reuses_one_cleaner_across_isolated_jobs(self) -> None:
        first_bytes = make_dxt1_texture_block(b"model wall")
        second_data = bytearray(make_dxt1_texture_block(b"model floor"))
        second_data[-8:] = b"\xff\xff\x00\x00\x00\x00\x00\x00"

        class FakeCleaner:
            instances = 0
            calls = 0

            def __init__(self, _model_path: Path) -> None:
                self.__class__.instances += 1

            def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
                self.__class__.calls += 1
                if wrap_padding != 16:
                    raise AssertionError(f"unexpected wrap padding {wrap_padding}")
                return source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            job_paths: list[Path] = []
            for number, data in ((35, first_bytes), (36, bytes(second_data))):
                source = root / "game" / "ROM" / "1" / f"{number}.DAT"
                source.parent.mkdir(parents=True, exist_ok=True)
                source.write_bytes(data)
                workspace = root / f"job-{number}"
                workspace.mkdir()
                job_path = workspace / "job.json"
                job_path.write_text(
                    json.dumps(
                        {
                            "name": f"Synthetic {number}",
                            "sourceDatPath": str(source),
                            "sourceRelativePath": f"ROM/1/{number}.DAT",
                            "sourceSha256": hashlib.sha256(data).hexdigest(),
                            "workspacePath": str(workspace),
                            "gameRootPath": str(root / "game"),
                        }
                    ),
                    encoding="utf-8",
                )
                analyze_job(job_path)
                job_paths.append(job_path)

            output = io.StringIO()
            model_hash_calls = 0
            original_sha256 = upscale._sha256

            def counting_sha256(path: Path) -> str:
                nonlocal model_hash_calls
                if path.resolve() == model.resolve():
                    model_hash_calls += 1
                return original_sha256(path)

            with patch.object(upscale, "_sha256", side_effect=counting_sha256):
                with redirect_stdout(output):
                    results = process_jobs(
                        [root / "missing-job.json", *job_paths],
                        model_path=model,
                        cleaner_factory=FakeCleaner,
                        cache_root=root / "cache",
                    )

            self.assertEqual(
                [row["status"] for row in results],
                ["failed", "completed", "completed"],
            )
            self.assertEqual(FakeCleaner.instances, 1)
            self.assertEqual(FakeCleaner.calls, 4)
            self.assertEqual(model_hash_calls, 1)
            batch_events = [
                json.loads(line)
                for line in output.getvalue().splitlines()
                if json.loads(line).get("type") == "batch-progress"
            ]
            # The GPU starts DAT 3 while DAT 2 finishes in the background, so DAT 3's start comes
            # before DAT 2's outcome; outcomes stay in job order.
            self.assertEqual(
                [event["phase"] for event in batch_events],
                ["dat-failed", "dat-start", "dat-start", "dat-complete", "dat-complete"],
            )
            self.assertEqual([event["current"] for event in batch_events], [1, 1, 2, 2, 3])
            self.assertTrue(all(event["total"] == 3 for event in batch_events))
            item_events = [
                json.loads(line)
                for line in output.getvalue().splitlines()
                if json.loads(line).get("type") == "item-progress"
            ]
            self.assertGreater(len(item_events), 0)
            self.assertEqual(item_events[0]["phase"], "prepare")
            self.assertEqual(item_events[0]["current"], 2)
            self.assertEqual(item_events[-1]["phase"], "complete")
            self.assertEqual(item_events[-1]["current"], 100)
            self.assertTrue(all(event["total"] == 100 for event in item_events))

    def test_process_many_reuses_one_cleaner_across_persistent_batch_requests(self) -> None:
        first_bytes = make_dxt1_texture_block(b"model wall")
        second_data = bytearray(make_dxt1_texture_block(b"model floor"))
        second_data[-8:] = b"\xff\xff\x00\x00\x00\x00\x00\x00"

        class FakeCleaner:
            instances = 0
            calls = 0

            def __init__(self, _model_path: Path) -> None:
                self.__class__.instances += 1

            def set_gpu_workload_mode(self, _mode: str) -> None:
                pass

            def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
                self.__class__.calls += 1
                return source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            job_paths: list[Path] = []
            for number, data in ((35, first_bytes), (36, bytes(second_data))):
                source = root / "game" / "ROM" / "1" / f"{number}.DAT"
                source.parent.mkdir(parents=True, exist_ok=True)
                source.write_bytes(data)
                workspace = root / f"job-{number}"
                workspace.mkdir()
                job_path = workspace / "job.json"
                job_path.write_text(
                    json.dumps(
                        {
                            "name": f"Synthetic {number}",
                            "sourceDatPath": str(source),
                            "sourceRelativePath": f"ROM/1/{number}.DAT",
                            "sourceSha256": hashlib.sha256(data).hexdigest(),
                            "workspacePath": str(workspace),
                            "gameRootPath": str(root / "game"),
                        }
                    ),
                    encoding="utf-8",
                )
                analyze_job(job_path)
                job_paths.append(job_path)

            state = app_worker._PersistentProcessingState()
            with redirect_stdout(io.StringIO()):
                first = process_jobs(
                    [job_paths[0]],
                    model_path=model,
                    cleaner_factory=FakeCleaner,
                    cache_root=root / "cache",
                    persistent_state=state,
                )
                second = process_jobs(
                    [job_paths[1]],
                    model_path=model,
                    cleaner_factory=FakeCleaner,
                    cache_root=root / "cache",
                    persistent_state=state,
                )

            self.assertEqual(first[0]["status"], "completed")
            self.assertEqual(second[0]["status"], "completed")
            self.assertEqual(FakeCleaner.instances, 1)
            self.assertEqual(FakeCleaner.calls, 4)

    def test_process_service_frames_requests_and_shutdown(self) -> None:
        requests = "\n".join(
            [
                json.dumps(
                    {
                        "command": "process-many",
                        "request_id": "batch-one",
                        "job_list": "jobs.json",
                        "result": "result.json",
                        "variant": "palette",
                        "gpu_mode": "full-speed",
                        "direct_build": True,
                    }
                ),
                json.dumps(
                    {
                        "command": "process-many",
                        "request_id": "batch-two",
                        "job_list": "jobs-two.json",
                        "result": "result-two.json",
                        "variant": "palette",
                        "gpu_mode": "full-speed",
                        "direct_build": True,
                    }
                ),
                json.dumps({"command": "shutdown", "request_id": "stop-one"}),
            ]
        )
        fake_results = [{"status": "completed", "report": {"ignored": True}}]
        output = io.StringIO()
        with (
            patch.object(sys, "stdin", io.StringIO(requests + "\n")),
            patch.object(app_worker, "_job_paths", return_value=[Path("job.json")]),
            patch.object(app_worker, "process_jobs", return_value=fake_results) as process,
            patch.object(app_worker, "_write_process_batch_report") as write_report,
            patch.object(
                app_worker._PersistentProcessingState,
                "release_transient_memory",
            ) as release_memory,
            redirect_stdout(output),
        ):
            app_worker.process_service(
                model_path=Path("pbrify.safetensors"),
                hdcube3_model_path=Path("hdcube.pth"),
                texturedat2_model_path=Path("texturedat.safetensors"),
            )

        states = [call.kwargs["persistent_state"] for call in process.call_args_list]
        self.assertEqual(process.call_count, 2)
        self.assertIs(states[0], states[1])
        self.assertIsInstance(states[0], app_worker._PersistentProcessingState)
        self.assertEqual(release_memory.call_count, 2)
        self.assertEqual(
            write_report.call_args_list,
            [
                call(Path("result.json"), fake_results),
                call(Path("result-two.json"), fake_results),
            ],
        )
        events = [json.loads(line) for line in output.getvalue().splitlines()]
        self.assertEqual(
            [(event["type"], event["request_id"]) for event in events],
            [
                ("request-complete", "batch-one"),
                ("request-complete", "batch-two"),
                ("service-stopped", "stop-one"),
            ],
        )

    def test_shared_cleaner_applies_mode_selected_before_lazy_model_load(self) -> None:
        from ffxi_texture_lab.gpu_workload import GAMING_GPU_MODE

        class FakeCleaner:
            def __init__(self) -> None:
                self.modes: list[str] = []

            def set_gpu_workload_mode(self, mode: str) -> None:
                self.modes.append(mode)

        cleaner = FakeCleaner()
        shared = app_worker._SharedCleanerFactory(lambda _path: cleaner)
        shared.set_gpu_workload_mode(GAMING_GPU_MODE)

        self.assertIs(shared(Path("model")), cleaner)
        self.assertEqual(cleaner.modes, [GAMING_GPU_MODE])

    def test_persistent_processing_rejects_changed_model_identity(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            model = Path(directory) / "model.safetensors"
            model.write_bytes(b"first model identity")
            state = app_worker._PersistentProcessingState()
            with redirect_stdout(io.StringIO()):
                process_jobs(
                    [],
                    model_path=model,
                    cleaner_factory=lambda _path: object(),
                    persistent_state=state,
                )
            model.write_bytes(b"changed model identity")

            with self.assertRaisesRegex(RuntimeError, "configuration changed"):
                process_jobs(
                    [],
                    model_path=model,
                    cleaner_factory=lambda _path: object(),
                    persistent_state=state,
                )

    def test_process_cleans_textures_in_batches_and_still_reuses_cache(self) -> None:
        """Equal-sized textures share one cleaner call, and reuse still bypasses the GPU."""
        # Three textures with genuinely different pixels, plus a fourth that duplicates the
        # first so the shared-cache-entry path is covered too.
        blocks = []
        for index, name in enumerate((b"wall\0", b"floor\0", b"roof\0")):
            block = bytearray(make_dxt1_texture_block(name))
            block[-8:] = bytes([0x11 * (index + 1)]) * 8
            blocks.append(bytes(block))
        duplicate = bytearray(blocks[0])
        duplicate[17:22] = b"copy\0"
        original = b"".join([*blocks, bytes(duplicate)])

        class BatchCleaner:
            group_sizes: list[int] = []
            single_calls = 0

            def __init__(self, _model_path: Path) -> None:
                pass

            @staticmethod
            def _grow(source: Image.Image) -> Image.Image:
                return source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )

            def upscale_images(
                self, sources: list[Image.Image], wrap_padding: int = 0
            ) -> list[Image.Image]:
                if wrap_padding != 16:
                    raise AssertionError(f"unexpected wrap padding {wrap_padding}")
                self.__class__.group_sizes.append(len(sources))
                return [self._grow(item) for item in sources]

            def upscale_image(
                self, source: Image.Image, wrap_padding: int = 0
            ) -> Image.Image:
                self.__class__.single_calls += 1
                return self._grow(source)

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Synthetic batch",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                    }
                ),
                encoding="utf-8",
            )
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            cache = root / "cache"
            analyze_job(job_path)

            first = process_job(
                job_path,
                model_path=model,
                cleaner_factory=BatchCleaner,
                cache_root=cache,
                selected_variant="palette",
            )
            # Same-sized textures are cleaned in a single grouped call rather than one call
            # each, and nothing falls back to the per-image entry point.
            self.assertEqual(len(BatchCleaner.group_sizes), 1)
            self.assertEqual(BatchCleaner.single_calls, 0)
            self.assertEqual(sum(BatchCleaner.group_sizes), first["new_clean_count"])
            self.assertEqual(first["completed_texture_count"], 4)
            # Textures sharing pixels share one cache entry instead of being cleaned twice.
            self.assertGreater(first["cache_hit_count"], 0)
            self.assertEqual(
                first["new_clean_count"] + first["cache_hit_count"],
                first["completed_texture_count"],
            )
            self.assertEqual(len(list(cache.rglob("*.png"))), first["new_clean_count"])

            for row in first["textures"]:
                with Image.open(Path(str(row["cleaned_4x"]))) as cleaned:
                    self.assertEqual(cleaned.size, (16, 16))
            self.assertEqual(
                first["textures"][0]["cleaned_4x_sha256"],
                first["textures"][3]["cleaned_4x_sha256"],
            )

            # A rebuilt workspace reuses the cache and never reaches the cleaner again.
            shutil.rmtree(workspace / "artifacts" / "process")
            BatchCleaner.group_sizes = []
            second = process_job(
                job_path,
                model_path=model,
                cleaner_factory=BatchCleaner,
                cache_root=cache,
                selected_variant="palette",
            )
            self.assertEqual(BatchCleaner.group_sizes, [])
            self.assertEqual(BatchCleaner.single_calls, 0)
            self.assertEqual(second["new_clean_count"], 0)
            self.assertEqual(second["cache_hit_count"], 4)
            self.assertEqual(second["completed_texture_count"], 4)
            self.assertEqual(
                [row["cleaned_4x_sha256"] for row in second["textures"]],
                [row["cleaned_4x_sha256"] for row in first["textures"]],
            )

    def test_world_job_routes_material_and_effect_blocks_to_distinct_cleaners(self) -> None:
        original = b"".join(
            [
                make_dxt1_texture_block(b"wall stone"),
                make_dxt1_texture_block(b"effect glow"),
            ]
        )

        class RecordingCleaner:
            def __init__(self, label: str, calls: list[tuple[str, int]]) -> None:
                self.label = label
                self.calls = calls

            def upscale_images(
                self, sources: list[Image.Image], wrap_padding: int = 0
            ) -> list[Image.Image]:
                self.calls.append((self.label, len(sources)))
                return [
                    source.convert("RGBA").resize(
                        (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                    )
                    for source in sources
                ]

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Synthetic routed world",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                        "isWorldArea": True,
                        "isFurnitureOrWorldObject": False,
                    }
                ),
                encoding="utf-8",
            )
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            analyze_job(job_path)
            calls: list[tuple[str, int]] = []

            report = process_job(
                job_path,
                model_path=model,
                cleaner_factory=lambda _path: RecordingCleaner("pbrify", calls),
                blend_cleaner_factory=lambda _path: RecordingCleaner("blend50", calls),
                cache_root=root / "cache",
                selected_variant="palette",
            )

            assert calls == [("pbrify", 1), ("blend50", 1)]
            assert [row["texture_treatment"] for row in report["textures"]] == [
                "pbrify-v4",
                "hdcube3-texturedat2-blend50",
            ]

    def test_gpu_cleaner_gaming_mode_limits_batches_releases_cache_and_yields(self) -> None:
        from unittest.mock import patch

        from ffxi_texture_lab.gpu_workload import GAMING_GPU_MODE, gpu_workload_policy
        from ffxi_texture_lab.upscale import PbrifyCleaner
        from ffxi_texture_lab.upscale import _load_cuda

        _load_cuda()

        cleaner = object.__new__(PbrifyCleaner)
        cleaner.workload_policy = gpu_workload_policy(GAMING_GPU_MODE)
        cleaner._available_vram = lambda: 64 * 1024**3  # type: ignore[method-assign]

        self.assertEqual(cleaner.plan_batch_size(64 * 64), 1)
        with (
            patch("ffxi_texture_lab.upscale.torch.cuda.empty_cache") as empty_cache,
            patch("ffxi_texture_lab.upscale.time.sleep") as sleep,
        ):
            cleaner._yield_after_pass(0.35)

        empty_cache.assert_called_once_with()
        sleep.assert_called_once_with(0.65)

        cleaner.set_gpu_workload_mode("full-speed")
        self.assertEqual(cleaner.plan_batch_size(64 * 64), 8)
        with (
            patch("ffxi_texture_lab.upscale.torch.cuda.empty_cache") as empty_cache,
            patch("ffxi_texture_lab.upscale.time.sleep") as sleep,
        ):
            cleaner._yield_after_pass(0.35)

        empty_cache.assert_not_called()
        sleep.assert_not_called()

    def test_process_many_applies_controlled_gpu_mode_at_next_dat_boundary(self) -> None:
        from ffxi_texture_lab.gpu_workload import GAMING_GPU_MODE

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            control = root / "gpu-mode.txt"
            control.write_text("full-speed", encoding="utf-8")
            job_paths: list[Path] = []
            for number in (35, 36):
                workspace = root / f"job-{number}"
                workspace.mkdir()
                job_path = workspace / "job.json"
                job_path.write_text(
                    json.dumps(
                        {
                            "sourceRelativePath": f"ROM/1/{number}.DAT",
                            "workspacePath": str(workspace),
                        }
                    ),
                    encoding="utf-8",
                )
                job_paths.append(job_path)

            seen_modes: list[str] = []

            def fake_process_job(job_path: Path, **kwargs: object) -> dict[str, object]:
                seen_modes.append(str(kwargs["gpu_workload_mode"]))
                if len(seen_modes) == 1:
                    control.write_text(GAMING_GPU_MODE, encoding="utf-8")
                return {
                    "status_summary": "completed",
                    "gallery": str(job_path.parent / "gallery.html"),
                }

            output = io.StringIO()
            with (
                patch.object(app_worker, "process_job", side_effect=fake_process_job),
                redirect_stdout(output),
            ):
                results = process_jobs(
                    job_paths,
                    model_path=model,
                    cleaner_factory=lambda _path: object(),
                    gpu_workload_control_path=control,
                )

            self.assertEqual([row["status"] for row in results], ["completed", "completed"])
            self.assertEqual(seen_modes, ["full-speed", GAMING_GPU_MODE])
            mode_events = [
                json.loads(line)
                for line in output.getvalue().splitlines()
                if json.loads(line).get("type") == "gpu-mode-active"
            ]
            self.assertEqual(
                [event["gpu_mode"] for event in mode_events],
                ["full-speed", GAMING_GPU_MODE],
            )

    def test_process_many_defers_remaining_jobs_after_current_dat(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            stop_control = root / "stop-after-current-dat.flag"
            job_paths: list[Path] = []
            for number in (35, 36, 37):
                workspace = root / f"job-{number}"
                workspace.mkdir()
                job_path = workspace / "job.json"
                job_path.write_text(
                    json.dumps(
                        {
                            "sourceRelativePath": f"ROM/1/{number}.DAT",
                            "workspacePath": str(workspace),
                        }
                    ),
                    encoding="utf-8",
                )
                job_paths.append(job_path)

            processed: list[Path] = []

            def fake_process_job(job_path: Path, **_kwargs: object) -> dict[str, object]:
                processed.append(job_path)
                stop_control.write_text("stop-after-current-dat", encoding="utf-8")
                return {
                    "status_summary": "completed",
                    "gallery": str(job_path.parent / "gallery.html"),
                }

            output = io.StringIO()
            with (
                patch.object(app_worker, "process_job", side_effect=fake_process_job),
                redirect_stdout(output),
            ):
                results = process_jobs(
                    job_paths,
                    model_path=model,
                    cleaner_factory=lambda _path: object(),
                    stop_after_current_dat_control_path=stop_control,
                )

            self.assertEqual(processed, [job_paths[0]])
            self.assertEqual(
                [row["status"] for row in results],
                ["completed", "deferred", "deferred"],
            )
            stop_events = [
                json.loads(line)
                for line in output.getvalue().splitlines()
                if json.loads(line).get("type") == "stop-after-dat"
            ]
            self.assertEqual(len(stop_events), 1)
            self.assertEqual(stop_events[0]["current"], 1)
            self.assertEqual(stop_events[0]["total"], 3)

    def test_process_is_resumable_and_uses_content_addressed_cache(self) -> None:
        original = make_dxt1_texture_block(b"model wall")

        class FakeCleaner:
            calls = 0

            def __init__(self, _model_path: Path) -> None:
                pass

            def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
                self.__class__.calls += 1
                self.assert_wrap(wrap_padding)
                return source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )

            @staticmethod
            def assert_wrap(value: int) -> None:
                if value != 16:
                    raise AssertionError(f"unexpected wrap padding {value}")

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Synthetic",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                    }
                ),
                encoding="utf-8",
            )
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            cache = root / "cache"
            analyze_job(job_path)

            first = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=cache,
            )
            self.assertEqual(FakeCleaner.calls, 2)
            self.assertEqual(first["new_clean_count"], 1)
            self.assertEqual(first["cache_hit_count"], 0)
            self.assertTrue(Path(str(first["gallery"])).is_file())
            prepared_3x = Path(str(first["textures"][0]["prepared_3x"]))
            self.assertTrue(prepared_3x.is_relative_to(workspace))
            cleaned_4x = Path(str(first["textures"][0]["cleaned_4x"]))
            self.assertTrue(cleaned_4x.is_relative_to(workspace))
            self.assertTrue(cleaned_4x.samefile(next(cache.rglob("*.png"))))
            with Image.open(prepared_3x) as prepared_image:
                self.assertEqual(prepared_image.size, (12, 12))
            self.assertEqual(
                first["textures"][0]["prepared_3x_sha256"],
                hashlib.sha256(prepared_3x.read_bytes()).hexdigest(),
            )
            gallery_page = Path(str(first["gallery"])).read_text(encoding="utf-8")
            self.assertIn('id="texture-review-data"', gallery_page)
            self.assertIn('"key":"palette-3x"', gallery_page)
            self.assertIn('data-layer="combined" open', gallery_page)
            self.assertIn("3×3 seams", gallery_page)
            review_report = json.loads(
                Path(str(first["review_report"])).read_text(encoding="utf-8")
            )
            self.assertIn("palette_locked_3x", review_report["textures"][0])
            self.assertIn("color_pop_3x", review_report["textures"][0])
            self.assertEqual(first["policy_routing"]["profile_set_id"], "ffxi-empirical-all-textures")
            self.assertEqual(first["textures"][0]["asset_class"], "zone-material")
            self.assertEqual(first["textures"][0]["policy_id"], "faithful-zone-material")
            self.assertEqual(review_report["textures"][0]["policy_label"], "Broad empirical restoration")
            self.assertFalse(review_report["textures"][0]["creative_enabled"])

            process_root = workspace / "artifacts" / "process"
            shutil.rmtree(process_root)
            FakeCleaner.calls = 0
            second = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=cache,
            )
            self.assertEqual(FakeCleaner.calls, 0)
            self.assertEqual(second["new_clean_count"], 0)
            self.assertEqual(second["cache_hit_count"], 1)
            self.assertEqual(source.read_bytes(), original)

            Path(str(second["textures"][0]["prepared_3x"])).unlink()
            FakeCleaner.calls = 0
            third = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=cache,
            )
            self.assertEqual(FakeCleaner.calls, 0)
            self.assertEqual(third["resume_count"], 1)
            self.assertTrue(Path(str(third["textures"][0]["prepared_3x"])).is_file())
            with Image.open(Path(str(third["textures"][0]["prepared_3x"]))) as regenerated:
                self.assertEqual(regenerated.size, (12, 12))

            decisions_path = workspace / "artifacts" / "review-decisions.json"
            decisions_path.write_text(
                json.dumps(
                    {
                        "included_texture_count": 1,
                        "excluded_texture_count": 0,
                        "textures": [
                            {
                                "block_index": 0,
                                "texture_name": "model wall",
                                "included": True,
                            }
                        ],
                    }
                ),
                encoding="utf-8",
            )
            texconv = root / "texconv.exe"
            texconv.write_bytes(b"test")

            def fake_encoder(
                _texconv: Path,
                source_png: Path,
                output_dir: Path,
                _texture_format: str,
                *,
                mipmaps: int,
            ) -> tuple[Path, DdsImage]:
                self.assertEqual(mipmaps, 1)
                output_dir.mkdir(parents=True, exist_ok=True)
                dds_path = output_dir / f"{source_png.stem}.DDS"
                dds_path.write_bytes(b"test")
                with Image.open(source_png) as image:
                    width, height = image.size
                payload = struct.pack("<HHI", 0xF800, 0x0000, 0)
                payload *= ((width + 3) // 4) * ((height + 3) // 4)
                return dds_path, DdsImage(width, height, 1, "DXT1", payload)

            built = build_job(
                job_path,
                variant="color-pop",
                texconv_path=texconv,
                encoder=fake_encoder,
            )
            self.assertEqual(built["variant"], "color-pop")
            self.assertTrue(built["validation_passed"])
            self.assertTrue(Path(str(built["output_dat"])).is_file())
            self.assertEqual(source.read_bytes(), original)

            built_3x = build_job(
                job_path,
                variant="color-pop-3x",
                texconv_path=texconv,
                encoder=fake_encoder,
            )
            self.assertEqual(built_3x["variant"], "color-pop-3x")
            self.assertEqual(built_3x["scale"], 3)
            self.assertEqual(built_3x["encoder"]["block_compression"], "uniform")
            self.assertEqual(built_3x["encoder"]["block_compression_flag"], "-bc u")
            self.assertTrue(built_3x["validation_passed"])
            self.assertEqual(built_3x["fallback_texture_count"], 0)
            self.assertIn("3x", built_3x["status_summary"])
            self.assertNotIn("color-pop-3x", built_3x["status_summary"])
            self.assertTrue(Path(str(built_3x["output_dat"])).is_file())
            self.assertEqual(compact_build_output_root(workspace, "color-pop-3x"), workspace / "b" / "e3")
            self.assertEqual(source.read_bytes(), original)

    def test_prepared_3x_hash_mismatch_and_missing_hash_regenerate_without_pbrify(self) -> None:
        original = make_dxt1_texture_block(b"model wall")

        class FakeCleaner:
            calls = 0

            def __init__(self, _model_path: Path) -> None:
                pass

            def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
                self.__class__.calls += 1
                if wrap_padding != 16:
                    raise AssertionError(f"unexpected wrap padding {wrap_padding}")
                return source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )

        def expected_prepared_bytes(cleaned_path: Path) -> bytes:
            with Image.open(cleaned_path) as cleaned_image:
                prepared = _resize_rgba_preserving_hidden_rgb(cleaned_image, (12, 12))
            return prepared.tobytes()

        def mutate_prepared(path: Path) -> bytes:
            with Image.open(path) as image:
                mutated = image.convert("RGBA")
                mutated.putpixel((0, 0), (1, 2, 3, 4))
                size = mutated.size
                mutated.save(path)
            self.assertEqual(size, (12, 12))
            return path.read_bytes()

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "name": "Synthetic",
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": hashlib.sha256(original).hexdigest(),
                        "workspacePath": str(workspace),
                        "gameRootPath": str(root / "game"),
                    }
                ),
                encoding="utf-8",
            )
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            cache = root / "cache"
            analyze_job(job_path)
            first = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=cache,
            )
            self.assertEqual(FakeCleaner.calls, 2)
            prepared_3x = Path(str(first["textures"][0]["prepared_3x"]))
            report_path = workspace / "artifacts" / "process" / "process-report.json"
            cleaned_4x = Path(str(first["textures"][0]["cleaned_4x"]))
            expected = expected_prepared_bytes(cleaned_4x)
            mutated = mutate_prepared(prepared_3x)
            self.assertNotEqual(hashlib.sha256(mutated).hexdigest(), first["textures"][0]["prepared_3x_sha256"])

            FakeCleaner.calls = 0
            second = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=cache,
            )
            self.assertEqual(FakeCleaner.calls, 0)
            regenerated = Path(str(second["textures"][0]["prepared_3x"]))
            with Image.open(regenerated) as image:
                self.assertEqual(image.size, (12, 12))
                self.assertEqual(image.tobytes(), expected)
            self.assertEqual(
                second["textures"][0]["prepared_3x_sha256"],
                hashlib.sha256(regenerated.read_bytes()).hexdigest(),
            )
            self.assertNotEqual(
                second["textures"][0]["prepared_3x_sha256"],
                hashlib.sha256(mutated).hexdigest(),
            )

            report = json.loads(report_path.read_text(encoding="utf-8"))
            report["textures"][0]["prepared_3x_sha256"] = ""
            report_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
            mutate_prepared(regenerated)
            FakeCleaner.calls = 0
            third = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=cache,
            )
            self.assertEqual(FakeCleaner.calls, 0)
            third_prepared = Path(str(third["textures"][0]["prepared_3x"]))
            with Image.open(third_prepared) as image:
                self.assertEqual(image.tobytes(), expected)
            self.assertEqual(
                third["textures"][0]["prepared_3x_sha256"],
                hashlib.sha256(third_prepared.read_bytes()).hexdigest(),
            )

            report = json.loads(report_path.read_text(encoding="utf-8"))
            report["textures"][0]["prepared_3x_sha256"] = "not-a-sha256"
            report_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
            mutate_prepared(third_prepared)
            FakeCleaner.calls = 0
            fourth = process_job(
                job_path,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=cache,
            )
            self.assertEqual(FakeCleaner.calls, 0)
            fourth_prepared = Path(str(fourth["textures"][0]["prepared_3x"]))
            self.assertEqual(
                fourth["textures"][0]["prepared_3x_sha256"],
                hashlib.sha256(fourth_prepared.read_bytes()).hexdigest(),
            )
            with Image.open(fourth_prepared) as image:
                self.assertEqual(image.tobytes(), expected)

    def test_process_many_legacy_entries_prepare_3x_without_additional_pbrify(self) -> None:
        first_bytes = make_dxt1_texture_block(b"model wall")
        second_data = bytearray(make_dxt1_texture_block(b"model floor"))
        second_data[-8:] = b"\xff\xff\x00\x00\x00\x00\x00\x00"

        class FakeCleaner:
            instances = 0
            calls = 0

            def __init__(self, _model_path: Path) -> None:
                self.__class__.instances += 1

            def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
                self.__class__.calls += 1
                if wrap_padding != 16:
                    raise AssertionError(f"unexpected wrap padding {wrap_padding}")
                return source.convert("RGBA").resize(
                    (source.width * 4, source.height * 4), Image.Resampling.NEAREST
                )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            model = root / "model.safetensors"
            model.write_bytes(b"fake deterministic model")
            job_paths: list[Path] = []
            for number, data in ((35, first_bytes), (36, bytes(second_data))):
                source = root / "game" / "ROM" / "1" / f"{number}.DAT"
                source.parent.mkdir(parents=True, exist_ok=True)
                source.write_bytes(data)
                workspace = root / f"job-{number}"
                workspace.mkdir()
                job_path = workspace / "job.json"
                job_path.write_text(
                    json.dumps(
                        {
                            "name": f"Synthetic {number}",
                            "sourceDatPath": str(source),
                            "sourceRelativePath": f"ROM/1/{number}.DAT",
                            "sourceSha256": hashlib.sha256(data).hexdigest(),
                            "workspacePath": str(workspace),
                            "gameRootPath": str(root / "game"),
                        }
                    ),
                    encoding="utf-8",
                )
                analyze_job(job_path)
                job_paths.append(job_path)

            first_results = process_jobs(
                job_paths,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=root / "cache",
            )
            self.assertEqual([row["status"] for row in first_results], ["completed", "completed"])
            self.assertEqual(FakeCleaner.instances, 1)
            self.assertEqual(FakeCleaner.calls, 4)

            for job_path in job_paths:
                workspace = job_path.parent
                report_path = workspace / "artifacts" / "process" / "process-report.json"
                report = json.loads(report_path.read_text(encoding="utf-8"))
                for row in report["textures"]:
                    row.pop("prepared_3x", None)
                    row.pop("prepared_3x_sha256", None)
                report_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
                shutil.rmtree(workspace / "artifacts" / "process" / "prepared-3x", ignore_errors=True)

            FakeCleaner.calls = 0
            FakeCleaner.instances = 0
            second_results = process_jobs(
                job_paths,
                model_path=model,
                cleaner_factory=FakeCleaner,
                cache_root=root / "cache",
            )
            self.assertEqual([row["status"] for row in second_results], ["completed", "completed"])
            self.assertEqual(FakeCleaner.calls, 0)
            self.assertEqual(FakeCleaner.instances, 0)
            for job_path, result in zip(job_paths, second_results, strict=True):
                self.assertNotIn("report", result)
                report = json.loads(
                    (job_path.parent / "artifacts" / "process" / "process-report.json").read_text(
                        encoding="utf-8"
                    )
                )
                self.assertEqual(report["new_clean_count"], 0)
                self.assertGreaterEqual(report["resume_count"], 1)
                prepared = Path(str(report["textures"][0]["prepared_3x"]))
                self.assertTrue(prepared.is_file())
                self.assertEqual(
                    report["textures"][0]["prepared_3x_sha256"],
                    hashlib.sha256(prepared.read_bytes()).hexdigest(),
                )
                with Image.open(prepared) as image:
                    self.assertEqual(image.size, (12, 12))

    def test_analysis_reports_categories_and_defers_extraction_without_changing_source(self) -> None:
        original = (
            make_dxt1_texture_block(b"model wall")
            + make_dxt1_texture_block(b"effect glow")
            + make_indexed_texture_block(b"model icon")
            + make_reviewed_pal32_texture_block(b"shiplt lt")
        )
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            game_root = root / "game"
            source = game_root / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            manifest = {
                "sourceDatPath": str(source),
                "sourceRelativePath": "ROM/1/35.DAT",
                "sourceSha256": hashlib.sha256(original).hexdigest(),
                "workspacePath": str(workspace),
            }
            job_path = workspace / "job.json"
            job_path.write_text(json.dumps(manifest), encoding="utf-8")

            report = analyze_job(job_path)

            self.assertTrue(report["analysis_succeeded"])
            self.assertTrue(report["process_allowed"])
            self.assertEqual(report["counts"]["recognized_textures"], 4)
            self.assertEqual(report["counts"]["eligible"], 2)
            self.assertEqual(report["counts"]["protected"], 0)
            self.assertEqual(report["counts"]["ignored_original"], 1)
            self.assertEqual(report["counts"]["unsupported_processing"], 1)
            self.assertEqual(report["counts"]["failures"], 0)
            self.assertEqual(
                report["policy_routing"]["action_counts"],
                {"enhance": 2, "keep-original": 1, "unsupported": 1},
            )
            self.assertEqual(
                report["categories"]["eligible"][0]["policy_id"],
                "faithful-zone-material",
            )
            self.assertEqual(report["categories"]["eligible"][1]["asset_class"], "effects-particles")
            self.assertEqual(
                report["categories"]["unsupported_processing"][0]["policy_action"],
                "unsupported",
            )
            self.assertEqual(
                report["categories"]["ignored_original"][0]["policy_action"],
                "keep-original",
            )
            self.assertEqual(source.read_bytes(), original)
            self.assertTrue((workspace / "artifacts" / "analysis-report.json").is_file())
            self.assertEqual(report["extraction_status"], "deferred-until-enhance-or-preview")
            self.assertFalse((workspace / "artifacts" / "extracted").exists())

    def test_analysis_refuses_a_changed_source(self) -> None:
        original = make_dxt1_texture_block(b"model wall")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "game" / "ROM" / "1" / "35.DAT"
            source.parent.mkdir(parents=True)
            source.write_bytes(original)
            workspace = root / "job"
            workspace.mkdir()
            job_path = workspace / "job.json"
            job_path.write_text(
                json.dumps(
                    {
                        "sourceDatPath": str(source),
                        "sourceRelativePath": "ROM/1/35.DAT",
                        "sourceSha256": "0" * 64,
                        "workspacePath": str(workspace),
                    }
                ),
                encoding="utf-8",
            )

            with self.assertRaisesRegex(RuntimeError, "analysis refused"):
                analyze_job(job_path)

            report = json.loads(
                (workspace / "artifacts" / "analysis-report.json").read_text(encoding="utf-8")
            )
            self.assertFalse(report["source_hash_matches"])
            self.assertEqual(report["counts"]["failures"], 1)


if __name__ == "__main__":
    unittest.main()
