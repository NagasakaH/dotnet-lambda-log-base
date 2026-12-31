# 運用・コスト・復旧・移行（Lambda ログ基盤 v2）

[全体構成図](architecture.md)と[設計](lambda-s3-v2-design.md)に対応した手順です。コマンドはリポジトリ直下から実行します。旧構成から移行する場合は、先に第8節を確認してください。

## 1. 構築手順

検証には .NET 10 SDK、Terraform 1.12.2、AWS Provider 6.40.0 を使いました。AWS 操作には設定済みの AWS CLI v2、抽出には Python 3.10 以上と zstd CLI が必要です。

```bash
# 1. ZIP を生成する
./scripts/build.sh
# 生成物: artifacts/sample.zip, artifacts/analyzer.zip（リポジトリ直下）

# 2. 変数を用意する
test -f terraform/terraform.tfvars || cp terraform/terraform.tfvars.example terraform/terraform.tfvars
# environment / service / alarm_email 等を編集する。秘密情報は書かない。

# 3. ローカル検証のみ（AWS へは接続しない）
terraform -chdir=terraform fmt -check -recursive
terraform -chdir=terraform init -backend=false
terraform -chdir=terraform validate
```

`validate` は ZIP が未生成でも通過します（`filename` にパスをそのまま指定し、存在判定はハッシュと `precondition` のみで行うため）。`apply` には実 ZIP が必須です。ZIP が無いと `precondition` で明確なエラーになります。

### AWS への反映

AWS の接続先、リージョン、バックエンドを確認してください。既存の v2 環境を更新する場合は同じ state を使い、初回は旧版と別の state を用意します。計画と state には環境固有の値が含まれます。権限を限定し、公開リポジトリに含めないでください。

```bash
aws sts get-caller-identity
terraform -chdir=terraform init
terraform -chdir=terraform plan -out=deploy.tfplan
```

想定外の削除や置換がなく、通知先と費用が適切な場合に保存した計画を適用します。以下は AWS 上の変更と課金を伴います。

```bash
terraform -chdir=terraform apply deploy.tfplan
```

初回は新しいハートビートが S3 と指標の両方に届くことを確認してから、[受け入れ手順](../e2e/acceptance.md)に進みます。古いオブジェクトの通知が自動で再送されるとは限りません。

## 2. 接続仕様

| 項目 | 値 |
|---|---|
| サンプル ZIP | `artifacts/sample.zip`（リポジトリ直下） |
| 解析 ZIP | `artifacts/analyzer.zip`（リポジトリ直下） |
| サンプル handler | `SampleLambda::SampleLambda.Function::FunctionHandler` |
| 解析 handler | `LogAnalyzer::LogAnalyzer.Function::FunctionHandler` |
| ランタイム | `dotnet10` |
| サンプル logging_config | DELIVERY グループ、JSON、Application INFO / System WARN |
| 解析 logging_config | 運用用 STANDARD グループ（短期保持）、JSON、Application INFO / System WARN |
| 解析環境変数 | `LOG_BUCKET`、`LOG_ENVIRONMENT`、`LOG_SERVICE` |
| 入力 kind | `normal`、`error`、`critical`、`heartbeat` |
| heartbeat | EventBridge `rate(5 minutes)` で `{"kind":"heartbeat","id":"..."}` をサンプルのみへ |
| 確認用 eventCode | `DeliveryHeartbeat`（標準 `timestamp` の鮮度 10 分以内が条件） |
| 指標 namespace | `LambdaLogBase` |
| 指標 dimensions | `Environment`、`Service`（大文字小文字厳守） |
| 指標 | `ApplicationError`（Maximum ≥ 1、欠測は正常）、`DeliveryHeartbeat`（欠測を異常、3 期間 × 5 分） |

`error` / `critical` はログのみで正常終了し、任意文字列で例外を発生させません。サンプルは副作用なし専用です。任意の業務ハンドラーをスケジュール起動しません。

初回作成時は、サンプル関数が Subscription Filter と S3 通知（キューポリシー込み）の後に作成されるよう `depends_on` で順序を固定しています。配信接続の前にログを出さないためです。

### 2.1 既存の業務 Lambda をこの基盤で使う

既存関数は作成・変更しません。利用側で次を行うだけです。

1. DELIVERY ロググループ名と ARN を取得する。

   ```bash
   terraform -chdir=terraform output -raw delivery_log_group_name
   terraform -chdir=terraform output -raw delivery_log_group_arn
   ```

2. 関数の `logging_config` を DELIVERY グループに向け、JSON 形式・Application INFO / System WARN にする。業務関数は標準 Logger のみを使い、独自送信は行わない。

   ```hcl
   logging_config {
     log_format            = "JSON"
     log_group             = "<delivery_log_group_name>"
     application_log_level = "INFO"
     system_log_level      = "WARN"
   }
   ```

3. 実行ロールへ最小権限だけを追加する。対象ロググループのストリームへの `CreateLogStream` / `PutLogEvents` のみで、S3・メトリクス送信は与えない。

   ```json
   {
     "Effect": "Allow",
     "Action": ["logs:CreateLogStream", "logs:PutLogEvents"],
     "Resource": ["<delivery_log_group_arn>:*"]
   }
   ```

4. 監視だけ追加したい場合は、`monitored_function_names` に関数名を登録する。関数自体は作らず、Errors / Throttles の 2 アラームだけが追加される。

   ```hcl
   monitored_function_names = ["orders-api", "billing-worker"]
   ```

   追加費用は関数 1 件あたり標準 Alarm 2 件（参考 USD 0.10 / 指標・月 × 2 = USD 0.20 / 月）。ログ配信・S3・解析の費用は既存の環境＋サービス単位に集約されるため、関数ごとに新しいバケットやキューは増えません。

## 3. データの流れと安全な構成

```
サンプル / 業務関数（標準 Logger のみ）
  → DELIVERY ロググループ（事前作成、空パターン Subscription Filter）
  → 配信用ロール（logs.amazonaws.com、StringLike で arn:partition:logs:region:account:*）
  → S3（環境＋サービス専用バケット、AWSLogs/ プレフィックス）
  → 標準 SQS（送信元アカウントとバケット ARN を制限するキューポリシー）
  → 解析 Lambda（部分バッチ失敗、DLQ、LambdaLogBase 指標のみ発行）
```

- 配信用ロールは対象バケットへの `s3:PutObject` のみ。業務ロールは対象ログストリームへの `logs:CreateLogStream` / `logs:PutLogEvents` のみが基本です。
- 解析関数は特定バケットの `s3:GetObject`、入力キューの受信・削除、namespace `LambdaLogBase` への `cloudwatch:PutMetricData`、運用用ロググループへの書き込みに限定します。
- 解析関数の運用ログは独立した短期保持の STANDARD グループに限定し、入力 S3 には戻しません。
- Athena 結果は入力バケットとは別のバケットに隔離し、短期削除します。
- Analytics に新しい STANDARD の業務ログを作りません。Metric Filter も作りません。
- SQS 可視性は解析 timeout の 6 倍＋バッチウィンドウ以上（既定 60 秒 × 6 ＋ 10 秒 = 370 秒）。DLQ は入力キュー（既定 4 日）より長く保持（既定 14 日）します。
- S3 は公開禁止・暗号化（AES256）、標準保持 365 日（変数化）。Glacier への一律移行は行いません。

## 4. コスト目安（東京の初段・参考単価）

設計書の参考単価に基づく概算です。請求確定値ではありません。

| 項目 | 参考単価 | 備考 |
|---|---|---|
| CloudWatch Logs 配信（DELIVERY） | USD 0.38 / GB | 取り込み |
| S3 Standard | USD 0.025 / GB・月 | 保持 365 日 |
| Athena | USD 5 / TB | 走査量。ワークグループの上限で制御 |
| 標準 Alarm | USD 0.10 / 指標・月 | AWS/Lambda、AWS/SQS 等 |
| カスタム指標 | USD 0.30 / 系列・月 | LambdaLogBase の Environment × Service 系列 |
| Lambda / SQS / SNS / 運用ログ | 別途計上 | リクエスト数・メッセージ数・通知数に依存 |

成功ログは簡潔にし、Error / Critical / Fatal の発生有無と配信確認だけを指標化することでコストを抑えます。低負荷時と集中時の p50 / p95 / p99・欠落・重複は、受け入れ後に実測して記録します（未検証）。

[プライベートサブネット向けの料金例](private-subnet.md)も参照してください。閉域 VPC を採用する際の追加 endpoint / NAT 固定費、および異常専用経路の比較は [VPCエンドポイントと異常経路](lambda-log-network-options.md) と [draw.io構成図](lambda-log-network-options.drawio) を参照。現行のサンプル・解析 Lambda は VPC 未接続。

## 5. アラームと通知

| 事象 | 指標 | 判定 |
|---|---|---|
| 関数失敗・スロットリング | AWS/Lambda Errors / Throttles | Sum、60 秒、1 以上 |
| 処理済み Error / Critical / Fatal | LambdaLogBase/ApplicationError | Maximum、60 秒、1 以上、欠測は正常 |
| 解析停止・遅れ | 解析 Lambda Errors、キューの最古メッセージ経過時間、DLQ 可視件数 | 個別に監視 |
| 無通信・配信停止 | LambdaLogBase/DeliveryHeartbeat | 欠測を異常、連続 3 期間 × 5 分 |

SNS は既存トピック（`existing_sns_topic_arn`）または新規作成（`create_sns_topic`）を使います。メール購読を設定した場合は、AWS が送る確認メールを受信して承認しなければ通知は届きません。SNS には秘密・ログ本文を渡しません。

## 6. Athena と実データ照合

初回作成の直後の配信で S3 ファイルは届いたが、SQS の対応する通知を確認できなかったため、初回や設定変更後は、5 分定期の新鮮な `DeliveryHeartbeat` が S3 経由でメトリクスに届くことを確認してから本試験・業務切替を行う。既存の S3 オブジェクトが自動で再通知される前提にしない。

実物は `AWSLogs/<アカウント>/<リージョン>/_<ロググループ>/<yyyy>/<mm>/<dd>/<hh>/` の `.log.zst` で、Zstandard 圧縮された 1 行 1 JSON です。外側の `timestamp` はミリ秒、`message` の内側 JSON に `level`、`eventCode`、`correlationId` などがあります。先頭 `_` のファイルは [Athena が隠しファイルとして読まない](https://docs.aws.amazon.com/athena/latest/ug/troubleshooting-athena.html) ため、生の `AWSLogs/` を Glue の location にしません。

Glue テーブル `delivery_logs` は、既存の 7 日削除の Athena 結果バケット内の `s3://<athena_results_bucket>/delivery-input/` を読みます。列は小文字の `timestamp`（bigint）、`level`、`eventcode`、`correlationid`、`requestid` のみで、ログ本文や任意のログデータは複製しません。

抽出は常時実行せず、オペレータが対象の UTC 1 時間だけを指定します。既定は dry-run で、アップロードは `--upload` の明示指定時だけです。

```bash
# terraform output から 2 バケットと DELIVERY ロググループを取得し、 dry-run
python3 scripts/extract_delivery_input.py --hour 2026-12-31T01 --region ap-northeast-1

# 内容を確認してから、必要な場合だけアップロード
python3 scripts/extract_delivery_input.py --hour 2026-12-31T01 --region ap-northeast-1 --upload
```

ツールは実アカウントとリージョン、ロググループから正確な prefix に限定し、`.log.zst` を 1 件ずつ上限付きで読みます。 `--max-objects`、`--max-source-bytes`、`--max-decompressed-bytes`、`--max-rows` で上限を調整できます。known level の行は eventCode が未知・欠落でも残し、eventcode は許可識別子以外を空文字にします。入力の自由な eventCode はコピーしません。射影行が 0 件なら空の gzip は作らず、アップロードも行いません。結果は `delivery-input/YYYY-MM-DDTHH.json.gz` の 1 オブジェクトにまとめ、既存キーは `--if-none-match` で上書きせず、部分的な失敗時はアップロードしません。アップロード用の一時ファイルは OS の安全な tempdir に置き、作業ツリー内の `.json.gz` は作りません。入力 S3 には書き込みません。生ログ・message・認証情報は表示・保存しません。

`--if-none-match` のため、対象時間が確定してから `--upload` を指定してください。配信中にアップロードすると、その後に届いたログを同じキーに追加できません。ハートビートの直近10分を照合する際は、直前の時間帯の配信完了と対象時刻を確認し、抽出後すぐに検索してください。

SQL は `terraform/modules/lambda-log-base/athena/` にあります。

- `verify-delivery.sql` — 投影後のレベル別・相関 ID 別の集計
- `verify-heartbeat.sql` — 新鮮な `DeliveryHeartbeat` の照合（10 分以内）
- `verify-errors.sql` — 構造化 level の Error / Critical / Fatal 照合

実行時は `REPLACE_WITH_GLUE_DATABASE` を `terraform -chdir=terraform output -raw glue_database` の値に置き換え、ワークグループは `terraform -chdir=terraform output -raw athena_workgroup` を使います。各 SQL のコメントにある `correlationid = '<試験UUID>'` を実際の試験 UUID に置き換えて照合できます。任意の S3 キーや指標データ点 0 件は合格にしません。2026-12-31 に dev/sample で抽出とアップロードを行い、Athena の3本の SQL で期待した結果を確認しました。

## 7. 復旧手順

| 障害 | 対応 |
|---|---|
| 配信停止の疑い | `DeliveryHeartbeat` アラームを確認し、Subscription Filter・配信用ロール・S3 通知・キューポリシーの存在を確認する。直ちに `destroy` しない |
| 解析の繰り返し失敗 | DLQ の可視件数と解析 Lambda の Errors を確認する。DLQ は自動で元キューに戻さない。原因を特定してから、手動で再投入するかを判断する |
| キュー滞留 | キューの最古メッセージ経過時間アラームを確認し、解析関数の Errors・スロットリング・権限拒否ログ（運用用グループ）を見る |
| SNS 未達 | 購読の確認メール承認、トピック ARN、アラームの状態遷移を確認する |
| 間違った apply | 旧 state を再利用しない。別 state・別名の v2 リソースを止め、旧リソースは残したまま切り戻す（§8） |

復旧操作も `destroy` を既定にしません。削除が必要な場合は、証跡（S3 のログ）があることを確認し、対象を限定してから行います。

## 8. 移行手順（旧構成から）

旧構成（STANDARD エラーグループ、Metric Filter、独自 ILoggerProvider 前提、自動 apply / destroy の E2E）は廃止です。手順:

1. 旧 state には触れず、v2 は別 state・別名（環境＋サービス単位の新バケット・新キュー・新ロググループ）で並行導入する。旧 state にそのまま apply すると削除が起き得るため絶対に混ぜない。
2. 新規 ZIP を生成し、v2 だけを検証する（`fmt` / `init -backend=false` / `validate`）。
3. 承認を得てから v2 を apply し、非破壊の受け入れ手順（`e2e/acceptance.md`）で一意 ID の流れを照合する。
4. 実データ照合（§6）が通るまで本番業務関数の切替をしない。旧配信は残したまま並行運用する。
5. 切替後は旧リソースの削除を急がない。証跡保持期間を過ぎてから、対象を限定した削除を別作業として扱う。

## 9. 検証後の片付けと未検証事項

バケットは `force_destroy = false` のため、データがあると自動削除できません。保存義務と検証対象を確認し、削除計画は別途確認します。Glue テーブルとデータベースの削除権限は別です。途中で拒否された場合は同じ state と AWS 上の実体を照合します。

2つのロググループは `skip_destroy = true` のため、Terraform 管理から外れても AWS に残ります。保持期限によりログが消えてもグループ名は残ります。同じ名前で再構築するときは既存のグループのクラスと所有者を確認し、再利用する場合は対象を明示してインポートしてください。

### 未検証事項

以下は、2026-12-31 の dev/sample 実測で未確認の項目です。実測済みの内容は [e2e/test-report.md](../e2e/test-report.md) を参照してください。

- メール購読 0 件・外部実受信
- 意図的な DLQ 等の隔離障害注入試験
- 負荷・コスト実測、p95 5 分以内の目標値の確認

旧 `e2e/test-report.md` の PASS 記録は旧構成の履歴であり、v2 の合格証ではありません。
