# 受け入れ結果（Lambda ログ基盤 v2）

この記録は試験時のものです。検証用の主要リソースはその後削除しました。

## 実測の概要

- 実施日: 2026-12-31（時刻は JST）
- 環境: ap-northeast-1 / dev/sample
S3 保存、監視、SNS 発行、Athena 検索を確認した。業務関数の切替と通知先の登録は行っていない。

## デプロイと配信

| 項目 | 実測 |
|---|---|
| 初回 Terraform | 39 件追加、0 件変更、0 件削除 |
| 初回の配信 | 初期化直後で S3 には到達したが、当時対応する SQS 通知は確認できず |
| 形式対応 | Zstandard（`.log.zst`）、外側 1 行 JSON・内側 `message` に対応 |
| 実測後 | `.log.zst` 対応の解析 Lambda コードのみ 1 件更新。業務関数は未接続 |
| IAM 反映後 | Glue テーブルの参照先と列定義を更新。追加0件、変更1件、削除0件 |
| 最終 Terraform plan | 差分なし。管理対象39件 |

## 共通試験

- 試験ごとに新しい UUID を生成し、通常・Error・Critical の3件を同じ ID で照合。値は非掲載。
- 標準 `ILambdaLogger`（.NET 10）で確認
- 通常 / Error / Critical: すべて StatusCode 200、FunctionError なし、応答 OK
- Error 10:58:28.137、Critical 10:58:28.533
- 同一 ID の 3 件を S3 へ 10:59:55 に確認

## 指標・通知・heartbeat

| 項目 | 実測 |
|---|---|
| `ApplicationError` | Maximum=1 を 11:00 台に観測 |
| ALARM | 11:01:40.396 に OK から ALARM |
| SNS アクション | 11:01:40.437 に成功 |
| アプリの復旧 | 11:07:40 に OK へ復旧。復旧時も SNS 発行成功。今回の ALARM 継続時間は6分 |
| 観測間隔 | 約 3 分 12 秒。単発観測で p95 は未確認 |
| EventBridge heartbeat | ログ・S3・`DeliveryHeartbeat=1` を確認 |
| heartbeat の復旧 | 11:01:02 の欠測 ALARM から OK へ復旧 |

## SQS と DLQ

- SQS の再受信・正常削除を確認。キュー・DLQ とも残 0。
- 隔離障害注入試験は未実施。
- 旧版の解析で滞留したメッセージの最長待ち時間は344秒。滞留アラームは11:02:28に発報し、11:04:28に復旧した。12:05にアラーム全8件が OK であることを確認した。

## Athena の検索結果

2026年12月31日 12:05 ごろ（日本時間）に、検証用ワークグループ `lambda-log-base-dev-sample-logs` で実行した。Glue の `lambda_log_base_dev_sample_logs.delivery_logs` は、必要な時間帯だけを抽出した S3 の `delivery-input/` を参照する。

[Athena はファイル名がアンダースコアで始まるファイルを無視する](https://docs.aws.amazon.com/athena/latest/ug/troubleshooting-athena.html)。該当する配信ログから時刻、レベル、イベントコード、相関 ID、リクエスト ID の5項目だけを取り出した。定期的なコピーは行わず、調査時に対象の UTC 1時間ごとに抽出する。

- 01時台と02時台（UTC）の `.log.zst` 17ファイルから20行を抽出し、全行に指定の5項目だけがあることを確認した。検索用の gzip 2ファイルは合計961バイト。元のログ本文は検索用バケットに複製していない。
- 配信とエラーの検索は共通試験 ID で絞り込んだ。ハートビートは EventBridge の定期実行分を時刻とイベントコードで照合した。

| 実行した SQL | 確認した結果 | スキャン量 |
|---|---|---:|
| `verify-delivery.sql` | Information、Error、Critical が各1件 | 961 B |
| `verify-errors.sql` | Error と Critical が各1件、通常ログは0件 | 961 B |
| `verify-heartbeat.sql` | 過去10分以内の自動確認ログ1件（11:57:58） | 961 B |

3本とも成功し、実スキャン量は合計2,883バイト。料金は [Athena のオンデマンド SQL 料金](https://aws.amazon.com/athena/pricing/) の最低課金量10 MB を各クエリに適用し、5 USD/TB、1 USD＝150円で約0.02円と見積もった。S3 リクエストや保存、税は別途。

## ローカル合成テスト

| 項目 | 結果 |
|---|---|
| .NET 合成テスト | 72 件成功 |
| Python 合成テスト | 7 件成功 |

## 未検証事項

- メールの実受信（SNS の確定・保留購読ともに0件）
- 意図的な DLQ 等の隔離障害注入試験
- 負荷・コスト実測、p95

受け入れ手順は [acceptance.md](acceptance.md) にあります。実施していない項目を合格扱いにしないでください。

## 履歴

旧構成（STANDARD エラーグループ・Metric Filter・自動 apply / destroy の E2E）の PASS 記録は履歴であり、v2 の合格証ではありません。旧 `run-e2e-tests.sh` と `e2e/main.tf` は廃止しました。
