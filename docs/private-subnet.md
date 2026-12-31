# プライベートサブネットで動く Lambda のログと通信費

**業務 Lambda だけを VPC に接続し、解析 Lambda は既定のまま使う構成なら、ログのために追加するネットワークの固定費は月0円です。** 業務コードは `context.Logger` を使用し、ロググループは事前に作成した DELIVERY を指定します。Lambda が標準出力を収集するので、業務サブネットからログ送信先への通信経路を用意する必要はありません。

対象は通常の Lambda 関数です。Lambda Managed Instances や独自のログ転送拡張機能は対象外です。[ログ経路ごとの比較](lambda-log-network-options.md)も参照してください。

このリポジトリのサンプルと解析関数には `vpc_config` がありません。利用者の VPC、NAT Gateway、VPC エンドポイントも作成しません。以下は Terraform と AWS のサービス仕様に基づく整理です。隔離サブネットへの配置試験は行っていません。

## どこから通信するか

```mermaid
flowchart TD
    subgraph Private["利用者のプライベートサブネットに接続"]
        App["業務 Lambda のコード"]
        App -->|業務通信| DB[("VPC 内の DB など")]
    end
    App -->|標準 Logger の出力| Lambda["Lambda サービスが収集"]
    Lambda --> Logs["CloudWatch Logs DELIVERY"]
    Logs -->|配信ロール| Bucket[("原本 S3")]
    Bucket -->|作成通知| Queue["SQS"]
    Queue -->|Lambda がポーリング| Parser["解析 Lambda<br/>利用者の VPC への接続なし"]
    Parser -->|GetObject| Bucket
    Parser -->|PutMetricData| Metrics["CloudWatch 指標"]
```

| 処理 | 利用者の VPC から必要な通信 |
|---|---|
| 業務関数が標準 Logger に出力 | ログ用の通信経路は不要。実行ロールには対象ロググループへの `logs:CreateLogStream` と `logs:PutLogEvents` が必要 |
| CloudWatch Logs から S3、S3 から SQS、アラームから SNS | AWS サービス間の処理。業務サブネットの経路は使わない |
| SQS から解析関数を起動 | Lambda のイベントソースマッピングがポーリング。関数コードから SQS API を直接呼ばないため、SQS 用エンドポイントは不要 |
| 解析関数が原本を読み、指標を送る | 既定では利用者の VPC を経由しない。解析関数も閉域に入れる場合は下記の2経路が必要 |
| 旧ロガーや拡張機能が `PutLogEvents` を直接実行 | インターネットへの出口、または CloudWatch Logs 用の `com.amazonaws.ap-northeast-1.logs` が必要 |
| VPC 内の呼び出し元が Lambda API を呼ぶ | 閉域なら呼び出し元に `com.amazonaws.ap-northeast-1.lambda` 等への経路が必要。標準ログの出力とは独立 |

## 解析関数も閉域に入れる場合

NAT などで AWS の公開 API に到達できず、同一リージョンのエンドポイントを使う場合の設定です。

1. **原本取得用の S3** にはゲートウェイ型の `com.amazonaws.ap-northeast-1.s3` を使います。対象サブネットのルートテーブルを関連付け、エンドポイントポリシーとバケットポリシーで原本の読み取りを許可します。ゲートウェイ型の追加料金はありません。
2. **指標送信用の CloudWatch** にはインターフェイス型の `com.amazonaws.ap-northeast-1.monitoring` を使います。VPC の DNS 解決と DNS ホスト名、エンドポイントのプライベート DNS を有効にします。関数のセキュリティグループからエンドポイントへの TCP 443 通信と、`cloudwatch:PutMetricData` を許可します。`logs` エンドポイントでは指標を送れません。

S3 バケットに `aws:SourceVpce` の一致を強制する明示的な拒否を追加すると、CloudWatch Logs の配信ロールによる書き込みも止めるおそれがあります。配信と読み取りの条件は分けて検証してください。

## 東京リージョンの追加費用

2026年12月の AWS 公開料金を使った例です。月730時間、1ドル150円、税別で計算しています。エンドポイントは同じ VPC の複数の関数で共有できます。

| 追加する設備 | 月額の目安 | 処理量に応じた費用 |
|---|---:|---:|
| 業務関数の標準ログのみ | 0円 | ログ用の NAT・エンドポイント料金は0円 |
| S3 ゲートウェイ型 | 0円 | エンドポイント料金は0円 |
| `monitoring` インターフェイス型、1 AZ | 10.22 USD（約1,533円） | 最初の1 PB は 0.01 USD/GB |
| 同じエンドポイントを2 AZ に配置 | 20.44 USD（約3,066円） | 同上 |
| 参考に、パブリック NAT Gateway を1 AZ に新設し IPv4 を1個使用 | 48.91 USD（約7,337円） | 0.062 USD/GB と別途適用される転送料 |

インターフェイス型は1サービス・1 AZ あたり時間単価 0.014 USD、通常の NAT Gateway は時間単価 0.062 USD にパブリック IPv4 の 0.005 USD を加えています。既設の NAT やエンドポイントを利用できれば、新設分の固定費はかかりません。AZ をまたぐ通信には別途料金がかかる場合があります。

ログ配信、S3 の保存とリクエスト、アラーム、カスタム指標などの[基盤費用](operations.md)は別です。業務コードが Secrets Manager、S3 や外部 API を直接呼ぶ場合、または閉域の運用端末から Athena や抽出ツールを使う場合は、その通信先も個別に確認してください。VPC 接続には ENI を管理する IAM 権限とサブネットの空き IP も必要です。

## 公式資料

- [Lambda のログ収集](https://docs.aws.amazon.com/lambda/latest/dg/monitoring-cloudwatchlogs.html) ・ [VPC 接続](https://docs.aws.amazon.com/lambda/latest/dg/configuration-vpc.html) ・ [SQS ポーリング](https://docs.aws.amazon.com/lambda/latest/dg/with-sqs.html)
- [S3 ゲートウェイ型](https://docs.aws.amazon.com/vpc/latest/privatelink/vpc-endpoints-s3.html) ・ [CloudWatch 指標用](https://docs.aws.amazon.com/AmazonCloudWatch/latest/monitoring/cloudwatch-and-interface-VPC.html) ・ [CloudWatch Logs 用](https://docs.aws.amazon.com/AmazonCloudWatch/latest/logs/cloudwatch-logs-and-interface-VPC.html)
- [AWS PrivateLink 料金](https://aws.amazon.com/privatelink/pricing/) ・ [Amazon VPC 料金](https://aws.amazon.com/vpc/pricing/) ・ [東京の VPC 単価表](https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AmazonVPC/current/ap-northeast-1/index.json)
