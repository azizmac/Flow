-- Запуск через psql в одноразовом контейнере описан в vector.md.
-- Таблицы создаются в pg_temp, расширение и DDL откатываются вместе с транзакцией.
\set ON_ERROR_STOP on
\timing on
BEGIN;
CREATE EXTENSION IF NOT EXISTS vector;
SELECT current_setting('server_version') AS postgres, extversion AS pgvector
FROM pg_extension WHERE extname = 'vector';
SET LOCAL max_parallel_maintenance_workers = 0;
SET LOCAL jit = off;
SET LOCAL maintenance_work_mem = '64MB';
SET LOCAL hnsw.ef_search = 100;
SET LOCAL hnsw.iterative_scan = relaxed_order;
SELECT setseed(0.42);

-- Независимые синтетические документы и запросы. Зависимость от i исключает общий initplan.
CREATE TEMP TABLE documents (id integer PRIMARY KEY, embedding halfvec(512) NOT NULL);
CREATE TEMP TABLE probes (LIKE documents);
INSERT INTO documents
SELECT i, ARRAY(SELECT (random() * 2 - 1 + i * 0)::real FROM generate_series(1, 512))::halfvec(512)
FROM generate_series(1, 5000) AS i;
INSERT INTO probes
SELECT i, ARRAY(SELECT (random() * 2 - 1 + i * 0)::real FROM generate_series(1, 512))::halfvec(512)
FROM generate_series(1, 50) AS i;
CREATE INDEX documents_cos ON documents USING hnsw (embedding halfvec_cosine_ops)
    WITH (m = 16, ef_construction = 64);
ANALYZE documents;
SELECT count(*) AS vectors, count(DISTINCT embedding::text) AS unique_vectors,
       pg_size_pretty(pg_table_size('pg_temp.documents')) AS heap,
       pg_size_pretty(pg_relation_size('pg_temp.documents_cos')) AS hnsw
FROM documents;

-- Планы контрольных запросов. Добавление нуля к расстоянию исключает приближённый индекс.
EXPLAIN (ANALYZE, BUFFERS)
SELECT id FROM documents ORDER BY embedding <=> (SELECT embedding FROM probes WHERE id = 1) LIMIT 10;
EXPLAIN (ANALYZE, BUFFERS)
SELECT id FROM documents ORDER BY (embedding <=> (SELECT embedding FROM probes WHERE id = 1)) + 0 LIMIT 10;

CREATE TEMP TABLE timings (exact_ms float8, hnsw_ms float8, recall float8);
DO $benchmark$
DECLARE
    probe halfvec(512);
    truth integer[];
    hits integer[];
    t0 timestamptz;
    t1 timestamptz;
    t2 timestamptz;
BEGIN
    FOR probe IN SELECT embedding FROM probes ORDER BY id LOOP
        t0 := clock_timestamp();
        truth := ARRAY(SELECT id FROM documents ORDER BY (embedding <=> probe) + 0 LIMIT 10);
        t1 := clock_timestamp();
        hits := ARRAY(SELECT id FROM documents ORDER BY embedding <=> probe LIMIT 10);
        t2 := clock_timestamp();
        IF cardinality(hits) <> 10 OR cardinality(truth) <> 10 THEN
            RAISE EXCEPTION 'Не удалось получить top-10';
        END IF;
        INSERT INTO timings SELECT extract(epoch FROM t1 - t0) * 1000, extract(epoch FROM t2 - t1) * 1000,
            (SELECT count(*) FROM unnest(hits) AS h WHERE h = ANY(truth)) / 10.0;
    END LOOP;
END
$benchmark$;
SELECT count(*) AS probes,
       round(percentile_cont(0.5) WITHIN GROUP (ORDER BY exact_ms)::numeric, 3) AS exact_p50_ms,
       round(percentile_cont(0.95) WITHIN GROUP (ORDER BY exact_ms)::numeric, 3) AS exact_p95_ms,
       round(percentile_cont(0.5) WITHIN GROUP (ORDER BY hnsw_ms)::numeric, 3) AS hnsw_p50_ms,
       round(percentile_cont(0.95) WITHIN GROUP (ORDER BY hnsw_ms)::numeric, 3) AS hnsw_p95_ms,
       round(avg(recall)::numeric, 3) AS recall_at_10
FROM timings;
ROLLBACK;
