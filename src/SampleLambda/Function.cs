using System.Text.Json;
using Amazon.Lambda.Core;

// Assembly attribute to enable the Lambda JSON input serializer
[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.SystemTextJson.DefaultLambdaJsonSerializer))]

namespace SampleLambda;

/// <summary>
/// 副作用のない確認専用サンプル関数。
/// Lambda 標準ランタイムのため公開引数なしコンストラクタを使い、
/// ハンドラ引数の <see cref="ILambdaContext.Logger"/> のみで標準構造化テンプレートを出力する。
/// timestamp / requestId は Lambda が自動付与する。入力 <c>kind</c> は
/// normal / error / critical / heartbeat のみ解釈し、それ以外・任意文字列でも
/// 例外を発生させない。error / critical はログのみで正常終了する。
/// 入力 <c>id</c> が正しい UUID の場合のみ、正規化した値を <c>{correlationId}</c>
/// として追加する。無効値は絶対に出力しない。
/// </summary>
public class Function
{
    // Lambda 標準ランタイムは公開引数なしコンストラクタ必須。
    public Function()
    {
    }

    public string FunctionHandler(JsonElement input, ILambdaContext context)
    {
        var kind = ParseKind(input);
        var correlationId = ParseCorrelationId(input);
        var logger = context.Logger;

        var (method, eventCode) = kind switch
        {
            "error" => ("error", "SampleError"),
            "critical" => ("critical", "SampleCritical"),
            "heartbeat" => ("information", "DeliveryHeartbeat"),
            "normal" => ("information", "SampleNormal"),
            _ => ("information", "SampleUnknown"),
        };

        var effectiveKind = kind == "unknown" ? "unknown" : kind;
        if (correlationId is not null)
        {
            const string template = "Event {eventCode} kind={kind} correlationId={correlationId}";
            switch (method)
            {
                case "error":
                    logger.LogError(template, eventCode, effectiveKind, correlationId);
                    break;
                case "critical":
                    logger.LogCritical(template, eventCode, effectiveKind, correlationId);
                    break;
                default:
                    logger.LogInformation(template, eventCode, effectiveKind, correlationId);
                    break;
            }
        }
        else
        {
            const string template = "Event {eventCode} kind={kind}";
            switch (method)
            {
                case "error":
                    logger.LogError(template, eventCode, effectiveKind);
                    break;
                case "critical":
                    logger.LogCritical(template, eventCode, effectiveKind);
                    break;
                default:
                    logger.LogInformation(template, eventCode, effectiveKind);
                    break;
            }
        }

        return "OK";
    }

    internal static string ParseKind(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("kind", out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            var value = prop.GetString();
            return value is not null && IsKnownKind(value) ? value.ToLowerInvariant() : "unknown";
        }

        return "unknown";
    }

    /// <summary>
    /// <c>id</c> が正しい UUID の場合のみ正規化（小文字・ハイフン区切り）した値を返す。
    /// 無効値・非文字列・欠落は null（出力しない）。
    /// </summary>
    internal static string? ParseCorrelationId(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("id", out var prop)
            && prop.ValueKind == JsonValueKind.String
            && Guid.TryParse(prop.GetString(), out var guid))
        {
            return guid.ToString();
        }

        return null;
    }

    private static bool IsKnownKind(string value) =>
        string.Equals(value, "normal", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "error", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "critical", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "heartbeat", StringComparison.OrdinalIgnoreCase);
}