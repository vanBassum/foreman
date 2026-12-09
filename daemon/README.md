# Foreman daemon

A headless development worker. It pairs with one Foreman account (one per instance, see "Several workers on one machine"), then takes that account's queued sessions and runs [Claude Code](https://docs.claude.com/en/docs/claude-code) for each of them in its work directory. Everything after the first start is done in Foreman's web UI or over MCP.

## Download

Foreman serves the worker itself: **Settings → Workers** has one file per platform (`foreman-worker.exe` for Windows x64, `foreman-worker` for Linux x64 and ARM64 and for macOS on Apple silicon). It is self-contained: no .NET needed. On Linux and macOS, make it executable (`chmod +x foreman-worker`) first.

```powershell
.\foreman-worker.exe --Foreman:ApiUrl=https://foreman.example.nl
```

A double-click works too: started without an address at a console, it asks for Foreman's address. It remembers the first address and work directory it is given in `%APPDATA%\Foreman\worker.json` (`~/.config/Foreman/worker.json` on Linux and macOS), so the next start needs no arguments. The command line, environment variables and `appsettings.json` still win over that file, but only for that start: they do not replace what is remembered, so a test run against a local Foreman leaves the worker as it was set up. To change what is remembered, delete the file; the worker then asks again.

The macOS build is not signed. If macOS refuses to start it, sign it ad hoc (`codesign -s - foreman-worker`) or run it from the source.

## Needs

- Nothing for the download. To build and run it from the source: .NET 10.
- `git`, with access to the project repositories (SSH key or credential helper). Git never prompts: there is nobody to answer.
- Claude Code (`claude`), signed in on this machine with your Claude account (`claude` once, interactively). The daemon uses that sign-in; it has no API key of its own.

## Start

```powershell
cd daemon/Foreman.Daemon
dotnet run -- --Foreman:ApiUrl=https://foreman.example.nl --Foreman:WorkDirectory=D:/foreman-work
```

The first time it has no token. It prints a link and a code, and opens the browser if the machine has one:

```text
  Pair this worker with your Foreman account:
    open   https://foreman.example.nl/pair?code=WDJB-MJHT
    code   WDJB-MJHT
```

Open the link on any device, sign in, and allow it (OAuth device flow, as with a TV app). The daemon then gets its own token and keeps it in `<WorkDirectory>/.foreman/credentials.json`. Removing the worker under **Settings → Workers** revokes the token; the daemon then asks to be paired again.

## Settings

Section `Foreman` in `appsettings.json`, environment variables (`Foreman__ApiUrl`) or the command line (`--Foreman:ApiUrl=…`).

| Key | Default | Meaning |
| --- | --- | --- |
| `ApiUrl` | (required) | Foreman's address, the origin of the UI |
| `Instance` | (none) | A name for this worker when the machine runs more than one; see "Several workers on one machine" |
| `WorkDirectory` | `~/foreman-work` (`~/foreman-work-<Instance>`) | The one folder Foreman works in. Do your own manual work elsewhere. One worker per folder: a second is refused |
| `Name` | machine name (`<machine>-<Instance>`) | Proposed name when pairing |
| `Capacity` | `2` | Sessions at once, unless the worker's owner set a limit in Foreman (**Settings → Workers**): that one holds then |
| `OpenBrowser` | `true` | Open the pairing link in a local browser |
| `ForwardApps` | `true` | Let the worker's owner open apps on this machine's localhost through Foreman |
| `AutoUpdate` | `true` | Update to the version Foreman serves (see "Updates") |
| `Claude:Command` | `claude` | Claude Code on the PATH, or a full path |
| `Claude:PermissionMode` | `bypassPermissions` | See below |
| `Claude:Model` | Claude Code's default | e.g. `sonnet`; only for a Foreman that does not choose the session's model (Foreman does: see below) |
| `Claude:ConfigDirectory` | as started (`~/.claude`, or `CLAUDE_CONFIG_DIR`); for an instance `%APPDATA%\Foreman\instances\<Instance>\claude` | Claude Code's own folder (`CLAUDE_CONFIG_DIR`): its sign-in, settings and conversations |
| `FlashLore:Url` | none | FlashLore's MCP endpoint, e.g. `https://flashlore.com/api/mcp`: sessions may read it (see below) |
| `FlashLore:Token` | none | A token FlashLore keeps from writing: a project API key (`flp_…`) or an MCP connection set to read only. A secret: set it in an environment variable (`Foreman__FlashLore__Token`), not in a file you share |

## Several workers on one machine

One machine can run a worker for each Foreman account, e.g. one for work and one for home. Give each its own name with `--Foreman:Instance`:

```powershell
.\foreman-worker.exe --Foreman:Instance=work --Foreman:ApiUrl=https://foreman.example.nl
.\foreman-worker.exe --Foreman:Instance=home --Foreman:ApiUrl=https://foreman.example.nl
```

Started without `Instance`, a worker is the machine's one worker, as before: nothing about it changes. A named instance keeps its own:

- **Remembered settings**: `%APPDATA%\Foreman\instances\<Instance>\worker.json` (`~/.config/Foreman/instances/…` on Linux and macOS) instead of `%APPDATA%\Foreman\worker.json`. The instance's name itself is not remembered: give it at every start (or as `Foreman__Instance` in the service's environment).
- **Work directory**, and with it its token (`.foreman/credentials.json`), repositories, sessions, environments and usage readings: `~/foreman-work-<Instance>` unless `WorkDirectory` says otherwise. Two workers never share a work directory: each holds `.foreman/worker.lock` while it runs, and a second one in the same folder stops at once with a message.
- **Worker name**: `<machine>-<Instance>`, so the two are told apart under **Settings → Workers**.
- **Claude Code folder**: `CLAUDE_CONFIG_DIR` points at `%APPDATA%\Foreman\instances\<Instance>\claude` for every Claude Code the worker starts, so each instance can use another Claude account. Sign in there once, interactively: `$env:CLAUDE_CONFIG_DIR="$env:APPDATA\Foreman\instances\work\claude"; claude` (Linux and macOS: `CLAUDE_CONFIG_DIR=~/.config/Foreman/instances/work/claude claude`). Until then the worker warns at start, and its turns fail. To share the machine's usual sign-in instead, give `--Foreman:Claude:ConfigDirectory=%USERPROFILE%\.claude` (`%HOME%/.claude` elsewhere; the worker expands the variable); a `CLAUDE_CONFIG_DIR` the worker was started with is used as well. Everything else Claude Code keeps in that folder is the instance's own too: user settings, plugins and MCP servers added with `claude` itself (turns do not use those servers: `--strict-mcp-config`, see below), the user `CLAUDE.md`, and the conversations of its sessions (which is where `--resume` finds them). The tools the daemon gives each turn (`--mcp-config`) do not depend on it.
- **Windows service**: give each its own service name with `sc create`, and pass `--Foreman:Instance` in its arguments.

The instances may run from the same file: an update is put in place by one of them at a time (`foreman-worker.exe.updating` is the lock), and the others find the new version already there and only restart (see "Updates"). A copy of the file per instance works as well.

What instances do **not** keep apart:

- **Localhost ports.** The dev servers of every instance listen on the same machine. Two that want the same port (both on 5173) collide: the second fails to start or picks another port, whatever the tool does. Nothing coordinates ports between instances, nor between the environment and sessions of one instance.
- **Apps through Foreman.** A worker's tunnel forwards to `localhost:<port>` of the machine, not of the instance: the owner of either worker can open what the other instance's processes serve, when they know the port.
- **The operating system.** Instances under the same OS user can read each other's files: work directories, tokens, Claude sign-ins. With `bypassPermissions` (see below) an agent can do that too, so a session of one account can reach the other account's token and repositories. On Windows `credentials.json` gets no ACL of its own; it has what its folder gives (on Linux and macOS it is `0600`, which does not help against the same user). For real separation, run each instance under its own OS user (or VM or container); that also separates `%APPDATA%`, `~/.claude` and the SSH keys and credential helpers git uses.
- **Git and other tools.** `git` (SSH keys, credential helper, `~/.gitconfig`), `npm`, `dotnet` and the rest use the OS user's own settings for every instance.

## What it does

- Every 2 seconds it asks Foreman for work (`POST /api/worker/poll`), which is also how Foreman knows it is online.
- A session gets its own folder, `<WorkDirectory>/<project>/<session>`, with a subfolder per repository of the project. Each subfolder is a git worktree on the session's own branch `foreman/<session>`, branched without tracking from the repository's default branch, so sessions next to each other do not touch each other's files and nothing is pushed by accident. The clones the worktrees come from are in `.foreman/repos`.
- It runs `claude -p --output-format stream-json` in that folder with the new messages, and passes each piece of text and the tools used ("Edited api/Program.cs", "Ran dotnet test") on to the session as they come. Follow-up messages continue the same Claude Code conversation (`--resume`), on another worker too (see below).
- Dev processes: Claude Code gets tools from the daemon itself, an MCP server on `127.0.0.1` (a free port; a token per turn, in `<WorkDirectory>/.foreman/mcp/<session>.json` while the turn runs, passed with `--mcp-config`): `start_process`, `stop_process`, `restart_process`, `list_processes`, `process_output`, `run_in_environment`, `set_session_title`, and `report_done` (tells Foreman the agent thinks its work is done, with a summary; a signal only, the session is completed by an orchestrator over Foreman's MCP). A process (`npm run dev`, `dotnet run`) runs through the shell, by default in the project's environment: the daemon asks Foreman to add it to the environment's processes, and the worker that runs the environment starts it there. With `folder: "session"` it runs in the session's own folder instead, to try something apart; that one is the session's alone. It keeps running after the turn, until the agent or the person stops it, or the daemon stops. The daemon reads the localhost addresses it prints, and reports processes, ports and their last output with every poll; Foreman shows them as links and terminals, and passes stop, restart and remove from the UI back in the poll's answer.
- Environments: every poll's answer says which projects' environments this worker runs, and what each should be: a ref per repository, the processes, and a generation. A new generation is carried out here, without an agent: in `<WorkDirectory>/<project>/main` every repository is fetched and checked out detached on its ref (a branch is whichever of the worker's own and the remote's is ahead, so a session's branch runs unpushed), the processes that changed start again (all of them when a commit moved), and those started are watched for 20 seconds. One that ends with an error fails the change: the repositories go back to the commits that ran before, and the processes start again there. A folder with changes nobody committed is not switched. The next poll reports what runs (`applying`, `running`, `failed`, with the error); after a restart of the daemon the environments start again as they were. `run_in_environment` asks Foreman to run the session's branch (or another ref) in the environment, and waits until it runs or failed.
- Integrations: with `features: ["integrations"]` in its poll, the answer lists sessions of this worker an orchestrator asked to integrate into a target branch. Without an agent, per repository of the session, under that repository's lock: changes nobody committed hold everything back (`uncommitted`); otherwise, after a fetch, the session's branch is merged with `--no-ff` onto `origin/<target>` in a scratch worktree (`.foreman/integrations/<id>/<repository>`, removed after), never in the session's own folder. A conflict is reported with its files (`conflict`) and its scratch worktree thrown away. Only when every repository merged or had nothing to merge (`upToDate`) is each merge pushed, with `git push origin <merge>:refs/heads/<target>`, never forced (`merged`, or `rejected` with git's reason); otherwise the clean merges are `heldBack` and nothing is pushed. The report goes to `POST /api/worker/integrations/{id}`; one that fails to arrive is carried out again at a later poll. An integration under way holds back an update, as a running session does.
- What the agent is told (`--append-system-prompt`): where it works (its worktrees, their branch, that files git ignores are not in them and where to find them), to start servers through the daemon, and that the person opens each port on its own through Foreman, from a browser that is often on another machine: a web UI calls its API by a relative path through its dev server's proxy, never at `http://localhost:<port>`.
- MCP servers: Claude Code runs with `--strict-mcp-config`, so a turn has only the servers of its own configuration, never those of the machine's Claude Code settings (such as a FlashLore connection that may write, or Foreman's own MCP with the owner's rights). Besides the daemon's tools that is FlashLore, read only, when `FlashLore:Url` and `FlashLore:Token` are set. Before each turn the daemon asks FlashLore (`read_guidance`) whether the token may write: only when FlashLore says plainly that it may not does the turn get FlashLore, and then without every tool FlashLore does not mark read-only (`--disallowedTools`). Otherwise (not set up, unreachable, a token that may write) the turn runs without FlashLore. The token is never logged; it is in the turn's configuration file while the turn runs, so the agent can read it: that is why it must be one that only reads.
- Stopping: when someone stops a session in Foreman, the next poll says so (`stops`); the daemon ends Claude Code for that session and finishes the turn as stopped, with what the turn used.
- Model, effort and context: each session has a model, an effort level and a context limit, chosen in Foreman (by default Claude Opus 5.5, medium and 200k tokens; over MCP with `list_models`, `start_session` and `set_session_model`). The daemon starts Claude Code with `--model` and `--effort` (which wins over the `effortLevel` in the machine's Claude Code settings) and sets `CLAUDE_CODE_AUTO_COMPACT_WINDOW` to the limit, so Claude Code compacts the conversation when it reaches it. Claude Code reports the model's own window; the daemon reports the smaller of the two.
- Usage: at the end of a turn the daemon reports what it used: the model calls it saw in the output (subagents included, each counted once), the tokens as the result adds them up over every model (or as the calls streamed, when no result came), and the largest context of a call of the main agent. Foreman adds them to the session's totals.
- Claude usage: the daemon reads the usage limits of the Claude subscription this machine is signed in with, and sends them with its poll, for the worker's owner alone (see "Claude usage" in the main README). Two sources, both without a model call and without touching credentials: `/usage` sent to `claude -p` on stdin (a local command of Claude Code; its `usage_report` lists every limit: the session, the week, a model's own week) at start, every 15 minutes, and two minutes after a turn at the soonest; and the `rate_limit_event` Claude Code writes along with a turn's answers (the session and the week, fresher while sessions run). Should Claude Code ever hand `/usage` to the model instead of answering it itself (an old version), the daemon stops asking until it restarts. The last reading is kept in `<WorkDirectory>/.foreman/usage.json`. Each limit says which account it is of: the ids of the account and its organization (`oauthAccount.accountUuid` and `organizationUuid` in Claude Code's `.claude.json`, nothing else of the file), read before and after a check and as a turn starts and its limits come in; when they differ, or there is none (an API key), the limit is of no known account. Foreman pseudonymizes them on arrival.
- Files sent with a message: the poll says `features: ["attachments"]`, and a job's messages then list their files (id, name, type, size, SHA-256). Before the turn the daemon downloads each from Foreman (with the worker's token) to `<session folder>/.attachments/<message id>/<name>`, beside the repositories, so nothing is committed by accident. The name is cleaned again here and can never lead out of that folder; a file whose checksum does not match is not kept; one already there from an earlier try of the turn is not downloaded again. The prompt lists the files' full paths under their message and asks Claude Code to open images with its Read tool, so it sees them. A file that could not be downloaded is named with the reason instead; the turn goes on.
- The conversation: the poll also says `features: ["transcripts"]`. After each turn (also a stopped or failed one) the daemon uploads Claude Code's transcript of the session, `<Claude config>/projects/<session folder, encoded>/<id>.jsonl` (`CLAUDE_CONFIG_DIR`, else `~/.claude`), and the files under `<id>/` (subagents, tool results), gzipped; only those whose SHA-256 differs from what Foreman has. Before a turn that goes on with a conversation this machine does not have (the session ran on another worker), it downloads them to where Claude Code looks, each checked against its SHA-256. Neither fails the turn: what cannot be uploaded is logged and tried again after the next turn; a conversation that cannot be had starts a new one, and Claude Code is told so. See "Durable storage" in the main README.
- VS Code workspace files: beside every checkout folder (a session's, and an environment's `main`) the daemon keeps a workspace file, `<WorkDirectory>/<project>/<folder>.code-workspace`, with one root per repository in the folder: outside every repository, so nothing is committed by accident. It is written when a session's folder is prepared, after every change of an environment, and for every folder at start; a file already right is left alone. Foreman no longer links to them: "Open on this computer" opens a personal checkout instead (see "Personal checkouts").
- When the daemon restarts in the middle of a turn, Foreman queues that session again.
- It keeps a WebSocket open to Foreman (`/api/worker/tunnel`). Through it the worker's owner opens what runs on this machine's `localhost` (a dev server the agent started) at `https://<port>-<worker>.<Foreman's host>`; see "Apps on workers" in the main README. No port on this machine is opened to the network.

## Personal checkouts (Open on this computer)

"Open on this computer" (in a session's details, and on the project's environment page) opens the project in VS Code on the computer you sit at, in a checkout of your own: **never** a worker's folders, which belong to the agents and the environment. A browser can neither run git nor write files, so the same `foreman-worker` file does that part: `foreman-worker local …` never pairs, takes no work and touches no work directory. That computer does not have to run a worker; it needs `git` (with your own access to the repositories) and VS Code.

Once per computer:

```powershell
.\foreman-worker.exe local setup                    # root C:\Workspace (~/Workspace on Linux and macOS)
.\foreman-worker.exe local setup --root D:\Code     # another root
.\foreman-worker.exe local status                   # root, link handler, git, checkouts, workers found here
.\foreman-worker.exe local remove                   # unregister the link handler; settings and checkouts stay
```

`setup` remembers the root in `%APPDATA%\Foreman\local.json` (`~/.config/Foreman/local.json`) and registers `foreman-local://` links for your user, pointing at this file: on Windows under `HKCU\Software\Classes\foreman-local`, on Linux as `~/.local/share/applications/foreman-local.desktop` (with `xdg-mime`). Move the file, and run `setup` again. macOS has no handler (it needs an app bundle): there, and wherever a click does nothing, run the command Foreman shows beside the link, `foreman-worker local open "<link>"` (options: `--root <folder>`, `--yes` to go ahead without being asked, `--no-vscode`).

What a link does, for project "Foreman" with repositories `foreman` and `strato-stack`:

- Folder `<root>/foreman`, with an independent clone per repository (`<root>/foreman/foreman`, `<root>/foreman/strato-stack`), and `<root>/foreman/foreman.code-workspace` listing them by relative path, so the folder can move as a whole. `.foreman-project.json` there says which Foreman project it is the checkout of.
- First it shows what it will do. Anything to clone or write is done only after you say yes.
- A clone that is there already (a `.git` folder, with a remote of the same repository, whatever its address: `git@github.com:me/x.git` and `https://github.com/me/x` are the same) is used as it is: no fetch, pull, reset or branch switch. It only says its branch and how many changes are uncommitted. A session's link mentions the session's branch; switch to it yourself once it is pushed.
- A workspace file that is there keeps everything in it; only missing folders are added. One with comments (or no valid JSON) is left alone, with a note of what to add.
- It refuses, and changes nothing, when: the folder would be in a worker's work directory, or hold one (the work directories worker.json files remember, `~/foreman-work*`, and any folder with a worker's `.foreman/worker.lock` or `credentials.json`, links followed); the folder is in a git repository; it is the checkout of another project of the same name; a repository's folder holds files but no repository, is a worktree (as a worker's are), a link, or a clone of another repository.
- Repositories are cloned with `git clone -- <address> <folder>` in the console, so your SSH key or credential helper may ask. Only `https`, `http`, `ssh`, `git` and `user@host:path` addresses are cloned. A repository Foreman knows by a path (only that worker has it) is left out, with a note. Foreman leaves credentials out of the link (a token in an https address is dropped), and the helper refuses an address that still holds a password.
- A clone that fails stops the rest; what was cloned stays, and is used next time.
- VS Code opens through a `vscode://file/…?windowId=_blank` link, in a window of its own.

The link is the project's name, its folder name and its repositories' addresses, base64url JSON; nothing secret and no worker path. Any web page could make such a link, which is why the helper always asks before it clones or writes, and why a click (`local handle`) takes the link alone, never options such as `--yes`.

**Ports.** Nothing here starts processes: run your dev servers in the checkout yourself. When this computer also runs a worker, its dev servers (the environment's, and sessions') listen on the same localhost; give yours other ports (`status` and `open` warn when they find a worker here). Nothing coordinates them.

## Updates

A downloaded worker keeps itself at the version Foreman serves (`GET /api/worker/release`; the version is the commit of Foreman's API image, `sha-<12 hex>`):

- At start and every 10 minutes it asks Foreman for the version. When it differs, the worker waits until it is idle: no session runs and no dev process is running. A dev process that keeps running holds the update back; stop it in **Terminals** to let it through.
- It then downloads the build for its platform next to its own file (`foreman-worker.exe.new`), checks its SHA-256 against what Foreman said, renames the running file to `foreman-worker.exe.old` and puts the new one in its place. It stops, and starts the new file with the same arguments in the same console. The new version removes the `.old` file.
- Run as a Windows service or under systemd, it does not start the new file itself: it exits with code 1 and leaves that to the service manager. Configure it to restart the worker on failure (systemd `Restart=on-failure`; for a Windows service, the recovery options with "Enable actions for stops with errors").
- A failed update (Foreman away, a wrong checksum) changes nothing: the running version stays, and it tries again at the next check.
- Several instances started from the same file swap it one at a time: whoever holds `foreman-worker.exe.updating` downloads and swaps; another one that finds the file busy tries again at its next check. One that finds the new version in place already (by its SHA-256) does not download it but only restarts, once it is idle itself. Until then it runs on from the `.old` file; on Windows that file cannot be removed while it runs, so a further update waits until every instance has restarted.
- A build from the source (`dotnet run`, version `dev`) never updates itself, nor does a worker started with `--Foreman:AutoUpdate=false`.

## Permissions: read this

The first version runs Claude Code with `--permission-mode bypassPermissions`: the agent may run any command and change any file the daemon's user can, without asking. Approvals through Foreman ("Waiting for your permission") come later. Until then, run the daemon only on a machine or VM set up for it, under a user without access to anything it should not touch.

## Develop

`dotnet test` in `daemon/` (needs git on the PATH: the tests make real worktrees). The image build (`api/Dockerfile`) runs these tests too, and publishes the worker for every platform with the version baked in (`-p:InformationalVersion=sha-…`).
