# 非破壊受け入れ手順（Lambda ログ基盤 v2）

旧 `run-e2e-tests.sh`（自動 apply / destroy）と `e2e/main.tf` は廃止しました。旧構成の `terraform destroy` で証跡やバケットを消す試験は行いません。本書は、既に承認・適用済みの v2 環境に対して、読み取り中心の照合を行う手順です。

**本手順の全項目が実施済みではありません。未実施項目を合格扱いにしないでください。2026-12-31 の dev/sample 実測は [test-report.md](test-report.md) に記録しています。**

## 前提

- `scripts/build.sh` で `artifacts/sample.zip` と `artifacts/analyzer.zip` を生成済み。
- 承認を得て `terraform apply` 済み。`terraform output` で以下を取得できること: `sample_function_name`、`log_delivery_bucket`、`analyzer_queue_url`、`sns_topic_arn`、`glue_database`、`athena_workgroup`。
- メール受信まで検証する場合は SNS の購読を確認メールで承認済みであること。購読がなければ SNS 発行と受信を分けて記録する。
- 実行者には読み取りに加え、対象サンプルの実行、検索用 S3 への書き込み、Athena のクエリ実行と結果取得の権限が必要。テスト用のエラーで通知が発生し得るため、検証用の環境と宛先で実施する。破壊的操作（destroy、バケット削除、メッセージの削除）はこの手順に含めない。

## 手順

> 初回作成の直後の配信で S3 ファイルは届いたが、SQS の対応する通知を確認できなかったため、初回や設定変更後は、5 分定期の新鮮な `DeliveryHeartbeat` が S3 経由でメトリクスに届くことを確認してから本試験・業務切替を行う。既存の S3 オブジェクトが自動で再通知される前提にしない。

### 1. 一意 ID を決める

```bash
export ACCEPT_ID="$(uuidgen | tr '[:upper:]' '[:lower:]')"
export AWS_REGION=ap-northeast-1
# Terraform の environment、service に合わせる
export ENVIRONMENT=dev SERVICE=sample
SAMPLE_FUNCTION="$(terraform -chdir=terraform output -raw sample_function_name)"
export SAMPLE_FUNCTION
# invoke 前に、対象の UTC 1 時間を設定する
export ACCEPT_HOUR="$(date -u +%Y-%m-%dT%H)"
```

### 2. サンプルへ試験イベントを送る

サンプルは副作用なし専用です。任意文字列で例外を発生させません。`error` / `critical` はログのみで正常終了します。入力の `id`（共通試験用 UUID）は、サンプルの構造化ログの `correlationId` として出力され、後段の照合キーになります。

合格条件は各 invoke について **3 点すべて** です: ① メタデータの `StatusCode` が 200、② `FunctionError` が無い、③ 結果本文が `"OK"`。いずれかを満たさなければ合格にしません。CLI 失敗もエラー終了とし、握り潰しません。応答ファイルは固定の `/tmp/` パスを使わず一時ディレクトリに置きます。

```bash
set -euo pipefail
ACCEPT_TMP="$(mktemp -d)"; trap 'rm -rf "$ACCEPT_TMP"' EXIT
for kind in normal error critical; do
  aws lambda invoke --function-name "$SAMPLE_FUNCTION" --region "$AWS_REGION" \
    --cli-binary-format raw-in-base64-out \
    --payload "{\"kind\":\"$kind\",\"id\":\"$ACCEPT_ID\"}" \
    "$ACCEPT_TMP/response-$kind.json" >"$ACCEPT_TMP/meta-$kind.json"
  # StatusCode=200・FunctionError 無し・結果 "OK" を検証する（結果は生の OK・JSON 文字列・base64 のいずれでも可）
  python3 - "$ACCEPT_TMP/meta-$kind.json" "$ACCEPT_TMP/response-$kind.json" "$kind" <<'PY'
import base64, json, sys
meta_file, payload_file, kind = sys.argv[1], sys.argv[2], sys.argv[3]
meta = json.load(open(meta_file, encoding="utf-8"))
assert meta.get("StatusCode") == 200, f"{kind}: StatusCode は 200 ではありません: {meta.get('StatusCode')!r}"
assert "FunctionError" not in meta, f"{kind}: FunctionError があります: {meta.get('FunctionError')!r}"
raw = open(payload_file, "rb").read().strip()
cands = [raw.decode("utf-8", errors="replace").strip()]
try:
    cands.append(base64.b64decode(raw, validate=True).decode("utf-8", errors="replace").strip())
except Exception:
    pass
assert any(c in ("OK", '"OK"') for c in cands), f"{kind}: 結果が OK ではありません: {cands[0]!r}"
print(f"OK kind={kind}: StatusCode=200, FunctionError 無し, 結果=OK")
PY
done
```

`check.sh` も同じ 3 点を検証します（`E2E_INVOKE=1` のとき）。

### 3. 対象時間の抽出

数分待ってから（配信と解析の遅延を許容）、`scripts/extract_delivery_input.py` で `$ACCEPT_HOUR` の UTC 1 時間だけを対象にする。ツールは terraform output の 2 バケットとロググループ、実アカウントとリージョンから正確な prefix に限定し、`.log.zst` を 1 件ずつ上限付きで読みます。生ログやメッセージは表示・保存せず、入力 S3 にも書きません。

```bash
# 既定は dry-run
python3 scripts/extract_delivery_input.py --hour "$ACCEPT_HOUR" --region "$AWS_REGION"

# Athena で照合するため、内容を確認してから明示的にアップロード
python3 scripts/extract_delivery_input.py --hour "$ACCEPT_HOUR" --region "$AWS_REGION" --upload
```

結果は `delivery-input/YYYY-MM-DDTHH.json.gz` にまとめられ、既存キーは `--if-none-match` で上書きされません。部分的な失敗時や射影行 0 件時はアップロードしません。`--max-objects`、`--max-source-bytes`、`--max-decompressed-bytes`、`--max-rows` で上限を設定できます。対象時間が確定してから `--upload` を指定してください。アップロード用の一時ファイルは OS の tempdir に置き、作業ツリー内の `.json.gz` は作りません。

### 4. Athena 照合

`terraform/modules/lambda-log-base/athena/` の SQL を、ワークグループ `athena_workgroup` で実行する。Glue の location は生の `AWSLogs/` ではなく、抽出済みの `delivery-input/` です。先頭 `_` の生ファイルは Athena が隠しファイルとして読まないため、直接照合の根拠にしません。

- `verify-delivery.sql`: 試験イベントのレベルが集計に現れ、`correlationid` が `$ACCEPT_ID` と一致すること。
- `verify-heartbeat.sql`: `DeliveryHeartbeat` が過去 10 分以内で、未来時刻でないこと。過去の再送と未来時刻は鮮度条件で除外されること。
- `verify-errors.sql`: `error` / `critical` の構造化 level だけが現れ、`correlationid` が `$ACCEPT_ID` と一致すること。本文の単語だけでは現れないこと。

配信とエラーの2本は `WHERE` に `AND correlationid = '<試験UUID>'` を加え、実際の `$ACCEPT_ID` に置き換える。定期実行のハートビートには別の ID が付くので、試験 UUID で絞らず、直近10分の確認ログがある時間帯も抽出して実行する。`timestamp` は投影したミリ秒の標準時刻である。

### 5. 指標とアラームの照合

```bash
aws cloudwatch get-metric-statistics --namespace LambdaLogBase \
  --metric-name ApplicationError --region "$AWS_REGION" \
  --start-time "$(python3 -c 'from datetime import datetime, timezone, timedelta; print((datetime.now(timezone.utc)-timedelta(minutes=15)).strftime("%Y-%m-%dT%H:%M:%SZ"))')" \
  --end-time "$(date -u +%Y-%m-%dT%H:%M:%SZ)" --period 60 --statistics Maximum \
  --dimensions Name=Environment,Value="$ENVIRONMENT" Name=Service,Value="$SERVICE"
```

- `error` / `critical` 投入後、`ApplicationError` が 1 以上になること。成功時の不要な 0 は送られないこと。
- 5 分待ってから `DeliveryHeartbeat` が 1 以上になること。欠測 3 期間 × 5 分でアラームになること。
- アラームの状態遷移が SNS へ届き、受信者で実際に確認できること。ログ本文や秘密情報が SNS に含まれないこと。

### 6. 復旧の確認

- `DeliveryHeartbeat` アラーム発生時: Subscription Filter・配信用ロール・S3 通知・キューポリシーの存在を確認する（`destroy` しない）。
- DLQ にメッセージがある場合: 自動で元キューに戻さない。原因を特定してから再投入するかを判断する。
- 取り込み停止・解析失敗・権限拒否の試験は、隔離環境（別環境名・別バケット）で行い、本番証跡に触れない。

### 7. 記録

試験 ID やリソース名などの照合情報は内部記録だけに残す。公開する [test-report.md](test-report.md) には匿名化した結果を記録し、実施していない項目は「未検証」と書く。合成データのローカルテストと AWS 実測は明確に区別する。

## 判定基準

- 一意 ID の流れ（生成 → S3 本文 → Athena → 指標 → ALARM → SNS 受信 → 復旧）がすべて追えること。
- 指標データ点が 0 件のままの合格はしない。
- 任意の S3 キーの存在だけを根拠にしない。
