# Changelog

## 1.13.1 — 2026-12-29

- Add **Repair paths…** to Chat history for chats hidden by disconnected profile paths. Preview the affected IDs and confirm an offline repair of broken references only. Keep working paths, transcripts and archive state intact.
- Accept `codex://threads/<ID>` links in Chat history search. Check attached chats under their owning thread when verifying repairs.
- Add `--broken-only` to the repair command and `-BrokenOnly` to the PowerShell helper. Existing full repair and MCP tools remain available.

## 1.13.0 — 2026-12-26

- Add Chat history for local chats across accounts. Search by title, project, folder or ID, filter by age and sort by size or last update.
- Archive, restore and permanently delete checked chats through Codex. Deletion requires archived chats and a confirmation matching the selection count.
- Show indexed transcript sizes including compressed agent files. Manage attached chats separately. Recheck the selected files, writer locks and agent relationships before each operation and stop on uncertain results.
- Keep all history actions in the GUI. No new MCP tools or database migrations.

## 1.12.10 — 2026-12-26

- Fix stale session status, final replies and saved Resume settings when multiple rollout files share a thread ID. Follow Codex's active SQLite path and verify the file header before reading.
- Support plain and Zstandard rollouts, including paths through a verified profile junction. Unavailable or invalid entries yield unknown rollout status and no saved context. No history migration or MCP parameter changes are needed.
- Validate CLI 0.180.0 and Desktop backend 0.180.0-alpha.5.1 on schema 64. Pin CI to CLI 0.180.0.

## 1.12.9 — 2026-12-03

- Show only project names in the picker column; retain paths in the details and search.
- Order projects by their most recently updated chat, including activity across multiple roots. Projects without chats appear last. Refresh preserves the selected project and chat when rows move.

## 1.12.8 — 2026-12-03

- Group current Desktop projects by project ID across all their roots. Honor server assignments and explicitly pending Desktop migration assignments, including projects sharing a directory.
- For unassigned CLI chats, infer an exact-root project by preferring a dedicated root, then a primary root; keep unresolved ties visible as folder entries. Never merge projects by display name or change stored assignments.
- Search secondary roots and assigned chats; retain project/chat selection after Refresh and rename. Resume uses the selected chat's cwd, with availability checked separately from the New chat root.
- Fix the live split between “Thiet ke mach” and “Thiết kế mạch VSYS”: all 19 sessions appear in one project. Keep existing MCP fields and parameters; no transcript or database repair is required for this display issue.
- Validate CLI 0.173.0 and Desktop backend 0.173.0-alpha.4.1; pin CI to CLI 0.173.0.

## 1.12.7 — 2026-11-29

- Read Desktop workspace metadata from `.codex-global-state.sqlite` after its settings migration. Prefer the live SQLite snapshot to retired JSON and refresh committed WAL updates.
- Read only selected workspace keys in the global scope; retain owner isolation. Unsupported, locked or malformed SQLite metadata reports a warning without reviving stale JSON or losing API sessions.
- Document the separate history of cloud Work/dot conversations, which are not local Codex CLI sessions.
- Validate CLI 0.172.0 and Desktop backend 0.171.0-alpha.13.2; state migration 64 remains supported with existing maintenance guards.

## 1.12.6 — 2026-11-24

- Support verified state migrations 62–64 for offline shared-session maintenance and profile deletion. Preserve attached-parent, session model-ID and listing metadata; unknown schemas, changed triggers and active clients still block writes.
- Read current project names and roots through paginated `project/list`. Desktop's retired JSON project cache no longer overrides renames or restores deleted projects. Keep the whole last successful catalog when either listing API fails.
- Resolve only explicitly pending legacy project assignments through the current host's migration mapping; read owner-scoped projectless metadata without mixing owners.
- Resume managed sessions with `excludeTurns` to avoid the deprecated full-history response.
- Validate CLI 0.170.0 and Desktop backend 0.171.0-alpha.13 with plain/compressed fixtures, project rename, profile deletion, archive/unarchive and metadata preservation.

## 1.12.5 — 2026-11-01

- Show Desktop project names from `local-projects` for every matching root, including WSL paths whose folder names differ after a project rename. Refresh rereads the saved name.
- Search project labels as well as directory paths and chat titles; searching a renamed project keeps its chats available to resume.
- Preserve launch paths, chat titles, IDs, project membership and the existing MCP response fields. Conflicting root labels keep the folder name; discovery does not write Desktop metadata or session databases.

## 1.12.4 — 2026-10-26

- Recover existing MCP clients after the Manager GUI or background bridge closes. Initialize MCP without starting a host; start one on demand and serialize competing startup attempts across processes.
- Retry only failures before a pipe connection is established. Never replay a delivered operation after a lost reply or application error.
- Keep the named-pipe listener alive when ten requests are in flight, with bounded connections and backpressure instead of an unobserved listener failure.
- Verify current CLI 0.164.0 and Desktop backend 0.164.0-alpha.11.1 against plain and compressed session fixtures. Retain schema 59–61 guards and existing MCP tools.
- Add an immediate offline path-repair script with transcript hashes and API verification; it does not wait, stop applications or delete accounts.

## 1.12.3 — 2026-10-18

- Fix WSL projects shown as missing `D:\home\...` folders when Windows app-server serializes a Linux cwd as a local drive path. Recover matching original cwd values by thread ID using read-only SQLite; retain RPC membership, titles and ordering.
- Resolve Linux cwd against saved WSL roots and explicit UNC session paths, honoring project assignments and the most specific unambiguous root. Keep unresolved Linux paths visible without guessing a distro or rewriting history.
- Cover RPC projection recovery, Windows path preservation, ambiguous distros, case-sensitive Linux matching, nested roots, project grouping and resume arguments.

## 1.12.2 — 2026-10-17

- Support verified Codex state migrations 60 and 61, which add guardian feedback and thread read receipts without changing rollout path columns. Report the actual migration and reject future schemas, incomplete migrations and schema changes during repair.
- Fix account deletion blocked by the former migration-59-only check. Add an explicit offline deletion command with exact account ID/name matching, the existing process and filesystem guards, and shared-history preservation.
- Delete private read-only Git/plugin cache files safely after detaching shared links; preserve attributes and contents of shared transcripts.
- Allow the deferred update helper to perform one explicitly requested account deletion after clients close. MCP tools and parameters are unchanged.

## 1.12.1 — 2026-10-14

- Recognize idle rollouts compressed as `.jsonl.zst` while SQLite retains logical `.jsonl` paths. Stream-decode audit metadata, session status and saved context without creating disk copies; resume preflights now find compressed chats.
- Preserve logical paths during repair, pin/hash the physical compressed files, and reject corrupt frames, mismatched IDs or compression races. Keep the current RPC discovery contract and schema guards.
- Record Manager version on GUI startup and sanitized startup failure diagnostics. Embed ZstdSharp.Port and its license notice in the single portable executable.

## 1.12.0 — 2026-10-13

- Prevent disappearing chats and `no rollout found` archive failures after account deletion by verifying and canonicalizing shared SQLite rollout paths before detaching profile junctions.
- Add read-only session-store audit and transactional offline repair commands using Windows SQLite. Reject missing/mismatched files, unsafe paths, unknown schema, busy databases and concurrent changes; preserve transcripts and all non-path metadata.
- Remove automatic JSONL session-list fallback. Keep the last successful catalog with a stale status on API errors and log sanitized RPC method, code and executable version.
- Validate CLI 0.162.1 and Desktop backend 0.162.0-alpha.17.2; retain existing MCP tool parameters. Add staged portable promotion that waits for clients to close before repair and update.

## 1.11.2 — 2026-10-03

- Fix terminal and worker registration when Windows has not yet initialized process modules; verify process identity through the kernel image query.

## 1.11.1 — 2026-10-03

- Add Open terminal to transfer the same stored thread/account to a normal interactive CLI without a new model turn. Add a Sessions window for managed background workers and interactive terminals, with current activity, latest response, Stop and explicit Force stop controls. Closing the viewer leaves CLI workers running.
- MCP start/resume/account switching now open a visible interactive terminal by default, with the initial prompt passed as one quoted CLI argument. Preserve saved model, effort and permission policy. Explicit visible=false selects app-server control.
- Show the owning session when Resume finds an existing worker. Distinguish completed idle workers from active work and recover current state from bounded rollout records.
- Classify quota-exhausted turn completion as failure, ignore partially written records and verify process identity before manual stop. Stop finished workers even when their protocol pipe is unresponsive.

## 1.11.0 — 2026-10-03

- Add 15 stdio MCP tools and a current-user named pipe; auto-start a headless Manager when the GUI is closed. No desktop input or unlock required.
- Persist Manager terminal identities and add independent Codex CLI app-server workers for resume, prompts, steering, explicit approvals, interruption and stop.
- Transfer existing terminals explicitly or switch accounts for the same stored thread after quota/exclusion checks. Preserve saved model, reasoning effort and permission policy; refuse duplicate owners.
- Keep notes/auth outside MCP results. No reset-credit, deletion, login or global-auth replacement tools.

## 1.10.4 — 2026-10-01

- Keep account cards and action buttons in place during manual/automatic Refresh and Warm up. Update content without replacing cards or changing their outer heights.
- Prevent focus-driven scrolling while disabling a busy card and during mouse clicks; retain keyboard navigation and scrolling while requests run.
- Show extra quota/error rows in a scrollable quota area so new results do not move other accounts.

## 1.10.3 — 2026-09-27

- Fix the Codex interactive terminal warning when the manager inherits `TERM=dumb` from its parent. Set `xterm-256color` inside newly opened CLI/login/resume consoles, preserving other terminal settings and the parent environment.

## 1.10.2 — 2026-09-27

- Fix new projectless chats using manager-only folders that Desktop did not recognize. Use Desktop's dated Documents/Codex layout with collision-safe names, work and outputs directories.
- Match Desktop's cwd classification for CLI-created projectless chats without changing its live global state. Preserve explicit project assignments and existing chat workspaces.
- Add an offline repair for 1.10.0/1.10.1 projectless chat membership with backup and Desktop-running checks; preserve working files, cwd and conversation history.

## 1.10.1 — 2026-09-27

- Manual Refresh locks only its account card. Other accounts can refresh concurrently, and the account list remains scrollable.
- Manual/automatic refresh and Warm up update only the affected card, preserving other controls and the scroll position. Card heights remain aligned when quota rows change.
- Prevent overlapping operations on the same account, cancel refresh subprocesses on close, and retain cached quota on failure without blocking the UI with a dialog.

## 1.10.0 — 2026-09-27

- Discover current CLI/Desktop sessions through paginated app-server `thread/list` and merge Desktop workspace roots. Keep a visible legacy JSONL fallback for older/unavailable APIs.
- Split Open CLI into Projects and Chats without project, with title search, refresh, new chat and exact-session resume. Projectless chats no longer appear as project folders.
- Support UNC/WSL shares, normalize WSL host aliases and repair historical mount paths only when the real destination exists. Browse can resume a missing-folder session in its new location.
- Start projectless chats in separate persistent workspaces; resume existing projectless chats even when their former workspace is gone. Preserve account isolation and shared session data.

## 1.9.0 — 2026-09-16

- Share Desktop SQLite session metadata and paginated history across every account window while keeping file credentials private. Apply the setting to existing profiles before launch and pass an explicit CLI override.
- Share archived sessions too; account deletion validates and detaches both junctions without traversing shared data.
- Normalize Windows device prefixes and existing WSL drive mounts in project discovery. Label junction status accurately as session-file linking.
- Add an explicit dry-run maintenance script for importing CLI-only history and repairing nonexistent `C:\mnt\<drive>` working directories with verified Windows destinations. Preserve original databases and conversation files.

## 1.8.0 — 2026-09-12

- Add a per-card Warm up button: send `reply "OK"` with `codex exec --ephemeral` in the background without saving session files.
- Use an empty temporary working directory, ignore user config/rules, and request read-only execution. No automatic retries; cancel on close and time out after 90 seconds.

## 1.7.0 — 2026-09-12

- Compact account cards: name and ID share a row; login/plan and shared sessions share a row; note and update time share a row.
- Reduce row spacing and padding while preserving full quota rows, equal card heights, tooltips and all actions.

## 1.6.0 — 2026-09-12

- Run automatic quota refresh in the background without locking the whole interface, one account at a time, with a two-second delay after startup and between completed attempts.
- Reuse detected CLI dependencies and avoid scanning/writing every profile config on startup.
- Add Use reset credit to each card's menu with account-specific confirmation and persistent idempotency keys for uncertain retries.
- Cancel background quota work when the manager closes.

## 1.5.1 — 2026-09-12

- Wait 60 seconds after the quota reset timestamp before the one-time automatic Refresh to allow for server delay.

## 1.5.0 — 2026-09-12

- Golden cards for weekly-only accounts; gray cards at 10% or less in either five-hour or weekly quota, with pale gold for weekly-only accounts.
- Equal card heights and plan type on the existing login-status line when returned by Codex.
- Rename Open to Open CLI and Resume to Resume in CLI.
- Automatically refresh once per known reset timestamp while the app is open; persist attempts across restarts and retain manual retry on failure.

## 1.4.0 — 2026-09-06

- Switch all app labels, menus, dialogs, errors and quota text to English.
- Render previously cached quota labels in English without changing stored account names or notes.

## 1.3.0 — 2026-09-05

- Edit account name and note through the Details dialog.
- Close login terminals automatically on successful login; retain them after failure.
- Sort project folders by repo name, then full path; missing folders appear last.
- Publish source and a clean framework-dependent Windows x64 portable package.

## 1.2.0 — 2026-09-05

- Display every quota window/bucket returned by the official app-server, including weekly-only accounts.
- Apply a managed login to the main Codex home after confirmation.
- Enforce file credential storage in profile TOML and CLI arguments.
- Prefer PowerShell 7, with UTF-8 setup for the authorized PowerShell 5.1 fallback.
- Add targeted cleanup of generated files without following junctions.

## 1.1.0 — 2026-09-05

- Lightweight portable executable without an embedded .NET runtime.
- Branded account cards, separate account/settings forms and optional default-account import.
- Copy original TOML settings during account creation.
- Select a project folder discovered from original sessions before Open.

## 1.0.0 — 2026-09-05

- Initial profile management with isolated Codex homes and shared-session NTFS junctions.
- Atomic metadata storage, safe account deletion and Windows integration tests.
