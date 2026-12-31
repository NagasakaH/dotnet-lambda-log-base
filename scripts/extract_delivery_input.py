#!/usr/bin/env python3
"""指定した UTC 1 時間の DELIVERY ログを、最小項目だけに射影する。

既定は dry-run で、S3 へのアップロードは --upload を明示した場合だけ行う。
実行には aws CLI、terraform、python3、zstd CLI が必要。生ログやmessageは
表示・保存せず、timestamp / level / eventcode / correlationid / requestid だけを
delivery-input/ の .json.gz にまとめる。AWS 接続テストでは使用しない。
"""

from __future__ import annotations

import argparse
import gzip
import io
import json
import os
import re
import subprocess
import sys
import tempfile
import uuid
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable, Iterable, Sequence

PROJECT_ROOT = Path(__file__).resolve().parent.parent
MAX_LINE_BYTES = 1024 * 1024
MAX_OUTPUT_BYTES = 64 * 1024 * 1024
MIN_TIMESTAMP_MS = 946684800000  # 2000-01-01 UTC
MAX_TIMESTAMP_MS = 253402300799999  # 9999-12-31 UTC

# 標準 Logger の既知レベルだけを通す。eventCode も業務の自由文字列を
# Athena に持ち込まないため、確認用の識別子だけを許可する。
KNOWN_LEVELS = {
    level.lower(): level
    for level in ("Trace", "Debug", "Information", "Warning", "Error", "Critical", "Fatal")
}
ALLOWED_EVENT_CODES = frozenset(
    {"SampleNormal", "SampleError", "SampleCritical", "DeliveryHeartbeat"}
)
UUID_PATTERN = re.compile(
    r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-"
    r"[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"
)


class ExtractionError(RuntimeError):
    """実行を止めるべき条件。生のログ本文をエラー出力に含めない。"""


@dataclass(frozen=True)
class SourceObject:
    key: str
    size: int


@dataclass
class ExtractionStats:
    source_objects: int = 0
    source_bytes: int = 0
    input_lines: int = 0
    skipped_lines: int = 0
    projected_rows: int = 0
    output_bytes: int = 0


def positive_int(value: str) -> int:
    try:
        number = int(value)
    except ValueError as exc:
        raise argparse.ArgumentTypeError("正の整数を指定してください") from exc
    if number <= 0:
        raise argparse.ArgumentTypeError("正の整数を指定してください")
    return number


def parse_hour(value: str) -> datetime:
    try:
        parsed = datetime.strptime(value, "%Y-%m-%dT%H")
    except ValueError as exc:
        raise ExtractionError("--hour は YYYY-MM-DDTHH の UTC 形式で指定してください") from exc
    return parsed.replace(tzinfo=timezone.utc)


def make_prefix(account: str, region: str, log_group: str, hour: datetime) -> str:
    if not re.fullmatch(r"[0-9]{12}", account):
        raise ExtractionError("AWS アカウント ID が 12 桁の数字ではありません")
    if not re.fullmatch(r"[a-z0-9-]+", region):
        raise ExtractionError("リージョンの形式が不正です")
    parts = log_group.strip("/").split("/")
    if (
        len(parts) != 3
        or parts[0] != "lambda-log-base"
        or any(not re.fullmatch(r"[a-z0-9-]+", part) for part in parts)
    ):
        raise ExtractionError("DELIVERY ロググループ名の形式が不正です")
    log_group_token = "_" + "_".join(parts)
    return (
        f"AWSLogs/{account}/{region}/{log_group_token}/"
        f"{hour:%Y/%m/%d/%H}/"
    )


def output_key(hour: datetime) -> str:
    # xxxx は UTC の 1 時間を表す。同じ時間なら同じキーになる。
    return f"delivery-input/{hour:%Y-%m-%dT%H}.json.gz"


def normalize_uuid(value: object) -> str:
    if not isinstance(value, str) or not UUID_PATTERN.fullmatch(value):
        return ""
    return str(uuid.UUID(value))


def parse_timestamp(value: object) -> int | None:
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        timestamp = value
    elif isinstance(value, str) and value.isdigit():
        timestamp = int(value)
    else:
        return None
    if not MIN_TIMESTAMP_MS <= timestamp <= MAX_TIMESTAMP_MS:
        return None
    return timestamp


def project_line(line: bytes) -> dict[str, object] | None:
    """known level の行を残し、eventCode は許可識別子以外を空文字にする。"""
    try:
        outer = json.loads(line)
    except (json.JSONDecodeError, UnicodeDecodeError, TypeError):
        return None
    if not isinstance(outer, dict):
        return None
    timestamp = parse_timestamp(outer.get("timestamp"))
    message = outer.get("message")
    if timestamp is None or not isinstance(message, str):
        return None
    try:
        inner = json.loads(message)
    except (json.JSONDecodeError, UnicodeDecodeError, TypeError):
        return None
    if not isinstance(inner, dict):
        return None

    level_value = inner.get("level")
    if not isinstance(level_value, str):
        return None
    level = KNOWN_LEVELS.get(level_value.lower())
    if level is None:
        return None

    # 業務ログでは eventCode が必須ではない。未知・欠落・非文字列は
    # 入力の自由文字列をコピーせず、空文字として射影する。
    eventcode_value = inner.get("eventCode")
    eventcode = (
        eventcode_value
        if isinstance(eventcode_value, str) and eventcode_value in ALLOWED_EVENT_CODES
        else ""
    )

    # 外側の id は数値のオブジェクト ID なので requestid には使わない。
    # 不正・欠落の ID は空文字にし、UUID 以外の値を出力しない。
    return {
        "timestamp": timestamp,
        "level": level,
        "eventcode": eventcode,
        "correlationid": normalize_uuid(inner.get("correlationId")),
        "requestid": normalize_uuid(inner.get("requestId")),
    }


def iter_lines(stream: io.BufferedReader, max_line_bytes: int = MAX_LINE_BYTES) -> Iterable[bytes]:
    """上限を超える行を読み切る前に停止し、生の行を外部へ出さない。"""
    while True:
        line = stream.readline(max_line_bytes + 1)
        if not line:
            return
        if len(line) > max_line_bytes:
            raise ExtractionError("1 行が上限を超えました")
        yield line


def extract_projection(
    objects: Sequence[SourceObject],
    read_lines: Callable[[str], Iterable[bytes]],
    *,
    max_rows: int,
    max_decompressed_bytes: int,
) -> tuple[bytes, ExtractionStats]:
    """オブジェクトを 1 件ずつ読み、完全に成功した場合だけ gzip を作る。"""
    rows: set[tuple[int, str, str, str, str]] = set()
    stats = ExtractionStats()
    total_decompressed = 0

    for source in objects:
        stats.source_objects += 1
        stats.source_bytes += source.size
        for line in read_lines(source.key):
            total_decompressed += len(line)
            if total_decompressed > max_decompressed_bytes:
                raise ExtractionError("展開後のサイズが上限を超えました")
            stats.input_lines += 1
            row = project_line(line)
            if row is None:
                stats.skipped_lines += 1
                continue
            item = (
                row["timestamp"],
                row["level"],
                row["eventcode"],
                row["correlationid"],
                row["requestid"],
            )
            if item not in rows:
                if len(rows) >= max_rows:
                    raise ExtractionError("射影後の行数が上限を超えました")
                rows.add(item)

    if not rows:
        raise ExtractionError("射影行が 0 件のため、空の gzip を作成しません")

    # 同一の射影結果は重複をまとめ、並びと gzip の時刻も固定にする。
    payload = bytearray()
    for timestamp, level, eventcode, correlationid, requestid in sorted(rows):
        record = {
            "timestamp": timestamp,
            "level": level,
            "eventcode": eventcode,
            "correlationid": correlationid,
            "requestid": requestid,
        }
        payload.extend(
            json.dumps(record, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
            + b"\n"
        )
    if len(payload) > MAX_OUTPUT_BYTES:
        raise ExtractionError("射影結果のサイズが上限を超えました")

    buffer = io.BytesIO()
    with gzip.GzipFile(
        filename="", mode="wb", fileobj=buffer, compresslevel=9, mtime=0
    ) as compressed:
        compressed.write(payload)
    result = buffer.getvalue()
    stats.projected_rows = len(rows)
    stats.output_bytes = len(result)
    return result, stats


def run_capture(command: Sequence[str], label: str, cwd: Path | None = None) -> bytes:
    env = os.environ.copy()
    env["AWS_PAGER"] = ""
    env["AWS_CLI_AUTO_PROMPT"] = "off"
    try:
        completed = subprocess.run(
            list(command),
            cwd=str(cwd) if cwd else None,
            env=env,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            check=False,
        )
    except OSError as exc:
        raise ExtractionError(f"{label} を実行できません") from exc
    if completed.returncode != 0:
        # stderr にログ本文や認証情報が混ざり得るため表示しない。
        raise ExtractionError(f"{label} が失敗しました（終了コード {completed.returncode}）")
    return completed.stdout


def load_terraform_outputs(terraform_bin: str, terraform_dir: Path) -> dict[str, str]:
    raw = run_capture([terraform_bin, "output", "-json"], "terraform output", terraform_dir)
    try:
        document = json.loads(raw)
    except (json.JSONDecodeError, UnicodeDecodeError) as exc:
        raise ExtractionError("terraform output の JSON を解釈できません") from exc
    names = ("log_delivery_bucket", "athena_results_bucket", "delivery_log_group_name")
    values: dict[str, str] = {}
    for name in names:
        item = document.get(name) if isinstance(document, dict) else None
        value = item.get("value") if isinstance(item, dict) else None
        if not isinstance(value, str) or not value:
            raise ExtractionError(f"terraform output {name} が空です")
        values[name] = value
    return values


class AwsCli:
    def __init__(self, aws_bin: str, zstd_bin: str):
        self.aws_bin = aws_bin
        self.zstd_bin = zstd_bin

    @staticmethod
    def _env() -> dict[str, str]:
        env = os.environ.copy()
        env["AWS_PAGER"] = ""
        env["AWS_CLI_AUTO_PROMPT"] = "off"
        return env

    def _json(self, arguments: Sequence[str], label: str) -> dict:
        raw = run_capture([self.aws_bin, *arguments], label)
        try:
            value = json.loads(raw)
        except (json.JSONDecodeError, UnicodeDecodeError) as exc:
            raise ExtractionError(f"{label} の JSON を解釈できません") from exc
        if not isinstance(value, dict):
            raise ExtractionError(f"{label} の応答形式が不正です")
        return value

    def account_id(self, region: str) -> str:
        raw = run_capture(
            [
                self.aws_bin,
                "sts",
                "get-caller-identity",
                "--region",
                region,
                "--query",
                "Account",
                "--output",
                "text",
            ],
            "AWS アカウント確認",
        )
        account = raw.decode("utf-8", errors="strict").strip()
        if not re.fullmatch(r"[0-9]{12}", account):
            raise ExtractionError("AWS アカウント ID が 12 桁の数字ではありません")
        return account

    def list_objects(
        self,
        bucket: str,
        prefix: str,
        region: str,
        *,
        max_objects: int,
        max_source_bytes: int,
    ) -> list[SourceObject]:
        objects: list[SourceObject] = []
        total_bytes = 0
        token: str | None = None
        seen_tokens: set[str] = set()
        while True:
            arguments = [
                "s3api",
                "list-objects-v2",
                "--bucket",
                bucket,
                "--prefix",
                prefix,
                "--max-keys",
                "1000",
                "--region",
                region,
                "--output",
                "json",
            ]
            if token is not None:
                arguments.extend(["--starting-token", token])
            page = self._json(arguments, "S3 オブジェクト一覧")
            contents = page.get("Contents") or []
            if not isinstance(contents, list):
                raise ExtractionError("S3 オブジェクト一覧の形式が不正です")
            for item in contents:
                if not isinstance(item, dict):
                    raise ExtractionError("S3 オブジェクト一覧の形式が不正です")
                key = item.get("Key")
                size = item.get("Size")
                if (
                    not isinstance(key, str)
                    or not key.startswith(prefix)
                    or isinstance(size, bool)
                    or not isinstance(size, int)
                    or size < 0
                ):
                    raise ExtractionError("S3 オブジェクトの情報が不正です")
                if not key.endswith(".log.zst"):
                    continue
                objects.append(SourceObject(key=key, size=size))
                if len(objects) > max_objects:
                    raise ExtractionError("対象オブジェクト数が上限を超えました")
                total_bytes += size
                if total_bytes > max_source_bytes:
                    raise ExtractionError("対象オブジェクトの合計サイズが上限を超えました")
            if not page.get("IsTruncated"):
                break
            next_token = page.get("NextContinuationToken")
            if (
                not isinstance(next_token, str)
                or not next_token
                or next_token in seen_tokens
            ):
                raise ExtractionError("S3 のページ送りを解釈できません")
            seen_tokens.add(next_token)
            token = next_token
        return objects

    def read_zstd_lines(self, bucket: str, key: str, region: str) -> Iterable[bytes]:
        """S3 から標準出力へ読み、zstd で逐次展開する。中間ファイルを作らない。"""
        source = f"s3://{bucket}/{key}"
        aws_command = [
            self.aws_bin,
            "s3",
            "cp",
            source,
            "-",
            "--region",
            region,
            "--only-show-errors",
        ]
        zstd_command = [self.zstd_bin, "-d", "-c"]
        try:
            aws_process = subprocess.Popen(
                aws_command,
                stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL,
                env=self._env(),
            )
        except OSError as exc:
            raise ExtractionError("S3 からの読み込みを開始できません") from exc
        try:
            zstd_process = subprocess.Popen(
                zstd_command,
                stdin=aws_process.stdout,
                stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL,
                env=self._env(),
            )
        except OSError as exc:
            aws_process.kill()
            aws_process.wait()
            raise ExtractionError("zstd を実行できません") from exc

        # 親プロセスが同じパイプを開いたままにしない。
        if aws_process.stdout is not None:
            aws_process.stdout.close()
        try:
            if zstd_process.stdout is None:
                raise ExtractionError("zstd の出力を読み取れません")
            for line in iter_lines(zstd_process.stdout):
                yield line
            zstd_status = zstd_process.wait()
            aws_status = aws_process.wait()
            if zstd_status != 0 or aws_status != 0:
                raise ExtractionError("S3 または zstd の読み込みが失敗しました")
        finally:
            for process in (zstd_process, aws_process):
                if process.poll() is None:
                    process.kill()
            for process in (zstd_process, aws_process):
                try:
                    process.wait(timeout=5)
                except (subprocess.TimeoutExpired, OSError):
                    pass
            for stream in (zstd_process.stdout, aws_process.stdout):
                if stream is not None and not stream.closed:
                    stream.close()

    def put_object(self, bucket: str, key: str, payload: bytes, region: str) -> None:
        """OS の安全な tempdir に射影結果だけを置き、既存キーは上書きしない。"""
        temporary_path: Path | None = None
        try:
            # 作業ツリー内に .json.gz の一時ファイルを作らない。
            with tempfile.NamedTemporaryFile(
                prefix=".extract-",
                suffix=".json.gz",
                delete=False,
            ) as temporary:
                temporary.write(payload)
                temporary_path = Path(temporary.name)
            run_capture(
                [
                    self.aws_bin,
                    "s3api",
                    "put-object",
                    "--bucket",
                    bucket,
                    "--key",
                    key,
                    "--body",
                    str(temporary_path),
                    "--content-type",
                    "application/gzip",
                    "--if-none-match",
                    "*",
                    "--region",
                    region,
                    "--output",
                    "json",
                ],
                "抽出結果のアップロード",
            )
        finally:
            if temporary_path is not None:
                try:
                    temporary_path.unlink()
                except FileNotFoundError:
                    pass


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--hour", required=True, help="対象の UTC 1 時間（YYYY-MM-DDTHH）")
    parser.add_argument(
        "--region",
        default=os.environ.get("AWS_REGION") or "ap-northeast-1",
        help="AWS リージョン（既定: AWS_REGION または ap-northeast-1）",
    )
    parser.add_argument(
        "--upload",
        action="store_true",
        help="明示指定時だけ Athena 結果バケットへアップロードする",
    )
    parser.add_argument("--max-objects", type=positive_int, default=100)
    parser.add_argument("--max-source-bytes", type=positive_int, default=100 * 1024 * 1024)
    parser.add_argument(
        "--max-decompressed-bytes", type=positive_int, default=256 * 1024 * 1024
    )
    parser.add_argument("--max-rows", type=positive_int, default=100000)
    parser.add_argument("--terraform-dir", type=Path, default=PROJECT_ROOT / "terraform")
    parser.add_argument("--terraform-bin", default="terraform")
    parser.add_argument("--aws-bin", default="aws")
    parser.add_argument("--zstd-bin", default="zstd")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        hour = parse_hour(args.hour)
        if not re.fullmatch(r"[a-z0-9-]+", args.region):
            raise ExtractionError("リージョンの形式が不正です")
        outputs = load_terraform_outputs(args.terraform_bin, args.terraform_dir)
        source_bucket = outputs["log_delivery_bucket"]
        destination_bucket = outputs["athena_results_bucket"]
        log_group = outputs["delivery_log_group_name"]
        if source_bucket == destination_bucket:
            raise ExtractionError("入力バケットと出力バケットを同じにすることはできません")

        aws = AwsCli(args.aws_bin, args.zstd_bin)
        account = aws.account_id(args.region)
        prefix = make_prefix(account, args.region, log_group, hour)
        objects = aws.list_objects(
            source_bucket,
            prefix,
            args.region,
            max_objects=args.max_objects,
            max_source_bytes=args.max_source_bytes,
        )
        if not objects:
            raise ExtractionError("対象時間に .log.zst オブジェクトがありません")

        payload, stats = extract_projection(
            objects,
            lambda key: aws.read_zstd_lines(source_bucket, key, args.region),
            max_rows=args.max_rows,
            max_decompressed_bytes=args.max_decompressed_bytes,
        )
        key = output_key(hour)
        if args.upload:
            aws.put_object(destination_bucket, key, payload, args.region)
            print(f"UPLOADED: s3://{destination_bucket}/{key}")
        else:
            print("DRY-RUN: アップロードしません")
        print(f"hour(UTC): {hour:%Y-%m-%dT%H}")
        print(f"prefix: {prefix}")
        print(f"objects: {stats.source_objects}, source bytes: {stats.source_bytes}")
        print(f"input lines: {stats.input_lines}, skipped: {stats.skipped_lines}")
        print(f"projected rows: {stats.projected_rows}, output bytes: {stats.output_bytes}")
        print(f"output key: {key}")
        return 0
    except ExtractionError as exc:
        print(f"エラー: {exc}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    sys.exit(main())
