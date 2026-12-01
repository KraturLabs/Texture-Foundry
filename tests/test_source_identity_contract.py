import hashlib
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from ffxi_texture_lab import app_worker, extract_dat


class SourceIdentityContractTests(unittest.TestCase):
    def test_authoritative_read_captures_one_stable_hash_and_stamp(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.DAT"
            source.write_bytes(b"")
            with patch.object(app_worker, "_sha256") as unexpected_hash:
                data, actual, size, mtime = app_worker._read_authoritative_source(source)
            self.assertEqual(data, b"")
            self.assertEqual(actual, hashlib.sha256(data).hexdigest())
            self.assertEqual((size, mtime), (source.stat().st_size, source.stat().st_mtime_ns))
            unexpected_hash.assert_not_called()

    def test_unchanged_metadata_skips_fallback_hash(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.DAT"
            source.write_bytes(b"same content")
            size, mtime = source.stat().st_size, source.stat().st_mtime_ns
            expected = hashlib.sha256(source.read_bytes()).hexdigest()
            with patch.object(app_worker, "_sha256") as source_hash:
                result = app_worker._verify_source_snapshot(
                    source, expected, size, mtime, "changed"
                )
            self.assertEqual(result, (size, mtime))
            source_hash.assert_not_called()

    def test_metadata_drift_with_identical_content_uses_one_fallback_hash(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.DAT"
            source.write_bytes(b"same content")
            old_size, old_mtime = source.stat().st_size, source.stat().st_mtime_ns
            os.utime(source, ns=(old_mtime + 10_000_000, old_mtime + 10_000_000))
            expected = hashlib.sha256(source.read_bytes()).hexdigest()
            with patch.object(app_worker, "_sha256", return_value=expected) as source_hash:
                result = app_worker._verify_source_snapshot(
                    source, expected, old_size, old_mtime, "changed"
                )
            self.assertEqual(result, (source.stat().st_size, source.stat().st_mtime_ns))
            source_hash.assert_called_once_with(source)

    def test_changed_content_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.DAT"
            source.write_bytes(b"new content")
            with self.assertRaisesRegex(RuntimeError, "changed"):
                app_worker._verify_source_snapshot(
                    source, hashlib.sha256(b"old content").hexdigest(), 11, 1, "source changed"
                )

    def test_lazy_extraction_reuses_authoritative_hash(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.DAT"
            source.write_bytes(b"")
            output = Path(directory) / "extracted"
            supplied_hash = "a" * 64
            with patch.object(extract_dat.hashlib, "sha256") as hash_factory:
                extract_dat.extract(
                    source,
                    output,
                    block_indices=set(),
                    write_contact_sheet=False,
                    source_sha256=supplied_hash,
                    source_mtime_ns=source.stat().st_mtime_ns,
                )
            hash_factory.assert_not_called()
            manifest = json.loads((output / "manifest.json").read_text(encoding="utf-8"))
            self.assertEqual(manifest["source_sha256"], supplied_hash)

    def test_normal_cache_miss_source_contract_is_three_reads_one_hash(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.DAT"
            source.write_bytes(b"")
            extraction = Path(directory) / "extracted"
            original_read_bytes = Path.read_bytes
            original_sha256 = app_worker.hashlib.sha256
            with patch.object(Path, "read_bytes", autospec=True,
                              side_effect=lambda path: original_read_bytes(path)) as reads:
                with patch.object(app_worker.hashlib, "sha256", wraps=original_sha256) as hashes:
                    data, source_hash, size, mtime = app_worker._read_authoritative_source(source)
                    app_worker._ensure_extracted_textures(source, extraction, [], source_hash, size, mtime)
                    source.read_bytes()  # Build's independent source parse/reconstruction read.
            source_reads = sum(
                1 for call in reads.call_args_list
                if call.args[0].resolve() == source.resolve()
            )
            self.assertEqual(data, b"")
            self.assertEqual(source_reads, 3)
            self.assertEqual(hashes.call_count, 1)


if __name__ == "__main__":
    unittest.main()
