# ログ経路の選択肢と VPC エンドポイント（設計オプション）

2026-12-31 更新。対象：通常の Lambda Event Function / .NET 10。**比較用の設計資料であり、実装・Terraform・本番設定は変更しない。** 現行方針は [v2 設計](lambda-s3-v2-design.md) の標準 Logger ＋ DELIVERY ＋ S3。構成図は [編集可能な draw.io](lambda-log-network-options.drawio)（4 ページ）を参照。

現在の構成の通信経路と円換算の試算は[プライベートサブネットでの運用](private-subnet.md)にまとめています。

## 1. 結論

閉域 VPC に接続する業務 Lambda を前提とする場合、ログの行き先を変えただけで全方式が同じエンドポイントになるわけではない。**AWS 管理のログ配信・イベント連携と、関数内 SDK の API 呼び出しを区別する。**

- 現行案では標準 Logger を Lambda サービスが収集する。Lambda → CloudWatch Logs DELIVERY → S3 の管理経路と S3 通知 → SQS → Lambda イベントソースマッピングは、業務 VPC から SDK で呼び出す経路ではない。これら自体に顧客 VPC のエンドポイント新設は不要。現行解析 Lambda は VPC 未接続のため、その S3 GetObject / CloudWatch PutMetricData にも顧客 VPC のエンドポイントは不要。
- 正常・異常すべての Logger を DELIVERY に残し、異常のみ追加で別 STANDARD グループへ SDK 送信する案なら、閉域業務 Lambda に Logs interface endpoint（または既存の許可済み NAT 経路）が必要。**Lambda の logging_config は 1 ロググループを選ぶ設定であり、ログレベル別 2 グループへの自動分岐ではない。**
- 通知だけが目的なら、異常時に直接 PutMetricData する方法は monitoring interface endpoint。logs とは別サービス。既存 monitoring endpoint が業務 VPC にあれば共用できる。直接 S3 に書くなら無料の S3 gateway endpoint、SQS / SNS 等への直接送信なら各サービスの有料 interface endpoint。
- 標準 Logger 制約とコストを守るなら現行を既定にする。秒単位の処理済み Error 検知が必要な場合、先に既存エンドポイントと通知要件を調査し、必要な場合だけ追加経路を採用する。

前提：同一リージョン、通常の Event Function、同じ VPC 内の利用。Lambda Managed Instances、Web Functions、拡張機能／独自ログエージェントやクロスリージョン通信は別設計。Managed Instances では標準ログ収集自体にも VPC 到達性が必要となるため本表を流用しない。

## 2. オプション比較

| 案 | ログ・異常の経路 | 閉域の業務 Lambda に必要な追加到達性 | 特徴 |
|---|---|---|---|
| A 現行（推奨） | 全ログ標準 Logger → DELIVERY → S3 → SQS → 解析 → 指標/Alarm/SNS | なし | 開発改修なし。S3 到達の遅延に依存。AWS/Lambda Errors/Throttles は別途直接監視 |
| B 異常ログだけ STANDARD へ複製 | A + Error/Critical のみ AWS SDK PutLogEvents → 専用 STANDARD → Metric Filter → Alarm/SNS | `com.amazonaws.ap-northeast-1.logs` interface | 監視が S3 配信遅延に依存しない。異常ログの二重取り込み、別送処理/抑制/失敗対処が必要 |
| C 異常メトリクスのみ直接通知 | A + Error/Critical のみ SDK PutMetricData → Alarm/SNS | `com.amazonaws.ap-northeast-1.monitoring` interface | 生ログは二重保存しない。最小の二値指標。独自送信/権限と実行時間増 |
| D 異常イベント直接渡し | A + SDK SendMessage → 専用 SQS → 非VPC通知 Lambda | `com.amazonaws.ap-northeast-1.sqs` interface | 非同期/再試行/DLQ対応。通知経路の追加運用。SNS Publish なら `sns`、S3 PutObject なら S3 gateway |
| E 標準 Logger のみ別案 | 全ログ STANDARD → Metric Filter / STANDARD Subscription → Firehose → S3 等 | AWS 管理経路のみならなし | Logger のままで低遅延と履歴を得られるが全ログ STANDARD 取り込み・配信/Firehose費用。エラーのみ別群に分ける案ではない |

B～E は検証未実施の比較候補。A の受け入れ結果を読み替えない。DELIVERY グループへ Metric Filter や EMF 集計を追加して B/C を実現することはできない。ログクラスは作成後変更不可。STANDARD の EMF（Embedded Metric Format）ならログから指標化できるが、現行 DELIVERY のままでは代替にならない。

B/C/D は業務ログの全件を A に残す。異常の二重発報を避けるため、高速経路を主通知、解析側の ApplicationError を履歴・遅延時のフォールバックとして扱う（同じ環境/サービス/時間窓の二値化、同じ通知キー、重複抑制の仕様を別途テスト）。実行失敗・タイムアウトの組み込み Errors/Throttles は独立に残す。処理済み例外を組み込み Errors だけで検知できるとはみなさない。追加 API が失敗しても元ログを A で保存し、業務継続・通知欠落の監視を分離する。通信不能時の短い timeout、少数の再試行、本文・機密の非送信、最小権限を条件とする。

## 3. エンドポイント実体と配置

| 呼出元 / API | NATなしの顧客 VPC 内で必要な到達性 | 備考 |
|---|---|---|
| Event Function の標準 ILambdaLogger / stdout | 専用VPCE不要 | Lambda 標準管理経路、IAMへのログ書込権限は別途必要 |
| DELIVERY → S3、S3通知 → SQS、SQS ESM → Lambda、Alarm → SNS | 専用VPCE不要 | サービス間 IAM/queue policy 等は必要 |
| VPC接続の業務/解析 Lambda の SDK Logs | logs interface | CreateLogStream/PutLogEvents の対象グループに限定 |
| VPC接続の解析/業務 Lambda の SDK CloudWatch | monitoring interface | PutMetricData の namespace 制約 |
| VPC接続の解析/業務 Lambda の SDK S3 | s3 gateway（同リージョン） | 関数サブネットのルート表、バケット/endpoint policy。S3 interface はオンプレ等の別用途 |
| VPC接続の Lambda から SDK SQS/SNS | sqs / sns interface | ESM のポーリングや Alarm の SNS 送信とは別 |
| VPC接続の Lambda から SDK Firehose | kinesis-firehose interface | 直接 API 送信の場合のみ。CloudWatch 管理配信とは別 |

同じサービスの endpoint が既に同一 VPC にあり、private DNS、security group 443、ルート/DNS、endpoint policy と IAM が許せば既存を共用し、追加の固定費は発生しない。別 VPC/AZ の共用を同一視しない。複数 AZ での冗長性、AZ 間転送料、VPC Peering/TGW/Resolver 費用は設計時に別途判断。既存 NAT 経路が許可されている場合、interface endpoint を必ず新設する必要はない。閉域化できないサービスを新たに増やさない。現在のサンプル・解析は VPC 未接続であり、閉域での実測は未実施。

## 4. 東京コスト例（税別 USD / 月）

AWS公開価格表を 2026-12-31 に取得。東京の通常 interface endpoint は $0.014/時/AZ、初段データ処理 $0.01/GB（AmazonVPC 公開価格 2026-12-14）。NAT Gateway は $0.062/時、$0.062/GB（AmazonEC2 2026-12-29）。CloudWatch 標準取り込み $0.76/GB、S3 配信 $0.38/GB（初段、AmazonCloudWatch 2026-12-17）。S3 gateway の時間・処理追加料金はなし。

730h/月、2AZ、既存 endpoint なし、単一リージョン、PrivateLink 1PB/月以下、NAT 2AZ の例。

| 構成 | 固定費 / 月 | 1GB/月 の追加経路処理費 |
|---|---:|---:|
| A（解析 VPC未接続） | $0 | $0 |
| B または C の1種類 interface | $20.44 | $0.01 |
| B+C で logs + monitoring 2種類 | $40.88 | 各経路合算1GBなら $0.01 |
| S3 gateway | $0 | $0 |
| NAT 2AZ | $90.52 | $0.062（別途IPv4・転送料等） |

例：全ログ100GB/月、異常ログが1GB/月で A の費用に追加する B の場合、S3配信 $38 は共通、STANDARD取り込み $0.76＋新設2AZ logs固定 $20.44＋データ処理約 $0.01＝追加 $21.21/月（保存、アラーム、メトリクス、リクエスト、転送等は別）。既存 logs endpoint を共用できる場合は固定費増なし、追加 $0.77 程度。異常が少なくても endpoint 固定費は無通信時にも課金される。C は新しい指標系列、PutMetricData リクエスト、Alarm 費用を別計上。D は SQS / Lambda / DLQ 等、E は STANDARD の全量取り込み＋配信先費用を計上する。実際の請求、圧縮前後の計量、無料枠、料金階層、データ転送は Pricing Calculator または実績を使って確認。

## 5. 採用判断 / 受け入れ条件

- 既存の private DNS と endpoint、AZ、IAM/endpoint policy を棚卸しし、追加固定費を単独・共用別に提示。
- 目標通知遅延（現行 p95 5分以内、目標であり実測保証なし）を比較。数秒〜1分の要件が実際に必要な場合、B/C/D を選択。p50/p95/p99、ログ欠落、重複、再送、同時負荷を測る。
- 異常の発生率・増量、API失敗／endpoint不達時の業務影響、秘密非送信、タイムアウト、S3最終到達をテスト。ログクラス/レベル、SDKの有無、Lambda 種別を確認。
- 変更承認後にのみ別環境で試験する。現状の実装やTerraformには本オプションを反映しない。

## 6. 一次資料

- [Lambda logs to S3（DELIVERY設定）](https://docs.aws.amazon.com/lambda/latest/dg/logging-with-s3.html) / [LoggingConfig](https://docs.aws.amazon.com/lambda/latest/api/API_LoggingConfig.html) / [.NET Logger](https://docs.aws.amazon.com/lambda/latest/dg/csharp-logging.html)
- [Lambda 管理ログとメトリクス（AWS FAQ）](https://aws.amazon.com/lambda/faqs/) / [Lambda VPC 構成](https://docs.aws.amazon.com/lambda/latest/dg/troubleshooting-networking.html) / [Managed Instances のログ接続に関する例外](https://docs.aws.amazon.com/lambda/latest/dg/lambda-managed-instances-troubleshooting.html)
- [Log classes](https://docs.aws.amazon.com/AmazonCloudWatch/latest/logs/CloudWatch_Logs_Log_Classes.html) / [Metric filters](https://docs.aws.amazon.com/AmazonCloudWatch/latest/logs/MonitoringLogData.html) / [通常の Subscription（STANDARD）](https://docs.aws.amazon.com/AmazonCloudWatch/latest/logs/Subscriptions.html)（DELIVERY→S3は上の Lambda 専用手順を使用）/ [EMF](https://docs.aws.amazon.com/AmazonCloudWatch/latest/monitoring/CloudWatch_Embedded_Metric_Format_Lambda.html)
- [Logs interface](https://docs.aws.amazon.com/AmazonCloudWatch/latest/logs/cloudwatch-logs-and-interface-VPC.html) / [Monitoring interface](https://docs.aws.amazon.com/AmazonCloudWatch/latest/monitoring/cloudwatch-and-interface-VPC.html) / [S3 gateway](https://docs.aws.amazon.com/vpc/latest/privatelink/vpc-endpoints-s3.html) / [SQS interface](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/sqs-internetwork-traffic-privacy.html) / [SNS interface](https://docs.aws.amazon.com/sns/latest/dg/sns-vpc-create-endpoint.html) / [Firehose interface](https://docs.aws.amazon.com/firehose/latest/dev/vpc.html) / [Lambda ESM](https://docs.aws.amazon.com/lambda/latest/dg/invocation-eventsourcemapping.html)
- [PrivateLink料金](https://aws.amazon.com/privatelink/pricing/) / [VPC料金](https://aws.amazon.com/vpc/pricing/) / [CloudWatch料金](https://aws.amazon.com/cloudwatch/pricing/)
- 公開価格 JSON: [AmazonVPC 東京](https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AmazonVPC/current/ap-northeast-1/index.json) / [AmazonEC2 東京](https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AmazonEC2/current/ap-northeast-1/index.json) / [AmazonCloudWatch 東京](https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AmazonCloudWatch/current/ap-northeast-1/index.json)
