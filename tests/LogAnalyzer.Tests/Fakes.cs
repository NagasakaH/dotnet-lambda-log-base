using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Amazon.Lambda.SQSEvents;
using LogAnalyzer;
using ZstdSharp;

namespace LogAnalyzer.Tests;

public sealed class FakeFetcher : IS3LogFetcher
{
    private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
    public HashSet<string> ThrowOnKeys { get; } = new(StringComparer.Ordinal);

    public FakeFetcher Add(string key, string content) => AddBytes(key, Encoding.UTF8.GetBytes(content));

    public FakeFetcher AddBytes(string key, byte[] content)
    {
        _objects[key] = content;
        return this;
    }

    public FakeFetcher AddGzip(string key, string content)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionMode.Compress, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            gzip.Write(bytes, 0, bytes.Length);
        }

        return AddBytes(key, stream.ToArray());
    }

    public FakeFetcher AddZstd(string key, string content) =>
        AddBytes(key, TestData.ZstdBytes(content));

    public FakeFetcher AddZstdFrames(string key, params string[] contents) =>
        AddBytes(key, TestData.ZstdBytes(contents));

    public Task<byte[]> GetObjectBytesAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        if (ThrowOnKeys.Contains(key))
        {
            throw new InvalidOperationException($"Simulated fetch failure for {key}");
        }

        if (!_objects.TryGetValue(key, out var bytes))
        {
            throw new KeyNotFoundException($"No fake object for key {key}");
        }

        return Task.FromResult(bytes);
    }
}

public sealed record PublishCall(
    string Namespace,
    IReadOnlyList<KeyValuePair<string, string>> Dimensions,
    IReadOnlyList<MetricPoint> Points);

public sealed class FakePublisher : IMetricPublisher
{
    public List<PublishCall> Calls { get; } = new();
    public bool ThrowOnPublish { get; set; }

    public Task PublishAsync(
        string metricNamespace,
        IReadOnlyList<KeyValuePair<string, string>> dimensions,
        IReadOnlyList<MetricPoint> points,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnPublish)
        {
            throw new InvalidOperationException("Simulated PutMetricData failure");
        }

        Calls.Add(new PublishCall(metricNamespace, dimensions.ToList(), points.ToList()));
        return Task.CompletedTask;
    }
}

public static class TestData
{
    public const string Bucket = "logs-bucket";

    public static AnalyzerOptions Options(long maxObjectBytes = 10L * 1024 * 1024, long maxDecompressedBytes = 10L * 1024 * 1024) =>
        new()
        {
            ExpectedBucket = Bucket,
            Environment = "prod",
            Service = "orders",
            MaxObjectBytes = maxObjectBytes,
            MaxDecompressedBytes = maxDecompressedBytes,
        };

    public static LogAnalyzerService Service(
        FakeFetcher fetcher,
        FakePublisher publisher,
        DateTimeOffset? now = null,
        AnalyzerOptions? options = null) =>
        new(options ?? Options(), fetcher, publisher, () => now ?? DateTimeOffset.UtcNow);

    public static SQSEvent Event(params (string MessageId, string Body)[] records) =>
        new()
        {
            Records = records
                .Select(r => new SQSEvent.SQSMessage { MessageId = r.MessageId, Body = r.Body, ReceiptHandle = r.MessageId })
                .ToList(),
        };

    /// <summary>S3 通知 JSON を作る。キーは URL エンコード済みで渡す。</summary>
    public static string Notification(string key, string bucket = Bucket) =>
        JsonSerializer.Serialize(new
        {
            Records = new[]
            {
                new
                {
                    @eventName = "ObjectCreated:Put",
                    s3 = new
                    {
                        bucket = new { name = bucket },
                        @object = new { key },
                    },
                },
            },
        });

    public static string TestEventBody() => JsonSerializer.Serialize(new
    {
        Service = "Amazon S3",
        Event = "s3:TestEvent",
        Time = DateTimeOffset.UtcNow.ToString("o"),
        Bucket = new { Name = Bucket },
    });

    public static string Line(string level, string message, string? eventCode = null, DateTimeOffset? timestamp = null, string? requestId = null)
    {
        var dict = new Dictionary<string, object?>
        {
            ["timestamp"] = (timestamp ?? DateTimeOffset.UtcNow).ToString("o"),
            ["level"] = level,
            ["message"] = message,
        };
        if (eventCode is not null)
        {
            dict["eventCode"] = eventCode;
        }

        if (requestId is not null)
        {
            dict["requestId"] = requestId;
        }

        return JsonSerializer.Serialize(dict);
    }

    /// <summary>実測した配信 envelop の形だけを模した合成データ。実データは使わない。</summary>
    public static string DeliveryRecord(
        string level,
        string eventCode,
        DateTimeOffset timestamp,
        string id = "123",
        string? correlationId = null)
    {
        var inner = new Dictionary<string, object?>
        {
            ["timestamp"] = timestamp.ToString("o"),
            ["level"] = level,
            ["eventCode"] = eventCode,
        };
        if (correlationId is not null)
        {
            inner["correlationId"] = correlationId;
        }

        var outer = new Dictionary<string, object?>
        {
            ["accountId"] = "000000000000",
            ["logGroup"] = "/synthetic/dev/sample",
            ["logStream"] = "synthetic-stream",
            ["id"] = id,
            ["timestamp"] = timestamp.ToUnixTimeMilliseconds(),
            ["message"] = JsonSerializer.Serialize(inner) + "\n",
        };
        return JsonSerializer.Serialize(outer);
    }

    /// <summary>1 本以上の Zstandard フレームを連結した合成本文を作る。</summary>
    public static byte[] ZstdBytes(params string[] contents)
    {
        using var output = new MemoryStream();
        foreach (var content in contents)
        {
            using var compressor = new Compressor();
            var compressed = compressor.Wrap(Encoding.UTF8.GetBytes(content)).ToArray();
            output.Write(compressed, 0, compressed.Length);
        }

        return output.ToArray();
    }
}