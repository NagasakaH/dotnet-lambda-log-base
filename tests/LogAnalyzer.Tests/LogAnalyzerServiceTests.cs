using System.Text;
using Amazon.Lambda.SQSEvents;
using LogAnalyzer;

namespace LogAnalyzer.Tests;

public class LogAnalyzerServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task NormalLog_PublishesNothing()
    {
        var fetcher = new FakeFetcher().Add("a.json", TestData.Line("Information", "hello", requestId: "r1"));
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(response.BatchItemFailures);
        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task ErrorLevel_PublishesApplicationErrorOnly()
    {
        var fetcher = new FakeFetcher().Add("a.json", TestData.Line("Error", "boom", requestId: "r1"));
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(response.BatchItemFailures);
        var call = Assert.Single(publisher.Calls);
        Assert.Equal("LambdaLogBase", call.Namespace);
        Assert.Contains(new KeyValuePair<string, string>("Environment", "prod"), call.Dimensions);
        Assert.Contains(new KeyValuePair<string, string>("Service", "orders"), call.Dimensions);
        var point = Assert.Single(call.Points);
        Assert.Equal("ApplicationError", point.MetricName);
        Assert.Equal(1, point.Value);
    }

    [Theory]
    [InlineData("Critical")]
    [InlineData("FATAL")]
    [InlineData("error")]
    [InlineData("ERROR")]
    public async Task ErrorLevels_AreCaseInsensitive(string level)
    {
        var fetcher = new FakeFetcher().Add("a.json", TestData.Line(level, "x", requestId: "r1"));
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Single(publisher.Calls);
        Assert.Equal("ApplicationError", Assert.Single(publisher.Calls[0].Points).MetricName);
    }

    [Fact]
    public async Task ErrorWordInMessageOnly_DoesNotPublish()
    {
        var fetcher = new FakeFetcher().Add("a.json", TestData.Line("Information", "this is an error report", requestId: "r1"));
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task InnerJsonError_DoesNotOverrideOuterInformationLevel()
    {
        // 外側が Information で message 内に Error JSON があっても誤通知しない。
        var inner = TestData.Line("Error", "nested", requestId: "inner");
        var outer = TestData.Line("Information", inner, requestId: "outer");
        var fetcher = new FakeFetcher().Add("a.json", outer);
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task InnerJsonInformation_DoesNotOverrideOuterErrorLevel()
    {
        var inner = TestData.Line("Information", "nested");
        var outer = TestData.Line("Error", inner, requestId: "outer");
        var fetcher = new FakeFetcher().Add("a.json", outer);
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Single(publisher.Calls);
        Assert.Equal("ApplicationError", Assert.Single(publisher.Calls[0].Points).MetricName);
    }

    [Fact]
    public async Task InnerHeartbeat_DoesNotOverrideOuterNonHeartbeat()
    {
        var inner = TestData.Line("Information", "nested", eventCode: "DeliveryHeartbeat", timestamp: Now);
        var outer = TestData.Line("Information", inner, eventCode: "SampleNormal", timestamp: Now);
        var fetcher = new FakeFetcher().Add("a.json", outer);
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task OuterLevelWithoutEventCode_FinalizesRecord_IgnoringInnerHeartbeat()
    {
        // 外側に level のみ（eventCode なし）でも構造化解析は確定し、
        // message 内の DeliveryHeartbeat を採用しない。
        var inner = TestData.Line("Information", "nested", eventCode: "DeliveryHeartbeat", timestamp: Now);
        var outer = TestData.Line("Information", inner, timestamp: Now);
        var fetcher = new FakeFetcher().Add("a.json", outer);
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task FreshHeartbeat_PublishesDeliveryHeartbeat()
    {
        var fetcher = new FakeFetcher().Add("a.json",
            TestData.Line("Information", "Delivery heartbeat", eventCode: "DeliveryHeartbeat", timestamp: Now.AddMinutes(-2)));
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(response.BatchItemFailures);
        var point = Assert.Single(Assert.Single(publisher.Calls).Points);
        Assert.Equal("DeliveryHeartbeat", point.MetricName);
        Assert.Equal(1, point.Value);
    }

    [Fact]
    public async Task OldHeartbeat_IsNotCounted()
    {
        var fetcher = new FakeFetcher().Add("a.json",
            TestData.Line("Information", "Delivery heartbeat", eventCode: "DeliveryHeartbeat", timestamp: Now.AddMinutes(-11)));
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task FutureHeartbeat_IsNotCounted()
    {
        var fetcher = new FakeFetcher().Add("a.json",
            TestData.Line("Information", "Delivery heartbeat", eventCode: "DeliveryHeartbeat", timestamp: Now.AddMinutes(1)));
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task UnknownEventCode_IsNotHeartbeat()
    {
        var fetcher = new FakeFetcher().Add("a.json",
            TestData.Line("Information", "something", eventCode: "SomeAppHeartbeat", timestamp: Now));
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task GzipAndMultiline_Parsed()
    {
        var content = string.Join("\n",
            TestData.Line("Information", "first", requestId: "r1"),
            TestData.Line("Error", "second", requestId: "r2"),
            TestData.Line("Information", "日本語のログ", requestId: "r3"));
        var fetcher = new FakeFetcher().AddGzip("a.json.gz", content);
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json.gz"))));

        Assert.Empty(response.BatchItemFailures);
        Assert.Single(publisher.Calls);
        Assert.Equal("ApplicationError", Assert.Single(publisher.Calls[0].Points).MetricName);
    }

    [Fact]
    public async Task CloudWatchEnvelope_InnerJsonParsed()
    {
        var inner = TestData.Line("Critical", "inner error", requestId: "r1");
        var envelope = $$"""
            {"messageType":"DATA_MESSAGE","logGroup":"/aws/lambda/x","logStream":"s",
             "logEvents":[{"id":"evt-1","timestamp":{{EpochMs(Now)}},"message":{{Json(inner)}}},
                          {"id":"evt-2","timestamp":{{EpochMs(Now)}},"message":"START RequestId: abc Version: 1"}]}
            """;
        var fetcher = new FakeFetcher().Add("a.json", envelope);
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(response.BatchItemFailures);
        Assert.Single(publisher.Calls);
        Assert.Equal("ApplicationError", Assert.Single(publisher.Calls[0].Points).MetricName);
    }

    [Fact]
    public async Task ControlMessage_IsSkippedNormally()
    {
        var fetcher = new FakeFetcher().Add("a.json", "{\"messageType\":\"CONTROL_MESSAGE\",\"ownerBy\":\"delivery\"}");
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(response.BatchItemFailures);
        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task PlatformRecords_AreSkippedNormally()
    {
        var envelope = $$"""
            {"messageType":"DATA_MESSAGE","logEvents":[
              {"id":"p1","timestamp":{{EpochMs(Now)}},"message":"START RequestId: abc Version: $LATEST"},
              {"id":"p2","timestamp":{{EpochMs(Now)}},"message":"END RequestId: abc"},
              {"id":"p3","timestamp":{{EpochMs(Now)}},"message":"REPORT RequestId: abc\tDuration: 1 ms"}]}
            """;
        var fetcher = new FakeFetcher().Add("a.json", envelope);
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Empty(response.BatchItemFailures);
        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task InvalidEnvelope_IsPartialFailure()
    {
        var fetcher = new FakeFetcher().Add("a.json", "{\"logEvents\":\"not-an-array\"}");
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Equal(new[] { "m1" }, response.BatchItemFailures.Select(f => f.ItemIdentifier));
    }

    [Fact]
    public async Task EmptyBody_IsPartialFailure()
    {
        var fetcher = new FakeFetcher().Add("a.json", "");
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Equal(new[] { "m1" }, response.BatchItemFailures.Select(f => f.ItemIdentifier));
    }

    [Fact]
    public async Task BrokenJsonLine_IsPartialFailure_ButOtherLinesStillCounted()
    {
        var content = TestData.Line("Error", "real error", requestId: "r1") + "\n{broken json\n";
        var fetcher = new FakeFetcher().Add("a.json", content);
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Equal(new[] { "m1" }, response.BatchItemFailures.Select(f => f.ItemIdentifier));
        Assert.Single(publisher.Calls);
    }

    [Fact]
    public async Task UrlEncodedKey_WithPlusAndPercent_IsDecoded()
    {
        var fetcher = new FakeFetcher().Add("logs/my file+name.json",
            TestData.Line("Error", "x", requestId: "r1"));
        var publisher = new FakePublisher();

        // 通知上は空白が '+'、リテラル '+' が %2B になる。
        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("logs/my+file%2Bname.json"))));

        Assert.Empty(response.BatchItemFailures);
        Assert.Single(publisher.Calls);
    }

    [Fact]
    public async Task DuplicateEvent_InBatch_PublishesOnce()
    {
        var line = TestData.Line("Error", "dup", requestId: "same", timestamp: Now);
        var fetcher = new FakeFetcher().Add("a.json", line).Add("b.json", line);
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(
                ("m1", TestData.Notification("a.json")),
                ("m2", TestData.Notification("b.json"))));

        Assert.Empty(response.BatchItemFailures);
        var call = Assert.Single(publisher.Calls);
        Assert.Single(call.Points);
    }

    [Fact]
    public async Task PartialFailure_OtherMessagesStillProcessed()
    {
        var fetcher = new FakeFetcher()
            .Add("good.json", TestData.Line("Error", "x", requestId: "r1"))
            .Add("bad.json", TestData.Line("Information", "y"));
        fetcher.ThrowOnKeys.Add("bad.json");
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(
                ("good", TestData.Notification("good.json")),
                ("bad", TestData.Notification("bad.json"))));

        Assert.Equal(new[] { "bad" }, response.BatchItemFailures.Select(f => f.ItemIdentifier));
        Assert.Single(publisher.Calls);
    }

    [Fact]
    public async Task UnexpectedBucket_IsFailure()
    {
        var fetcher = new FakeFetcher();
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json", bucket: "other-bucket"))));

        Assert.Equal(new[] { "m1" }, response.BatchItemFailures.Select(f => f.ItemIdentifier));
        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task TestEvent_IsSuccessWithoutMetrics()
    {
        var publisher = new FakePublisher();

        var response = await TestData.Service(new FakeFetcher(), publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.TestEventBody())));

        Assert.Empty(response.BatchItemFailures);
        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task RawSizeLimit_IsFailure()
    {
        var fetcher = new FakeFetcher().Add("a.json", TestData.Line("Error", "x"));
        var publisher = new FakePublisher();
        var options = TestData.Options(maxObjectBytes: 10);

        var response = await TestData.Service(fetcher, publisher, Now, options)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Equal(new[] { "m1" }, response.BatchItemFailures.Select(f => f.ItemIdentifier));
        Assert.Empty(publisher.Calls);
    }

    [Fact]
    public async Task DecompressedSizeLimit_IsFailure()
    {
        var fetcher = new FakeFetcher().AddGzip("a.json.gz", string.Join("\n", Enumerable.Repeat(TestData.Line("Information", "pad"), 50)));
        var publisher = new FakePublisher();
        var options = TestData.Options(maxDecompressedBytes: 100);

        var response = await TestData.Service(fetcher, publisher, Now, options)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json.gz"))));

        Assert.Equal(new[] { "m1" }, response.BatchItemFailures.Select(f => f.ItemIdentifier));
    }

    [Fact]
    public async Task MetricPublishFailure_FailsOnlyMetricContributors()
    {
        var fetcher = new FakeFetcher().Add("a.json", TestData.Line("Error", "x"));
        var publisher = new FakePublisher { ThrowOnPublish = true };

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        Assert.Equal(new[] { "m1" }, response.BatchItemFailures.Select(f => f.ItemIdentifier));
    }

    [Fact]
    public async Task MetricPublishFailure_MixedBatch_ReturnsOnlyContributorsAndPriorFailures()
    {
        // 正常ログ・TestEvent・エラー・取得失敗が混在。指標失敗時は
        // エラー対象と取得失敗だけを返し、正常ログと TestEvent は含めない。
        var fetcher = new FakeFetcher()
            .Add("normal.json", TestData.Line("Information", "ok", requestId: "n1"))
            .Add("error.json", TestData.Line("Error", "boom", requestId: "e1"));
        fetcher.ThrowOnKeys.Add("bad.json");
        var publisher = new FakePublisher { ThrowOnPublish = true };

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(
                ("normal", TestData.Notification("normal.json")),
                ("test", TestData.TestEventBody()),
                ("error", TestData.Notification("error.json")),
                ("bad", TestData.Notification("bad.json"))));

        Assert.Equal(
            new[] { "bad", "error" },
            response.BatchItemFailures.Select(f => f.ItemIdentifier));
    }

    [Fact]
    public async Task MixedBatch_NormalTestEventAndError_SucceedsWithMetric()
    {
        var fetcher = new FakeFetcher()
            .Add("normal.json", TestData.Line("Information", "ok", requestId: "n1"))
            .Add("error.json", TestData.Line("Error", "boom", requestId: "e1"));
        var publisher = new FakePublisher();

        var response = await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(
                ("normal", TestData.Notification("normal.json")),
                ("test", TestData.TestEventBody()),
                ("error", TestData.Notification("error.json"))));

        Assert.Empty(response.BatchItemFailures);
        var call = Assert.Single(publisher.Calls);
        Assert.Equal("ApplicationError", Assert.Single(call.Points).MetricName);
    }

    [Fact]
    public void BatchResponse_SerializesWithAwsJsonContract()
    {
        // Lambda シリアライザ経由で AWS 形式のキー名になることを検証する。
        var response = new SQSBatchResponse
        {
            BatchItemFailures = new List<SQSBatchResponse.BatchItemFailure>
            {
                new() { ItemIdentifier = "m-1" },
            },
        };

        var serializer = new Amazon.Lambda.Serialization.SystemTextJson.DefaultLambdaJsonSerializer();
        using var stream = new MemoryStream();
        serializer.Serialize(response, stream);
        var json = Encoding.UTF8.GetString(stream.ToArray());

        Assert.Contains("\"batchItemFailures\"", json);
        Assert.Contains("\"itemIdentifier\"", json);
        Assert.Contains("\"m-1\"", json);
    }

    [Fact]
    public async Task MalformedNotificationBody_IsFailure()
    {
        var publisher = new FakePublisher();

        var response = await TestData.Service(new FakeFetcher(), publisher, Now)
            .ProcessAsync(TestData.Event(("m1", "{not json")));

        Assert.Equal(new[] { "m1" }, response.BatchItemFailures.Select(f => f.ItemIdentifier));
    }

    [Fact]
    public async Task ErrorAndHeartbeat_PublishBothInOneCall()
    {
        var content = string.Join("\n",
            TestData.Line("Error", "x", requestId: "r1"),
            TestData.Line("Information", "hb", eventCode: "DeliveryHeartbeat", timestamp: Now.AddMinutes(-1)));
        var fetcher = new FakeFetcher().Add("a.json", content);
        var publisher = new FakePublisher();

        await TestData.Service(fetcher, publisher, Now)
            .ProcessAsync(TestData.Event(("m1", TestData.Notification("a.json"))));

        var call = Assert.Single(publisher.Calls);
        Assert.Equal(2, call.Points.Count);
        Assert.Contains(call.Points, p => p.MetricName == "ApplicationError");
        Assert.Contains(call.Points, p => p.MetricName == "DeliveryHeartbeat");
    }

    private static long EpochMs(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    private static string Json(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}