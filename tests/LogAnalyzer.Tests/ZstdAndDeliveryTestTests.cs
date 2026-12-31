using LogAnalyzer;

namespace LogAnalyzer.Tests;

public class ZstdAndDeliveryTestTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ZstdObservedEnvelope_ParsesInnerFieldsAndOuterMetadata()
    {
        var bytes = TestData.ZstdBytes(TestData.DeliveryRecord(
            "Error",
            "SampleError",
            Now,
            correlationId: "00000000-0000-0000-0000-000000000001"));

        var result = LogEventParser.Parse(bytes, 1024 * 1024);

        Assert.False(result.HadFormatError);
        var logEvent = Assert.Single(result.Events);
        Assert.Equal("Error", logEvent.Level);
        Assert.Equal("SampleError", logEvent.EventCode);
        Assert.Equal(Now, logEvent.Timestamp);
        Assert.Equal("123", logEvent.SourceId);
    }

    [Theory]
    [InlineData("Information", "SampleNormal", null)]
    [InlineData("Error", "SampleError", "ApplicationError")]
    [InlineData("Critical", "SampleCritical", "ApplicationError")]
    [InlineData("Information", "DeliveryHeartbeat", "DeliveryHeartbeat")]
    public async Task ZstdObservedRecords_ProduceExpectedMetrics(
        string level,
        string eventCode,
        string? expectedMetric)
    {
        var fetcher = new FakeFetcher().AddZstd(
            "sample.log.zst",
            TestData.DeliveryRecord(level, eventCode, Now));
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("sample.log.zst"))));

        Assert.Empty(response.BatchItemFailures);
        if (expectedMetric is null)
        {
            Assert.Empty(publisher.Calls);
        }
        else
        {
            var point = Assert.Single(Assert.Single(publisher.Calls).Points);
            Assert.Equal(expectedMetric, point.MetricName);
            Assert.Equal(1, point.Value);
        }
    }

    [Fact]
    public async Task ZstdMultiline_Parsed()
    {
        var content = string.Join("\n",
            TestData.DeliveryRecord("Information", "SampleNormal", Now, id: "1"),
            TestData.DeliveryRecord("Error", "SampleError", Now, id: "2")) + "\n";
        var fetcher = new FakeFetcher().AddZstd("sample.log.zst", content);
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("sample.log.zst"))));

        Assert.Empty(response.BatchItemFailures);
        Assert.Equal("ApplicationError", Assert.Single(Assert.Single(publisher.Calls).Points).MetricName);
    }

    [Fact]
    public async Task ZstdConcatenatedFrames_Parsed()
    {
        var fetcher = new FakeFetcher().AddZstdFrames(
            "sample.log.zst",
            TestData.DeliveryRecord("Information", "SampleNormal", Now, id: "1") + "\n",
            TestData.DeliveryRecord("Error", "SampleError", Now, id: "2") + "\n");
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("sample.log.zst"))));

        Assert.Empty(response.BatchItemFailures);
        Assert.Equal("ApplicationError", Assert.Single(Assert.Single(publisher.Calls).Points).MetricName);
    }

    [Fact]
    public async Task CorruptZstd_IsPartialFailure()
    {
        var fetcher = new FakeFetcher().AddBytes(
            "sample.log.zst",
            new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 1, 2, 3 });
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("sample.log.zst"))));

        Assert.Equal("m1", Assert.Single(response.BatchItemFailures).ItemIdentifier);
        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task TruncatedZstd_IsPartialFailure()
    {
        var bytes = TestData.ZstdBytes(TestData.DeliveryRecord("Error", "SampleError", Now));
        var fetcher = new FakeFetcher().AddBytes("sample.log.zst", bytes[..^2]);
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("sample.log.zst"))));

        Assert.Equal("m1", Assert.Single(response.BatchItemFailures).ItemIdentifier);
        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task ZstdDecompressedSizeLimit_IsPartialFailure()
    {
        var content = string.Join("\n", Enumerable.Repeat(
            TestData.DeliveryRecord("Information", "SampleNormal", Now),
            20));
        var fetcher = new FakeFetcher().AddZstd("sample.log.zst", content);
        var publisher = new FakePublisher();
        var options = TestData.Options(maxDecompressedBytes: 100);

        var response = await TestData.Service(fetcher, publisher, Now, options)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("sample.log.zst"))));

        Assert.Equal("m1", Assert.Single(response.BatchItemFailures).ItemIdentifier);
        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task ExactDeliveryTestKey_IsIgnoredWithoutFetching()
    {
        const string key = "AWSLogs/123456789012/ap-northeast-1/AWSLogs-DeliveryTest-ABCDEF0123";
        var fetcher = new FakeFetcher();
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification(key))));

        Assert.Empty(response.BatchItemFailures);
        Assert.Empty(publisher.Calls);
    }

    [Theory]
    [InlineData("AWSLogs/123/ap-northeast-1/AWSLogs-DeliveryTest-ABC")]
    [InlineData("AWSLogs/123456789012/ap-northeast-1/AWSLogs-DeliveryTest-XYZ")]
    [InlineData("AWSLogs/123456789012/ap-northeast-1/AWSLogs-DeliveryTest-ABC/extra")]
    [InlineData("AWSLogs/123456789012/AP-NORTHEAST-1/AWSLogs-DeliveryTest-ABC")]
    [InlineData("AWSLogs/123456789012/ap-northeast-1/AWSLogs-DeliveryTest-")]
    public async Task SimilarDeliveryTestKey_IsNotIgnored(string key)
    {
        var fetcher = new FakeFetcher();
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification(key))));

        Assert.Equal("m1", Assert.Single(response.BatchItemFailures).ItemIdentifier);
        Assert.Empty(publisher.Calls);
    }
}