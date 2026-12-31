variable "environment" {
  description = "環境名（例: dev, prod）。メトリクスの Environment ディメンションにも使われる。"
  type        = string

  validation {
    condition     = can(regex("^[a-z0-9][a-z0-9-]*$", var.environment))
    error_message = "environment は小文字英数字とハイフンのみで指定してください。"
  }
}

variable "service" {
  description = "サービス名（例: sample, orders）。メトリクスの Service ディメンションにも使われる。"
  type        = string

  validation {
    condition     = can(regex("^[a-z0-9][a-z0-9-]*$", var.service))
    error_message = "service は小文字英数字とハイフンのみで指定してください。"
  }
}

variable "aws_region" {
  description = "デプロイリージョン。配信先 S3 と同一リージョンにする。"
  type        = string
  default     = "ap-northeast-1"
}

variable "sample_zip_path" {
  description = "サンプル Lambda の ZIP パス。呼び出し側 root の path.root 基準で渡す。validate 時は未生成でもよいが、apply 時は実ファイル必須。"
  type        = string
}

variable "analyzer_zip_path" {
  description = "解析 Lambda の ZIP パス。呼び出し側 root の path.root 基準で渡す。validate 時は未生成でもよいが、apply 時は実ファイル必須。"
  type        = string
}

variable "bucket_prefix" {
  description = "S3 バケット名のプレフィックス。"
  type        = string
  default     = "lambda-log-base"
}

variable "log_retention_days" {
  description = "ログ配信バケットの保持日数。Glacier への一律移行は行わない。"
  type        = number
  default     = 365

  validation {
    condition     = var.log_retention_days >= 1 && var.log_retention_days <= 3650
    error_message = "log_retention_days は 1〜3650 の範囲で指定してください。"
  }
}

variable "analyzer_log_retention_days" {
  description = "解析 Lambda の運用ロググループ（STANDARD）の保持日数。入力 S3 には戻さない。"
  type        = number
  default     = 7
}

variable "analyzer_timeout_seconds" {
  description = "解析 Lambda の timeout（秒）。SQS 可視性はこれの 6 倍＋バッチウィンドウ以上にする。"
  type        = number
  default     = 60

  validation {
    condition     = var.analyzer_timeout_seconds >= 10 && var.analyzer_timeout_seconds <= 900
    error_message = "analyzer_timeout_seconds は 10〜900 の範囲で指定してください。"
  }
}

variable "analyzer_batch_size" {
  description = "SQS イベントソースのバッチサイズ。"
  type        = number
  default     = 10
}

variable "analyzer_batching_window_seconds" {
  description = "SQS イベントソースのバッチウィンドウ（秒）。"
  type        = number
  default     = 10
}

variable "queue_retention_seconds" {
  description = "入力キューの保持秒数。デフォルトは 4 日。"
  type        = number
  default     = 345600
}

variable "dlq_retention_seconds" {
  description = "DLQ の保持秒数。入力キューより長くする。デフォルトは 14 日。"
  type        = number
  default     = 1209600
}

variable "dlq_max_receive_count" {
  description = "DLQ へ振り分けるまでの受信回数上限。"
  type        = number
  default     = 5
}

variable "heartbeat_id" {
  description = "EventBridge がサンプルへ送る heartbeat の固定 id。鮮度判定はこの値ではなくログの標準 timestamp と requestId で行う。"
  type        = string
  default     = "11111111-2222-4333-8444-555555555555"
}

variable "create_sns_topic" {
  description = "true の場合アラーム用 SNS トピックを新規作成する。既存トピックを使う場合は existing_sns_topic_arn を指定する。"
  type        = bool
  default     = true
}

variable "existing_sns_topic_arn" {
  description = "既存の SNS トピック ARN。空文字の場合は新規作成（create_sns_topic が true のとき）。"
  type        = string
  default     = ""
}

variable "alarm_email" {
  description = "アラーム通知先メールアドレス。空文字の場合は購読を作成しない。購読の確認は手動で行う。"
  type        = string
  default     = ""
}

variable "queue_age_threshold_seconds" {
  description = "入力キューの最古メッセージ経過時間アラームの閾値（秒）。"
  type        = number
  default     = 300
}

variable "athena_results_retention_days" {
  description = "Athena 結果バケットの保持日数（短期削除）。"
  type        = number
  default     = 7
}

variable "athena_bytes_scanned_cutoff" {
  description = "Athena ワークグループのクエリあたり走査上限（バイト）。デフォルトは 10 GiB。"
  type        = number
  default     = 10737418240
}

variable "enable_athena" {
  description = "Athena ワークグループと Glue 定義を作成するかどうか。"
  type        = bool
  default     = true
}

variable "monitored_function_names" {
  description = "監視だけ追加する既存 Lambda の関数名。関数自体は作成・変更せず、Errors / Throttles のアラームだけを追加する。既定は空集合。サンプル・解析関数は登録不要。"
  type        = set(string)
  default     = []
}

variable "tags" {
  description = "全リソースに付与するタグ。"
  type        = map(string)
  default     = {}
}