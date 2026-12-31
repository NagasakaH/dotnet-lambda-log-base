variable "aws_region" {
  description = "デプロイリージョン（東京既定）。"
  type        = string
  default     = "ap-northeast-1"
}

variable "environment" {
  description = "環境名。メトリクスの Environment ディメンションにも使われる。"
  type        = string
  default     = "dev"
}

variable "service" {
  description = "サービス名。メトリクスの Service ディメンションにも使われる。"
  type        = string
  default     = "sample"
}

variable "sample_zip_path" {
  description = "サンプル ZIP。terraform/ を基準（path.root）とした相対パス。既定はリポジトリ直下の artifacts/sample.zip。"
  type        = string
  default     = "../artifacts/sample.zip"
}

variable "analyzer_zip_path" {
  description = "解析 ZIP。terraform/ を基準（path.root）とした相対パス。既定はリポジトリ直下の artifacts/analyzer.zip。"
  type        = string
  default     = "../artifacts/analyzer.zip"
}

variable "bucket_prefix" {
  description = "S3 バケット名のプレフィックス。"
  type        = string
  default     = "lambda-log-base"
}

variable "log_retention_days" {
  description = "ログ配信バケットの保持日数（Glacier 移行なし）。"
  type        = number
  default     = 365
}

variable "analyzer_log_retention_days" {
  description = "解析 Lambda の運用ロググループ保持日数。"
  type        = number
  default     = 7
}

variable "analyzer_timeout_seconds" {
  description = "解析 Lambda の timeout（秒）。SQS 可視性はこれの 6 倍＋バッチウィンドウ以上になる。"
  type        = number
  default     = 60
}

variable "heartbeat_id" {
  description = "heartbeat の固定 id。鮮度判定はログの標準 timestamp と requestId で行う。"
  type        = string
  default     = "11111111-2222-4333-8444-555555555555"
}

variable "create_sns_topic" {
  description = "アラーム用 SNS トピックを新規作成するか。"
  type        = bool
  default     = true
}

variable "existing_sns_topic_arn" {
  description = "既存 SNS トピック ARN。空文字の場合は新規作成。"
  type        = string
  default     = ""
}

variable "alarm_email" {
  description = "アラーム通知先メールアドレス。空文字の場合は購読を作成しない。"
  type        = string
  default     = ""
}

variable "queue_age_threshold_seconds" {
  description = "入力キューの最古メッセージ経過時間アラームの閾値（秒）。"
  type        = number
  default     = 300
}

variable "athena_results_retention_days" {
  description = "Athena 結果バケットの保持日数。"
  type        = number
  default     = 7
}

variable "enable_athena" {
  description = "Athena ワークグループと Glue 定義を作成するか。"
  type        = bool
  default     = true
}

variable "monitored_function_names" {
  description = "監視だけ追加する既存 Lambda の関数名。関数自体は作成・変更しない。既定は空集合。"
  type        = set(string)
  default     = []
}

variable "tags" {
  description = "全リソースに付与するタグ。"
  type        = map(string)
  default     = {}
}