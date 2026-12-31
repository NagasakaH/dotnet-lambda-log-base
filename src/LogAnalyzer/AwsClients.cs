using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Amazon.Lambda.Core;
using Amazon.Lambda.SQSEvents;
using Amazon.S3;
using Amazon.S3.Model;

namespace LogAnalyzer;

/// <summary>AWSSDK.S3 による取得実装。Function のみが生成する。</summary>
public sealed class S3LogFetcher : IS3LogFetcher, IDisposable
{
    private readonly IAmazonS3 _client;
    private readonly long _maxObjectBytes;

    public S3LogFetcher() : this(new AmazonS3Client(), 10L * 1024 * 1024)
    {
    }

    public S3LogFetcher(IAmazonS3 client, long maxObjectBytes = 10L * 1024 * 1024)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _maxObjectBytes = maxObjectBytes;
    }

    public async Task<byte[]> GetObjectBytesAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        using var response = await _client.GetObjectAsync(bucket, key, cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        // SDK 側でも読込上限を設け、巨大オブジェクトを丸ごとメモリに載せない。
        var buffer = new byte[8192];
        long total = 0;
        int read;
        while ((read = await response.ResponseStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > _maxObjectBytes)
            {
                throw new LogParseException(
                    $"Log object '{key}' exceeds the raw size limit of {_maxObjectBytes} bytes.");
            }

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    public void Dispose() => (_client as IDisposable)?.Dispose();
}

/// <summary>AWSSDK.CloudWatch による PutMetricData 実装。Function のみが生成する。</summary>
public sealed class CloudWatchMetricPublisher : IMetricPublisher, IDisposable
{
    private readonly IAmazonCloudWatch _client;

    public CloudWatchMetricPublisher() : this(new AmazonCloudWatchClient())
    {
    }

    public CloudWatchMetricPublisher(IAmazonCloudWatch client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task PublishAsync(
        string metricNamespace,
        IReadOnlyList<KeyValuePair<string, string>> dimensions,
        IReadOnlyList<MetricPoint> points,
        CancellationToken cancellationToken = default)
    {
        var dimensionList = dimensions
            .Select(d => new Dimension { Name = d.Key, Value = d.Value })
            .ToList();

        var request = new PutMetricDataRequest
        {
            Namespace = metricNamespace,
            MetricData = points
                .Select(p => new MetricDatum
                {
                    MetricName = p.MetricName,
                    Value = p.Value,
                    Unit = StandardUnit.Count,
                    TimestampUtc = p.Timestamp.UtcDateTime,
                    Dimensions = dimensionList,
                })
                .ToList(),
        };

        await _client.PutMetricDataAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => (_client as IDisposable)?.Dispose();
}

/// <summary>
/// S3 通知 → SQS → 解析の Lambda ハンドラ。
/// Lambda 標準ランタイムのため公開引数なしコンストラクタ必須。
/// 環境変数 LOG_BUCKET / LOG_ENVIRONMENT / LOG_SERVICE を使う。
/// </summary>
public class Function
{
    // Lambda 標準ランタイムは公開引数なしコンストラクタ必須。
    public Function()
    {
    }

    public async Task<SQSBatchResponse> FunctionHandler(SQSEvent sqsEvent, ILambdaContext context)
    {
        var bucket = Environment.GetEnvironmentVariable("LOG_BUCKET");
        var environment = Environment.GetEnvironmentVariable("LOG_ENVIRONMENT");
        var service = Environment.GetEnvironmentVariable("LOG_SERVICE");

        if (string.IsNullOrWhiteSpace(bucket)
            || string.IsNullOrWhiteSpace(environment)
            || string.IsNullOrWhiteSpace(service))
        {
            // 設定不足は黙って成功させない。全件失敗として再試行対象にする。
            context?.Logger.LogError("LogAnalyzer configuration is missing LOG_BUCKET, LOG_ENVIRONMENT, or LOG_SERVICE.");
            return new SQSBatchResponse
            {
                BatchItemFailures = sqsEvent.Records
                    .Select(r => new SQSBatchResponse.BatchItemFailure { ItemIdentifier = r.MessageId })
                    .ToList(),
            };
        }

        using var fetcher = new S3LogFetcher();
        using var publisher = new CloudWatchMetricPublisher();
        var analyzer = new LogAnalyzerService(
            new AnalyzerOptions
            {
                ExpectedBucket = bucket,
                Environment = environment,
                Service = service,
            },
            fetcher,
            publisher);

        return await analyzer.ProcessAsync(sqsEvent).ConfigureAwait(false);
    }
}