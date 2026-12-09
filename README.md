# Foreman

One repository, three parts that belong together:

| Folder | What | Image |
| --- | --- | --- |
| `api/` | ASP.NET Core API (.NET 10, EF Core, PostgreSQL), sign-in through Authentik | `ghcr.io/vanbassum/foreman-api` |
| `ui/` | React UI (Vite, TypeScript, Tailwind, shadcn/ui), served by nginx | `ghcr.io/vanbassum/foreman-ui` |
| `daemon/` | The worker: a headless .NET program that pairs with an account and runs Claude Code for its sessions ([daemon/README.md](daemon/README.md)) | inside the API image, for download |

UI and API share one origin: the UI image serves only the static files, and the reverse proxy in front routes `/api` (and `/.well-known/oauth-*`) to the API. The session cookie is then first-party and `SameSite=Strict`, and no CORS is needed. The API and UI started from Curio and Relic, stripped down to sign-in, user management and the MCP plumbing.

## Local development

Every developer sets up their own environment: `appsettings.Development.json` and `docker-compose*.yml` in `api/` are ignored. The API needs:

- **PostgreSQL**, wherever you like to run it.
- `api/Foreman.Api/appsettings.Development.json` with at least:

  ```json
  {
    "ConnectionStrings": { "Foreman": "Host=…;Port=…;Database=foreman;Username=…;Password=…" },
    "Database": { "MigrateOnStartup": true },
    "Auth": { "PublicOrigin": "http://localhost:5177" }
  }
  ```

- A way to sign in. The quickest is the **dev login**: add it to `Auth` in `appsettings.Development.json`, and signing in makes you `dev@foreman.localhost` at once, without a provider. That address is admin through the bootstrap rule, as long as no other active admin exists. It works only in Development: the API refuses to start with it enabled anywhere else. `Auth:DevLogin:Email` and `Auth:DevLogin:DisplayName` change the test user.

  ```json
  "BootstrapAdminEmail": "dev@foreman.localhost",
  "DevLogin": { "Enabled": true }
  ```

- Or a real sign-in provider and the first admin, as user secrets in `api/Foreman.Api/`. Locally, use a provider of your own rather than production's Authentik: a local Authentik, or [mock-oauth2-server](https://github.com/navikt/mock-oauth2-server). Give it a client whose redirect URI is `http://localhost:5177/api/auth/callback/oidc` and whose post-logout redirect URI is `http://localhost:5177/login?signedOut`. In Development the provider may be plain http.

  ```powershell
  dotnet user-secrets set "Auth:Oidc:Authority" "http://localhost:18090/default"
  dotnet user-secrets set "Auth:Oidc:ClientId" "foreman-dev"
  dotnet user-secrets set "Auth:Oidc:ClientSecret" "dev-only"
  dotnet user-secrets set "Auth:BootstrapAdminEmail" "<the address your provider signs in>"
  ```

Run the API in `api/Foreman.Api/` with `dotnet run --launch-profile http` (http://localhost:5200). Run the UI in `ui/` with `pnpm install` and `pnpm dev`. Then open http://localhost:5177: the UI's dev server forwards `/api` to the API.

- New migration: `dotnet ef migrations add <Name> --project Foreman.Api --output-dir Data/Migrations` (in `api/`).
- API tests: `dotnet test` in `api/` (SQLite in memory, no Docker needed).
- UI checks: `pnpm lint` and `pnpm build` in `ui/`.

## Sign-in and security model

- **Access in Authentik, rights in Foreman.** Foreman signs people in through one OpenID Connect provider, Authentik (`Auth:Oidc`). Authentik decides who may open Foreman at all. Foreman decides what they may do in it: admin or not, blocked or not. Someone Authentik lets through and Foreman does not know yet becomes a regular user. `Auth:BootstrapAdminEmail` becomes admin while no active admin exists. A new user needs a *verified* e-mail address.
- **Identity is issuer + subject.** A user is recognised by the ID token's `iss` and `sub` together, never by e-mail. An address that already belongs to a user is never linked to a new identity: that sign-in is refused (`email_in_use`).
- **Backend-for-frontend.** The API runs the OpenID Connect code flow with PKCE as a confidential client. The browser gets only an HttpOnly session cookie (`__Host-foreman-session` outside Development). No token reaches the browser. Logout also signs out at the provider (OIDC RP-Initiated Logout, back to `/login?signedOut`).
- **Server-side sessions** (`Sessions` table, only a hash of the key is stored). Sessions expire after 8 hours idle and 7 days absolute. The user is reloaded on every request, so a role change or block applies at once.
- **CSRF.** Every non-GET request needs the header `X-Foreman-Csrf: 1`; `Origin` and `Sec-Fetch-Site` are checked when present. GET endpoints must never change state.
- **Other measures.** Every endpoint requires a signed-in user unless marked otherwise; admin endpoints require the admin role; rate limiting per client IP; security headers and `Cache-Control: no-store`; an audit log (`AuditEvents`).

## AI clients (MCP)

AI clients connect on `/api/mcp` (streamable HTTP, stateless) with an OAuth 2.1 token, never with the session cookie. They register themselves (`POST /api/oauth/register`), the user allows them on `/connect` in the UI, and they get a token for `Mcp:TokenLifetime` (90 days). Users see and revoke their connections under **Settings → Your AI**.

The tools (`api/Foreman.Api/Mcp/ForemanTools.cs`) let an AI do on the user's behalf what the user can do in the UI:

- projects: `list_projects`, `get_project`, `create_project`, `rename_project`, `delete_project`
- repositories: `add_repository`, `update_repository`, `remove_repository`
- workers: `list_workers`, `get_worker`, `rename_worker`, `remove_worker`, `get_worker_limit`, `set_worker_limit` (how many sessions run on it at once), `get_usage` (how much of the Claude subscription's limits is used, per worker of the user's own)
- goals: `list_goals` (by project, status or text), `get_goal` (with its sessions), `create_goal`, `update_goal`, `delete_goal`, `link_session_to_goal`, `unlink_session_from_goal`
- sessions: `list_sessions`, `get_session`, `start_session` (optionally on one worker, towards one goal), `send_message` (also resumes an idle or failed session), `answer_session`, `stop_session` (ends the agent; what was asked until then will not run), `delete_session` (by whoever started it or the project's owner, not while it runs), `complete_session` (an idle session, by an AI only; see "Completing a session" below), `reopen_session`, `integrate_session` and `get_integration` (by an AI only; see "Integrating a session" below)
- processes: `list_processes` (with a link per port to open the app in the user's browser), `app_link` (a 15-minute link the AI can fetch or browse itself, to test an app), `process_output`, `stop_process`, `restart_process`, `remove_process` (an environment's process is taken out of its list too)
- attachments: `start_session` and `send_message` take files (see "Attachments" below), `import_file`, `upload_link`, `read_attachment`, `list_attachments`
- environments: `get_environment` (refs, commits, processes and whether it runs), `run_in_environment` (a branch, commit or tag, or a session's branch; per repository or all), `set_environment_process`, `remove_environment_process`, `set_environment_worker`
- `queue_status`: why queued sessions wait, read-only. Per worker its slots as its daemon last reported them, how many sessions wait for it and the scheduler's recent events there; per queued session its place in line and the reason (`next_up`, `behind_others`, `worker_full`, `no_slot_report`, `worker_offline`, `no_worker`)
- `who_am_i`

Pairing a worker stays with the person at the machine. What an AI does shows in the UI as done by that AI for that user.

## Workspace

Projects, their git repositories, workers, checkouts and coding-agent sessions live in the database and are private: each user sees only their own projects and workers, and the sessions in them. Someone else's answers as not found (404). An AI connected over MCP acts as its user and sees the same.

- **Projects** are the menu's main part: **All projects** (`/projects`) shows them at a glance and makes new ones, and each project has one page (`/projects/:id`) with tabs for its overview (goals and sessions), its repositories and its people. A project is renamed, deleted, shared and given repositories there, never under Settings, which keeps what is not one project's: workers, your AI, users. A project has any number of git repositories (the UI and the API apart, for example); a session works in all of them at once, each in its own subfolder.
- **Workers** are machines running the daemon. They are not made by hand: the daemon pairs with your account (**Settings → Workers**, and the `/pair` page it links to). Each has its own token, revoked by removing the worker.
- **Sessions** start *queued*. A worker of yours takes one up (or the one you chose), makes its working folder (a git worktree per repository, on branch `foreman/<session>`), runs Claude Code and writes back what it says and does. A message written while the agent works waits for the end of its turn; one written to an idle session queues it again on the same worker.
- **Completing a session**: idle is not done. An idle session has finished a turn and waits; only *completed* means its work is accepted. The agent can call `report_done` (a daemon tool) with a summary: that is a signal, kept in the conversation as an agent message starting with "Reported done: ", and shown as `doneReported` until a later message from someone else. It never changes the status. The orchestrator, an AI connected over MCP, checks the work and calls `complete_session`, which only takes an idle session; neither the UI nor a person in it completes one. A completed session refuses messages (`session_completed`) until `reopen_session` makes it idle again. Both are in the audit log. Completing cleans nothing up, merges nothing and keeps the branch and folder as they are.
- **Integrating a session**: merging a session's branch into a branch of the project (`main`, `develop`) is asked for explicitly, by the orchestrator only (`integrate_session`, of an idle or completed session; never a `foreman/…` branch). The session's worker carries it out at its next poll, without an agent: per repository it merges the session's committed branch (`merge --no-ff`) onto the target as the remote has it, in a scratch worktree, so the session's own folder and branch are never touched. Only when every repository merged cleanly (or had nothing to merge) does it push, never forced: a target that moved meanwhile is refused by the remote, and that repository is reported `rejected`. A conflict anywhere, or changes nobody committed, pushes nothing anywhere; the report names the conflicting files per repository. The integration has its own state (`pending`, `integrated`, `conflict`, `failed`), apart from the session's status: integrated is not completed, and completing does not integrate. With `askAgentOnConflict`, a conflict sends the session's agent a message in the orchestrator's name: merge the target into its own branch, resolve, test, commit, and not push to the target itself. Its resolution is never integrated by itself: the orchestrator checks it and calls `integrate_session` again. One integration per session is pending at a time; one its worker has not reported after 15 minutes makes way for a new one. Pushes to several repositories are not one transaction: if a push is refused after another went through, asking again merges only what is left (the others are up to date). Both the request and the report are in the audit log. Nothing is cleaned up or deployed.
- **Goals** are what a project means to reach: a title, a description and a status (open, in progress, done, cancelled) that people (or their AI) set; nothing sets it for them. A session can work towards one goal of its project, a goal has any number of sessions, and a session without a goal is fine. Clicking a project in the menu opens its overview: the goals, each with its sessions and how many of them are queued, running, waiting, idle, failed or completed. Everyone in the project sees and changes its goals, as with its sessions. Deleting a goal leaves its sessions, without a goal. No tasks, order or planning on purpose.
- **Model, effort and context**: a session's agent runs on Claude Opus 5.5 at medium effort, with its conversation kept within 200k tokens, unless chosen otherwise when it starts or later, for its next turn (over MCP: `list_models` gives the choices, `start_session` and `set_session_model` take them). Claude Code compacts the conversation when it reaches the limit. Unchosen means the default of the moment: a session follows a changed default.
- **Usage**: each session adds up what its agent used, turn by turn, as Claude Code reports it: model calls (subagents included), input and output tokens, tokens read from and written to the prompt cache, and the largest context of a call. Every call reads the whole conversation again, mostly from the cache, so the cache reads grow with the calls times the context's size. The session's details show it, and so does every session over MCP.
- **Spending the subscription**: the MCP server's instructions tell the AI that drives Foreman how to spare the user's Claude limits: a question is not an order to build, one session per request (never more than two side by side), follow-ups in one message, go on in a session that knows the work while its context is under half full, the model fitted to the task (Haiku for inventories, Sonnet for regular work, Opus for the hard parts), and `get_usage` before starting work (frugal above 50%, nothing new to build without the user above 80%).
- **Stopping**: stopping a session ends its agent: a running one at its worker's next poll (the session shows `stopping` until then), a queued or waiting one at once. It goes idle, and what was asked of it until then will not run; its changes stay on its branch. Sessions are not archived: every session stays in its project's list in the sidebar (the five most recent, the rest under "Show N more") until it is deleted. Sessions archived in an earlier version show up there again; the old `ArchivedAt` column is kept, unused, so no data is lost.
- **How many sessions run at once** on a worker is its owner's to set (**Settings → Workers**, or `set_worker_limit`), 1 to 8. Without it, the worker's own `Capacity` holds (2 unless configured). The limit counts from the worker's next poll: a lower one lets running sessions finish and keeps the rest queued, a higher one lets more in. Foreman holds it when it hands out work: a poll locks its worker's row until it has counted what runs and taken what fits, so two polls at once never fill the same place. A waiting session holds its place.
- **Environment**: each project has one development environment, apart from its sessions: one worker runs every repository of the project on a ref (the default branch, a branch, a commit or a tag) in the project's own folder (`<work>/<project>/main`), with the project's processes running there. It is the first item under the project in the menu, with its apps, the version per repository, the processes and their terminals. Foreman keeps what it should be (the worker, a ref per repository, the processes) with a generation that goes up with every change; the worker carries out a new generation at its next poll, without an agent: fetch, check out, restart what changed, and watch the processes 20 seconds. A change whose process fails goes back to what ran before, and the environment says why. A session asks it to run its branch (`run_in_environment`), as do the UI and an AI over MCP; what a session starts in the project's folder is added to the environment's processes, and can be edited in the UI after. A process in the session's own folder (`folder: "session"`) stays the session's: a short test, gone with it.
- The UI polls `GET /api/workspace` every 5 seconds and an open session's messages every 3 seconds.

## Attachments

A message (the first of a session, or a later one) can carry files: screenshots, logs, documents. The agent gets the files themselves, not just their names.

- **In the UI**: paste an image (Ctrl+V; a paste that also carries text pastes the text), drop files on the message box, or use the paperclip (on a phone: photos, camera or files). Each file uploads at once with its progress, a preview, its name and size; one can be removed (its upload is deleted) or retried. The message goes once all files are uploaded; text is optional when there are files. In the chat, images show as thumbnails that open large, other files as downloads.
- **Storage**: metadata in the database (`Attachments`); the bytes in the object store (`projects/<project>/attachments/<id>`, see "Durable storage") when one is configured, else in the database (`AttachmentContents`). Files from before the object store stay readable from the database; at startup the API copies them to the object store, without removing them from the database. Deleted with their message, session or project (the database rows; objects in the store are left, see "Durable storage"). An upload is the uploader's alone until it is sent with a message; then everyone in the project can read it. One never sent is deleted after 24 hours.
- **Limits** (`api/Foreman.Api/Workspace/Attachments.cs`): 20 MB a file, 10 files and 50 MB a message, 200 MB of unsent uploads per user. Names are cleaned (last path segment only, no control characters, none Windows refuses, no device names, at most 120 characters). The type of an image is read from its bytes (PNG, JPEG, GIF, WebP); anything else, SVG and HTML included, is served as a download (`Content-Disposition: attachment`, `nosniff`).
- **HTTP**: `POST /api/projects/{id}/attachments?name=…` (raw body or multipart, cookie + CSRF header) → `{id, name, contentType, size, image}`; `GET /api/attachments/{id}` (`?download=true` to save), `DELETE /api/attachments/{id}` (unsent only). Send them with `attachmentIds` in `POST /api/sessions` or `POST /api/sessions/{id}/messages`. Someone outside the project, or an unsent upload of someone else, answers 404.
- **Workers**: the daemon announces `features: ["attachments"]` in its poll; a job's message then lists its files with a SHA-256, and the daemon downloads each (`GET /api/worker/attachments/{id}`, only for a session running or waiting on that worker) into the session folder; see `daemon/README.md`. An older daemon gets the message with a note that files came with it and the worker must be updated.

### Over MCP

`start_session` and `send_message` take two optional arrays. An AI can only pass a file it can actually reach; a path on its own machine or in its sandbox (`/mnt/data/…`, `C:\…`, `file:`, `sandbox:`) is refused with `local_path_not_supported`, as Foreman cannot read it.

- `files`: **ChatGPT** (Apps SDK). Both tools declare `_meta["openai/fileParams"] = ["files"]`, so ChatGPT fills it with the files the user gave it: `{"download_url": "...", "file_id": "...", "mime_type": "...", "file_name": "..."}`. Foreman downloads each `download_url` once, with the same protections as a URL below.
- `attachments`: any client, each item one of:
  - `{"url": "https://…", "name": "optional"}`: Foreman fetches it. https on port 443 only, no credentials in the URL; every address the name resolves to must be public (no private, loopback, link-local or metadata addresses, IPv6 ULA, mapped or NAT64 forms), and the connection goes to the address that was checked; at most 3 redirects, each checked again; 30 s and 20 MB at most. Logs carry the host only, never the URL's path or query.
  - `{"contentBase64": "…", "name": "error.log", "contentType": "text/plain"}`: a small file inline, at most 5 MB.
  - `{"attachmentId": "…"}`: an upload through `upload_link`, for an AI that can run `curl` or a script. `upload_link(project)` gives a URL that works for 15 minutes without any other sign-in; it only adds unsent uploads for that user and project.
- `read_attachment(attachmentId)`: a file of a session's message (`get_session` lists them per message): an image up to 5 MB as an image, text up to 256 KB as text, anything else described.
- `import_file(project, files?, attachments?)`: takes files in ahead of a message, with the same `files` (ChatGPT) and `attachments` (`url`, `contentBase64`) as above, and answers each with an attachment id. The AI can look at it with `read_attachment` (an unsent import is the uploader's alone) and then send it by `{"attachmentId": …}`. Unsent imports go after 24 hours, as any upload.
- `list_attachments(sessionId)`: the files of a session's messages, oldest first, each with its `sha256` and where it is on the worker: `relativePath` in the session's folder (`.attachments/<message>/<name>`, the agent's working folder) and `workerPath`, the full path once a worker has a folder for the session (null before). Names are the daemon's: a second `sprite.png` in one message is `sprite (2).png`. `handledByAgent` says the turn with that message has run; the worker saves a message's files when that turn starts. The path is worked out from what the worker reported and how the daemon lays files out; Foreman is not told that each download succeeded (a failed one is reported to the agent, in its turn).

Examples:

```json
{"name": "start_session", "arguments": {"project": "Foreman", "message": "Why does this page break?",
  "attachments": [{"url": "https://example.com/screenshot.png"}]}}

{"name": "send_message", "arguments": {"sessionId": "…", "text": "Here is the log.",
  "attachments": [{"name": "build.log", "contentType": "text/plain", "contentBase64": "ZXJyb3I6IC4uLg=="}]}}

{"name": "send_message", "arguments": {"sessionId": "…", "text": "The user's screenshot.",
  "files": [{"download_url": "https://files.oaiusercontent.com/…", "file_id": "file_…", "mime_type": "image/png", "file_name": "shot.png"}]}}
```

```sh
# upload_link → {"url": "https://foreman.example/api/attachments/upload/…", "expiresAt": …, "maxSize": 20971520, "howTo": …}
curl -F "file=@screenshot.png" "$URL"   # → {"id": "…", "name": "screenshot.png", …}
# then: send_message with "attachments": [{"attachmentId": "<id>"}]
```

What ChatGPT can actually hand over, and what takes the user:

| Source | Route | Works |
| --- | --- | --- |
| A file the user attached to the chat | `files` in `import_file`, `start_session`, `send_message` | Yes: ChatGPT gives a temporary `download_url` Foreman fetches. |
| An image ChatGPT generated (image generation, or `/mnt/data/…` from its Python sandbox) | `files` as well | Only when ChatGPT turns it into a file with a `download_url`. That is not documented by OpenAI and does not always happen: often it passes the sandbox path, which Foreman refuses with `local_path_not_supported` and the hint below. |
| A sandbox path, `sandbox:/…`, `C:\…` | — | Never: Foreman cannot reach it. |
| Inline base64 | `attachments[].contentBase64`, at most 5 MB | Technically, but the model has to write out every byte as tool arguments: fine for a log, impractical for a generated PNG of a few MB. |
| `upload_link` + `curl` | | Not from ChatGPT: its sandbox has no network. For Claude Code, Codex and other AIs with a shell. |
| Manual | The user downloads the image and attaches it to the ChatGPT chat (then `files` works), or adds it to a message in Foreman's UI | Always. |

So for AssetFurnace: ask ChatGPT to pass the generated image to `import_file` (or straight to `send_message`) in `files`; if it answers `local_path_not_supported`, download the image, attach it to the chat, and ask again. `list_attachments` then tells where the worker saved it.

Not supported: Claude.ai's own file upload to MCP tools (an experimental extension of a later MCP revision, for listed connectors; the C# MCP SDK has no support for it yet). In Claude.ai, pass a URL, inline content or an `upload_link` upload.

## Durable storage

What a session leaves behind does not depend on the worker it ran on: files sent with messages, and the agent's full conversation.

- **Object store**: any S3-compatible store (in production MinIO), configured with `BlobStorage:S3:*` (see "Configuration"). Without it, attachments go to the database as before and conversations are not kept. Objects are only ever written, never removed or expired by Foreman; the database says which belong to what.
- **The agent's conversation**: Claude Code's transcript of a session (`<id>.jsonl`, its full JSONL) and the files in its folder (`<id>/subagents/…`, `<id>/tool-results/…`). After each turn, also a stopped or failed one, the daemon uploads the files that changed, gzipped (`PUT /api/worker/sessions/{id}/transcripts/{agentSessionId}/file?path=…`, only for a session running on that worker, at most 128 MB gzipped and 512 MB unpacked a file, 5000 files a session). Foreman checks each upload whole, stores it at `projects/<project>/sessions/<session>/transcripts/<agentSessionId>/<path>.gz` and keeps its size and SHA-256 in `SessionTranscriptFiles`.
- **Another worker**: a session whose worker was removed or released goes on with its conversation on the next worker, when Foreman has its `<id>.jsonl`; the daemon downloads the files to where Claude Code looks before `--resume`. Without it (never kept, or an older daemon that does not announce `features: ["transcripts"]`) the agent starts a new conversation and is told so. The repositories come from git: what was not pushed stays on the old worker.
- **People in the project**: `GET /api/sessions/{id}/transcripts` lists a session's files, `GET /api/sessions/{id}/transcripts/{agentSessionId}/file?path=…` downloads one, unpacked. A transcript holds whatever the agent read or ran (secrets in a file it opened, too), so it is the project's, like the session; anyone else gets 404.

## Claude usage

The menu's foot shows how much of your Claude subscription's limits is used, as each of your workers reads it from its own Claude Code: the session (five hours), the week of all models, and a model's own week where the plan has one, each with its percentage, its reset and when it was read, and a mark where it would be had the limit been spent evenly over the window (five hours, a week), so you see whether you run ahead or behind. The five hours and the week are always in sight, as bars; folded to icons, a ring shows the limit closest to full. `get_usage` over MCP gives the same pace (`evenPacePercent`, `aheadPoints`), so an AI driving Foreman knows whether to slow down or may go on. A popover has the details; with several workers you pick one, since each may be signed in with another account: percentages are never added up.

- **Only what Claude Code says.** The daemon asks Claude Code's `/usage` (a local command: no model call, nothing paid) and takes the `rate_limit_event` that comes along with a turn (see `daemon/README.md`). Nothing is estimated from tokens, and no credentials leave the worker.
- **Private to the worker's owner.** `GET /api/workers/usage` gives the user's own workers only. A worker shared in a project runs on its owner's account: its usage is in neither the workspace nor MCP, and project members never see it.
- **Shown as it is.** A reading over 30 minutes old is marked stale; a window that started over since it was read shows no percentage until it is read again; a worker that reports nothing, or whose Claude Code gives no limits (an API key, an old version), says so.
- Kept in memory only: the daemon sends its last reading with every poll.

## Claude telemetry

What the agents use, per project, session, turn, worker and model: API requests with their tokens (input, output, cache read, cache write), duration and time to first token, errors and retries, and the agent's active time per turn. It is measured, not priced: what a token costs is worked out apart, in the dashboard's database views.

- **From Claude Code itself.** The daemon turns on Claude Code's OpenTelemetry log events for every turn (`ClaudeTelemetry` in the daemon): logs over OTLP/HTTP, and its metrics and traces too when Foreman passes them on (`Telemetry:ForwardEndpoint`). It clears every `OTEL_` variable of the machine first and never turns on prompts, responses, tool details or raw API bodies. Nothing about requests, routing, retries or sign-in changes; there is no proxy.
- **Per turn.** With a turn Foreman hands the daemon a token (Data Protection, three days), which Claude Code sends along as resource attribute `foreman.telemetry`. Foreman takes the session, worker and turn from the token alone, so an agent can only report on its own turn.
- **Through a collector.** Claude Code posts to the collector (`stacks/foreman/otel-collector.yaml` in strato-stack), at `https://<host>/api/telemetry/v1/logs` with the collector's bearer token. It keeps the API, tool and prompt events, drops every attribute that is not on its list (prompt text, tool input, e-mail, user id, host name), lifts the account's and organization's ids to the resource for the API to pseudonymize (see Accounts below) and passes the rest to the API's `POST /api/telemetry/v1/logs`, on the internal network only.
- **Stored raw.** `TelemetryEvents` holds an event's own figures: token counts per kind (cache writes split into 5 minutes and 1 hour where Claude Code says, otherwise of unknown TTL), model, speed, times, duration, request, prompt, session and subagent ids, status and error. The API too reads only the attributes it knows. What Claude Code says a request cost is kept as `ReportedCostUsd`, as Claude Code's figure, never used as the cost. An event the collector sends again is stored once; a request Claude Code itself reported twice stays twice, so that it can be found.
- **Agent time.** At the end of a turn the daemon reports the turn's usage as Claude Code's stream gave it, and how long the agent was busy with it (`SessionTurns`). The sum of active turns, not the time a session was open.
- **Analysis.** The views of schema `analysis` (`stacks/foreman/analysis.sql`): `requests` prices every request at the price valid when it was made (`analysis.model_prices`, by model, speed and date), `turns` puts a turn's stream usage next to its telemetry, `session_usage_check` a session's totals next to its turns, `duplicate_requests` and `errors`. Database role `foreman_grafana` reads that schema and nothing else, read-only.
- **Passed on.** With `Telemetry:ForwardEndpoint` set, the API passes logs, metrics and traces on to the shared collector (strato-stack `stacks/observability/`: Prometheus, Loki, Tempo), after the logs are stored (`TelemetryForwarder`). Per resource it drops the turn's token and anything `foreman.*` the sender set, and puts what it read from the token instead: `foreman.session_id`, `foreman.session` (title), `foreman.turn`, `foreman.worker_id`, `foreman.worker`, `foreman.project_id`, `foreman.project`. A resource without a valid token is dropped. Metrics and traces Foreman does not keep. When the shared collector does not take an export the API answers 503, so that the collector in front sends it again; the logs are stored once. `QuotaTelemetry` sends the subscription limits as the daemons report them, raw, every minute: gauges `foreman.quota.utilization` (%), `foreman.quota.resets_at` and `foreman.quota.observed_at` (Unix seconds), and an event `foreman.quota_snapshot` per new observation. Nothing is added up or priced on the way in; that is for the dashboards.
- **Standalone.** Claude Code outside Foreman, on someone's own machine (CLI or the VS Code extension), can report into the same stack. It sends to the same collector URL, with a token of its own instead of the collector's (`Telemetry__StandaloneToken` in strato-stack), set in that machine's `~/.claude/settings.json` (`env`). The collector puts the Authorization header a resource came with on it as `foreman.collector_authorization`; with no turn's token, and a token whose SHA-256 is in `Telemetry:StandaloneClients`, the API passes it on with `foreman.source` = `standalone` and `foreman.worker` = that client's name, and nothing else of Foreman: no session, turn or project. It is never stored in `TelemetryEvents`. A turn's token always wins, so a turn on such a machine stays the turn's (Claude Code's settings win over the daemon's environment for the generic OTLP header, so it comes in with the standalone token, which the collector accepts too); a turn's token that is not valid is dropped, never made standalone. Foreman's own resources carry `foreman.source` = `foreman`. The same collector lists hold for both: no prompts, responses, tool input or results. Client and entry point come from Claude Code itself: `app.entrypoint` (`cli`, `claude-vscode`, `sdk-cli`) and `terminal.type`.
- **Accounts and quota pools.** Several workers and standalone clients may use the same Claude account, so machine, runner, account and quota pool are told apart. Machine and runner are `foreman.worker` and `foreman.source`. The account comes from Claude Code itself: every record carries `user.account_uuid` and `organization.id` (the `oauthAccount` ids in its `.claude.json`). The collector lifts those two to the resource; the API turns them into pseudonyms and drops them (`ClaudeAccounts`): `foreman.account` (`acct-…`), `foreman.organization` (`org-…`) and `foreman.quota_pool` (`pool-…`), HMAC-SHA256 with `Telemetry:PseudonymKey`, so the same account has the same pseudonym from every worker and client, and nothing outside Foreman can turn one back. The quota pool is the seat: the account in that organization (a Team plan has limits per seat). The same account in another organization is another pool; a plan or rate limit tier is never taken for an identity. Only UUIDs count: anything else, or no key, leaves the attribute off, which the dashboard shows as unknown; nothing is guessed or joined. E-mail and `user.id` never leave the collector. The daemon reads the same two ids from `.claude.json` (nothing else of it) before and after a `/usage` check, and as a turn starts and when its limits come in; only when they are the same are the limits that account's, otherwise they are nobody's for sure. `QuotaTelemetry` then sends the raw observations per worker with `foreman.account`, `foreman.organization` and `foreman.quota_pool`, and per pool, limit and window (its reset, `quota.reset`) the latest valid observation of any worker: `foreman.quota.pool.utilization`, `.resets_at`, `.observed_at` and `.workers` (how many workers saw it). Never a sum or the highest over workers; a limit that has reset no longer counts; a limit of an unknown pool stays its worker's own (`foreman.worker` instead of a pool). Standalone clients have no daemon, so no limits: their requests do carry the account. Requests are added up over unique requests: the dashboard counts each `api_request` once by its `request_id` (else session and `event.sequence`), so an event that arrives twice counts once.
- **Dashboard.** In the shared Grafana at https://grafana.vanbassum.com (strato-stack `stacks/grafana/`, sign-in through Authentik, Admins only): folder Foreman, dashboard "Foreman telemetry", on datasource `foreman-analysis` as `foreman_grafana`, read-only. Folder Claude: "Claude Code Metrics" (dashboard 25255, Prometheus) and "Claude Usage Overview" (limits, API value per project and session, from Loki and Prometheus).

Limits:

- Costs are API list prices, not what a subscription is billed. The prices in `analysis.model_prices` are a starting point: check them against Anthropic's price list, and add a row with a new `valid_from` when a price changes, never change an old one.
- Claude Code before 2.1.300 does not say a cache write's TTL. Those are priced as 5 minutes; `cost_if_1h_usd` is the upper bound.
- Claude Code has no event for a turn; a turn is what Foreman handed out. Subagent ids come with 2.1.310.
- Agent time includes Claude Code waiting on API retries and rate limits.
- Claude Code sends its events every two seconds; what it had not sent when the process ended is lost. So are events while the collector or the API is down for longer than the collector retries.
- Only sessions started after telemetry was turned on can match their totals.
- An account is known only from Claude Code 2.1 with a Claude account (not an API key), and from a daemon that has the account check; before, it is unknown. A quota pool is known only from a worker: standalone clients report no limits.
- The quantiles of the API value per request are taken per event, not per unique request: LogQL has no quantiles over a deduplicated set.

## Apps on workers

What an agent starts on a worker (a dev server on `localhost:5173`) opens in your browser through Foreman, without opening anything on the worker's network:

- The daemon keeps a WebSocket open to Foreman (`/api/worker/tunnel`, with its worker token). Foreman sends requests for an app through it; the daemon makes them to `localhost` and sends the answers back. WebSockets go through as well, so a dev server's hot reload works.
- Each app has a host of its own: `https://5173-<worker id>.foreman.example.nl` is port 5173 on that worker. Not a path under Foreman: an app is code an agent wrote, and on Foreman's origin its script could act with your Foreman session. Its own host also keeps apps that expect to sit at `/` (Vite, Next) working.
- The worker's owner gets in to any port; the people of a project only to the ports of that project's running processes. A link in the UI goes to `GET /api/forward/open`, which checks that and hands the browser a one-time ticket (one minute) for the app's host; the app's host turns it into a cookie of its own (12 hours), valid for that one app. Foreman's own session cookie never reaches an app, and an app's cookies stay on its host.
- Dev servers come up by themselves: the project's environment runs them (see **Environment** above), or an agent starts one in its session's folder through the daemon (see "Dev processes" in `daemon/README.md`). The daemon reads the addresses they print (`Local: http://localhost:5173/`), and **Apps** lists each one as a link: the environment's on its page, a session's own in the session's details. Both have their **Terminals**, with stop and restart.
- Links to `localhost:<port>` in an agent's messages open the app too, and **Apps** has a box for any other port. A daemon started with `--Foreman:ForwardApps=false` forwards nothing.
- Each port opens on its own host, in a browser that is often not on the worker: `localhost` there is not the worker. A web UI that calls its API at `http://localhost:<port>` therefore fails through Foreman (another origin, and nothing on that port). Its dev server should proxy the API's path and the UI call it by a relative path; agents are told so.
- A redirect (`Location`) to `http://localhost:<port>` (or `127.0.0.1`, `[::1]`) of the same worker goes to that port's host, when you may open that port; otherwise it stays as the app sent it. The other host has its own cookie, so the first visit there goes by Foreman once more for a ticket. Only redirects are rewritten: not links, scripts, `fetch` calls, or a sign-in provider's own redirect back to `localhost`.
- Removing a worker closes its tunnel at once, and with it every app request and WebSocket; open WebSockets are checked again every 30 seconds, so a blocked user loses them too. Both ends of the tunnel ping every 15 seconds and drop it after 15 more without an answer; the daemon then connects again.

Hosting needs, besides what Foreman already has:

- A wildcard DNS record `*.foreman.example.nl` to the same server as `foreman.example.nl`.
- A wildcard certificate for `*.foreman.example.nl`. Let's Encrypt issues those only through the DNS-01 challenge, so the reverse proxy (Traefik, Caddy) needs API access to the DNS provider.
- The reverse proxy sends every request for `*.foreman.example.nl` to the API container (all paths, WebSockets included), and `/api/worker/tunnel` on Foreman's own host as a WebSocket like the rest of `/api`.

Locally nothing is needed: browsers resolve `*.localhost` themselves, and `Forwarding:BaseUrl` = `http://localhost:5200` puts apps straight on the API (`http://5173-<worker id>.localhost:5200`).

## Configuration (API)

| Key | Meaning |
| --- | --- |
| `ConnectionStrings:Foreman` | PostgreSQL |
| `Database:MigrateOnStartup` | Apply migrations at startup |
| `Auth:PublicOrigin` | The origin the browser sees, e.g. `https://foreman.example.nl` |
| `Auth:Oidc:Authority`, `Auth:Oidc:ClientId`, `Auth:Oidc:ClientSecret` | The OpenID Connect provider (Authentik): issuer URL and confidential client |
| `Auth:BootstrapAdminEmail` | First admin |
| `Mcp:TokenLifetime` | How long an AI connection lasts |
| `Forwarding:BaseUrl` | The origin app hosts hang under (`https://<port>-<worker>.<host>`); empty: `Auth:PublicOrigin` |
| `ReverseProxy:KnownProxies`, `ReverseProxy:KnownNetworks` | Proxies trusted for `X-Forwarded-*` |
| `Workers:DownloadPath` | The worker builds for download (default: `workers` next to the API; the image has them) |
| `BlobStorage:S3:ServiceUrl`, `BlobStorage:S3:Bucket`, `BlobStorage:S3:AccessKey`, `BlobStorage:S3:SecretKey` | The S3-compatible object store for attachments and conversations (see "Durable storage"); the bucket must exist. Empty: none |
| `Telemetry:LogsEndpoint` | The OTLP/HTTP logs URL Claude Code on the workers posts to: the collector (see "Claude telemetry"). Empty: no telemetry |
| `Telemetry:CollectorToken` | The collector's bearer token, handed to the workers with each turn |
| `Telemetry:ForwardEndpoint` | The shared collector's OTLP/HTTP base URL Foreman passes telemetry on to. Empty: nothing passed on, no metrics or traces from the workers |
| `Telemetry:ForwardToken` | The shared collector's bearer token for Foreman |
| `Telemetry:StandaloneClients:<name>` | SHA-256 (hex) of a standalone client's token; `<name>` is what its telemetry goes on as (`foreman.worker`). Empty: no standalone telemetry |
| `Telemetry:PseudonymKey` | The key of the Claude account, organization and quota pool pseudonyms, at least 32 characters (see "Claude telemetry"). Another key gives other pseudonyms. Empty: every account unknown |

In Docker these are environment variables with `__` for `:`, e.g. `ConnectionStrings__Foreman`, `Auth__Oidc__Authority`. Both images listen on port 8080; the API's health check is `GET /api/health`.

In Authentik, create an OAuth2/OpenID provider (confidential client) with redirect URI `https://<host>/api/auth/callback/oidc` and post-logout redirect URI `https://<host>/login?signedOut`. The `Authority` is the provider's issuer, e.g. `https://login.example.nl/application/o/foreman/`.

## Build and images

GitHub Actions builds each part in Docker on the self-hosted `strato` runners, only when its folder changes:

- `.github/workflows/api.yml` (on changes in `api/` or `daemon/`; built from the repository root with `-f api/Dockerfile`): the API's and the worker's tests (Dockerfile stage `test`), then on `main` publishes `ghcr.io/vanbassum/foreman-api:sha-<12 hex>` and `:main`.
- `.github/workflows/ui.yml`: lint and build (stage `build`), then on `main` publishes `ghcr.io/vanbassum/foreman-ui:sha-<12 hex>` and `:main`.

### The worker for download

The API image carries the worker: one self-contained file per platform (`win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`) under `/app/workers/<platform>/foreman-worker(.exe)`, and `/app/workers/release.json` with the version (the image's `sha-<12 hex>`, build argument `FOREMAN_VERSION`) and each file's SHA-256. **Settings → Workers** offers them for download.

- `GET /api/worker/release` (open): the version and the files, `{ version, files: [{ rid, url, sha256, size }] }`; `version` is null when the API has no builds (locally).
- `GET /api/worker/download/{platform}` (open): the file. Only files `release.json` lists are served.

Workers update themselves to that version (see "Updates" in [daemon/README.md](daemon/README.md)): a new API image is also a new worker for everyone, installed once their workers are idle.
