---
name: nexus-free
description: Direct route for any Windows command or script that needs Administrator / SYSTEM elevation, without a UAC prompt.
---

# NexusFree

MCP server for universal elevation shared by Claude, Codex and Antigravity.

The server's instructions and the tool descriptions say when and how to call `free`, `free_result` and `free_status`. This
guide keeps the points that matter most and adds what they do not say.

## Keep in mind

- Keep to the requested scope: a diagnosis stays a diagnosis. Needing elevation does not change the goal of the operation.
- SYSTEM has its own profile, environment and current directory: use absolute paths for the user's scripts and files, or
  `as_user=true` for what belongs to the user's account.
- The scheduled task being present does not prove execution: check the actual result.
- Cancelling a call stops its command and the processes it started, but undoes nothing: check the actual state before
  going on.

## Beyond the tool descriptions

- `winget` writes UTF-8: before piping or capturing its output, set
  `[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)`.
- In an app with MCP background tasks, a command over 10 seconds goes on as a task that ends with the command, and
  `timeout_seconds` is not used.
- Reading the exit code: a program's own code is kept (3010 and 1641 usually mean success with a restart, robocopy
  succeeds below 8). Code 0 with a `[Warning]` means that something was written to standard error on the way, or that a
  program failed inside a function or a script block: read it before calling the work done. A stopped command comes back
  with exit code 130 and is never a success.

## Logs: finding a failure

- `elevation.log` (written by the `SYSTEM` side, rotated at 1 MB into `elevation.log.1`, readable by the authorized
  account): one line per step of a request, by its id: `Running request`, `finished (ExitCode: N) in S s`, `stopped`,
  `refused:` with its cause (the file's owner SID, unreadable JSON, no command) and `failed` with the exception. Never
  the command. Read it with `free_status(id)` when `free` or `free_result` returns an error you cannot explain.
- The shared journal `%USERPROFILE%\.nexus\journal\free\<agent>\<YYYY-MM>.jsonl`: one line per tool call, `appel` =
  the request id. `issue` is `✓` or `✗` (with a short `erreur`), `~` for a wait that timed out (`délai dépassé`: the
  command keeps running), for a `free_result` that found it still running or waiting, and for exit codes 3010 and 1641
  (`redémarrage nécessaire`); the `free_result` line that reads the end carries the command's real outcome. A client
  that is not Claude, Codex or Antigravity is journaled under `unknown`.
