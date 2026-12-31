locals {
  name_prefix = "${var.bucket_prefix}-${var.environment}-${var.service}"

  delivery_log_group_name = "/lambda-log-base/${var.environment}/${var.service}"
  analyzer_log_group_name = "/lambda-log-base/${var.environment}/${var.service}/analyzer-ops"

  # ZIP は validate 時に未生成でも通過させる。apply 時は precondition で実ファイルを必須にする。
  sample_zip_exists   = fileexists(var.sample_zip_path)
  analyzer_zip_exists = fileexists(var.analyzer_zip_path)

  sample_zip_hash   = local.sample_zip_exists ? filebase64sha256(var.sample_zip_path) : null
  analyzer_zip_hash = local.analyzer_zip_exists ? filebase64sha256(var.analyzer_zip_path) : null

  # SQS 可視性は関数 timeout の 6 倍＋バッチウィンドウ以上。
  analyzer_visibility_timeout_seconds = var.analyzer_timeout_seconds * 6 + var.analyzer_batching_window_seconds

  sns_topic_arn = var.existing_sns_topic_arn != "" ? var.existing_sns_topic_arn : try(aws_sns_topic.alarm[0].arn, "")
  alarm_actions = local.sns_topic_arn != "" ? [local.sns_topic_arn] : []

  common_tags = merge(var.tags, {
    Environment = var.environment
    Service     = var.service
    ManagedBy   = "terraform"
    Component   = "lambda-log-base"
  })

  metric_dimensions = {
    Environment = var.environment
    Service     = var.service
  }
}

data "aws_caller_identity" "current" {}
data "aws_region" "current" {}
data "aws_partition" "current" {}

# ============================================================
# S3: ログ配信バケット（環境＋サービスの単位専用）
# ============================================================

resource "aws_s3_bucket" "log_delivery" {
  bucket        = "${local.name_prefix}-${data.aws_caller_identity.current.account_id}"
  force_destroy = false

  tags = merge(local.common_tags, { Purpose = "log-delivery" })
}

resource "aws_s3_bucket_public_access_block" "log_delivery" {
  bucket = aws_s3_bucket.log_delivery.id

  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_server_side_encryption_configuration" "log_delivery" {
  bucket = aws_s3_bucket.log_delivery.id

  rule {
    apply_server_side_encryption_by_default {
      sse_algorithm = "AES256"
    }
  }
}

resource "aws_s3_bucket_lifecycle_configuration" "log_delivery" {
  bucket = aws_s3_bucket.log_delivery.id

  rule {
    id     = "expire-logs"
    status = "Enabled"
    filter {}

    # Glacier への一律移行は行わない。標準保持のみを変数化する。
    expiration {
      days = var.log_retention_days
    }

    abort_incomplete_multipart_upload {
      days_after_initiation = 7
    }
  }
}

# Athena 結果は入力バケットと隔離する。
resource "aws_s3_bucket" "athena_results" {
  count = var.enable_athena ? 1 : 0

  bucket        = "${local.name_prefix}-athena-results-${data.aws_caller_identity.current.account_id}"
  force_destroy = false

  tags = merge(local.common_tags, { Purpose = "athena-results" })
}

resource "aws_s3_bucket_public_access_block" "athena_results" {
  count = var.enable_athena ? 1 : 0

  bucket = aws_s3_bucket.athena_results[0].id

  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_server_side_encryption_configuration" "athena_results" {
  count = var.enable_athena ? 1 : 0

  bucket = aws_s3_bucket.athena_results[0].id

  rule {
    apply_server_side_encryption_by_default {
      sse_algorithm = "AES256"
    }
  }
}

resource "aws_s3_bucket_lifecycle_configuration" "athena_results" {
  count = var.enable_athena ? 1 : 0

  bucket = aws_s3_bucket.athena_results[0].id

  rule {
    id     = "expire-athena-results"
    status = "Enabled"
    filter {}

    expiration {
      days = var.athena_results_retention_days
    }

    abort_incomplete_multipart_upload {
      days_after_initiation = 1
    }
  }
}

# ============================================================
# CloudWatch Logs: DELIVERY（業務・サンプル共通）と解析運用ログ（STANDARD）
# ============================================================

resource "aws_cloudwatch_log_group" "delivery" {
  name              = local.delivery_log_group_name
  log_group_class   = "DELIVERY"
  skip_destroy      = true
  retention_in_days = null

  # DELIVERY クラスは保持期間を変更できないため、state 側の値で差分を出さない。
  lifecycle {
    ignore_changes = [retention_in_days]
  }

  tags = merge(local.common_tags, {
    Purpose = "delivery"
    Class   = "DELIVERY"
  })
}

resource "aws_cloudwatch_log_group" "analyzer_ops" {
  name              = local.analyzer_log_group_name
  log_group_class   = "STANDARD"
  retention_in_days = var.analyzer_log_retention_days
  skip_destroy      = true

  tags = merge(local.common_tags, {
    Purpose = "analyzer-ops"
    Class   = "STANDARD"
  })
}

# 配信用ロール: logs.amazonaws.com のみ、同一リージョン・同一アカウントの
# CloudWatch Logs リソースに限定し、対象バケットへの PutObject のみを許可する。
# 信頼条件は Lambda の S3 配信公式手順（StringLike で arn:partition:logs:region:account:*）に従う。
# https://docs.aws.amazon.com/lambda/latest/dg/logging-with-s3.html
resource "aws_iam_role" "cwl_to_s3" {
  name = "${local.name_prefix}-cwl-to-s3"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect    = "Allow"
      Principal = { Service = "logs.amazonaws.com" }
      Action    = "sts:AssumeRole"
      Condition = {
        StringLike = {
          "aws:SourceArn" = "arn:${data.aws_partition.current.partition}:logs:${var.aws_region}:${data.aws_caller_identity.current.account_id}:*"
        }
      }
    }]
  })

  tags = local.common_tags
}

resource "aws_iam_role_policy" "cwl_to_s3" {
  name = "${local.name_prefix}-cwl-to-s3"
  role = aws_iam_role.cwl_to_s3.id

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect   = "Allow"
      Action   = ["s3:PutObject"]
      Resource = ["${aws_s3_bucket.log_delivery.arn}/*"]
    }]
  })
}

resource "aws_cloudwatch_log_subscription_filter" "s3_delivery" {
  name            = "${local.name_prefix}-s3-delivery"
  log_group_name  = aws_cloudwatch_log_group.delivery.name
  filter_pattern  = ""
  destination_arn = aws_s3_bucket.log_delivery.arn
  role_arn        = aws_iam_role.cwl_to_s3.arn

  depends_on = [aws_iam_role_policy.cwl_to_s3]
}

# ============================================================
# SQS: 入力キューと DLQ（標準キュー、部分失敗対応）
# ============================================================

resource "aws_sqs_queue" "dlq" {
  name                        = "${local.name_prefix}-dlq"
  message_retention_seconds   = var.dlq_retention_seconds
  visibility_timeout_seconds  = local.analyzer_visibility_timeout_seconds
  sqs_managed_sse_enabled     = true
  content_based_deduplication = false

  tags = merge(local.common_tags, { Purpose = "analyzer-dlq" })
}

resource "aws_sqs_queue" "analyzer" {
  name                        = "${local.name_prefix}-analyzer"
  message_retention_seconds   = var.queue_retention_seconds
  visibility_timeout_seconds  = local.analyzer_visibility_timeout_seconds
  sqs_managed_sse_enabled     = true
  content_based_deduplication = false

  redrive_policy = jsonencode({
    deadLetterTargetArn = aws_sqs_queue.dlq.arn
    maxReceiveCount     = var.dlq_max_receive_count
  })

  tags = merge(local.common_tags, { Purpose = "analyzer-input" })
}

# S3 からの送信は送信元アカウントとバケット ARN に限定する。
resource "aws_sqs_queue_policy" "analyzer" {
  queue_url = aws_sqs_queue.analyzer.id

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Sid       = "AllowS3SendMessage"
      Effect    = "Allow"
      Principal = { Service = "s3.amazonaws.com" }
      Action    = "sqs:SendMessage"
      Resource  = aws_sqs_queue.analyzer.arn
      Condition = {
        StringEquals = {
          "aws:SourceArn"     = aws_s3_bucket.log_delivery.arn
          "aws:SourceAccount" = data.aws_caller_identity.current.account_id
        }
      }
    }]
  })
}

resource "aws_s3_bucket_notification" "log_delivery" {
  bucket = aws_s3_bucket.log_delivery.id

  queue {
    queue_arn = aws_sqs_queue.analyzer.arn
    events    = ["s3:ObjectCreated:*"]

    # CloudWatch Logs 配信のキーは AWSLogs/ で始まる。
    filter_prefix = "AWSLogs/"
  }

  depends_on = [aws_sqs_queue_policy.analyzer]
}

# ============================================================
# Lambda: サンプル（副作用なし専用）と解析
# ============================================================

resource "aws_iam_role" "sample" {
  name = "${local.name_prefix}-sample"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect    = "Allow"
      Principal = { Service = "lambda.amazonaws.com" }
      Action    = "sts:AssumeRole"
    }]
  })

  tags = local.common_tags
}

resource "aws_iam_role_policy" "sample" {
  name = "${local.name_prefix}-sample"
  role = aws_iam_role.sample.id

  # 対象 DELIVERY ロググループへの書き込みのみ。S3・メトリクス送信は持たせない。
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect   = "Allow"
      Action   = ["logs:CreateLogStream", "logs:PutLogEvents"]
      Resource = ["${aws_cloudwatch_log_group.delivery.arn}:*"]
    }]
  })
}

resource "aws_lambda_function" "sample" {
  function_name = "${local.name_prefix}-sample"
  description   = "副作用のない確認・試験用サンプル。標準 Logger のみを使用する。"
  role          = aws_iam_role.sample.arn
  handler       = "SampleLambda::SampleLambda.Function::FunctionHandler"
  runtime       = "dotnet10"
  architectures = ["x86_64"]
  timeout       = 30
  memory_size   = 128

  filename         = var.sample_zip_path
  source_code_hash = local.sample_zip_hash

  logging_config {
    log_format            = "JSON"
    log_group             = aws_cloudwatch_log_group.delivery.name
    application_log_level = "INFO"
    system_log_level      = "WARN"
  }

  environment {
    variables = {
      LOG_ENVIRONMENT = var.environment
      LOG_SERVICE     = var.service
    }
  }

  tags = merge(local.common_tags, { Purpose = "sample" })

  # 初回作成時に未接続の配信にならないよう、Subscription Filter と
  # S3 通知（キュー政策込み）が揃ってから関数を作成する。
  depends_on = [
    aws_iam_role_policy.sample,
    aws_cloudwatch_log_subscription_filter.s3_delivery,
    aws_s3_bucket_notification.log_delivery,
  ]

  lifecycle {
    precondition {
      condition     = local.sample_zip_exists
      error_message = "サンプル ZIP が見つかりません: ${var.sample_zip_path}。先に scripts/build.sh を実行して artifacts/sample.zip を生成してください（validate では未生成でも構いません）。"
    }
  }
}

resource "aws_iam_role" "analyzer" {
  name = "${local.name_prefix}-analyzer"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect    = "Allow"
      Principal = { Service = "lambda.amazonaws.com" }
      Action    = "sts:AssumeRole"
    }]
  })

  tags = local.common_tags
}

resource "aws_iam_role_policy" "analyzer" {
  name = "${local.name_prefix}-analyzer"
  role = aws_iam_role.analyzer.id

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Effect   = "Allow"
        Action   = ["s3:GetObject"]
        Resource = ["${aws_s3_bucket.log_delivery.arn}/*"]
      },
      {
        Effect = "Allow"
        Action = [
          "sqs:ReceiveMessage",
          "sqs:DeleteMessage",
          "sqs:GetQueueAttributes",
        ]
        Resource = [aws_sqs_queue.analyzer.arn]
      },
      {
        Effect   = "Allow"
        Action   = ["cloudwatch:PutMetricData"]
        Resource = "*"
        Condition = {
          StringEquals = {
            "cloudwatch:Namespace" = "LambdaLogBase"
          }
        }
      },
      {
        Effect   = "Allow"
        Action   = ["logs:CreateLogStream", "logs:PutLogEvents"]
        Resource = ["${aws_cloudwatch_log_group.analyzer_ops.arn}:*"]
      },
    ]
  })
}

resource "aws_lambda_function" "analyzer" {
  function_name = "${local.name_prefix}-analyzer"
  description   = "S3 配信ログを解析し LambdaLogBase 指標を発行する。部分バッチ失敗に対応する。"
  role          = aws_iam_role.analyzer.arn
  handler       = "LogAnalyzer::LogAnalyzer.Function::FunctionHandler"
  runtime       = "dotnet10"
  architectures = ["x86_64"]
  timeout       = var.analyzer_timeout_seconds
  memory_size   = 256

  filename         = var.analyzer_zip_path
  source_code_hash = local.analyzer_zip_hash

  logging_config {
    log_format            = "JSON"
    log_group             = aws_cloudwatch_log_group.analyzer_ops.name
    application_log_level = "INFO"
    system_log_level      = "WARN"
  }

  environment {
    variables = {
      LOG_BUCKET      = aws_s3_bucket.log_delivery.bucket
      LOG_ENVIRONMENT = var.environment
      LOG_SERVICE     = var.service
    }
  }

  tags = merge(local.common_tags, { Purpose = "analyzer" })

  depends_on = [aws_iam_role_policy.analyzer]

  lifecycle {
    precondition {
      condition     = local.analyzer_zip_exists
      error_message = "解析 ZIP が見つかりません: ${var.analyzer_zip_path}。先に scripts/build.sh を実行して artifacts/analyzer.zip を生成してください（validate では未生成でも構いません）。"
    }
  }
}

resource "aws_lambda_event_source_mapping" "analyzer" {
  event_source_arn                   = aws_sqs_queue.analyzer.arn
  function_name                      = aws_lambda_function.analyzer.arn
  enabled                            = true
  batch_size                         = var.analyzer_batch_size
  maximum_batching_window_in_seconds = var.analyzer_batching_window_seconds
  function_response_types            = ["ReportBatchItemFailures"]

  scaling_config {
    maximum_concurrency = 10
  }
}

# ============================================================
# EventBridge: 5 分おきに副作用のない heartbeat をサンプルのみに送る
# ============================================================

resource "aws_cloudwatch_event_rule" "heartbeat" {
  name                = "${local.name_prefix}-heartbeat"
  description         = "副作用のないサンプルへ 5 分おきに heartbeat を送る。"
  schedule_expression = "rate(5 minutes)"

  tags = local.common_tags
}

resource "aws_cloudwatch_event_target" "heartbeat" {
  rule      = aws_cloudwatch_event_rule.heartbeat.name
  target_id = "sample-heartbeat"
  arn       = aws_lambda_function.sample.arn
  input     = jsonencode({ kind = "heartbeat", id = var.heartbeat_id })
}

resource "aws_lambda_permission" "heartbeat" {
  statement_id  = "AllowEventBridgeHeartbeat"
  action        = "lambda:InvokeFunction"
  function_name = aws_lambda_function.sample.function_name
  principal     = "events.amazonaws.com"
  source_arn    = aws_cloudwatch_event_rule.heartbeat.arn
}

# ============================================================
# SNS とアラーム
# ============================================================

resource "aws_sns_topic" "alarm" {
  count = var.create_sns_topic && var.existing_sns_topic_arn == "" ? 1 : 0

  name = "${local.name_prefix}-alarm"

  tags = local.common_tags
}

resource "aws_sns_topic_subscription" "alarm_email" {
  count = var.alarm_email != "" ? 1 : 0

  topic_arn = local.sns_topic_arn
  protocol  = "email"
  endpoint  = var.alarm_email
}

# 処理済み Error / Critical。発生時のみ 1 を発行し、欠測は正常。
resource "aws_cloudwatch_metric_alarm" "application_error" {
  alarm_name          = "${local.name_prefix}-application-error"
  comparison_operator = "GreaterThanOrEqualToThreshold"
  evaluation_periods  = 1
  metric_name         = "ApplicationError"
  namespace           = "LambdaLogBase"
  period              = 60
  statistic           = "Maximum"
  threshold           = 1
  treat_missing_data  = "notBreaching"
  alarm_description   = "解析済み Error/Critical が検出された（LambdaLogBase/ApplicationError）。"
  alarm_actions       = local.alarm_actions
  ok_actions          = local.alarm_actions
  dimensions          = local.metric_dimensions

  tags = local.common_tags
}

# 無通信・配信停止: DeliveryHeartbeat の欠測を異常とする。3 期間 × 5 分。
resource "aws_cloudwatch_metric_alarm" "delivery_heartbeat" {
  alarm_name          = "${local.name_prefix}-delivery-heartbeat-missing"
  comparison_operator = "LessThanThreshold"
  evaluation_periods  = 3
  metric_name         = "DeliveryHeartbeat"
  namespace           = "LambdaLogBase"
  period              = 300
  statistic           = "Maximum"
  threshold           = 1
  treat_missing_data  = "breaching"
  alarm_description   = "DeliveryHeartbeat が 15 分間欠測している。配信停止または解析停止の可能性がある。"
  alarm_actions       = local.alarm_actions
  ok_actions          = local.alarm_actions
  dimensions          = local.metric_dimensions

  tags = local.common_tags
}

# Lambda 失敗・スロットリング（サンプルと解析の両方を個別に監視）。
resource "aws_cloudwatch_metric_alarm" "lambda_errors" {
  for_each = {
    sample   = aws_lambda_function.sample.function_name
    analyzer = aws_lambda_function.analyzer.function_name
  }

  alarm_name          = "${local.name_prefix}-${each.key}-errors"
  comparison_operator = "GreaterThanOrEqualToThreshold"
  evaluation_periods  = 1
  metric_name         = "Errors"
  namespace           = "AWS/Lambda"
  period              = 60
  statistic           = "Sum"
  threshold           = 1
  treat_missing_data  = "notBreaching"
  alarm_description   = "${each.key} Lambda の実行エラー。"
  alarm_actions       = local.alarm_actions
  ok_actions          = local.alarm_actions
  dimensions = {
    FunctionName = each.value
  }

  tags = local.common_tags
}

resource "aws_cloudwatch_metric_alarm" "lambda_throttles" {
  for_each = {
    sample   = aws_lambda_function.sample.function_name
    analyzer = aws_lambda_function.analyzer.function_name
  }

  alarm_name          = "${local.name_prefix}-${each.key}-throttles"
  comparison_operator = "GreaterThanOrEqualToThreshold"
  evaluation_periods  = 1
  metric_name         = "Throttles"
  namespace           = "AWS/Lambda"
  period              = 60
  statistic           = "Sum"
  threshold           = 1
  treat_missing_data  = "notBreaching"
  alarm_description   = "${each.key} Lambda のスロットリング。"
  alarm_actions       = local.alarm_actions
  ok_actions          = local.alarm_actions
  dimensions = {
    FunctionName = each.value
  }

  tags = local.common_tags
}

# 既存の業務 Lambda は関数自体を作成・変更せず、監視だけを追加する。
# 登録名ごとに Errors / Throttles の 2 アラームを、サンプル・解析と同じ条件で作る。
resource "aws_cloudwatch_metric_alarm" "monitored_errors" {
  for_each = var.monitored_function_names

  alarm_name          = "${local.name_prefix}-external-${each.value}-errors"
  comparison_operator = "GreaterThanOrEqualToThreshold"
  evaluation_periods  = 1
  metric_name         = "Errors"
  namespace           = "AWS/Lambda"
  period              = 60
  statistic           = "Sum"
  threshold           = 1
  treat_missing_data  = "notBreaching"
  alarm_description   = "既存 Lambda ${each.value} の実行エラー。"
  alarm_actions       = local.alarm_actions
  ok_actions          = local.alarm_actions
  dimensions = {
    FunctionName = each.value
  }

  tags = local.common_tags
}

resource "aws_cloudwatch_metric_alarm" "monitored_throttles" {
  for_each = var.monitored_function_names

  alarm_name          = "${local.name_prefix}-external-${each.value}-throttles"
  comparison_operator = "GreaterThanOrEqualToThreshold"
  evaluation_periods  = 1
  metric_name         = "Throttles"
  namespace           = "AWS/Lambda"
  period              = 60
  statistic           = "Sum"
  threshold           = 1
  treat_missing_data  = "notBreaching"
  alarm_description   = "既存 Lambda ${each.value} のスロットリング。"
  alarm_actions       = local.alarm_actions
  ok_actions          = local.alarm_actions
  dimensions = {
    FunctionName = each.value
  }

  tags = local.common_tags
}

# 解析停止・遅れ: 入力キューの最古メッセージ経過時間。
resource "aws_cloudwatch_metric_alarm" "queue_age" {
  alarm_name          = "${local.name_prefix}-queue-age"
  comparison_operator = "GreaterThanThreshold"
  evaluation_periods  = 1
  metric_name         = "ApproximateAgeOfOldestMessage"
  namespace           = "AWS/SQS"
  period              = 60
  statistic           = "Maximum"
  threshold           = var.queue_age_threshold_seconds
  treat_missing_data  = "notBreaching"
  alarm_description   = "解析入力キューの最古メッセージが滞留している。"
  alarm_actions       = local.alarm_actions
  ok_actions          = local.alarm_actions
  dimensions = {
    QueueName = aws_sqs_queue.analyzer.name
  }

  tags = local.common_tags
}

resource "aws_cloudwatch_metric_alarm" "dlq_visible" {
  alarm_name          = "${local.name_prefix}-dlq-visible"
  comparison_operator = "GreaterThanThreshold"
  evaluation_periods  = 1
  metric_name         = "ApproximateNumberOfMessagesVisible"
  namespace           = "AWS/SQS"
  period              = 60
  statistic           = "Maximum"
  threshold           = 0
  treat_missing_data  = "notBreaching"
  alarm_description   = "DLQ に可視メッセージがある。解析の繰り返し失敗を確認する。"
  alarm_actions       = local.alarm_actions
  ok_actions          = local.alarm_actions
  dimensions = {
    QueueName = aws_sqs_queue.dlq.name
  }

  tags = local.common_tags
}

# ============================================================
# Athena / Glue（読み取り専用の調査用）
# ============================================================

resource "aws_athena_workgroup" "logs" {
  count = var.enable_athena ? 1 : 0

  name  = "${local.name_prefix}-logs"
  state = "ENABLED"

  configuration {
    enforce_workgroup_configuration    = true
    bytes_scanned_cutoff_per_query     = var.athena_bytes_scanned_cutoff
    publish_cloudwatch_metrics_enabled = true

    result_configuration {
      output_location = "s3://${aws_s3_bucket.athena_results[0].bucket}/"

      encryption_configuration {
        encryption_option = "SSE_S3"
      }
    }
  }

  tags = local.common_tags
}

resource "aws_glue_catalog_database" "logs" {
  count = var.enable_athena ? 1 : 0

  name        = replace("${local.name_prefix}_logs", "-", "_")
  description = "Lambda DELIVERY ログの調査用外部テーブル（実データ照合用）。"
}

# 実測形式に合わせた最小投影。抽出ツールが生の .log.zst を読み、
# Athena が読まない先頭 _ のファイルを複製せず、既存の結果バケットへ
# delivery-input/ 配下の .json.gz を必要な時だけ作成する。
resource "aws_glue_catalog_table" "delivery_logs" {
  count = var.enable_athena ? 1 : 0

  name          = "delivery_logs"
  database_name = aws_glue_catalog_database.logs[0].name
  table_type    = "EXTERNAL_TABLE"

  parameters = {
    EXTERNAL = "TRUE"
  }

  storage_descriptor {
    location      = "s3://${aws_s3_bucket.athena_results[0].bucket}/delivery-input/"
    input_format  = "org.apache.hadoop.mapred.TextInputFormat"
    output_format = "org.apache.hadoop.hive.ql.io.HiveIgnoreKeyTextOutputFormat"

    ser_de_info {
      serialization_library = "org.openx.data.jsonserde.JsonSerDe"
    }

    columns {
      name = "timestamp"
      type = "bigint"
    }

    columns {
      name = "level"
      type = "string"
    }

    columns {
      name = "eventcode"
      type = "string"
    }

    columns {
      name = "correlationid"
      type = "string"
    }

    columns {
      name = "requestid"
      type = "string"
    }
  }
}