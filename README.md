# dotnet-lambda-log-base

.NET 10 の Lambda が標準の `ILambdaLogger` で出した JSON ログを、Amazon S3 に長期保存する Terraform モジュールとサンプルです。関数が正常終了した場合も、記録された `Error`・`Critical`・`Fatal` を非同期で検知できます。数分の通知遅延を許容し、障害調査のときだけ Athena を使いたいサービスを想定しています。

[全体構成図・シーケンス図](docs/architecture.md) · [プライベートサブネットと料金](docs/private-subnet.md) · [構築と運用](docs/operations.md) · [検証結果](e2e/test-report.md)

## 仕組み

```mermaid
flowchart TD
    E["EventBridge・5分ごと"] -->|配信確認| F["サンプル Lambda"]
    F -->|標準 Logger| L["CloudWatch Logs・DELIVERY"]
    L -->|全件を圧縮して配信| S[("S3 原本・365日")]
    S -->|作成通知| Q["SQS"]
    Q -->|バッチ| A["解析 Lambda"]
    Q -->|再処理の上限超過| D["DLQ"]
    A -->|原本取得| S
    A -->|エラーと配信確認| M["CloudWatch アラーム"]
    N["Lambda・SQS の標準指標"] --> M
    M -->|発報・復旧| T["SNS"]
    S -->|調査時のみ5項目を抽出| B[("検索用 S3・7日")]
    B --> H["Athena ＋ Glue"]
```

- アプリの実行中に S3 への書き込みや解析を待つ必要はありません。独自ロガー、ログの二重送信、終了時の明示的なフラッシュも不要です。
- SQS に入るのはファイル作成通知です。解析関数が S3 から原本を取得し、構造化されたログレベルと確認イベントを判定します。解析関数自身の運用ログは別の STANDARD グループに7日間保存します。
- 既定のアラームは8件です。アプリのエラーと配信確認に2件、Lambda の実行失敗・スロットリングに4件、SQS の滞留と DLQ に2件を使います。SNS は状態が変わったときに通知します。
- 業務 Lambda がプライベートサブネットにあっても、標準ログ専用の NAT Gateway や VPC エンドポイントは不要です。解析関数は既定で利用者の VPC に接続しません。

## アプリからの使い方

```csharp
// ILambdaContext context と UUID の correlationId を使う例
context.Logger.LogInformation("Order accepted {correlationId}", correlationId);
context.Logger.LogError("Order processing failed {correlationId}", correlationId);
```

実際の処理結果に応じて呼び分けます。ログ本文に認証情報や個人情報を含めないでください。`ApplicationError` は1バッチ内の発生有無を表します。継続中のエラー件数を調べる場合はログを検索します。

既存関数の接続には、JSON 形式と DELIVERY ロググループの指定、実行ロールのログ書き込み権限が必要です。`monitored_function_names` に関数名を登録すると、標準の Errors と Throttles の監視だけが追加されます。ログの送信先は利用側で変更します。[既存関数の接続手順](docs/operations.md)を参照してください。

## ローカルで検証する

.NET 10 SDK、Bash、zip、unzip、Python 3.10 以上、Terraform 1.12 以上を使います。AWS Provider は 6.40.0 です。依存パッケージの取得にはインターネット接続が必要です。次の手順で AWS リソースは作成されません。

```bash
./scripts/build.sh
python3 scripts/test_extract_delivery_input.py
terraform -chdir=terraform fmt -check -recursive
terraform -chdir=terraform init -backend=false
terraform -chdir=terraform validate
```

ビルド時にテストを実行し、`artifacts/sample.zip` と `artifacts/analyzer.zip` を生成します。

## AWS で使う前に

1. **既存の .NET 8 版から移行する場合は、旧 Terraform state を分けてください。** 構成が変わるため、旧 state への適用で既存リソースが削除されるおそれがあります。新しい環境名と別の state を使い、[並行導入と切り戻し](docs/operations.md)を確認してください。
2. 検証環境と認証先を確認し、`terraform/terraform.tfvars.example` を参考に変数を設定します。新規構築でもアラームとカスタム指標の料金が発生し得ます。S3 の保存量、配信量、ポーリングなども課金対象です。料金の目安は[運用資料](docs/operations.md)にあります。
3. [デプロイ手順](docs/operations.md)で計画を確認してから適用し、[受け入れ手順](e2e/acceptance.md)で検証します。メール通知が必要なら `alarm_email` を設定し、受信者が SNS の購読を確定します。

## 検証範囲と制限

以下は検証時の記録です。検証用の主要リソースは試験後に削除しました。東京リージョンのサンプルで、Error 出力から S3 到着まで約87秒、SNS 発行まで約3分12秒を観測しました。単発の実測です。業務関数への切り替え、メール受信、意図的な DLQ 隔離試験、負荷試験は未実施です。

アンダースコアで始まる原本を Athena が読み飛ばすため、調査時に `scripts/extract_delivery_input.py` で UTC 1時間分ごとに抽出します。対象は時刻、レベル、イベントコード、相関 ID、リクエスト ID の5項目です。既定の動作は読み取りと集計です。`--upload` を指定したときだけ検索用 S3 に保存します。

## 資料

| 知りたいこと | 参照先 |
|---|---|
| 配信経路、再試行、通知、Athena の流れ | [全体構成とシーケンス図](docs/architecture.md) |
| VPC に接続するときの通信と追加費用 | [プライベートサブネット](docs/private-subnet.md) |
| ほかのログ経路とエンドポイントの比較 | [比較資料](docs/lambda-log-network-options.md) ・ [編集用 draw.io](docs/lambda-log-network-options.drawio) |
| 設計判断、指標の意味と制限 | [設計](docs/lambda-s3-v2-design.md) |
| デプロイ、IAM、検索、障害復旧、旧構成からの移行 | [運用手順](docs/operations.md) |
| AWS 上の検証方法と観測値 | [受け入れ手順](e2e/acceptance.md) ・ [検証結果](e2e/test-report.md) |
| 実装と設定 | [サンプル関数](src/SampleLambda/) ・ [解析関数](src/LogAnalyzer/) ・ [Terraform モジュール](terraform/modules/lambda-log-base/) |

## ライセンス

MIT
