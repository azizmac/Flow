-- Эскиз A1 для следующих этапов. Не входит в выполняемую миграцию AddAiContext.
-- Зависимости: существующие таблицы ядра, pgvector и ai_sessions.
CREATE EXTENSION IF NOT EXISTS vector;

CREATE TABLE ai_skills (
    id uuid PRIMARY KEY,
    name varchar(80) NOT NULL UNIQUE CHECK (name ~ '^[a-z][a-z0-9-]+$'),
    description varchar(500) NOT NULL CHECK (description LIKE 'Use when:%'),
    body_md text NOT NULL,
    version integer NOT NULL CHECK (version > 0),
    enabled boolean NOT NULL DEFAULT false,
    updated_at timestamptz NOT NULL
);

CREATE TABLE knowledge_items (
    id uuid PRIMARY KEY,
    board_id uuid NOT NULL REFERENCES "Boards"("Id") ON DELETE CASCADE,
    author_id uuid NOT NULL REFERENCES "Users"("Id"),
    task_id uuid REFERENCES "TaskItems"("Id") ON DELETE CASCADE,
    session_id uuid REFERENCES ai_sessions("Id") ON DELETE CASCADE,
    title varchar(250) NOT NULL,
    body_md text NOT NULL,
    source varchar(20) NOT NULL CHECK (source IN ('Manual','Task','Session','ExternalDoc')),
    source_ref text,
    tags text[] NOT NULL DEFAULT '{}',
    embedding halfvec(512),
    model_version varchar(160),
    updated_at timestamptz NOT NULL,
    CHECK (embedding IS NULL OR model_version IS NOT NULL),
    CHECK ((source = 'Task') = (task_id IS NOT NULL)),
    CHECK ((source = 'Session') = (session_id IS NOT NULL))
);
CREATE INDEX knowledge_board ON knowledge_items (board_id, author_id, updated_at);
CREATE INDEX knowledge_task ON knowledge_items (task_id);
CREATE INDEX knowledge_session ON knowledge_items (session_id);
CREATE INDEX knowledge_cosine ON knowledge_items USING hnsw (embedding halfvec_cosine_ops)
    WITH (m = 16, ef_construction = 64);

CREATE TABLE ai_artifacts (
    id uuid PRIMARY KEY,
    series_id uuid NOT NULL,
    board_id uuid NOT NULL REFERENCES "Boards"("Id") ON DELETE CASCADE,
    author_id uuid NOT NULL REFERENCES "Users"("Id"),
    task_id uuid REFERENCES "TaskItems"("Id") ON DELETE CASCADE,
    knowledge_id uuid REFERENCES knowledge_items(id) ON DELETE CASCADE,
    kind varchar(20) NOT NULL CHECK (kind IN ('Spec','Diagram','Decomposition')),
    version integer NOT NULL CHECK (version > 0),
    parent_artifact_id uuid,
    content text NOT NULL,
    status varchar(12) NOT NULL CHECK (status IN ('Draft','Reviewed','Applied')),
    created_at timestamptz NOT NULL,
    CHECK (num_nonnulls(task_id, knowledge_id) <= 1),
    CHECK (parent_artifact_id IS NULL OR parent_artifact_id <> id),
    UNIQUE (board_id, author_id, series_id, version),
    UNIQUE (board_id, author_id, id),
    FOREIGN KEY (board_id, author_id, parent_artifact_id)
        REFERENCES ai_artifacts (board_id, author_id, id)
);
CREATE INDEX artifact_parent ON ai_artifacts (parent_artifact_id);
CREATE INDEX artifact_task ON ai_artifacts (task_id);
CREATE INDEX artifact_knowledge ON ai_artifacts (knowledge_id);
