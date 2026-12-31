output "delivery_log_group_name" {
  description = "DELIVERY ロググループ名（サンプルと業務関数が共用）。"
  value       = aws_cloudwatch_log_group.delivery.name
}

output "delivery_log_group_arn" {
  description = "DELIVERY ロググループ ARN。既存関数の logging_config と最小権限ポリシーで使う。"
  value       = aws_cloudwatch_log_group.delivery.arn
}

output "analyzer_log_group_name" {
  description = "解析 Lambda の運用ロググループ名（STANDARD、短期保持）。"
  value       = aws_cloudwatch_log_group.analyzer_ops.name
}

output "log_delivery_bucket" {
  description = "ログ配信バケット名。"
  value       = aws_s3_bucket.log_delivery.bucket
}

output "log_delivery_bucket_arn" {
  description = "ログ配信バケット ARN。"
  value       = aws_s3_bucket.log_delivery.arn
}

output "athena_results_bucket" {
  description = "Athena 結果バケット名（enable_athena が false の場合は空文字）。"
  value       = var.enable_athena ? aws_s3_bucket.athena_results[0].bucket : ""
}

output "analyzer_queue_url" {
  description = "解析入力キューの URL。"
  value       = aws_sqs_queue.analyzer.url
}

output "analyzer_queue_arn" {
  description = "解析入力キューの ARN。"
  value       = aws_sqs_queue.analyzer.arn
}

output "dlq_arn" {
  description = "DLQ の ARN。"
  value       = aws_sqs_queue.dlq.arn
}

output "sample_function_name" {
  description = "サンプル Lambda の関数名。"
  value       = aws_lambda_function.sample.function_name
}

output "analyzer_function_name" {
  description = "解析 Lambda の関数名。"
  value       = aws_lambda_function.analyzer.function_name
}

output "sns_topic_arn" {
  description = "アラーム通知 SNS トピック ARN（未設定の場合は空文字）。"
  value       = local.sns_topic_arn
}

output "athena_workgroup" {
  description = "Athena ワークグループ名（enable_athena が false の場合は空文字）。"
  value       = var.enable_athena ? aws_athena_workgroup.logs[0].name : ""
}

output "glue_database" {
  description = "Glue データベース名（enable_athena が false の場合は空文字）。"
  value       = var.enable_athena ? aws_glue_catalog_database.logs[0].name : ""
}