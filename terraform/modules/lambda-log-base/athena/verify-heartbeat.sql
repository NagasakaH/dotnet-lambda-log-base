-- DeliveryHeartbeat だけを、投影した標準 timestamp の鮮度 10 分で照合する。
-- 試験 UUID で絞る場合は WHERE に correlationid = '<試験UUID>' を追加する。
-- 過去の再送と未来時刻は鮮度条件で除外し、固定 id や本文の単語では確認扱いにしない。

WITH events AS (
    SELECT
        from_unixtime(t.timestamp / 1000) AS event_time,
        t.timestamp,
        t.eventcode,
        t.correlationid,
        t.requestid
    FROM "REPLACE_WITH_GLUE_DATABASE".delivery_logs AS t
)
SELECT
    event_time,
    timestamp,
    eventcode,
    correlationid,
    requestid
FROM events
WHERE eventcode = 'DeliveryHeartbeat'
  AND event_time > current_timestamp - interval '10' minute
  AND event_time <= current_timestamp
ORDER BY event_time DESC;