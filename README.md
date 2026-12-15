<picture>
  <source media="(prefers-color-scheme: dark)" srcset="src/Flow.Client/wwwroot/brand/logo-inverse.svg">
  <img src="src/Flow.Client/wwwroot/brand/logo.svg" alt="Flow" height="44">
</picture>

English · [Русский](README.ru.md)

A project task tracker built on .NET 10: backend, authentication and a Blazor Interactive Server interface hosted together by Flow.Api. The whole stack starts with a single Docker command.

## What it is for

Flow tracks a team's work: projects (boards) with their own status sets, tasks with human-readable codes (`FLOW-12`), assignees, roles and access rules. Everything runs on your own infrastructure — no external services required.

OpenCode answers questions about repository code and reviews task requirements. Projects default to a local model. Project administrators can opt into a subscription, which sends questions, task descriptions and code snippets to an external provider. Plans for team knowledge, specifications and task decomposition are tracked in [#1](https://github.com/azizmac/Flow/issues/1) and [#5](https://github.com/azizmac/Flow/issues/5).

## What works today

- **Projects and tasks.** A board with a key (`^[A-Z][A-Z0-9]{1,9}$`), four default statuses, tasks coded `KEY-N`, assignment, filtering by assignee.
- **Users.** Profiles (name, contacts, external links), `Invited / Active / Deactivated` states, search and autocomplete.
- **Roles and permissions.** `Reader → Member → Developer → Admin → Owner`; the permission matrix is enforced on the server, and the client hides actions the current user cannot perform. A "last Owner" rule prevents locking the instance out of administration.
- **Task timeline.** Markdown comments with `@mentions` (a GitHub-style editor with preview and toolbar) and a change log: title, description, status, assignee, due date, deleted comments. Due dates with overdue highlighting.
- **Authentication.** The `Flow.Auth` module is hosted by `Flow.Api`: ASP.NET Core Identity with BCrypt and OpenIddict (authorization code + PKCE, refresh, client credentials). The interface uses a cookie session; the JSON API validates Bearer JWTs locally. The initial password must be changed at first sign-in.
- **Attachments.** Files on a task: stored in S3-compatible storage, size and type limits, downloads only over an authorised request. Listing, upload, image previews and deletion live in the task card and the drawer. A file can be dropped onto the card or straight into a comment (screenshots paste from the clipboard too): it is attached to the task, and the text gets an inline image or a download link.
- **Search.** Hybrid vector and full-text search over tasks, comments, projects, people and the contents of attached files (PDF, docx, xlsx, pptx, plain text) on pgvector: it finds by meaning, not by substring. A sidebar box with live suggestions and a results page with filters; the index is updated in the same transaction as the edit.
- **Interface.** A Flow.Client Razor component library using Blazor Interactive Server and the MudBlazor UI kit, hosted by Flow.Api: the dark Flow theme, a task list with server-side sorting across six fields and paging, a task drawer, keyboard shortcuts and full keyboard navigation, a CodeMirror Markdown editor. Aimed at desktops and laptops (1280 px and up); the sidebar collapses to icons on narrow screens.
- **Infrastructure.** PostgreSQL 16, EF Core, migrations applied on backend startup. Build, tests and image publishing run in GitHub Actions.

![Tasks of a project](docs/images/board.png)

![Task timeline](docs/images/task-timeline.png)

## Roadmap

Done:

- [x] Boards, statuses, tasks, task codes
- [x] User profiles and external links
- [x] Roles, user states, permission matrix
- [x] OpenIddict authentication module, OIDC sign-in from the client
- [x] Mandatory initial password change
- [x] Whole stack in Docker with one command, CI building and publishing images
- [x] Comments, change log and Markdown editor on a task, due dates
- [x] Vector search: pgvector index, Qwen3 embedder, hybrid ranking with RRF and search in the UI (stages 1-5 of `docs/TZ_search_vector.md`)

Next — the `Flow.AI` subsystem ([#5](https://github.com/azizmac/Flow/issues/5), [#1](https://github.com/azizmac/Flow/issues/1)):

- [ ] **Phase A. Context storage design** — schema for memory, skills, sessions, knowledge base and artifacts; memory budgeting and consolidation; session history compression; pgvector on the existing PostgreSQL
- [ ] **Phase B. Integration spike** — pick an LLM and embedding provider, build a vertical slice of `POST /ai/chat` with memory and history, prototype skill trigger matching
- [ ] **Phase C. Specifications and diagrams** — a draft → decompose → critique → apply loop with versioned artifacts and task creation on a board; generating and reading draw.io diagrams, rendering them in the client

Every write performed by the AI goes through human confirmation: draft, confirm, then persist.

## Running it

Install Docker with Compose and, for the shell script, OpenSSL. If you already have this revision on another computer, open the repository and run just the start command. [Setup on another computer](docs/OpenCode_setup.md) covers model selection and signing in again.

```bash
git clone https://github.com/azizmac/Flow.git
cd Flow
sh docker/up.sh                                  # network and volumes, then data and application
```

On Windows, run `powershell -ExecutionPolicy Bypass -File docker/up.ps1`. The start script creates a missing `.env` with two random passwords. If the file exists, check `BOOTSTRAP_PASSWORD` and `OPENCODE_SERVER_PASSWORD`. Each enabled service needs its own secret of at least 16 characters. For a manual start with the bundled server, first create `.env` from the template and set both passwords, then run these commands.

```bash
sh docker/data/init-env.sh                       # once: shared network and data volumes
docker compose -f docker-compose.data.yml up -d  # PostgreSQL, S3 and OpenCode
docker compose up -d --build                     # application
```

The first build takes a few minutes. Once the containers are up, Flow is at http://localhost:8080 — continue with "First sign-in" below. There is no separate frontend on port 5016.

Services: interface, JSON API (`/api`) and authentication :8080, OpenCode :4096, PostgreSQL :5432, S3-compatible storage :9000 with its console on :9001. Ports and the bootstrap user's credentials come from `.env`, which is not tracked in git — the same file feeds both stacks. If a local PostgreSQL already holds port 5432, set `POSTGRES_PORT=5433`. On Windows, run `docker/data/init-env.ps1` instead of the shell script.

Choose the model and synchronize a repository in project settings with `ManageGit`. Questions and task reviews require `RunAgent`. Check the answer on `/agents/test`. Sign in to OpenCode CLI v2 again on each new computer. The [setup guide](docs/OpenCode_setup.md) uses `openai/gpt-6-astra` as an example for subscriptions that include this model.

Token-signing certificates are generated on first start. Migrations create one `flow` database layout: core tables in the `public` schema and Identity/OpenIddict tables in `auth`. The two stacks start in any order: the backend waits for the database when necessary (`Startup:DatabaseWaitTimeoutSeconds`, 60 s by default).

### The start script

`docker/up.sh` (and its Windows twin `docker/up.ps1`) is the same three commands in the right order, because Compose has no `depends_on` across projects and the data stack has to come up separately. Step by step:

1. The script creates **`.env`** only if it is missing. Existing settings are preserved.
2. **`docker/data/init-env.sh`** — the shared `flow-network`, the internal `flow-opencode` network and the external `flow-postgres-data`, `flow-minio-data`, `flow-models-data`, `flow-repository-workspaces` volumes. `DATA_ROOT` puts the volumes on a directory of your choice: `DATA_ROOT=/mnt/flow sh docker/up.sh` (only honoured when the volumes are created).
3. **Data services** include PostgreSQL and S3. The script starts OpenCode and its proxy when the agent is enabled with the default URL.
4. **Application stack** — `docker compose up -d --build`: one api service hosting authentication and the server-rendered client.

| Flag | What it does |
|---|---|
| *none* | brings everything up, rebuilding the application images |
| `--no-build` (`-NoBuild` in PowerShell) | skips the rebuild — a fast restart on unchanged code |
| `--help` | the short usage text from the script header |

Every step is idempotent: an existing network, volumes and `.env` are left alone, and running containers are not needlessly recreated. So the same `sh docker/up.sh` both sets the project up from scratch and updates it after a `git pull`.

For external databases/storage, set `POSTGRES_HOST` and `S3_ENDPOINT` in `.env`, create the shared network and volumes with init, then bring up the application — `docker compose up -d --build`. The agent still requires an available OpenCode server; to run it separately, use `docker compose -f docker-compose.data.yml up -d opencode`.

In Rider, prepare `.env` with both passwords and run `Flow (init Windows)` or `Flow (init Linux/macOS)` before the first start. `Flow (data stack)` starts infrastructure including OpenCode, `Flow (full stack)` then starts the application, and `Flow Only` starts only the application on an existing data stack. `Flow Only` uses the Debug overlay; choose Debug rather than Run to attach the debugger. Init is not called automatically by the stack configurations.

### Two stacks, and why

Data and the OpenCode service live in the `flow-data` Compose project. PostgreSQL, S3 and repository workspaces use external volumes, so `docker compose down -v` in the application stack cannot touch them — it only drops the Auth module's keys and certificates, which are recreated on the next start. Only Flow.Api accesses checkouts in `flow-repository-workspaces`. OpenCode receives selected snippets without a repository mount.

| What you want | Command |
|---|---|
| Update the application | `docker compose up -d --build` |
| Reset the application, keep the data | `docker compose down -v && docker compose up -d` |
| Stop the data stack (data stays) | `docker compose -f docker-compose.data.yml down` |
| Delete the data, deliberately | `docker compose -f docker-compose.data.yml down` then `docker volume rm flow-postgres-data flow-minio-data` |

To keep the data somewhere specific, create the volumes with `DATA_ROOT=/mnt/flow sh docker/data/init-env.sh`. To use a managed PostgreSQL or an external S3, point `POSTGRES_HOST` and `S3_ENDPOINT` at them in `.env` and skip the local postgres/s3 services. The agent still needs an available OpenCode server with an empty workspace.

### Backups

```bash
# one-off backup into ./backups/<timestamp>
docker compose -f docker-compose.data.yml --profile backup run --rm backup /scripts/backup.sh

# scheduled: BACKUP_CRON (03:00 daily), keeping BACKUP_KEEP copies
docker compose -f docker-compose.data.yml --profile backup up -d

# restore; stop the application first, and `stop s3` for the objects
docker compose -f docker-compose.data.yml --profile backup run --rm backup \
    /scripts/restore.sh 2026-09-11T03-00-00 --yes
```

### Search: index and embeddings

Hybrid search over tasks, comments, projects, people and the contents of attachments
(`docs/TZ_search_vector.md`): vectors plus full text, merged with RRF, with highlighting. Postgres runs
the `pgvector/pgvector:pg16` image (same data, same volumes); the `vector` extension comes with a migration.

Three models in two services of the `ai` profile in the data stack. Both text models live in one
`llama-server` running in router mode: it serves them on one port and picks one by the `model` field of
the request, loading a model only when something asks for it. Which models it serves and how is
`docker/ai/models.ini`.

| Model | What it adds | Service | Hardware |
|---|---|---|---|
| `Qwen3-Embedding-0.6B` (llama.cpp) | search by meaning rather than by substring | `ai`, port 8081 | CPU is enough |
| `bge-reranker-v2-m3` (llama.cpp) | the second ranking stage, the "Точнее" toggle | `ai`, port 8081 | CPU is enough |
| `Qwen3-VL-Embedding-2B` (llama.cpp, GGUF + mmproj) | search over images and scans, no OCR | `ai`, port 8081 — same router as the text models | off by default: 1.5 GB of extra weights |

With an NVIDIA card, add the hardware overlay so the text service uses the CUDA build of the same image:
`docker compose -f docker-compose.data.yml -f docker/ai/nvidia.yml --profile ai up -d`.

From scratch on a new machine:

```bash
sh docker/up.sh                                                 # creates a missing .env and starts Flow
sh docker/data/pull-models.sh                                   # embedder and reranker weights, ~1.2 GB
docker compose -f docker-compose.data.yml --profile ai up -d    # the models
docker compose up -d --build                                    # the application
```

The same steps on Windows, via `init-env.ps1` and `pull-models.ps1`:

```powershell
powershell -ExecutionPolicy Bypass -File docker/data/init-env.ps1
powershell -ExecutionPolicy Bypass -File docker/data/pull-models.ps1
```

Weights are the only thing that does not ship with the images: `pull-models.sh` puts two GGUF files into
the `flow-models-data` volume (names must match `EMBEDDINGS_MODEL_FILE` and `RERANKER_MODEL_FILE`), skips
what is already there and re-downloads with `--force`. The visual model is not part of the default set —
it is only needed with `VISION_ENABLED=true`, and it is another 1.5 GB: `pull-models.sh vision` puts its
weights next to the others, plus the separate projector weights (`mmproj`) without which the model accepts
text only. `MODELS_ROOT` picks the volume location: weights usually live away from
the data, since they are not backed up and get reused between installations.

Flags belong in `.env`, not in a command prefix: a prefix lasts for one run, and `docker compose up -d`
recreates the `api` container — the setting silently falls back to its default.

| Flag | Default | What it turns off |
|---|---|---|
| `SEARCH_ENABLED` | `true` | search entirely: no endpoints, no queue, no worker |
| `EMBEDDINGS_ENABLED` | `true` | **smart search**: no vectors, no images, no reranker — words only |
| `VISION_ENABLED` | `false` | the visual half (images and scans) |
| `RERANK_ENABLED` | `false` | the second stage and the "Точнее" toggle |

After the first start the index has to be filled once — `POST /search/reindex` as Owner; after that it
maintains itself.

No GPU: leave `VISION_ENABLED` at `false` — the visual half is the only part that really needs a card.
The second stage runs on CPU too: on an i9-14900KF the shipped window takes 8.5 s and ranks correctly.
The old "tens of seconds on CPU" verdict was computed for a different model and a window of 25 pairs.
The time is linear in text volume, so `MaxDocumentChars` and `TopN` are the levers — thread count is not,
it barely moves. No models at all:
`EMBEDDINGS_ENABLED=false` — search works by words, indexing keeps writing chunks
without vectors, and once a model shows up Flow.Api queues those sources on startup and the vectors fill
in. If the model runs on another machine, skip the `ai` profile entirely and point
`EMBEDDINGS_QUERY_ENDPOINT` and `EMBEDDINGS_INDEXING_ENDPOINT` at it.

The second stage tells "export crashes" apart from "add CSV export": a cross-encoder reorders the first
page of results, adding about a second to the request. The first request after the service starts is
slower than the rest — the model is warming up.

The visual half puts the frame and the query text into one space, so a screenshot is found by a
description of what is on it, without OCR. An image gets a second chunk under its own model version, and a
query searches both halves at once. Scans go there too: a PDF with no extractable text is indexed page by
page (the first three by default). The visual model lives in the same `ai` service as the text ones — a third
preset section with an `mmproj` key — and answers on the same port: the `llama-server` router tells models
apart by the `model` field in the request body. The request shape for images is its own, not OpenAI-style:
a media marker holds the frame's place in the prompt, and the server hands that marker out at `/props`,
regenerating it on every model start.

After that the index fills itself: every edit of a task, comment, project or person is queued in the same
transaction as the edit, and a background worker computes the vectors. Endpoints:

| Method | Path | Who | What for |
|---|---|---|---|
| `GET` | `/search?q=…` | any role | Hybrid search: vectors plus full text, merged with RRF, with highlighting |
| `GET` | `/search/status` | Admin, Owner | Queue size, stuck entries, chunk counts per type, model version, embedder availability |
| `POST` | `/search/reindex` | Owner | Queue everything (or one project / selected source types) — on first enable and after a model change |

Search parameters: `types` (`task,comment,board,user`), `boardId`, `includeArchived` (closed tasks are hidden by
default), `mode` (`hybrid`, `semantic`, `text` — for debugging relevance), `limit` and `offset`. With the model
unavailable the request still succeeds: the full-text half answers and the response is flagged `degraded: true`.

Part of the query is parsed without the model: `@ivanov` and `мои` ("mine") filter by assignee, `PROJ-142` jumps
straight to the task, plus `проект:DBACK` (project), `статус:в работе` (status), `просроченные` (overdue) and
`за неделю` (last week). Recognised filters are shown as chips and the rest of the line goes to normal search.
Alongside it, `GET /tasks/{id}/similar` returns similar tasks from the task's own vector, with no model call —
in the UI that is the "Похожие задачи" block on the task card and in the create form.

In the UI search is a box in the sidebar (suggestions as you type, grouped by type) and a `/search` page
with filters, match highlighting and pagination.

### Coming from a single-stack checkout

Volumes were renamed, so an existing deployment has to move its data over once:

```bash
docker compose down
sh docker/data/init-env.sh
docker run --rm -v flow_postgres-data:/from -v flow-postgres-data:/to alpine \
    sh -c 'cd /from && cp -a . /to'
docker run --rm -v flow_minio-data:/from -v flow-minio-data:/to alpine \
    sh -c 'cd /from && cp -a . /to'
docker compose -f docker-compose.data.yml up -d
docker compose up -d
```

Check `docker compose -f docker-compose.data.yml logs postgres` and sign in before removing the old volumes (`docker volume rm flow_postgres-data flow_minio-data`).

## First sign-in

The first start creates a bootstrap user — the single account every other account is created from:

| | |
|---|---|
| Login | `admin` (the email `admin@flow.com` works too) |
| Password | The value of `BOOTSTRAP_PASSWORD` in `.env` |
| Role | Owner: full rights over projects, people and roles |

For a new owner, `BOOTSTRAP_USERNAME` and `BOOTSTRAP_EMAIL` set the login and email. On upgrade outside Development, Flow replaces the legacy default password `admin` with `BOOTSTRAP_PASSWORD` if the bootstrap owner still uses that default. Custom passwords are preserved.

**1. Open http://localhost:8080.** The interface and `/account/login` sign-in page are served by the same host. The login field accepts either a username or an email.

![Flow sign-in page](docs/images/login.png)

**2. Set your own password.** Enter the temporary password from `.env` and choose a new password of at least eight characters. The initial owner must complete this step before using the app.

![Mandatory initial password change](docs/images/change-password.png)

**3. You are in.** After saving, the browser returns to the client with a session, on the Projects page. From there, "Новый проект" asks for a name and a key (say `WEB`), and tasks get codes `WEB-1`, `WEB-2` and so on.

![Project list](docs/images/boards.png)

**4. Check yourself under "Люди" (People).** The bootstrap user shows up as "Основатель" (Owner) with an active status; the "Добавить" button creates everyone else — invited users can defer changing a temporary password until their next sign-in.

![People section showing the bootstrap user](docs/images/users.png)

Sign out with the icon next to your name at the bottom of the sidebar. A forgotten password is reset by an Owner from that person's profile; if the Owner account itself is lost, removing the data volumes (see "Two stacks, and why") wipes everything and the bootstrap user is created again.

The interface is in Russian.

### Email invitations

Email is off by default. To enable invitations, set `SMTP_ENABLED=true`, `SMTP_HOST`, `SMTP_PORT` (587 by default),
and `SMTP_FROM` in the deployment environment. The SMTP relay must support STARTTLS. Set both `SMTP_USERNAME` and
`SMTP_PASSWORD` if it requires authentication. Store the password as a secret. Set `AUTH_ISSUER` to Flow's public HTTPS
URL. Only Development allows HTTP on loopback.

Flow sends a link after saving a new user and profile. Share the temporary password separately. The recipient
opens the link and clicks the confirmation button within 24 hours, then signs in. Existing accounts keep their
current sign-in process. Invited users can defer the password change for one session. The bootstrap owner must
change it on first sign-in.

If delivery fails, the user remains in People and the creator sees a warning. A sign-in attempt with the correct
password requests a fresh link for an unconfirmed address, at most once per minute per account on each server.
Turning off SMTP keeps existing invitations valid and confirmation mandatory for those accounts.
Changing an invited account's address invalidates the old link and requires confirmation of the new address.

## Documentation

Project documentation is written in Russian.

- [`AGENTS.md`](AGENTS.md) — architecture, invariants, conventions, commands
- [`docs/TZ_board_task_status.md`](docs/TZ_board_task_status.md) — boards, statuses, tasks
- [`docs/TZ_user.md`](docs/TZ_user.md) — users and profiles
- [`docs/TZ_user_roles.md`](docs/TZ_user_roles.md) — roles, states, permission matrix
- [`docs/TZ_modular_monolith.md`](docs/TZ_modular_monolith.md) — current backend and authentication-module architecture
- [`docs/TZ_auth.md`](docs/TZ_auth.md) — historical specification of the former standalone authentication service
- [`docs/TZ_infra_data_split.md`](docs/TZ_infra_data_split.md) — splitting the database and S3 into a data stack
- [`docs/TZ_task_activity_comments.md`](docs/TZ_task_activity_comments.md) — comments, change log, Markdown editor, due dates
- [`docs/TZ_attachments.md`](docs/TZ_attachments.md) — attachments: storage, drag & drop, search by content
- [`docs/TZ_search_vector.md`](docs/TZ_search_vector.md) — vector and smart search: model, storage, indexing, stages
- [`docs/TZ_search_stage1-3.md`](docs/TZ_search_stage1-3.md) — index schema, embedder and indexing (stages 1–3)
- [`docs/TZ_client_mudblazor.md`](docs/TZ_client_mudblazor.md) — web client: the MudBlazor UI kit, design system, server-side task sorting
- [`docs/Struktura_board_task_status.md`](docs/Struktura_board_task_status.md) — domain model structure
- [`docs/Sravnenie_DbContext_podhodov.md`](docs/Sravnenie_DbContext_podhodov.md) — DbContext approaches compared

## License

The source is open: anyone may use, study, modify and self-host Flow for their own purposes, free of charge. Selling Flow — as a product, a subscription, or a hosted service — is reserved to the copyright holders. A formal license text will be added separately.
