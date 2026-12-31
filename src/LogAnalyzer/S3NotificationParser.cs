using System.Text.Json;

namespace LogAnalyzer;

/// <summary>S3 通知の解釈失敗。黙って成功扱いせず、呼び出し側で SQS 失敗へ落とす。</summary>
public sealed class S3NotificationParseException : Exception
{
    public S3NotificationParseException(string message) : base(message)
    {
    }

    public S3NotificationParseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public static class S3NotificationParser
{
    /// <summary>
    /// SQS 本文の S3 通知を解釈する。
    /// <c>s3:TestEvent</c> の場合は空リスト（＝処理不要・成功）を返す。
    /// Records が 1 件でも不正なら例外にする（部分的に黙って捨てない）。
    /// </summary>
    public static IReadOnlyList<S3ObjectReference> Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new S3NotificationParseException("S3 notification body is empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new S3NotificationParseException("S3 notification body is not valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new S3NotificationParseException("S3 notification root is not a JSON object.");
            }

            // S3 テスト通知（s3:TestEvent）は処理対象がない正常系。
            if (root.TryGetProperty("Event", out var evt)
                && evt.ValueKind == JsonValueKind.String
                && string.Equals(evt.GetString(), "s3:TestEvent", StringComparison.Ordinal))
            {
                return Array.Empty<S3ObjectReference>();
            }

            if (!root.TryGetProperty("Records", out var records)
                || records.ValueKind != JsonValueKind.Array
                || records.GetArrayLength() == 0)
            {
                throw new S3NotificationParseException("S3 notification has no Records.");
            }

            var result = new List<S3ObjectReference>();
            foreach (var record in records.EnumerateArray())
            {
                result.Add(ParseRecord(record));
            }

            return result;
        }
    }

    private static S3ObjectReference ParseRecord(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object
            || !record.TryGetProperty("s3", out var s3)
            || s3.ValueKind != JsonValueKind.Object)
        {
            throw new S3NotificationParseException("S3 notification record has no 's3' object.");
        }

        var bucket = GetString(s3, "bucket", "name");
        var key = GetString(s3, "object", "key");
        if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key))
        {
            throw new S3NotificationParseException("S3 notification record is missing bucket name or object key.");
        }

        // S3 通知のキーは URL エンコードされ、空白は '+' で表される。
        return new S3ObjectReference(bucket, Uri.UnescapeDataString(key.Replace('+', ' ')));
    }

    private static string? GetString(JsonElement parent, string first, string second)
    {
        if (parent.TryGetProperty(first, out var child)
            && child.ValueKind == JsonValueKind.Object
            && child.TryGetProperty(second, out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }
}