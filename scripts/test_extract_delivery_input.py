#!/usr/bin/env python3
"""AWS に接続しない抽出ツールの合成テスト。"""

from __future__ import annotations

import gzip
import importlib.util
import io
import json
import subprocess
import sys
import unittest
from datetime import datetime, timezone
from pathlib import Path

MODULE_PATH = Path(__file__).with_name("extract_delivery_input.py")
SPEC = importlib.util.spec_from_file_location("extract_delivery_input", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
extractor = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = extractor
SPEC.loader.exec_module(extractor)

CORRELATION_ID = "123e4567-e89b-42d3-a456-426614174000"
REQUEST_ID = "123e4567-e89b-42d3-a456-426614174001"


def make_line(
    *,
    timestamp: int = 1798681765764,
    level: str = "Information",
    eventcode: object = "SampleNormal",
    correlationid: object = CORRELATION_ID,
    requestid: object = REQUEST_ID,
    include_eventcode: bool = True,
) -> bytes:
    inner = {
        "timestamp": "2026-12-31T01:49:25.764Z",
        "level": level,
        "eventCode": eventcode,
        "correlationId": correlationid,
        "requestId": requestid,
        "message": "secret-text-must-not-be-projected",
    }
    if not include_eventcode:
        del inner["eventCode"]
    outer = {
        "accountId": "123456789012",
        "logGroup": "/lambda-log-base/dev/sample",
        "logStream": "test-stream",
        "id": "123",
        "timestamp": timestamp,
        "message": json.dumps(inner, separators=(",", ":")),
    }
    return (json.dumps(outer, separators=(",", ":")) + "\n").encode("utf-8")


class ExtractDeliveryInputTests(unittest.TestCase):
    def test_projects_only_five_safe_fields(self) -> None:
        row = extractor.project_line(make_line())
        self.assertIsNotNone(row)
        assert row is not None
        self.assertEqual(
            row,
            {
                "timestamp": 1798681765764,
                "level": "Information",
                "eventcode": "SampleNormal",
                "correlationid": CORRELATION_ID,
                "requestid": REQUEST_ID,
            },
        )
        self.assertNotIn("secret-text-must-not-be-projected", json.dumps(row))

    def test_known_level_keeps_unknown_eventcode_as_empty(self) -> None:
        unknown = extractor.project_line(make_line(eventcode="ArbitrarySecret"))
        assert unknown is not None
        self.assertEqual(unknown["eventcode"], "")
        self.assertNotIn("ArbitrarySecret", json.dumps(unknown))

        missing = extractor.project_line(make_line(include_eventcode=False))
        assert missing is not None
        self.assertEqual(missing["eventcode"], "")
        null = extractor.project_line(make_line(eventcode=None))
        assert null is not None
        self.assertEqual(null["eventcode"], "")

        self.assertIsNone(extractor.project_line(make_line(level="Verbose")))
        row = extractor.project_line(
            make_line(correlationid="not-a-uuid", requestid=CORRELATION_ID.upper())
        )
        assert row is not None
        self.assertEqual(row["correlationid"], "")
        self.assertEqual(row["requestid"], CORRELATION_ID)

    def test_prefix_and_output_key_are_exact(self) -> None:
        hour = datetime(2026, 12, 31, 1, tzinfo=timezone.utc)
        self.assertEqual(
            extractor.make_prefix(
                "123456789012", "ap-northeast-1", "/lambda-log-base/dev/sample", hour
            ),
            "AWSLogs/123456789012/ap-northeast-1/_lambda-log-base_dev_sample/2026/12/31/01/",
        )
        self.assertEqual(
            extractor.output_key(hour), "delivery-input/2026-12-31T01.json.gz"
        )

    def test_projection_is_deterministic_and_deduplicated(self) -> None:
        first = make_line()
        second = make_line(eventcode="SampleError", level="Error")
        objects = [extractor.SourceObject("a", 1), extractor.SourceObject("b", 1)]

        def read_lines(key: str):
            return iter([first, second, first] if key == "a" else [second])

        payload, stats = extractor.extract_projection(
            objects, read_lines, max_rows=10, max_decompressed_bytes=100000
        )
        payload_again, _ = extractor.extract_projection(
            list(reversed(objects)),
            lambda key: iter([second, first] if key == "b" else [first, second]),
            max_rows=10,
            max_decompressed_bytes=100000,
        )
        self.assertEqual(payload, payload_again)
        self.assertEqual(stats.projected_rows, 2)
        lines = gzip.decompress(payload).splitlines()
        self.assertEqual(len(lines), 2)
        for line in lines:
            record = json.loads(line)
            self.assertEqual(
                set(record), {"timestamp", "level", "eventcode", "correlationid", "requestid"}
            )
            self.assertNotIn(b"secret-text", line)

    def test_limits_stop_extraction(self) -> None:
        objects = [extractor.SourceObject("a", 1)]
        with self.assertRaises(extractor.ExtractionError):
            extractor.extract_projection(
                objects,
                lambda key: iter([make_line(), make_line(eventcode="SampleError")]),
                max_rows=1,
                max_decompressed_bytes=100000,
            )
        with self.assertRaises(extractor.ExtractionError):
            extractor.extract_projection(
                objects,
                lambda key: iter([make_line()]),
                max_rows=10,
                max_decompressed_bytes=1,
            )

    def test_empty_projection_is_not_created(self) -> None:
        objects = [extractor.SourceObject("a", 1)]
        with self.assertRaises(extractor.ExtractionError):
            extractor.extract_projection(
                objects,
                lambda key: iter([make_line(level="Verbose")]),
                max_rows=10,
                max_decompressed_bytes=100000,
            )

    def test_zstd_cli_synthetic_round_trip(self) -> None:
        raw = make_line() + make_line(eventcode="DeliveryHeartbeat", level="Information")
        compressed = subprocess.run(
            ["zstd", "-q", "-c"], input=raw, stdout=subprocess.PIPE, check=True
        ).stdout
        decompressed = subprocess.run(
            ["zstd", "-d", "-c"],
            input=compressed,
            stdout=subprocess.PIPE,
            check=True,
        ).stdout
        rows = [
            row
            for row in (
                extractor.project_line(line)
                for line in extractor.iter_lines(io.BytesIO(decompressed))
            )
            if row is not None
        ]
        self.assertEqual(len(rows), 2)
        self.assertEqual(rows[1]["eventcode"], "DeliveryHeartbeat")


if __name__ == "__main__":
    unittest.main()
