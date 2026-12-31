-- 構造化 level が Error / Critical / Fatal の行だけを照合する。
-- 試験 UUID で絞る場合は WHERE に correlationid = '<試験UUID>' を追加する。
-- 本文の単語だけでは発報対象にせず、ログ本文や例外文は選択しない。

WITH events AS (
    SELECT
        from_unixtime(t.timestamp / 1000) AS event_time,
        upper(t.level) AS level,
        t.eventcode,
        t.correlationid,
        t.requestid,
        t.timestamp
    FROM "REPLACE_WITH_GLUE_DATABASE".delivery_logs AS t
)
SELECT
    event_time,
    timestamp,
    level,
    eventcode,
    correlationid,
    requestid
FROM events
WHERE level IN ('ERROR', 'CRITICAL', 'FATAL')
  AND event_time >= current_timestamp - interval '1' day
ORDER BY event_time DESC;