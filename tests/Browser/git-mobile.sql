-- Только для чистой временной базы в сценарии git-mobile.cjs.
DO $$
DECLARE
    owner_id uuid := (SELECT "Id" FROM "Users" WHERE "Username" = 'flowqa');
    bot_id uuid := '00000000-0000-0000-0000-00000000f10b';
    board_id uuid := 'f1020000-0000-0000-0000-000000000001';
    task_id uuid := 'f1020000-0000-0000-0000-000000000002';
    spec_id uuid := gen_random_uuid();
    initial_id uuid := gen_random_uuid();
    final_id uuid := gen_random_uuid();
    type_id uuid := gen_random_uuid();
    connection_id uuid := gen_random_uuid();
    repo_id uuid := gen_random_uuid();
    url text := 'https://git.example.invalid/flow/';
    untrusted text := '<b>текст</b> [тест](https://link.example.invalid)';
BEGIN
    IF current_database() <> 'flow_git_qa' OR owner_id IS NULL OR EXISTS (SELECT 1 FROM "Boards") THEN
        RAISE EXCEPTION 'Expected an empty QA database';
    END IF;
    INSERT INTO "Users" ("Id","Username","Email","FirstName","LastName","Status","CreatedAt")
        VALUES (bot_id,'flow-bot','flow-bot@example.invalid','Flow','Bot',2,now());
    INSERT INTO "Boards" ("Id","Key","Name","CreatedAt","NextTaskNumber")
        VALUES (board_id,'PROJ','Стенд Git',now(),3),
               (gen_random_uuid(),'TEST','Другой проект',now(),1);
    INSERT INTO "Statuses" ("Id","BoardId","Name","SortOrder","IsInitial","IsFinal","Type")
        VALUES (initial_id,board_id,'Новая',0,true,false,0), (final_id,board_id,'Готово',1,false,true,3);
    INSERT INTO "TaskTypes" ("Id","BoardId","Name","Kind","SortOrder","IsDefault","IsArchived")
        VALUES (type_id,board_id,'Задача',2,0,true,false);
    INSERT INTO "TaskItems" ("Id","BoardId","Code","Title","StatusId","CreatedAt","TypeId","UpdatedAt","Rank")
        VALUES (task_id,board_id,'PROJ-1','Тест задачи',initial_id,now(),type_id,now(),'a0'),
               (gen_random_uuid(),board_id,'PROJ-2','Готовая задача',final_id,now(),type_id,now(),'a1');
    INSERT INTO "ai_artifacts" ("Id","DocumentId","BoardId","ActorId","Version","Title","Markdown","Sources","Remarks","Model","Template","CreatedAt")
        VALUES (spec_id,spec_id,board_id,owner_id,1,'ТЗ проекта',E'# ТЗ проекта\n\n## Приёмка\n\nПроверить переход.', '[]','[]','qa','spec-local-v1',now() - interval '1 minute');
    INSERT INTO "ai_artifacts" ("Id","DocumentId","BoardId","ActorId","ParentId","Version","Title","Markdown","Sources","Remarks","Model","Template","CreatedAt")
        VALUES (gen_random_uuid(),spec_id,board_id,owner_id,spec_id,2,'ТЗ проекта с уточнениями',
            E'# ТЗ проекта с уточнениями\n\n## Проверка истории\n\nПроверить код заявки ' || repeat('ABC123', 15) || '.',
            '[]','[]','qa','spec-local-v1',now());
    UPDATE "TaskItems" SET "Description" = format('[ТЗ v1, раздел 2](/boards/%s/specs/%s#section-2)', board_id, spec_id)
        WHERE "Id" = task_id;
    INSERT INTO "GitHostConnections" ("Id","Provider","Name","SecretProtected","CreatedById","CreatedAt")
        VALUES (connection_id,0,'QA','unused',owner_id,now());
    INSERT INTO "GitRepositories" ("Id","ConnectionId","ExternalId","FullName","WebUrl","DefaultBranch","WebhookSecretProtected","IsActive","CreatedAt")
        VALUES (repo_id,connection_id,'101','qa/flow',url,'main','unused',true,now());
    INSERT INTO "GitRepositoryBoards" ("RepositoryId","BoardId","CreatedById","CreatedAt")
        VALUES (repo_id,board_id,owner_id,now());
    INSERT INTO "GitIntegrationJobs" ("Id","RepositoryId","DeliveryId","Event","ReceivedAt","Status","Attempts","NextAttemptAt","Payload","LastError")
        VALUES (gen_random_uuid(),repo_id,'failed','push',now(),2,8,now(),'{}','Сбой тестовой доставки'),
               (gen_random_uuid(),repo_id,'ok','pull_request',now(),1,1,now(),'{}',null);
    INSERT INTO "GitDevelopmentLinks" ("Id","TaskId","RepositoryId","Kind","ExternalId","Url","Title","State","AuthorLogin","SourceBranch","TargetBranch","OccurredAt","UpdatedAt")
        VALUES (gen_random_uuid(),task_id,repo_id,2,'42',url||'pull/42','Orchid '||untrusted,0,'dev','PROJ-1-demo','main',now(),now()),
               (gen_random_uuid(),task_id,repo_id,0,'PROJ-1-demo',url||'tree/PROJ-1-demo','',0,'dev',null,null,now(),now()),
               (gen_random_uuid(),(SELECT "Id" FROM "TaskItems" WHERE "Code"='PROJ-2'),repo_id,2,'43',url||'pull/43','Orchid готово',2,'dev','PROJ-2-done','main',now(),now());
    INSERT INTO "GitDevelopmentLinks" ("Id","TaskId","RepositoryId","Kind","ExternalId","Url","Title","AuthorLogin","OccurredAt","UpdatedAt")
        SELECT gen_random_uuid(),task_id,repo_id,1,'a1b2c3'||i||'0',url||'commit/a1b2c3'||i||'0','Lotus '||i||' '||untrusted,'dev',now()+i*interval '1 second',now()
        FROM generate_series(1,7) AS i;
    INSERT INTO "TaskActivities" ("Id","TaskId","ActorId","Type","OldValue","NewValue","CreatedAt","Source","SourceUrl")
        VALUES (gen_random_uuid(),task_id,bot_id,3,final_id::text,initial_id::text,now(),'PR #42',url||'pull/42');
    INSERT INTO "SearchIndexQueue" ("Id","SourceType","SourceId","Operation","Priority","EnqueuedAt","AttemptCount","NextAttemptAt")
        SELECT gen_random_uuid(),6,"Id",1,1,now(),0,now() FROM "GitDevelopmentLinks" WHERE "Kind" <> 0;
END
$$;
