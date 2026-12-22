---
name: nexus-free
description: Direct route for any Windows command or script that needs Administrator / SYSTEM elevation, without a UAC prompt.
---

# NexusFree

MCP server for universal elevation shared by Claude, Codex and Antigravity.

## Direct routing

- For any Windows operation that needs Administrator / SYSTEM elevation, call `free` directly with the command or
  script suited to the requested operation. The choice depends on the privileges needed, never on a list of command
  names. It also covers commands, binaries and scripts that appear in no example.
- When the operation is known, do not start with a web search, a non-elevated attempt or another elevation method.
  If its syntax must be checked, check it, then run the elevated operation through `free`.
- `free_status` is for diagnosis when `free` fails or when the user asks about the bridge; it is not a prerequisite
  to every command. The task being present does not prove execution: check the actual result.
- Keep to the requested scope: a diagnosis stays a diagnosis; a repair or a change runs when it is asked for. Needing
  elevation does not change the goal of the operation.
- SYSTEM has its own profile, environment and current directory: use absolute paths for the user's scripts and
  files, or `as_user=true` for what belongs to the user's account.
- The wait timeout of `free` does not stop the SYSTEM command: it keeps running. The timeout message gives the
  request id; read its state and its result with `free_result(id)` before running again an operation that could run
  twice.
- Cancelling a `free` call (the user interrupts) stops its command and the processes it started. What it had already
  done is not undone: check the actual state before going on.

## Tools

### `free(command, as_user=false, timeout_seconds=600)`
Runs any PowerShell command or binary with `SYSTEM` rights, without any UAC window.
* `command` (required): exact PowerShell command, binary or script call to run elevated. It runs in PowerShell 7
  (`pwsh`) when it is installed for all users, else in Windows PowerShell 5.1, never in cmd:
  - call a program with `& "C:\path\tool.exe" args`;
  - `&` is not a cmd chain (it starts a background job): use `;` or `if ($?) { ... }`;
  - avoid a nested `powershell -Command "...$..."` (`pwsh` expands `$` first): prefer `-File` or single quotes;
  - run a UTF-8 script without BOM with `pwsh -File`, not `powershell.exe` 5.1 (which reads it in the ANSI page).
* `as_user` (optional, default false): `true` runs it elevated as the signed-in user instead of `SYSTEM`, without any
  window, for what belongs to the user's account: `winget`, `HKCU`, the user profile and its files. Everything else
  stays under `SYSTEM`. `winget` writes UTF-8: before piping or capturing its output, set
  `[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)`.
* `timeout_seconds` (optional, default 600): longest wait in seconds; the command keeps running past it.
  In an app with MCP background tasks, a command over 10 seconds goes on as a task that ends with the command, and
  this limit is not used.
* Returns: the exit code and the command's output, standard error last under `[Standard error]`; an error is flagged
  with `isError`. The exit code is that of the last statement (a program's own code is kept: 3010 and 1641 usually mean
  success with a restart, robocopy succeeds below 8). Code 0 with a `[Warning]` means that something was written to
  standard error on the way, or that a program failed inside a function or a script block: read it before calling the
  work done. A stopped command comes back
  with exit code 130 and is never a success.

### `free_result(id)`
Reads the result of a `free` request whose wait timed out. Runs nothing.
* `id` (required): the request id of the timeout message (`req-...`).
* Returns: the exit code and output once the command has ended (kept 24 hours, readable again), or its state: still
  running, waiting for the SYSTEM task, or unknown.

### `free_status(id=None)`
Checks the health of the SYSTEM bridge: the scheduled task's state and last run, and the communication spool. Runs
nothing.
* `id` (optional): a request id (`req-...`); only that request's lines of the SYSTEM log are shown.
* Returns: the state, with `logLines`, the last 30 lines of `%ProgramData%\NexusFree\logs\elevation.log` (or those of
  `id`, the previous log `elevation.log.1` included).

## Logs: finding a failure

- `elevation.log` (written by the `SYSTEM` side, rotated at 1 MB into `elevation.log.1`, readable by the authorized
  account): one line per step of a request, by its id: `Running request`, `finished (ExitCode: N) in S s`, `stopped`,
  `refused:` with its cause (the file's owner SID, unreadable JSON, no command) and `failed` with the exception. Never
  the command. Read it with `free_status(id)` when `free` or `free_result` returns an error you cannot explain.
- The shared journal `%USERPROFILE%\.nexus\journal\free\<agent>\<YYYY-MM>.jsonl`: one line per tool call, `appel` =
  the request id. `issue` is `✓` or `✗` (with a short `erreur`), `~` for a wait that timed out (`délai dépassé`: the
  command keeps running) and for a `free_result` that found it still running or waiting; the `free_result` line that
  reads the end carries the command's real outcome. A client that is not Claude, Codex or Antigravity is journaled
  under `unknown`.
