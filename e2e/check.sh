#!/usr/bin/env bash
# 非破壊の読み取り中心チェック。apply / destroy / 削除は一切行わない。
# ZIP の欠如や AWS CLI の失敗はエラー終了とする（|| true で握り潰さない）。
# 既定では AWS へ読み取りだけを行う。Lambda への invoke は E2E_INVOKE=1 のときだけ行う。
# 使い方: E2E_INVOKE=1 SAMPLE_FUNCTION=... LOG_DELIVERY_BUCKET=... AWS_REGION=ap-northeast-1 ./e2e/check.sh
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

: "${AWS_REGION:=ap-northeast-1}"
: "${SAMPLE_FUNCTION:?SAMPLE_FUNCTION を指定してください（terraform output -raw sample_function_name）}"
: "${LOG_DELIVERY_BUCKET:?LOG_DELIVERY_BUCKET を指定してください（terraform output -raw log_delivery_bucket）}"

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT

# invoke のメタデータ（StatusCode / FunctionError）と結果本文を検証する。
# 合格条件: StatusCode=200、FunctionError 無し、結果が "OK"。
# 結果本文は生の OK、JSON 文字列 "OK"、または base64 後のいずれでも受理する。
check_invoke() {
  local meta_file="$1" payload_file="$2" kind="$3"
  python3 - "$meta_file" "$payload_file" "$kind" <<'PY'
import base64, json, sys

meta_file, payload_file, kind = sys.argv[1], sys.argv[2], sys.argv[3]
with open(meta_file, encoding="utf-8") as f:
    meta = json.load(f)
if meta.get("StatusCode") != 200:
    sys.exit(f"FAIL kind={kind}: StatusCode は 200 ではありません: {meta.get('StatusCode')!r}")
if "FunctionError" in meta:
    sys.exit(f"FAIL kind={kind}: FunctionError があります: {meta['FunctionError']!r}")
with open(payload_file, "rb") as f:
    raw = f.read().strip()
candidates = [raw.decode("utf-8", errors="replace").strip()]
try:
    candidates.append(base64.b64decode(raw, validate=True).decode("utf-8", errors="replace").strip())
except Exception:
    pass
ok = any(c in ("OK", '"OK"') for c in candidates)
if not ok:
    sys.exit(f"FAIL kind={kind}: 結果が OK ではありません: {candidates[0]!r}")
print(f"OK kind={kind}: StatusCode=200, FunctionError 無し, 結果=OK")
PY
}

echo "== ZIP の存在確認（ローカル） =="
for zip in "$REPO_ROOT/artifacts/sample.zip" "$REPO_ROOT/artifacts/analyzer.zip"; do
  if [ ! -f "$zip" ]; then
    echo "エラー: $zip が未生成です。先に scripts/build.sh を実行してください。" >&2
    exit 1
  fi
  echo "OK: $zip"
done

echo "== ロググループの読み取り確認（失敗したらエラー終了） =="
aws logs describe-log-groups --region "$AWS_REGION" \
  --log-group-name-prefix "/lambda-log-base/" --query 'logGroups[].logGroupName' --output text

echo "== S3 配信オブジェクトの読み取り確認（AWSLogs/ 配下） =="
# list-objects-v2 はキー順で返るため「先頭 5 件」＝「最新 5 件」ではない。
# 全件列挙は料金とメモリがかかるので先頭ページ（--max-keys 1000）のみ取得し、
# その中から LastModified 降順の上位 5 件を表示する（先頭ページ内の新しい順）。
# パイプと heredoc はどちらも標準入力を使うため併用できない。
# 一度ファイルに書き出してから、引数で渡したファイルを開く。
aws s3api list-objects-v2 --no-paginate --max-keys 1000 \
  --bucket "$LOG_DELIVERY_BUCKET" --prefix "AWSLogs/" \
  --region "$AWS_REGION" --output json >"$TMP_DIR/s3.json"
python3 - "$TMP_DIR/s3.json" <<'PY'
import json, sys

with open(sys.argv[1], encoding="utf-8") as f:
    data = json.load(f)
contents = data.get("Contents") or []
if not contents:
    print("(AWSLogs/ 配下のオブジェクトはまだありません)")
else:
    contents.sort(key=lambda c: c.get("LastModified", ""), reverse=True)
    for c in contents[:5]:
        print(c.get("LastModified"), c.get("Size"), "bytes", c.get("Key"))
    print("（表示は先頭ページ内の新しい順の上位 5 件）")
PY

if [ "${E2E_INVOKE:-0}" = "1" ]; then
  echo "== サンプルへ normal イベントを 1 件 invoke（副作用なし） =="
  ID="$(uuidgen | tr '[:upper:]' '[:lower:]')"
  echo "invoke した id: $ID（ログの correlationId と照合してください）"
  aws lambda invoke --function-name "$SAMPLE_FUNCTION" --region "$AWS_REGION" \
    --cli-binary-format raw-in-base64-out \
    --payload "{\"kind\":\"normal\",\"id\":\"$ID\"}" \
    "$TMP_DIR/response.json" >"$TMP_DIR/meta.json"
  check_invoke "$TMP_DIR/meta.json" "$TMP_DIR/response.json" "normal"
else
  echo "E2E_INVOKE が未設定のため invoke は行いません（読み取りのみ）。副作用なし確認は e2e/acceptance.md を参照してください。"
fi

echo "完了（破壊的操作は行っていません）。"