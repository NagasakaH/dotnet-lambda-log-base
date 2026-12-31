-- 抽出済みの最小投影を照合する。timestamp は外側レコードのミリ秒。
-- 試験 UUID で絞る場合は WHERE に correlationid = '<試験UUID>' を追加する。
-- 読み取り専用。走査上限は Athena ワークグループで制御する。

WITH events AS (
    SELECT
        from_unixtime(t.timestamp / 1000) AS event_time,
        upper(t.level) AS level,
        t.eventcode,
        t.correlationid
    FROM "REPLACE_WITH_GLUE_DATABASE".delivery_logs AS t
)
SELECT
    date_trunc('hour', event_time) AS event_hour,
    level,
    eventcode,
    correlationid,
    count(*) AS event_count
FROM events
WHERE event_time >= current_timestamp - interval '1' day
GROUP BY 1, 2, 3, 4
ORDER BY 1, 2, 3, 4;