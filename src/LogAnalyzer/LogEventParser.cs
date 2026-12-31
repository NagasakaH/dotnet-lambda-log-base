using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ZstdSharp;

namespace LogAnalyzer;

/// <summary>S3 本文の展開・形式異常。呼び出し側で SQS 失敗へ落とす。</summary>
public sealed class LogParseException : Exception
{
    public LogParseException(string message) : base(message)
    {
    }

    public LogParseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed record LogParseResult(IReadOnlyList<ParsedLogEvent> Events, bool HadFormatError);

/// <summary>
/// S3 に届いたログ本文（Zstandard / gzip / 非圧縮、改行区切り JSON）を解析する純粋ロジック。
/// 対応形式:
/// <list type="bullet">
/// <item>標準 JSON 行: <c>{"timestamp":...,"level":...,"eventCode":...,"message":...}</c></item>
/// <item>CloudWatch 配信形式: <c>logEvents[].message</c> 内の JSON（入れ子）</item>
/// <item>メタデータ（外側）と message 文字列の組</item>
/// </list>
/// 外側に構造化フィールド（level / eventCode / timestamp / requestId）がある場合は
/// message 内の任意 JSON で上書きしない。内側の Error や Heartbeat で誤通知しない。
/// 本文中の「error」という単語は判定に使わない。
/// </summary>
public static class LogEventParser
{
    private const int MaxNestingDepth = 3;

    public static LogParseResult Parse(byte[] content, long maxDecompressedBytes)
    {
        if (content.Length == 0)
        {
            // 空本文は黙って成功させず、形式異常として扱う。
            return new LogParseResult(Array.Empty<ParsedLogEvent>(), HadFormatError: true);
        }

        var text = DecompressToText(content, maxDecompressedBytes);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new LogParseResult(Array.Empty<ParsedLogEvent>(), HadFormatError: true);
        }

        var events = new List<ParsedLogEvent>();
        var hadFormatError = false;

        // 複数行にまたがる単一ドキュメント（整形済みエンベロープ等）は全体で試す。
        try
        {
            using var whole = JsonDocument.Parse(text);
            if (whole.RootElement.ValueKind == JsonValueKind.Object)
            {
                try
                {
                    Extract(whole.RootElement, events, depth: 0);
                }
                catch (LogParseException)
                {
                    hadFormatError = true;
                }

                return new LogParseResult(events, hadFormatError);
            }
        }
        catch (JsonException)
        {
            // 改行区切り JSON として行単位で処理する。
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                Extract(document.RootElement, events, depth: 0);
            }
            catch (LogParseException)
            {
                // 無効なエンベロープは他行を巻き込まず、形式異常として記録する。
                hadFormatError = true;
            }
            catch (JsonException)
            {
                hadFormatError = true;
            }
        }

        return new LogParseResult(events, hadFormatError);
    }

    private static string DecompressToText(byte[] content, long maxDecompressedBytes)
    {
        using var rawInput = new MemoryStream(content, writable: false);
        Stream input = rawInput;
        if (IsZstdFrame(content))
        {
            // checkEndOfStream を有効にし、切り詰めや末尾の不正データも失敗扱いにする。
            // DecompressionStream は連結フレームも順に展開する。
            input = new DecompressionStream(rawInput, checkEndOfStream: true, leaveOpen: false);
        }
        else if (content.Length >= 2 && content[0] == 0x1F && content[1] == 0x8B)
        {
            input = new GZipStream(rawInput, CompressionMode.Decompress);
        }

        try
        {
            using (input)
            using (var output = new MemoryStream())
            {
                var buffer = new byte[8192];
                long total = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > maxDecompressedBytes)
                    {
                        throw new LogParseException(
                            $"Decompressed log object exceeds the size limit of {maxDecompressedBytes} bytes.");
                    }

                    output.Write(buffer, 0, read);
                }

                return Encoding.UTF8.GetString(output.ToArray());
            }
        }
        catch (LogParseException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ZstdException or IOException or InvalidDataException)
        {
            // 圧縮形式の破損・切断は、部分的なログを成功扱いにしない。
            throw new LogParseException("Log object is not valid compressed data.", ex);
        }
    }

    private static bool IsZstdFrame(byte[] content) =>
        content.Length >= 4
        && content[0] == 0x28
        && content[1] == 0xB5
        && content[2] == 0x2F
        && content[3] == 0xFD;

    private static void Extract(JsonElement element, List<ParsedLogEvent> events, int depth)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new LogParseException("Log line is not a JSON object.");
        }

        // CONTROL_MESSAGE は正常スキップ（形式異常にしない）。
        if (string.Equals(GetString(element, "messageType"), "CONTROL_MESSAGE", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (element.TryGetProperty("logEvents", out var logEvents))
        {
            if (logEvents.ValueKind != JsonValueKind.Array)
            {
                throw new LogParseException("Envelope 'logEvents' is not an array.");
            }

            foreach (var entry in logEvents.EnumerateArray())
            {
                ExtractLogEventEntry(entry, events, depth);
            }

            return;
        }

        ExtractWithFallback(element, fallback: null, events, depth);
    }

    private static void ExtractLogEventEntry(JsonElement entry, List<ParsedLogEvent> events, int depth)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new LogParseException("Envelope 'logEvents' entry is not a JSON object.");
        }

        if (!entry.TryGetProperty("message", out var messageProp)
            || messageProp.ValueKind != JsonValueKind.String)
        {
            throw new LogParseException("Envelope 'logEvents' entry has no string 'message'.");
        }

        var message = messageProp.GetString() ?? string.Empty;
        if (IsPlatformMessage(message))
        {
            // Lambda platform レコード（START / END / REPORT）は正常スキップ。
            return;
        }

        var fallback = new ParsedLogEvent(
            Timestamp: TryParseTimestamp(entry),
            Level: null,
            EventCode: null,
            RequestId: null,
            Message: null,
            SourceId: GetString(entry, "id"));

        // message が JSON なら内側を解析する。外側の timestamp / id を補完として渡す。
        if (depth < MaxNestingDepth && TryParseJson(message) is { } inner)
        {
            using (inner)
            {
                if (inner.RootElement.ValueKind == JsonValueKind.Object)
                {
                    ExtractWithFallback(inner.RootElement, fallback, events, depth + 1);
                    return;
                }
            }
        }

        events.Add(fallback with { Message = message });
    }

    /// <summary>
    /// message が JSON の場合は内側へ再帰し、外側の構造化フィールドを fallback として伝える。
    /// 最終イベントは「現在の要素優先、欠けているものだけ fallback」で作る。
    /// つまり外側に level / eventCode がある場合は内側で上書きしない。
    /// </summary>
    private static void ExtractWithFallback(
        JsonElement element,
        ParsedLogEvent? fallback,
        List<ParsedLogEvent> events,
        int depth)
    {
        if (element.TryGetProperty("message", out var messageProp)
            && messageProp.ValueKind == JsonValueKind.String
            && depth < MaxNestingDepth
            && TryParseJson(messageProp.GetString()) is { } inner)
        {
            using (inner)
            {
                if (inner.RootElement.ValueKind == JsonValueKind.Object)
                {
                    // 現在の要素を新しい fallback として内側へ渡す（外側優先）。
                    ExtractWithFallback(inner.RootElement, CombineFallback(fallback, element), events, depth + 1);
                    return;
                }
            }
        }

        events.Add(CombineFallback(fallback, element));
    }

    private static ParsedLogEvent CombineFallback(ParsedLogEvent? fallback, JsonElement element)
    {
        var current = new ParsedLogEvent(
            Timestamp: TryParseTimestamp(element),
            Level: ParseLevel(element),
            EventCode: GetString(element, "eventCode") ?? GetString(element, "event_code"),
            RequestId: GetString(element, "requestId") ?? GetString(element, "request_id"),
            Message: GetString(element, "message"),
            SourceId: GetString(element, "id"));

        if (fallback is null)
        {
            return current;
        }

        // 外側（fallback）に level がある場合はそのレコードで構造化解析を確定する。
        // message 内の任意 JSON の level / eventCode（DeliveryHeartbeat 含む）を
        // 外側の eventCode が無くても採用しない。
        if (fallback.Level is not null)
        {
            return current with
            {
                Timestamp = fallback.Timestamp ?? current.Timestamp,
                Level = fallback.Level,
                EventCode = fallback.EventCode,
                RequestId = fallback.RequestId ?? current.RequestId,
                SourceId = fallback.SourceId ?? current.SourceId,
            };
        }

        return current with
        {
            Timestamp = fallback.Timestamp ?? current.Timestamp,
            Level = current.Level ?? fallback.Level,
            EventCode = fallback.EventCode ?? current.EventCode,
            RequestId = fallback.RequestId ?? current.RequestId,
            SourceId = fallback.SourceId ?? current.SourceId,
        };
    }

    private static bool IsPlatformMessage(string message)
    {
        return message.StartsWith("START ", StringComparison.Ordinal)
            || message.StartsWith("END ", StringComparison.Ordinal)
            || message.StartsWith("REPORT ", StringComparison.Ordinal);
    }

    private static string? ParseLevel(JsonElement element)
    {
        if (!element.TryGetProperty("level", out var level))
        {
            return null;
        }

        return level.ValueKind switch
        {
            JsonValueKind.String => level.GetString(),
            JsonValueKind.Number when level.TryGetInt32(out var numeric) => numeric switch
            {
                0 => "Trace",
                1 => "Debug",
                2 => "Information",
                3 => "Warning",
                4 => "Error",
                5 => "Critical",
                _ => null,
            },
            _ => null,
        };
    }

    private static DateTimeOffset? TryParseTimestamp(JsonElement element)
    {
        if (!element.TryGetProperty("timestamp", out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => ParseTimestampString(value.GetString()),
            JsonValueKind.Number when value.TryGetInt64(out var epochMs) => DateTimeOffset.FromUnixTimeMilliseconds(epochMs),
            _ => null,
        };
    }

    private static DateTimeOffset? ParseTimestampString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static JsonDocument? TryParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.TrimStart()[0] != '{')
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}