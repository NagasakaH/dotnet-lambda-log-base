# Lambda ログ基盤 v2 の最小利用例。
# 旧構成（STANDARD エラーグループ・Metric Filter・独自 ILoggerProvider 前提）は廃止済み。
# 旧 state を再利用しないこと。別 state・別名で並行導入し、切替手順は docs/operations.md を参照。

module "lambda_log_base" {
  source = "./modules/lambda-log-base"

  aws_region                    = var.aws_region
  environment                   = var.environment
  service                       = var.service
  sample_zip_path               = "${path.root}/${var.sample_zip_path}"
  analyzer_zip_path             = "${path.root}/${var.analyzer_zip_path}"
  bucket_prefix                 = var.bucket_prefix
  log_retention_days            = var.log_retention_days
  analyzer_log_retention_days   = var.analyzer_log_retention_days
  analyzer_timeout_seconds      = var.analyzer_timeout_seconds
  heartbeat_id                  = var.heartbeat_id
  create_sns_topic              = var.create_sns_topic
  existing_sns_topic_arn        = var.existing_sns_topic_arn
  alarm_email                   = var.alarm_email
  queue_age_threshold_seconds   = var.queue_age_threshold_seconds
  athena_results_retention_days = var.athena_results_retention_days
  enable_athena                 = var.enable_athena
  monitored_function_names      = var.monitored_function_names
  tags                          = var.tags
}