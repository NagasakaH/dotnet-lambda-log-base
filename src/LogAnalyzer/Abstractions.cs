namespace LogAnalyzer;

/// <summary>解析対象の 1 イベント。取得・計測と分離した純粋なデータ表現。</summary>
public sealed record ParsedLogEvent(
    DateTimeOffset? Timestamp,
    string? Level,
    string? EventCode,
    string? RequestId,
    string? Message,
    string? SourceId);

/// <summary>1 つの S3 オブジェクト参照（URL デコード済みキー）。</summary>
public sealed record S3ObjectReference(string Bucket, string Key);

/// <summary>S3 オブジェクトのバイト列取得。AWS 実装とテスト用フェイクで差し替え可能。</summary>
public interface IS3LogFetcher
{
    Task<byte[]> GetObjectBytesAsync(string bucket, string key, CancellationToken cancellationToken = default);
}

/// <summary>CloudWatch への指標送信。AWS 実装とテスト用フェイクで差し替え可能。</summary>
public interface IMetricPublisher
{
    Task PublishAsync(
        string metricNamespace,
        IReadOnlyList<KeyValuePair<string, string>> dimensions,
        IReadOnlyList<MetricPoint> points,
        CancellationToken cancellationToken = default);
}

public sealed record MetricPoint(string MetricName, double Value, DateTimeOffset Timestamp);

/// <summary>解析サービスの固定設定。環境変数 LOG_* から Function が組み立てる。</summary>
public sealed class AnalyzerOptions
{
    public required string ExpectedBucket { get; init; }
    public required string Environment { get; init; }
    public required string Service { get; init; }

    /// <summary>展開後サイズの上限（バイト）。既定 10 MiB。</summary>
    public long MaxDecompressedBytes { get; init; } = 10L * 1024 * 1024;

    /// <summary>S3 読込自体の上限（圧縮前バイト）。既定 10 MiB。</summary>
    public long MaxObjectBytes { get; init; } = 10L * 1024 * 1024;

    /// <summary>DeliveryHeartbeat とみなす鮮度（現在から過去この範囲内）。既定 10 分。</summary>
    public TimeSpan HeartbeatFreshnessWindow { get; init; } = TimeSpan.FromMinutes(10);

    public const string MetricNamespace = "LambdaLogBase";
    public const string ApplicationErrorMetric = "ApplicationError";
    public const string DeliveryHeartbeatMetric = "DeliveryHeartbeat";
    public const string HeartbeatEventCode = "DeliveryHeartbeat";
}