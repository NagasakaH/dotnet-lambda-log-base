output "delivery_log_group_name" {
  description = "DELIVERY ロググループ名。"
  value       = module.lambda_log_base.delivery_log_group_name
}

output "delivery_log_group_arn" {
  description = "DELIVERY ロググループ ARN。既存関数の logging_config と最小権限ポリシーで使う。"
  value       = module.lambda_log_base.delivery_log_group_arn
}

output "analyzer_log_group_name" {
  description = "解析 Lambda の運用ロググループ名。"
  value       = module.lambda_log_base.analyzer_log_group_name
}

output "log_delivery_bucket" {
  description = "ログ配信バケット名。"
  value       = module.lambda_log_base.log_delivery_bucket
}

output "log_delivery_bucket_arn" {
  description = "ログ配信バケット ARN。"
  value       = module.lambda_log_base.log_delivery_bucket_arn
}

output "athena_results_bucket" {
  description = "Athena 結果バケット名。"
  value       = module.lambda_log_base.athena_results_bucket
}

output "analyzer_queue_url" {
  description = "解析入力キューの URL。"
  value       = module.lambda_log_base.analyzer_queue_url
}

output "analyzer_queue_arn" {
  description = "解析入力キューの ARN。"
  value       = module.lambda_log_base.analyzer_queue_arn
}

output "dlq_arn" {
  description = "DLQ の ARN。"
  value       = module.lambda_log_base.dlq_arn
}

output "sample_function_name" {
  description = "サンプル Lambda の関数名。"
  value       = module.lambda_log_base.sample_function_name
}

output "analyzer_function_name" {
  description = "解析 Lambda の関数名。"
  value       = module.lambda_log_base.analyzer_function_name
}

output "sns_topic_arn" {
  description = "アラーム通知 SNS トピック ARN。"
  value       = module.lambda_log_base.sns_topic_arn
}

output "athena_workgroup" {
  description = "Athena ワークグループ名。"
  value       = module.lambda_log_base.athena_workgroup
}

output "glue_database" {
  description = "Glue データベース名。"
  value       = module.lambda_log_base.glue_database
}