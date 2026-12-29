# Architecture

Codex Account Manager is a portable Windows x64 WinForms application targeting .NET 8.
It uses the official Codex CLI for authentication and quota queries. It is an independent
project, not an OpenAI product. The executable does not bundle the .NET runtime or Codex CLI.

## Components

### MCP and locked-desktop session control (1.11.0)

`--mcp` implements newline-delimited JSON-RPC stdio; `--call` invokes the same validated tool handlers.
Both proxy to a root/user-specific named pipe with `PipeOptions.CurrentUserOnly`, without HTTP listeners
or desktop input. The GUI marshals operations to its message loop; `--automation-host` owns `manager.lock`
when the GUI is closed. GUI reopening transfers this lock without stopping independent session workers.

Each `--session-host` worker maintains an isolated native `codex app-server --listen stdio://` process,
initializes/resumes a stored thread, starts/steers turns and waits for interruption acknowledgement.
Workers survive MCP/UI disconnection. Pending server requests require explicit replies; diagnostics are
drained without retaining raw output. Bounded state stores recent event kinds and latest assistant text.

Atomic session records validate IDs/paths and PID creation time/executable. Prior interactive launches
are imported only by verified portable-Manager parent ownership or an exact generated launch script.
Taking control stops that wrapper tree and resumes the same thread. Duplicate active owners are refused.
Switching prepares/checks the target before stopping the source; stale/error quota, missing 5h/weekly
allowance and caller exclusions reject the switch. Account notes and credentials are never projected.
Saved model, effort, approval policy and sandbox mode are restored; unsupported policies fail before
starting a turn. RPC errors are surfaced without a legacy execution fallback. See the current
[Codex App Server protocol](https://learn.chatgpt.com/docs/app-server) and
[MCP stdio transport](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports).

- `src/CodexAccountManager`: account cards, add/details/settings/project dialogs.
- `src/CodexAccountManager.Core`: metadata persistence, profile lifecycle, NTFS junctions,
  isolated CLI processes, quota parsing and session project discovery.
- `tests/CodexAccountManager.Tests`: executable Windows integration tests with synthetic profiles.
- `scripts`: build, publish, package and targeted cleanup.

## Storage and isolation

`DesktopWorkspaceState` reads the current `.codex-global-state.sqlite` settings table through
read-only Windows SQLite, selecting only workspace keys in `scope=global`. SQLite takes precedence
whenever present, including an empty settings table; only installations without that database read
the original JSON file. Unsupported schemas, locks and malformed values report metadata failure,
retain API sessions and never silently reuse stale JSON. Existing owner-scoped migration and
projectless rules remain unchanged. This reader does not inspect cloud conversations or credentials.
Work/dot cloud history is separate from local Codex threads and is not imported into shared storage.

The executable directory is the portable root. `accounts.json` contains account metadata
and quota snapshots; `settings.json` contains local paths. Both use atomic replacement.
A file lock prevents two managers from writing the same portable root.

Each account has a GUID directory under `profiles`. Creation copies the default TOML settings
and enforces root `cli_auth_credentials_store = "file"`. Other settings remain intact.
Authentication is separate unless the user explicitly copies the default login during Add.
The CLI receives a profile-specific `CODEX_HOME` and a file credential override. Known inherited
credential and remote-attachment environment variables are removed from the child process.

`sessions` and `archived_sessions` are shared through NTFS directory junctions. Before each
launch, `sqlite_home` is set to the default Codex home in the profile config and CLI override.
Current Codex metadata, names, recency and paginated history therefore use the same SQLite
databases as Desktop across all windows. Other SQLite stores under this root are shared too.
Authentication, config, input history and the legacy JSONL name index remain profile-local.
Existing private SQLite files are preserved. The historical import script is a separate manual
operation; session-path repair never imports private history or restores deliberately deleted threads.
No whole-home linking or copying.
Deletion verifies paths, junction tag and target, rejects unexpected reparse points, detaches
both links without recursion and deletes only the private tree, after canonicalizing every shared
database reference through that profile. It never recursively traverses
the shared sessions directory.

## User operations

- Add: new official CLI login or explicit copy of default `auth.json`, plus name/note.
- Open: a transient `CodexThreadReader` app-server connection lists all pages of interactive,
  non-archived threads from shared SQLite (`useStateDbOnly`, no provider filter). Merge saved Desktop
  workspace roots and normalize Windows device paths, UNC/WSL aliases and verified historical mount paths.
  `WorkspacePaths` checks original POSIX cwd values in shared SQLite read-only for the listed IDs: Windows
  app-server can project `/home/...` onto its current drive. Only an exact matching projection is restored;
  RPC still owns membership/titles/order. Linux paths resolve against known WSL roots, scoped by explicit
  project assignments, using the longest unambiguous case-sensitive Linux prefix. Unresolved paths remain
  visible and unavailable rather than being interpreted as local Windows directories. No database writes.
  `WorkspaceCatalogService` separates explicitly projectless Desktop chats and manager chat workspaces;
  a missing folder or null project ID alone never makes a project chat projectless. Desktop state is read only.
  The picker has project/session and projectless tabs, search, refresh, new-chat and exact-ID resume actions.
  Missing projects remain visible; Browse can relocate a selected session for launch without rewriting history.
  CLI receives an explicit `--cd` for exact-ID resume. New projectless chats use the Desktop default layout
  `<UserProfile>/Documents/Codex/YYYY-MM-DD/new-chat[-N]` with `work` and `outputs`. Atomic directory
  creation avoids collisions with Desktop or other launches. The Desktop 26.924 cwd classifier recognizes
  these paths without a projectless-ID entry or modifying its in-memory/global state. Its historical dated
  layout is recognized too. Explicit project assignments take precedence. Existing chat workspaces are reused.
  Legacy `manager-chats` remains discoverable; the explicit offline Python repair registers old chat IDs/path
  hints after checking Desktop is closed, with a backup and concurrent-change checks. No history or file moves.
  API failure retains the last complete successful catalog per shared/profile home in the same process,
  with an explicit stale warning. First-load failure is an error. Cancellation never replaces cached data.
  Automatic JSONL catalog fallback has been removed; RPC errors preserve code, method and sanitized
  executable version in logs, without raw response text or stderr.
  Opening a project permits ordinary UNC paths and directory links; destructive profile operations retain
  their original strict local-drive and no-reparse validation.
- Login: prefer PowerShell 7; authorized Windows PowerShell 5.1 fallback uses UTF-8 setup.
  Successful login exits its terminal; failed login leaves the terminal available.
- Refresh: a transient native Codex app-server subprocess reads `account/rateLimits/read`
  over stdio. Every returned quota bucket/window is represented. Errors preserve a stale
  snapshot instead of inventing zero usage. No model turn or reset is requested. Manual requests
  run dependency detection, profile validation and status/quota reads off the UI thread. A per-account
  in-flight set permits concurrent requests for different accounts while excluding automatic refresh
  and Warm up for the same account. Results are committed and saved on the UI thread.
  Only affected card content is updated; the card and its action buttons retain their identities.
  Card heights are chosen when building the list and stay fixed during refresh; extra quota/error
  rows scroll inside a bounded quota viewport. Focus leaves a busy card for the list before disabling
  it. Scoped ScrollToControl suppression preserves the current viewport during synchronous updates,
  and pointer focus cannot scroll buttons under the mouse. Keyboard focus still reveals off-screen
  controls, and user scrolling during a request is preserved at completion. Closing cancels the
  bounded refresh subprocesses; failures update the card without a modal error dialog.
- Apply: after confirmation to close the main Codex clients, atomically replace only the
  configured default home's `auth.json`. The manager does not terminate Codex processes.
- Details: edit name/note without changing the account ID, profile or authentication.
- Automatic Refresh: one background request at a time, two seconds after startup and after each
  completion. Only the active card is disabled; dependency detection is reused. Closing cancels the request.
- Use reset credit: explicit per-account confirmation invokes the official consume method in that
  profile's isolated app-server. Persist the idempotency key before sending; uncertain retries reuse
  it across restarts. This operation never purchases credits or runs from the automatic timer.

## Distribution boundary

### Desktop project grouping (1.12.8)

The workspace catalog reads paginated `project/list` on the same short-lived app-server connection
as `thread/list`. Both must succeed before replacing the cached catalog. Current API projects own
names and roots; the retired `local-projects` JSON cache cannot override them or restore deleted
projects. Current projects form one catalog entry per project ID, even when they have multiple
roots or share roots with another project. Explicit server assignments take precedence over pending
Desktop assignments. Unassigned CLI sessions match exact roots, preferring a single-root project,
then a primary-root match. Unresolved ties remain separate folder entries; no name-based merging
or arbitrary API-order tie breaking occurs. Nested folders do not inherit a project without an
assignment. These display memberships are excluded from existing MCP response fields.
The picker column shows names only and orders projects by their latest chat update (1.12.9),
with projects without chats last. Paths remain in the details and search. The picker searches
names, all project roots, chat titles and chat cwd values. Refresh retains
selection by project ID and chat ID. New chat uses the first available project root (otherwise the
primary root is displayed as unavailable); Resume always uses the selected chat's own cwd and checks
its availability independently. Rootless projects retain assigned chats for display and Browse.
Chat names still come from `thread/list`; no session, directory or Desktop metadata is renamed.
Only assignments explicitly pending Desktop migration may use a legacy project ID, mapped to an
existing API project for the same shared home. Owner-scoped projectless outputs are read only when
their owner is unambiguous. Multiple owner entries are never combined. The metadata-only managed
resume request sets `excludeTurns=true`, avoiding a full history response.

### Chat history (1.13.0)

The main window opens the shared home directly through a short-lived Codex app-server.
The GUI paginates `thread/list` for one archive state at a time and reuses project grouping.
Attached chats use a separate `attachedToThreadId` scope. SQLite is read-only. The index
checks canonical paths, archived state, timestamps, pin state and attachment counts. It
traverses spawn edges only when the child source identifies the same parent. Sizes cover
the indexed physical rollouts including agents, excluding independent attached chats.

Archive, restore and delete map to `thread/archive`, `thread/unarchive` and `thread/delete`.
Only an explicit GUI confirmation can initiate a batch. Delete additionally requires
archived chats, no remaining attachments and a typed count. The service compares a fresh
catalog with the preview and checks revisions, file headers, runtime owners and writer locks
before each call. Codex owns the mutation and handles agent descendants. Checks are advisory
across processes and cannot make multiple RPCs atomic. Each result is verified separately.
An error or uncertain response stops the batch without retrying or rolling back earlier
successes. A failed refresh disables changes until a fresh listing succeeds. No cleanup
action is exposed through MCP.

### Session status and Resume context (1.12.10)

Multiple files can carry the same `session_meta.payload.id`. For each status or saved-context read,
Manager queries the active thread's `rollout_path` in `state_5.sqlite` through a read-only connection.
It closes the connection before opening the transcript. A profile alias must point to the shared
`sessions` directory through a verified junction. Both plain and Zstandard files are checked for
the expected thread ID. The reader keeps the verified stream open for the tail or context scan.
An unavailable index, archived row, missing file or invalid header yields unknown rollout status
and no saved context. Manager never searches by filename or modification time for a substitute.
The project picker still lists chats through the app-server API.

### Shared-session maintenance (1.12.0)

Since 1.13.1, Chat history can audit missing chats independently of the API catalog.
The GUI holds the Manager lock and asks for confirmation before repairing broken profile
references. Its scope matches `--session-store-repair --broken-only`. The transaction compares
the entire audit with the preview, including working aliases, but updates only verified
missing references. A changed selection or live Codex process blocks the batch. After the
commit, API verification lists each relevant archive state and attachment owner separately.
An API error after commit is reported separately from a transaction failure.

`--session-store-audit` reads `state_5.sqlite` in a read transaction. `--session-store-repair`
holds the Manager lock and uses Windows `winsqlite3.dll`, with no bundled native library or Python
dependency. Supported migrations 59–64, required column types and known trigger events are checked
before writes. The repair command checks the current paginated API before updates, then optionally
verifies visibility with `--verify-api`. Audit never starts an app-server. Unknown state database
generations, failed migrations and trigger changes fail closed.
The current integration targets are CLI 0.180.0 and Desktop backend 0.180.0-alpha.5.1. Migrations
62–64 add attached-parent metadata, session model IDs and interactive-listing indexes; they do not
change the path columns or introduce path-update triggers.

Only managed profile aliases into shared `sessions`/`archived_sessions` become repair candidates.
Existing canonical device-prefixed paths remain unchanged. Every file header must identify the same
thread; paths, junction targets and ordinary ancestors are verified. Files and directories are pinned
against replacement during repair. `BEGIN IMMEDIATE`, an in-transaction re-audit, compare-and-swap
updates and repeated idle checks protect the complete batch; only `rollout_path` is written. Profile
deletion runs this guard before detaching either junction. Active `codex` or `ChatGPT` processes block
writes/deletion conservatively even if they use another home; no client is terminated.

Since 1.12.2, verified state migrations 59–61 are accepted while the required columns and trigger
guards remain enforced. Migrations 60/61 add guardian feedback and read receipts; neither requires
rewriting threads or history. Audit reports the actual migration, and repair rejects a migration
change since audit. Unsupported versions and failed migrations stop maintenance before mutation.
`--delete-account` requires an exact ID plus expected name and an exclusive account-store lock;
it invokes the same guarded profile deletion and removes only that account's metadata. The optional
deferred helper deletion runs only after clients close. No account deletion is exposed through MCP.
Private read-only plugin/Git cache files have only their read-only flag cleared before deletion, inside
the pinned and validated profile tree after shared junctions are detached. Shared file attributes stay unchanged.

Since 1.12.1, `RolloutFile` resolves a logical `.jsonl` to its existing `.jsonl.zst` sibling when
needed, preferring a live plain file if both exist. Managed ZstdSharp.Port 0.8.8 decodes a read-only
stream without materializing files on disk; decoding errors become bounded I/O diagnostics.
The audit retains the logical canonical database path and reports the physical file separately.
Repair pins/verifies that physical file and detects compression changes between audit and commit.
Session discovery remains RPC-based; local status/context readers and resume preflights also support
compressed rollouts. Tail reads retain only the last 1 MiB of decompressed bytes. Unknown/corrupt
compression cannot pass identity verification. Startup errors log type/HResult/executable, while
successful GUI startup records its version; credentials and raw error responses are excluded.

`scripts/finish-update.ps1` is a one-shot offline helper: it waits for Codex and Manager processes to
exit, verifies the staged release hash, repairs, compares transcript hashes and checks API visibility,
then promotes the portable executable and updates MCP registration. It records local status/results
without making database backups. Existing clients remain on their original binary until closed.

Source control excludes all runtime account data. Release ZIPs use an explicit allowlist:
exactly `CodexAccountManager.exe`. Public documentation remains on GitHub. Never zip a used portable directory wholesale.
The .NET apphost provides a runtime download dialog when the required desktop runtime is absent.

### MCP recovery (1.12.4)

MCP initialization/tool listing does not launch a bridge. A tool call reconnects on demand after a
failed pipe connection; only this pre-delivery failure is retried. A lost response, protocol error or
operation error is returned to the caller without replay. `bridge-start.lock` serializes startup
across clients; a held account-store lock makes startup wait for the existing GUI/host, with a
25-second bound and at most one child launch per attempt. Workers and CLI terminals are untouched.
The listener reserves one of ten connection slots before creating each Windows pipe instance, so
capacity causes backpressure instead of terminating the listener. Each connection retains its
90-second read deadline and 1 MiB input limit.

Register MCP against the stable portable executable, not a `versions/<version>` staging path.
`scripts/repair-shared-sessions.ps1` is an immediate, user-run offline repair: all clients must
already be closed, the normal database guards apply, and transcript hashes/API visibility are checked.
It does not schedule work, stop clients, remove accounts or promote a release.

## Interactive MCP sessions (1.11.1)
MCP start/resume/switch defaults to a visible PowerShell 7 terminal and passes `text` once as a quoted positional CLI prompt after `--`. Native TUI owns subsequent keyboard input. The Manager retains process identity, account, cwd and exact stored thread; quota and bounded rollout reads require no desktop access. Explicit `visible=false` selects the independent app-server host for full protocol control.
`session_open_terminal` validates the target profile, history and representable saved context before stopping the old owner, then opens the same thread/account. Active transfers interrupt current work and require caller authorization. A live terminal is reused rather than duplicated. Saved model, effort, approval and sandbox settings are supplied to the CLI command.
Sessions is a separate viewer with Open terminal/Stop and an explicit Force stop after graceful shutdown fails. Closing it does not close workers. A versioned executable can share the parent portable data root. The release promotion helper waits for all users of the original executable to exit; it never terminates sessions.

## Process identity during startup (1.11.2)
New PowerShell terminals and managed workers register through `SessionRuntime.RegisterProcess`.
`Process.MainModule` may be null before the child initializes its loader. Image identity instead comes
from [QueryFullProcessImageNameW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-queryfullprocessimagenamew)
on the process handle; the executable path is never assumed from launch arguments. Liveness and stop
checks use the same image query and still verify PID and creation time. A failed/exited registration
does not write a live session or retry launching another process. The registry format is unchanged.
