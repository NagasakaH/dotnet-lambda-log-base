using System.Text.Json;
using SampleLambda;

namespace SampleLambda.Tests;

public class FunctionTests
{
    private static (Function Function, FakeLambdaLogger Logger) Create()
    {
        var logger = new FakeLambdaLogger();
        return (new Function(), logger);
    }

    [Theory]
    [InlineData("normal", "LogInformation", "SampleNormal")]
    [InlineData("error", "LogError", "SampleError")]
    [InlineData("critical", "LogCritical", "SampleCritical")]
    [InlineData("heartbeat", "LogInformation", "DeliveryHeartbeat")]
    public void KnownKinds_LogStructuredEventCodeAndReturnOk(string kind, string method, string eventCode)
    {
        var (function, logger) = Create();

        var result = function.FunctionHandler(Input.Kind(kind), new FakeLambdaContext(logger));

        Assert.Equal("OK", result);
        var call = Assert.Single(logger.Calls);
        Assert.Equal(method, call.Method);
        Assert.Equal("Event {eventCode} kind={kind}", call.Template);
        Assert.Equal(eventCode, Assert.IsType<string>(call.Args[0]));
        Assert.Equal(kind, Assert.IsType<string>(call.Args[1]));
    }

    [Theory]
    [InlineData("{\"kind\":\"ERROR\"}")]
    [InlineData("{\"kind\":\"Heartbeat\"}")]
    public void KindIsCaseInsensitive(string json)
    {
        var (function, logger) = Create();

        var result = function.FunctionHandler(Input.Raw(json), new FakeLambdaContext(logger));

        Assert.Equal("OK", result);
        Assert.Single(logger.Calls);
    }

    [Theory]
    [InlineData("{\"kind\":\"something-else\"}")]
    [InlineData("{\"foo\":\"bar\"}")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"error\"")]
    [InlineData("123")]
    public void UnknownOrMalformedInput_DoesNotThrowAndLogsUnknown(string json)
    {
        var (function, logger) = Create();

        var result = function.FunctionHandler(Input.Raw(json), new FakeLambdaContext(logger));

        Assert.Equal("OK", result);
        var call = Assert.Single(logger.Calls);
        Assert.Equal("LogInformation", call.Method);
        Assert.Equal("SampleUnknown", Assert.IsType<string>(call.Args[0]));
    }

    [Fact]
    public void ErrorAndCritical_ReturnNormallyWithoutThrowing()
    {
        var (function, logger) = Create();

        Assert.Equal("OK", function.FunctionHandler(Input.Kind("error"), new FakeLambdaContext(logger)));
        Assert.Equal("OK", function.FunctionHandler(Input.Kind("critical"), new FakeLambdaContext(logger)));
        Assert.Equal(2, logger.Calls.Count);
    }

    [Fact]
    public void Heartbeat_UsesDeliveryHeartbeatEventCode()
    {
        var (function, logger) = Create();

        function.FunctionHandler(Input.Kind("heartbeat"), new FakeLambdaContext(logger));

        var call = Assert.Single(logger.Calls);
        Assert.Equal("DeliveryHeartbeat", Assert.IsType<string>(call.Args[0]));
    }

    [Fact]
    public void ValidUuidId_IsNormalizedAndEmittedAsCorrelationId()
    {
        var (function, logger) = Create();

        var result = function.FunctionHandler(
            Input.WithId("heartbeat", "{3F2504E0-4F89-11D3-9A0C-0305E82C3301}"),
            new FakeLambdaContext(logger));

        Assert.Equal("OK", result);
        var call = Assert.Single(logger.Calls);
        Assert.Equal("Event {eventCode} kind={kind} correlationId={correlationId}", call.Template);
        Assert.Equal("DeliveryHeartbeat", Assert.IsType<string>(call.Args[0]));
        Assert.Equal("heartbeat", Assert.IsType<string>(call.Args[1]));
        // 大文字・波括弧の入力は小文字ハイフン区切りに正規化される。
        Assert.Equal("3f2504e0-4f89-11d3-9a0c-0305e82c3301", Assert.IsType<string>(call.Args[2]));
    }

    [Theory]
    [InlineData("not-a-uuid")]
    [InlineData("12345")]
    [InlineData("")]
    [InlineData("3f2504e0-4f89-11d3-9a0c")]
    public void InvalidId_IsNeverEmitted(string id)
    {
        var (function, logger) = Create();

        var result = function.FunctionHandler(Input.WithId("normal", id), new FakeLambdaContext(logger));

        Assert.Equal("OK", result);
        var call = Assert.Single(logger.Calls);
        Assert.Equal("Event {eventCode} kind={kind}", call.Template);
        Assert.Equal(2, call.Args.Length);
        Assert.DoesNotContain(id, call.Args.Select(a => a?.ToString()));
    }

    [Fact]
    public void NonStringId_IsNeverEmitted()
    {
        var (function, logger) = Create();

        function.FunctionHandler(Input.Raw("{\"kind\":\"error\",\"id\":123}"), new FakeLambdaContext(logger));

        var call = Assert.Single(logger.Calls);
        Assert.Equal("Event {eventCode} kind={kind}", call.Template);
        Assert.Equal("LogError", call.Method);
    }

    [Fact]
    public void NoArgumentConstructor_ExistsForLambdaRuntime()
    {
        Assert.NotNull(typeof(Function).GetConstructor(Type.EmptyTypes));
    }
}