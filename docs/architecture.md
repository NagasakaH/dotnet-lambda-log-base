# 全体構成とシーケンス図

.NET 10 の標準 `ILambdaLogger` で出力し、Amazon S3 に原本を保管する構成です。既定の `dev/sample` を東京リージョンで検証しました。図は検証時点の構成です。検証用の主要リソースは試験後に削除しました。

## 1. 全体構成

実線は検証で設定した処理、点線は未接続の業務関数とメール購読です。ログの保存と監視は自動で動きます。検索用データを作るのは調査時だけです。

```mermaid
flowchart TD
    Timer["EventBridge<br/>5分ごと"] --> App["サンプル Lambda<br/>.NET 10"]
    App -->|標準 Logger・JSON| Log["CloudWatch Logs<br/>DELIVERY"]
    Biz["既存の業務 Lambda"] -. 未接続 .-> Log
    Log -->|全件を配信| Raw[("原本 S3<br/>.log.zst・365日")]
    Raw -->|オブジェクト作成通知| Queue["標準 SQS<br/>保持4日"]
    Queue -->|バッチ| Parser["解析 Lambda<br/>.NET 10"]
    Parser -->|GetObject| Raw
    Queue -->|受信上限5回| Dead["SQS DLQ<br/>保持設定14日"]
    Parser --> Ops["運用ログ<br/>STANDARD・7日"]
    Parser -->|エラーと配信確認| Alarm["CloudWatch<br/>アラーム8件"]
    Native["Lambda と SQS<br/>標準指標"] -->|6件| Alarm
    Alarm -->|ALARM・OK| Topic["SNS トピック"]
    Topic -. 購読未設定 .-> Mail["メール"]
    Raw -->|調査時のみ| Extract["手動抽出<br/>UTC 1時間単位"]
    Extract -->|5項目| Temp[("検索用 S3<br/>抽出分と結果・7日")]
    Temp -->|入力| Query["Athena<br/>上限 10 GiB / SQL"]
    Query -->|結果| Temp
    Catalog["Glue Data Catalog"] -->|テーブル定義| Query
    classDef archive fill:#e4f5ef,stroke:#147c71,color:#0d3a36
    classDef observe fill:#eaf1fc,stroke:#3563ac,color:#193a68
    classDef lookup fill:#f1ebfb,stroke:#7653ae,color:#422c71
    classDef pending fill:#fff3e5,stroke:#ac5819,color:#67320d,stroke-dasharray: 5 4
    class Timer,App,Log,Raw archive
    class Queue,Parser,Dead,Ops,Native,Alarm,Topic observe
    class Extract,Temp,Query,Catalog lookup
    class Mail,Biz pending
```

- **アプリ**は標準 Logger を呼び出すだけです。S3 への配信は CloudWatch Logs が担当し、SQS にはバケット名やオブジェクトキーを含む通知が入ります。
- **解析 Lambda** は S3 から原本を取得し、`LambdaLogBase` 名前空間に指標を送ります。関数自身のログは別の STANDARD グループに記録します。
- **標準指標**を使う6件のアラームはログ解析に依存しません。2つの Lambda の Errors と Throttles に各1件、SQS の滞留と DLQ の可視件数に各1件です。
- **ネットワーク**は業務関数だけをプライベートサブネットに置けます。標準ログのための NAT や VPC エンドポイントは不要です。[通信と追加料金](private-subnet.md)も参照してください。

## 2. ログに記録したエラーの検知と通知

```mermaid
sequenceDiagram
    participant F as サンプル関数
    participant L as Logs DELIVERY
    participant B as 原本 S3
    participant Q as SQS
    participant A as 解析 Lambda
    participant C as CloudWatch
    participant N as SNS
    F->>L: 標準 Logger で JSON を出力
    Note over F,L: Error を記録して正常終了
    L->>B: .log.zst を保存
    Note over L,B: Error から約87秒で到着
    B->>Q: ObjectCreated 通知
    Q->>A: Lambda がポーリングしてバッチを渡す
    A->>B: GetObject
    B-->>A: 圧縮ログ
    Note over A: 展開して構造化 level を判定
    opt Error・Critical・Fatal のいずれかを検出
        A->>C: ApplicationError = 1
        Note over A,C: 1バッチに複数あっても1点
        C->>N: ALARM に遷移
        Note over C,N: Error から約3分12秒で発行
        C->>N: OK に復旧
        Note over C,N: 今回の ALARM 継続は6分
    end
```

`ApplicationError` は発生有無を表し、1分間の最大値が1以上で発報します。該当しないバッチでは指標を送りません。ALARM が続いている間、個々のエラーごとに SNS 通知は届きません。時間は1回の観測値で、到着保証はありません。SNS への発行まで確認し、メール購読は未設定です。

## 3. 配信の監視と解析失敗時の再試行

```mermaid
sequenceDiagram
    participant E as EventBridge
    participant F as サンプル関数
    participant B as Logs と S3
    participant Q as 入力 SQS
    participant A as 解析 Lambda
    participant C as CloudWatch
    participant D as DLQ
    loop 5分ごと
        E->>F: 確認専用イベント
        F->>B: DeliveryHeartbeat ログを出力・保存
        B->>Q: オブジェクト作成通知
        Q->>A: 最大10件のバッチ
        A->>B: 原本を取得
        alt 確認ログが過去10分以内
            A->>C: DeliveryHeartbeat = 1
        else 古い確認ログまたは未来の時刻
            Note over A,C: 確認指標の対象外
        end
    end
    Note over A,C: 5分単位で3期間を評価し、欠測を異常とする
    opt 取得・解析・指標送信の一部が失敗
        A-->>Q: 部分応答を受け、Lambda が成功分を削除
        Note over Q,A: 可視性タイムアウトは受信開始から370秒
        Q->>A: 再び可視になった失敗分を再処理
        opt 受信上限の5回でも処理できない
            Q->>D: 失敗した通知を隔離
        end
    end
```

確認ログはサンプル関数だけから送信します。個々の業務関数の稼働を保証するものではありません。`ReportBatchItemFailures` による再試行は SQS メッセージ単位です。滞留が300秒を超えた場合と DLQ に可視メッセージがある場合に、別のアラームが作動します。再処理と復旧を確認済みで、意図的な DLQ 隔離試験は未実施です。

## 4. 必要な時間帯の Athena 検索

```mermaid
sequenceDiagram
    actor U as 運用者
    participant T as 抽出ツール
    participant B as 原本 S3
    participant R as 検索用 S3
    participant G as Glue
    participant A as Athena
    U->>T: UTC で対象の1時間を指定
    T->>B: 指定時間の .log.zst を取得
    B-->>T: 圧縮ログ
    Note over T: 展開して5項目だけ抽出
    alt 既定の動作
        T-->>U: 件数とサイズを表示
    else --upload 指定時
        T->>R: delivery-input/ に .json.gz を保存
    end
    opt 検索用ファイルの準備後
        U->>A: ワークグループで SELECT
        A->>G: テーブル定義を参照
        A->>R: 抽出済みデータを読む
        A->>R: 結果を入力と別のキーに保存
        A-->>U: 検索結果
    end
```

配信ファイル名の先頭が `_` の場合、[Athena はファイルを読み飛ばします](https://docs.aws.amazon.com/athena/latest/ug/troubleshooting-athena.html)。抽出するのは時刻、レベル、イベントコード、相関 ID、リクエスト ID の5項目です。原本は変更せず、ログ本文は検索用バケットに複製しません。

[構築と運用](operations.md) · [検証結果](../e2e/test-report.md) · [README](../README.md)
