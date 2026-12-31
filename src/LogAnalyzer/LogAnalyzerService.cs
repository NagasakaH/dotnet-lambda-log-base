using System.Text.RegularExpressions;
using Amazon.Lambda.SQSEvents;

namespace LogAnalyzer;

/// <summary>
/// SQS バッチを処理し、部分失敗応答を作るオーケストレーション。
/// 取得（<see cref="IS3LogFetcher"/>）と計測（<see cref="IMetricPublisher"/>）を分離し、
/// 1 レコードの失敗が他レコードを巻き戻さない。同一バッチ内の重複イベントは除き、
/// 指標は二値（発生した指標のみ Value=1）で送る。
/// </summary>
public sealed class LogAnalyzerService
{
    // CloudWatch Logs が生成する配信用の試験キーだけを対象外にする。
    // アカウント・region・hex 以外の類似キーは通常の取得・失敗処理を維持する。
    private static readonly Regex DeliveryTestKeyPattern = new(
        @"^AWSLogs/[0-9]{12}/[a-z]{2}(?:-[a-z0-9]+)+-[0-9]/AWSLogs-DeliveryTest-[0-9A-Fa-f]+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly AnalyzerOptions _options;
    private readonly IS3LogFetcher _fetcher;
    private readonly IMetricPublisher _publisher;
    private readonly Func<DateTimeOffset> _clock;

    public LogAnalyzerService(
        AnalyzerOptions options,
        IS3LogFetcher fetcher,
        IMetricPublisher publisher,
        Func<DateTimeOffset>? clock = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _fetcher = fetcher ?? throw new ArgumentNullException(nameof(fetcher));
        _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<SQSBatchResponse> ProcessAsync(SQSEvent sqsEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sqsEvent);

        var failures = new List<string>();
        // 指標送信対象となった messageId（重複イベントを含む）。送信失敗時に
        // 全件ではなくこの群＋既存失敗だけを再試行対象にする。
        var metricContributors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasApplicationError = false;
        var hasFreshHeartbeat = false;

        foreach (var record in sqsEvent.Records)
        {
            var recordContributedToMetric = false;
            try
            {
                var objects = S3NotificationParser.Parse(record.Body);
                foreach (var obj in objects)
                {
                    if (!string.Equals(obj.Bucket, _options.ExpectedBucket, StringComparison.Ordinal))
                    {
                        throw new S3NotificationParseException(
                            $"Unexpected bucket '{obj.Bucket}'. Expected '{_options.ExpectedBucket}'.");
                    }

                    if (DeliveryTestKeyPattern.IsMatch(obj.Key))
                    {
                        // 再設定時の CWL 試験通知は SQS 再試行対象にしない。
                        // 本文は読み込まず、ログ本文も出力しない。
                        continue;
                    }

                    var bytes = await _fetcher.GetObjectBytesAsync(obj.Bucket, obj.Key, cancellationToken)
                        .ConfigureAwait(false);
                    if (bytes.Length > _options.MaxObjectBytes)
                    {
                        throw new LogParseException(
                            $"Log object '{obj.Key}' exceeds the raw size limit of {_options.MaxObjectBytes} bytes.");
                    }

                    var parsed = LogEventParser.Parse(bytes, _options.MaxDecompressedBytes);

                    foreach (var logEvent in parsed.Events)
                    {
                        // 重複イベントでも指標送信対象の messageId には含める。
                        if (IsErrorLevel(logEvent.Level) || IsFreshHeartbeat(logEvent, _clock()))
                        {
                            recordContributedToMetric = true;
                        }

                        if (!seen.Add(DedupeKey(logEvent)))
                        {
                            continue;
                        }

                        if (IsErrorLevel(logEvent.Level))
                        {
                            hasApplicationError = true;
                        }

                        if (IsFreshHeartbeat(logEvent, _clock()))
                        {
                            hasFreshHeartbeat = true;
                        }
                    }

                    if (parsed.HadFormatError)
                    {
                        // 解析済みイベントは指標判定に使ってもよいが、このメッセージは再試行対象。
                        throw new LogParseException("Log object contained malformed JSON lines.");
                    }
                }

                if (recordContributedToMetric)
                {
                    metricContributors.Add(record.MessageId);
                }
            }
            catch (Exception)
            {
                // 個別失敗は batchItemFailures に集約し、他メッセージは継続する。
                // ログ本文は再出力しない。
                failures.Add(record.MessageId);
            }
        }

        if (hasApplicationError || hasFreshHeartbeat)
        {
            var now = _clock();
            var points = new List<MetricPoint>();
            if (hasApplicationError)
            {
                points.Add(new MetricPoint(AnalyzerOptions.ApplicationErrorMetric, 1, now));
            }

            if (hasFreshHeartbeat)
            {
                points.Add(new MetricPoint(AnalyzerOptions.DeliveryHeartbeatMetric, 1, now));
            }

            try
            {
                await _publisher.PublishAsync(
                    AnalyzerOptions.MetricNamespace,
                    new[]
                    {
                        new KeyValuePair<string, string>("Environment", _options.Environment),
                        new KeyValuePair<string, string>("Service", _options.Service),
                    },
                    points,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 指標送信失敗時は、指標送信対象となった messageId 群（重複分も含む）
                // ＋既に失敗していた ID だけを再試行対象にする。正常ログや TestEvent は含めない。
                foreach (var id in metricContributors)
                {
                    if (!failures.Contains(id))
                    {
                        failures.Add(id);
                    }
                }
            }
        }

        return new SQSBatchResponse
        {
            BatchItemFailures = failures
                .Select(id => new SQSBatchResponse.BatchItemFailure { ItemIdentifier = id })
                .ToList(),
        };
    }

    /// <summary>構造化レベルによる判定。本文の単語は使わない。大文字小文字を無視する。</summary>
    public static bool IsErrorLevel(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            return false;
        }

        return level.Equals("Error", StringComparison.OrdinalIgnoreCase)
            || level.Equals("Critical", StringComparison.OrdinalIgnoreCase)
            || level.Equals("Fatal", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// eventCode が DeliveryHeartbeat かつ timestamp が現在から過去の鮮度ウィンドウ内のみ確認扱い。
    /// 未来・古い・未知の文字列は確認扱いしない。
    /// </summary>
    public static bool IsFreshHeartbeat(ParsedLogEvent logEvent, DateTimeOffset now, TimeSpan? freshnessWindow = null)
    {
        if (!string.Equals(logEvent.EventCode, AnalyzerOptions.HeartbeatEventCode, StringComparison.Ordinal))
        {
            return false;
        }

        if (logEvent.Timestamp is not { } timestamp)
        {
            return false;
        }

        var window = freshnessWindow ?? TimeSpan.FromMinutes(10);
        var age = now - timestamp;
        return age >= TimeSpan.Zero && age <= window;
    }

    private bool IsFreshHeartbeat(ParsedLogEvent logEvent, DateTimeOffset now) =>
        IsFreshHeartbeat(logEvent, now, _options.HeartbeatFreshnessWindow);

    private static string DedupeKey(ParsedLogEvent logEvent)
    {
        if (!string.IsNullOrEmpty(logEvent.SourceId))
        {
            return "id:" + logEvent.SourceId;
        }

        return string.Join("|",
            logEvent.RequestId ?? string.Empty,
            logEvent.Timestamp?.UtcTicks.ToString() ?? string.Empty,
            logEvent.EventCode ?? string.Empty,
            logEvent.Level ?? string.Empty,
            logEvent.Message ?? string.Empty);
    }
}