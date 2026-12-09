-- NPQ8: local view revision behaviour per area, from a pulled session (BPMD, PMD and PMD2 frames).
-- Mirrors session_report.py: per book (conn, wsSession, area, market, contract) a delta (isSnapshot = false) whose
-- previous revision is known is "ok" (+1), a "gap" (> +1) or "not_increasing" (<= previous). Snapshots only set the base.
-- Compact recordings (no "frame" field, Recording:CompactDeltas) are not covered: decode raw first.
-- Usage:  duckdb -c "SET VARIABLE session='D:/TestFolder/binary-api-azure/env=mt/host=azure/session=<s>'" -f npq8_revision_gaps.sql
WITH frames AS (
  SELECT seq, conn, wsSession, frame
  FROM read_ndjson(getvariable('session') || '/pmd*.ndjson*',
       columns = {seq: 'BIGINT', conn: 'VARCHAR', wsSession: 'VARCHAR', dir: 'VARCHAR', type: 'VARCHAR', frame: 'JSON'})
  WHERE dir = 'in' AND type = 'local_view'
), books AS (
  SELECT seq, conn, wsSession,
         frame->>'$.localView.deliveryAreaId' AS area,
         coalesce((frame->>'$.localView.isSnapshot')::BOOLEAN, false) AS snap,
         lv->>'$.marketType' AS market, lv->>'$.contractId' AS contract,
         coalesce((lv->>'$.revisionNo')::BIGINT, 0) AS rev
  FROM frames, UNNEST(json_transform(frame->'$.localView.localViews', '["JSON"]')) AS t(lv)
), steps AS (
  SELECT *, lag(rev) OVER (PARTITION BY conn, wsSession, area, market, contract ORDER BY seq) AS prev
  FROM books
)
SELECT conn, area,
       count(*) FILTER (WHERE snap) AS snapshot_books,
       count(*) FILTER (WHERE NOT snap AND prev IS NOT NULL AND rev = prev + 1) AS ok,
       count(*) FILTER (WHERE NOT snap AND prev IS NOT NULL AND rev > prev + 1) AS gaps,
       count(*) FILTER (WHERE NOT snap AND prev IS NOT NULL AND rev <= prev) AS not_increasing,
       min(seq) FILTER (WHERE NOT snap AND prev IS NOT NULL AND rev > prev + 1) AS first_gap_seq
FROM steps GROUP BY conn, area ORDER BY conn, area;
