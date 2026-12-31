# Lambda ログ基盤 v2　実装設計・受け入れ条件

この構成では .NET 10 の標準 Logger を使い、S3 にログを保管します。アプリで処理したエラーの検知には、S3 配信と解析に伴う数分程度の遅延を見込みます。[全体構成とシーケンス図](architecture.md)で各サービスの役割を確認できます。

現行設計を変更せず、異常のみの別送ルートと VPC エンドポイント費用を [比較オプション](lambda-log-network-options.md) および [draw.io構成図](lambda-log-network-options.drawio) に整理する。採用・実装は別判断。

## 1. データの流れと責務

- 通常の Lambda .NET 10（Amazon Linux 2023）で AWS 標準 ILambdaLogger を使い、JSON 化は Lambda 側に一任。独自 ILoggerProvider、PutLogEvents、バッファ、Flush、業務からの PutMetricData、任意入力で例外を起こす旧テストコードを排除。サンプルは副作用がない関数。自動の requestId、timestamp、level、message に加え、必要な場合だけ試験用の制限された相関 ID を使う。eventCode は必須とせず、未知・欠落時は空文字に射影する。本文・トークン・例外の秘密情報は記録しない。コスト削減のため成功ログは簡潔にする。
- 業務ログを logging_config（JSON、Application INFO、System WARN、調整可能）の log_group で事前作成した DELIVERY に結ぶ。空パターン Subscription Filter と CloudWatch Logs 用ロールで同一リージョンの S3 へ。IAM ポリシーの反映後に接続してから関数を有効化。配信用ロールだけに対象保存先への PutObject。業務ロールは対象ログストリームへの CreateLogStream / PutLogEvents のみを基本とする。
- S3 ObjectCreated → 標準 SQS → .NET 10 LogAnalyzer。失敗時は部分バッチ応答と再試行、上限で DLQ。S3 の通知を許可する queue policy は送信元アカウントとバケット ARN を制限。キュー可視性は関数 timeout の 6 倍＋バッチウィンドウ以上。DLQ は元キューより長く保持。解析関数の運用ログは独立した短期保持のグループに限定して、入力 S3 に戻さない。Athena 結果は別バケットへ隔離。
- 初期単位は環境＋サービス（同一担当の複数関数を束ねられる構造）。各単位専用の入力バケットと対応キューに限定。メトリクスの環境・サービスはデプロイ設定で決める。リクエスト ID・例外文・オブジェクト名をディメンションにしない。

## 2. データ契約、障害時の動作

- SQS 本文の S3 通知（複数 Records、URL エンコードと +、s3:TestEvent）を解釈し、想定外のバケットと不正データを黙って成功させない。S3 の本文は Zstandard（`.log.zst`）と非圧縮を扱い、展開後のサイズを制限する。実測形式は外側が 1 行 JSON、内側の `message` に標準 Logger の JSON を持つ。複数行・複数イベントに対応し、システムレコードや制御通知を区別する。Athena には必要時だけ、オペレータが指定した UTC 1 時間の対象オブジェクトを、timestamp（ミリ秒）・level・eventcode・correlationid・requestid の 5 項目へ射影し、既存の結果バケットへ `.json.gz` を置く。生ログ本文や任意のログデータは Athena に複製しない。
- Error、Critical（ERROR、FATAL 等も含む）を大文字小文字に依存せず構造化 level で判定する。本文の「error」という単語だけでは発報しない。例外処理後に正常 return しても検知する。標準の業務アラームはエラーの有無を示す ApplicationError=1 を発生時だけまとめて PutMetricData、Maximum >= 1。成功時は不要な 0 を送らない。遅延到着時も検知できるよう評価時刻は解析時。SQS は少なくとも一度配信。同一バッチ内で同一イベントを識別し重複を除き、再送で件数を水増ししない二値判定にする。別期間の再配信による再通知はあり得る。厳密な一回性、監査台帳、全件メール送付は保証しない。
- S3 取得・展開・形式異常・メトリクス送信失敗は対応する SQS messageId を batchItemFailures へ。個別失敗で正常な他のメッセージを巻き戻さない。失敗時にもログ本文を再出力しない。IAM は特定バケット、SQS、PutMetricData の名前空間、運用用ログに限定。
- 監視停止対策として副作用のない専用の確認経路に EventBridge で 5 分おきに固定の確認イベントを投入。同じ DELIVERY と S3 へ一意な識別子と時刻を含むログを出し、解析側で新鮮な確認ログだけを DeliveryHeartbeat=1 として記録。過去の再送や通常ログでは正常扱いしない。任意の業務ハンドラーをスケジュール起動しない。

## 3. 運用とコスト

| 検知する事象 | 初期設定 |
|---|---|
| 関数失敗、タイムアウト、スロットリング | AWS/Lambda Errors、Throttles を個別に Sum、60 秒、1 以上 |
| 処理済み Error / Critical | ApplicationError、Maximum、60 秒、1 以上。欠測は正常 |
| 解析停止・遅れ | 解析 Lambda Errors、キュー最古メッセージ経過時間、DLQ 可視件数を監視 |
| 無通信・配信停止 | DeliveryHeartbeat の欠測を異常、連続 3 期間 × 5 分を初期値 |
| 通知 | Alarm の状態遷移を SNS に送る。既存トピックまたは作成と購読の設定、受信確認手順を用意 |

目標はエラーログ生成から通知到着まで p95 5 分以内。保証値ではない。低負荷時と集中時に p50/p95/p99・欠落・重複を測る。通常の業務関数の監視は S3 の待ち時間に依存しない。SNS には秘密・ログ本文を渡さない。

S3 は暗号化・公開禁止、標準保持 365 日を変数化。Glacier への一律移行は行わない。Athena は読み取り専用の調査用 SQL と Glue 定義、走査上限付き Workgroup、結果の短期削除とする。Zstandard 入力、UTC の時間 prefix、必要時のみの 5 項目抽出、Athena 用 `.json.gz` の照合手順を明記。単価見積もりは東京の初段で配信 USD 0.38/GB、S3 Standard 0.025/GB月、Athena 5/TB、標準 Alarm 0.10/指標月、カスタム指標 0.30/系列月を参考に、別途リクエスト数・SQS・解析・通知・運用ログを計上。

## 4. 検証範囲

1. .NET 10 SDK、net10.0 と dotnet10、AWS Provider 6.40.0 対応。サンプルと解析 Lambda のテスト・Release publish・ZIP 作成手順を用意。ローカル試験は AWS と疎通せず、AWS 実測と分けて記録する。
2. 正常、処理済み Error、Critical、再送、テスト通知、URL エンコード、日本語、複数、制御、破損、サイズ上限、古い確認ログ、部分失敗、送信失敗を合成データでテスト。AWS 実測と合成試験を明確に区別する。
3. Terraform は再利用可能な構成と最小の利用例を用意し、fmt / init -backend=false / validate。旧構成を使う手順を混在させない。旧 state にそのまま apply すると削除が起き得るため別 state と別名で並行導入し、切替・復旧手順を文書化。既存バケットや証跡を破壊しない。
4. AWS 受け入れ手順を更新する。一意 ID で生成→S3 到達→必要時のみの 5 項目抽出→Athena→指標→ALARM→SNS 受信→復旧を照合。取り込み停止・解析失敗・DLQ・権限拒否も隔離環境で試験。任意の S3 キーや指標データ点 0 件は合格にしない。実施していない試験結果は未検証と記す。
5. [運用手順](operations.md)と[検証記録](../e2e/test-report.md)を分け、受信と復旧までの確認範囲を記載しています。

根拠 [Lambda から S3](https://docs.aws.amazon.com/lambda/latest/dg/logging-with-s3.html) ・ [C# ログ](https://docs.aws.amazon.com/lambda/latest/dg/csharp-logging.html) ・ [SQS 部分失敗](https://docs.aws.amazon.com/lambda/latest/dg/services-sqs-errorhandling.html)
