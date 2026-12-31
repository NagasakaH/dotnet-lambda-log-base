using System.Text.Json;
using Amazon.Lambda.Core;

namespace SampleLambda.Tests;

public sealed record LogCall(string Method, string Template, object?[] Args);

public sealed class FakeLambdaLogger : ILambdaLogger
{
    public List<LogCall> Calls { get; } = new();

    public string LastLogEvent { get; set; } = string.Empty;

    public void Log(string message) => Calls.Add(new LogCall("Log", message, Array.Empty<object?>()));

    public void LogLine(string message) => Calls.Add(new LogCall("LogLine", message, Array.Empty<object?>()));

    public void Log(string message, params object[] args) =>
        Calls.Add(new LogCall("Log", message, args.Cast<object?>().ToArray()));

    public void LogDebug(string message) => Calls.Add(new LogCall("LogDebug", message, Array.Empty<object?>()));

    public void LogDebug(string message, params object[] args) =>
        Calls.Add(new LogCall("LogDebug", message, args.Cast<object?>().ToArray()));

    public void LogInformation(string message) =>
        Calls.Add(new LogCall("LogInformation", message, Array.Empty<object?>()));

    public void LogInformation(string message, params object[] args) =>
        Calls.Add(new LogCall("LogInformation", message, args.Cast<object?>().ToArray()));

    public void LogWarning(string message) => Calls.Add(new LogCall("LogWarning", message, Array.Empty<object?>()));

    public void LogWarning(string message, params object[] args) =>
        Calls.Add(new LogCall("LogWarning", message, args.Cast<object?>().ToArray()));

    public void LogError(string message) => Calls.Add(new LogCall("LogError", message, Array.Empty<object?>()));

    public void LogError(string message, params object[] args) =>
        Calls.Add(new LogCall("LogError", message, args.Cast<object?>().ToArray()));

    public void LogCritical(string message) => Calls.Add(new LogCall("LogCritical", message, Array.Empty<object?>()));

    public void LogCritical(string message, params object[] args) =>
        Calls.Add(new LogCall("LogCritical", message, args.Cast<object?>().ToArray()));

    public void LogTrace(string message) => Calls.Add(new LogCall("LogTrace", message, Array.Empty<object?>()));

    public void LogTrace(string message, params object[] args) =>
        Calls.Add(new LogCall("LogTrace", message, args.Cast<object?>().ToArray()));
}

public sealed class FakeLambdaContext : ILambdaContext
{
    public FakeLambdaContext(ILambdaLogger logger, string requestId = "test-request-id")
    {
        Logger = logger;
        AwsRequestId = requestId;
    }

    public string AwsRequestId { get; }
    public string FunctionName => "SampleLambda";
    public string FunctionVersion => "1";
    public string InvokedFunctionArn => "arn:aws:lambda:ap-northeast-1:123456789012:function:SampleLambda";
    public int MemoryLimitInMB => 128;
    public TimeSpan RemainingTime => TimeSpan.FromSeconds(30);
    public string LogGroupName => "/aws/lambda/SampleLambda";
    public string LogStreamName => "test-stream";
    public ILambdaLogger Logger { get; }
    public ICognitoIdentity? Identity => null;
    public IClientContext? ClientContext => null;
}

public static class Input
{
    public static JsonElement Kind(string kind)
    {
        using var doc = JsonDocument.Parse($"{{\"kind\":\"{kind}\"}}");
        return doc.RootElement.Clone();
    }

    public static JsonElement Raw(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static JsonElement WithId(string kind, string id) =>
        Raw($"{{\"kind\":\"{kind}\",\"id\":{JsonSerializer.Serialize(id)}}}");
}