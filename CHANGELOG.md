# Changelog

All notable changes to the **NexusFree** product are documented in this file.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

## [1.7.12] - 2027-01-01

### Fixed
- Antigravity: a command that lasts more than 3 minutes is no longer stopped halfway. Antigravity gives up on a tool call
  after 3 minutes, which stopped the command. `free` now answers shortly before, and the command goes on: its result is read
  with `free_result`. A longer `timeout_seconds` is shortened too, as it is in Claude Code and Codex when it exceeds their own
  limits (30 minutes, one hour). Cancelling a call still stops its command.

## [1.7.11] - 2026-12-29

### Fixed
- A direct `free` call whose wait ran out before the SYSTEM task had taken its request (Codex, Antigravity, any app without
  background tasks): the request is taken back and the answer says that nothing ran, as background tasks already did. It
  could run later, a second time if it had been sent again. A command already running is still left to run.
- A request that nothing took in time and that cannot be taken back, because another program holds its file, is no longer
  marked as stopped: a command starting at that moment could be ended although nobody had asked for it. The answer says
  that the outcome is unknown, that the command may still run, and gives the id to follow with `free_result`. The same
  goes for a task that could not be started, and for an installation sent through NexusFree.
- A command that writes a huge output (a listing of a whole disk) gets its answer: the first 64 MB of standard output and
  of standard error are kept, and a line says how much was left out. A character of ordinary UTF-8 text cut by that limit
  is left out whole. The result was lost, and the command was said to be interrupted.
- Commands run at normal priority, as in an administrator terminal: the scheduled task gave them a below-normal processor
  priority and a low disk priority.
- Installation and update: an antivirus reading the new program, or the installed one, for a moment no longer makes them fail,
  and the installed program stays in place meanwhile.
- Journal: a command such as `whoami.exe;hostname.exe`, or on several lines, is recorded as `whoami.exe`. Part of the
  command's text could be written there as the program's name.

## [1.7.10] - 2026-12-28

### Fixed
- A command that the SYSTEM task had not taken after ten minutes was said to be over (background task `completed`, `--exec`
  ending with 124) while its request was still waiting: it could run later, a second time if it had been sent again. The
  request is now taken back first, and the answer says that nothing ran and nothing will.
- `tasks/cancel`: a task is `cancelled` only when its command was really stopped. A command that failed by itself just before
  keeps its real result, and one whose stop is not confirmed is read again where it is. A command stopped while it ran is
  still `cancelled` after a restart of the server.
- `NexusFree.exe --version`, which the installer asks of a package not installed yet, no longer writes
  `~\.nexus\status\free.json`: only a finished installation and a started server do. The file says `installed`, no longer
  "up to date", which was never checked. The tests no longer write it in the profile of whoever runs them.
- A last line without a line break, after lines in UTF-16: `你好`, whose bytes are all ASCII, came back as "`O}Y", and (since
  1.7.9) a short French line such as `passé!` as `慰獳⇩`.

## [1.7.9] - 2026-12-28

### Fixed
- A last line in Chinese or Japanese written in UTF-16 without a line break is read as it is: `東京` came back as `qg¬N`. It is
  recognized by the byte order mark or by the UTF-16 lines before it.

## [1.7.8] - 2026-12-26

### Fixed
- Exit codes 3010 and 1641 (usually: succeeded, restart needed) are journaled `~` (`redémarrage nécessaire`) instead of a
  failure, for `free` and `free_result`.
- An antivirus or indexing service that opens a request or an answer for a moment no longer loses it: a request stayed
  unanswered until a later call ran it, and the output of a command that had run was gone.
- A request left in the inbox for more than 24 hours (the PC went off, the task did not start) is refused instead of
  being run by the next call, whenever that came.
- `free` no longer says that nothing ran when its own task start failed, or its stop came, while another call's
  dispatcher had already taken the command, or was taking it. "Nothing ran" is said only once the request is out of the
  inbox; a request that another program keeps open is stopped instead, and its outcome is told as unknown.
- An update no longer rewrites `config.json` when the account is unchanged, and otherwise replaces it whole: a command
  sent at that moment could stay unanswered, or the update fail.
- Updating from a user folder whose name has a typographic apostrophe (`O’Brien`) works.
- A long output of short lines that hold NUL characters no longer takes seconds more for each megabyte, in most cases.
- A request that fails on a disk error (`tasks/cancel` with a full disk) gets an error instead of no answer.

## [1.7.7] - 2026-12-22

### Changed
- The plugin's description names Claude Code, Codex and Antigravity.

## [1.7.6] - 2026-12-22

### Changed
- The guide no longer repeats the server's instructions and the tool descriptions: it keeps a short reminder and what they
  do not say (winget's encoding, background tasks, reading exit codes, the logs).

## [1.7.5] - 2026-12-22

### Fixed
- A line that PowerShell starts and a native program ends (`Write-Host 'Résultat : ' -NoNewline; cmd /c ...`), or that was
  cut inside a character, keeps its accents.
- Lines that native programs draw come back as such (`├───`), not as `ÃÄÄÄ`.

## [1.7.4] - 2026-12-22

### Fixed
- On a French Windows, the no-break spaces of native programs (`dir`, `tasklist`, `dism`, `powercfg`...) came back as `ÿ`
  (`17ÿ635 octets`), and an accent on the same line could be lost with them.
- The README says which exit code comes back: that of the last statement.

## [1.7.3] - 2026-12-22

### Fixed
- Tables come back. Since 1.7.1, a command that ended in objects of one to four properties
  (`Get-Service | Select-Object Name, Status`) could answer with nothing and exit code 0, and lost all it wrote after
  them, errors included. A test now compares the output of everyday commands with that of PowerShell alone.
- A syntax error names its line. A command cut short (`... |`, `$x =`) is refused as PowerShell alone refuses it: it ran,
  with exit code 0.
- The shared journal no longer drops a line when two AI sessions write at the same moment.
- The documented provenance check of `get.ps1` works: it lacked `--signer-repo`, and failed on a genuine release.
- `--help` says what `--install --apply` does, and `--install` alone no longer claims that NexusFree is installed. The tool
  says that Windows PowerShell 5.1 is used when PowerShell 7 is not installed.

## [1.7.2] - 2026-12-22

### Fixed
- `NexusFree.exe --exec` waits for the command's end (24 hours at most) instead of giving up after 10 minutes with exit
  code 124 while it kept running: a long DISM repair passed for a failure, and could be started a second time.
- The shared journal keeps the cause of a French error: it was cut at the first apostrophe ("L").

## [1.7.1] - 2026-12-21

### Security
- The command is no longer on PowerShell's command line. Windows' PowerShell event logs keep that line when a command
  fails (always, with Windows PowerShell 5.1), and the PC's other accounts can read them. It now runs from a file only
  `SYSTEM` and Administrators can read, removed afterwards.

### Fixed
- Several `free` calls made at once could run the same command twice under `SYSTEM`, or drop one before it ran. Each
  request is now taken by one dispatcher alone.
- Output of `sfc` and `wsl` (UTF-16) is readable, captured by PowerShell or not.
- The program's exit code is also kept when an ignored error comes earlier in the same `if`, loop or `try`. A program
  that fails inside a script block or a function, or before `return`, is pointed out instead of passing for a success.
- Commands that begin with `using namespace` or `param()` run.
- With a Windows regional format such as Hindi or Georgian, every command came back as a failure without output.
- A background task has its request's id: `free_result` reads it, and it survives a restart of the server. A cancelled
  task says what became of its command. Tasks are announced for as long as a command may run.
- `free_status` and `free_result` refuse an argument they do not know; parallel calls no longer fill the log with false
  errors; a malformed message cannot end the server, and a notification is never answered.
- Codex waits for a command up to an hour instead of stopping it after 5 minutes.
- Installation: a failed copy leaves the previous dispatcher in place, an update whose `SYSTEM` side failed is tried
  again, and installing again repairs a `SYSTEM` side that no longer works.

## [1.7.0] - 2026-12-21

### Added
- `free` can run a command elevated as the signed-in user instead of `SYSTEM` (`as_user=true`, or `--as-user` after
  `--exec`), for what belongs to that account: `winget`, `HKCU`, the user profile. No prompt, no password, no window.
  It needs that account's Windows session (locked is enough) and an administrator account; it is refused, with the
  reason, when nobody is signed in or when Windows Administrator Protection is on. The default stays `SYSTEM`.

### Changed
- `free` refuses an argument it does not know instead of ignoring it: nothing runs, and the answer names it.
- CI: shared release workflows pinned to NexusSystem v1.12.9.

Restart the AI conversations opened before the update: their NexusFree server does not know `as_user`, ignores it and
runs the command as `SYSTEM`.

## [1.6.9] - 2026-12-21

### Changed
- In an app with MCP background tasks (Claude Code), a command that ends within 10 seconds is answered directly instead
  of becoming a task to come back to. A longer one still goes on in the background.
- Standard error is shown apart, after the output, under `[Standard error]`.
- `free_result` and `free_status` are declared read-only (`readOnlyHint`), so an AI app can call them without asking.

### Fixed
- The real exit code of the last program comes back. PowerShell reduced it to 0 or 1: an installer that answered 3010
  ("succeeded, restart needed") looked like a plain failure. 3010 and 1641 are now explained in the answer.
- A command whose first step failed and whose last step worked came back as an unmarked success. The exit code stays
  0, and the answer now warns that the command wrote to standard error.
- A background task no longer ends as failed after 10 minutes while its command is still running: it ends with the
  command. If the `SYSTEM` task is interrupted, it says so instead of waiting.
- A command could be shown as unknown while it ran, when two dispatchers met on the same request.
- `NexusFree.exe --exec` and `--result` are written to the shared journal: programs that elevate this way left no line.
- A request with a field of the wrong type gets an error instead of no answer at all.

## [1.6.8] - 2026-12-15

### Fixed
- The installer now enables NexusFree in Antigravity (`plugins.nexus-free.enabled` in
  `%USERPROFILE%\.gemini\config\config.json`): the plugin was written but stayed off until enabled by hand. A plugin
  you disabled stays disabled, other entries are untouched, and an unreadable `config.json` is never overwritten.

## [1.6.7] - 2026-12-14

### Added
- NexusFree speaks MCP 2026-07-28, the stateless revision: `server/discover`, `resultType` on every answer, and an
  unknown version refused with the supported ones (`-32022`). Initialize-based clients are unchanged.
- `free` runs as a background task (MCP Tasks extension) for a client that declares it, as Claude Code does: the
  call returns at once and `tasks/get` gives the command's outcome, so the agent keeps working during a long elevated
  command and resumes on its result. `tasks/cancel` stops the command, as a cancelled request does. Codex and
  Antigravity, which do not declare the extension, wait as before.

## [1.6.6] - 2026-12-11

### Changed
- What NexusFree tells the AI is always in English, as with the other Nexus MCP servers: the MCP instructions, the
  tool and parameter descriptions, and Antigravity's guide (the French copy of the guide is removed). What you read
  yourself (command line, results, errors) still follows the Windows display language: French on a French Windows,
  English otherwise.

## [1.6.5] - 2026-12-10

### Security
- Built with .NET 11.0.1, Microsoft's security update of 2026-12-08: NexusFree.exe, compiled ahead of time with Native AOT, embeds the fixed runtime.
  Nothing changes in how you use it; the update arrives like any other version.

## [1.6.4] - 2026-12-04

### Fixed
- Accents of native programs captured by PowerShell (a variable, a pipe) are readable: `iisreset` or `sc.exe` came
  back as `Tentative d'arr�t`. PowerShell decodes their output with `[Console]::OutputEncoding`, which NexusFree forced
  to UTF-8 while these programs write the OEM code page. The console now keeps its code page (no more `chcp 65001`),
  so native programs and PowerShell's decoding agree; PowerShell's own output is still written in UTF-8.
- Programs that write the ANSI code page instead of the OEM one are readable: `appcmd.exe` returned
  `╔chec de l'exÚcution`. A line that is not UTF-8 is read in whichever of the two pages gives text.
- Errors and warnings come back as text instead of a `#< CLIXML <Objs…>` block (`-OutputFormat Text`).
- No ANSI colour codes (`[33;1mAVERTISSEMENT`) in the output: plain text rendering, and `NO_COLOR` for the programs
  the command starts.

### Changed
- The description of `command` and the skill say that the command runs in PowerShell 7, never cmd: how to call a
  program (`& "path" args`), that `&` starts a background job instead of chaining, to avoid nested
  `powershell -Command "…$…"`, and to run a UTF-8 script without BOM with `pwsh -File`.

## [1.6.3] - 2026-12-01

### Added
- `free_status` shows the last 30 lines of the `SYSTEM` log (`logs\elevation.log`), or with its new optional `id` only
  that request's lines, the previous log included. Nothing read that log before, so an AI could not see why the
  `SYSTEM` side refused or failed a request. It is read as the calling account and never holds a command.
- `elevation.log` gives each request's duration.

### Changed
- `elevation.log` is renamed `elevation.log.1` at 1 MB (one previous file kept) instead of growing without limit. The
  rename stays in the logs folder, so both files keep its rights (read-only for the authorized account). Parallel
  dispatchers no longer lose a line when two write at once.
- A client that is not Claude, Codex or Antigravity (and an `--agent` with another name) is journaled as `unknown`
  instead of being counted as Antigravity.

### Fixed
- The cause of a refused request is written to `elevation.log`: the request file's owner SID, the position of
  unreadable JSON or a missing command (never the request's text). The log only said `failed (DispatchException)`,
  and the cause was lost with the answer after 24 hours.
- A `free` wait that times out is journaled `~` (`délai dépassé`) instead of a failure with exit code 124: the command
  keeps running. The `free_result` call that reads its end now journals the command's real outcome (`✓`, or `✗` with
  its cause), and `~` while it still runs or waits.

### Removed
- CI: the zizmor workflow audit. CodeQL (language `actions`) and OpenSSF Scorecard already audit the workflows.

## [1.6.2] - 2026-12-01

### Fixed
- A long command is no longer cut off without an answer. The `SYSTEM` task was limited to 30 minutes: past that,
  Windows ended it with the command, nothing was answered and `free_result` could only say the request was unknown,
  although a wait that times out is meant to leave the command running. The task has no limit of its own any more;
  NexusFree ends a command that is still running after 24 hours (as long as a result is kept) and answers it as such:
  exit code 137, the output written until then, and `stopped at the limit` in `logs\elevation.log`.
- A command longer than about 12,000 characters runs. It did not fit on a Windows command line once encoded and
  failed with "PowerShell could not be started"; it is now run from a script written to `staging` (`SYSTEM` and
  Administrators only), with the same output and exit code, and removed afterwards.
- What an interrupted run (a shutdown while a command ran) left in `staging`, a request with its command's text, is
  removed by the next run instead of staying there.

## [1.6.1] - 2026-11-30

### Security
- Installation refuses a spool folder it cannot vouch for. `%ProgramData%` lets every Windows account create folders,
  so another account of the PC could prepare `%ProgramData%\NexusFree` (or one of its folders) as a link or as its own
  folder before NexusFree was first installed, and later change the authorized account's requests before `SYSTEM` ran
  them. The setup now keeps an existing spool folder only when it is a real folder owned by `SYSTEM` or
  Administrators; otherwise it stops before installing anything and names the folder to remove. An installation made
  on a PC where no other account had prepared that folder was not exposed; updating checks it again.
- The `SYSTEM` shell is never taken from a folder an ordinary account can change. When PowerShell 7 is not in
  `%ProgramFiles%\PowerShell\7`, it is looked for in the system `PATH`: a `pwsh.exe` is now used only when it and its
  folder belong to `SYSTEM`, Administrators or TrustedInstaller and no other account can write there; otherwise
  Windows PowerShell is used.

### Fixed
- A malformed message from the AI app (a `method` that is not text, a cancellation whose `params` is not an object)
  no longer ends the NexusFree server of that session: it is skipped like any other unreadable line.
- `NexusFree.exe --exec`, `--result` or `--agent` without its value is refused with the usage text, instead of
  starting the MCP server, which waits on standard input and looks frozen.

## [1.6.0] - 2026-11-28

### Added
- Cancelling a `free` call stops its command. When the AI app cancels the call (you interrupt the agent), the
  command, the processes it started and theirs are ended under `SYSTEM`, instead of running on with nobody to read
  them. The outcome is recorded as stopped, never as a success: exit code 130, the output written until then, and
  `Request <id> stopped at its caller's request` in `logs\elevation.log`. A request still waiting for the `SYSTEM` task
  is withdrawn and never runs. `NexusFree.exe --exec` does the same on Ctrl+C. What the command had already done is
  not undone.
- `free_result(id)`: reads the result of a request whose wait timed out, by the id the timeout message gives. Once the
  command has ended it returns its exit code and output (kept 24 hours, readable more than once); before that it says
  whether the command is still running or still waiting. It runs nothing and reads the spool as your own account, so
  it opens no new way in. Same from a terminal: `NexusFree.exe --result <id>` (exit code 259 while it still runs).

### Changed
- A wait that times out still leaves the command running, on purpose (a long repair is read later with
  `free_result`); the timeout message now says so and names the id to read. The server's instructions and the plugin
  guide say the same in the three AI apps.

## [1.5.0] - 2026-11-27

### Changed
- Runs on .NET 11: the engine is compiled ahead of time with the .NET 11 toolchain. Nothing to install: it is
  still one native `NexusFree.exe` with no .NET runtime needed.

## [1.4.2] - 2026-11-27

### Fixed
- Journal: a SYSTEM command that fails without writing to stderr is recorded with its exit code (`exit code 1`)
  instead of no cause at all (the empty error text was not treated as missing; seen on 2026-11-25).

## [1.4.1] - 2026-11-27

### Changed
- Dependencies: xUnit v3 4.0.3 for the tests; CodeQL action 4.39.3, setup-dotnet 6.1.0, zizmor action 0.8.1 and the
  shared NexusSystem release workflows 1.8.0 in CI. Dependabot no longer proposes a new major of the AOT compiler
  and trimmer alone: they follow the .NET 10 runtime that global.json pins.

### Fixed
- `NexusFree.exe --help` printed nothing and seemed frozen: any argument the engine did not know started the MCP
  server, which waits on its input. `--help` (`-h`) now prints the usage, and an unknown argument is refused with the
  usage and exit code 2. With no argument, or with `--mcp`, the engine is still the MCP server of the AI apps.
- Build: the dispatcher waits for a command's output with `WaitAsync` instead of racing it against a `Task.Delay`
  that kept its timer running (analyzer CA2027, an error since 2026-11-21, broke the build).
- Tests: the error-mode check in a child process expects only the two bits always inherited
  (`SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX`): the runtime briefly sets exactly those two while it loads a
  native library on another thread, so a child started in that window lacked `SEM_NOGPFAULTERRORBOX` and the check
  failed now and then in CI. The full mode is still checked in the test process right after it is set.

## [1.4.0] - 2026-11-08

### Changed
- The engine is compiled ahead of time (Native AOT): one native `NexusFree.exe` per architecture, no .NET to install,
  no JIT at start-up. Measured on the same PC (x64), 1.3.4 single file → 1.4.0: file 70.2 MB → 4.1 MB; start-up
  (`--version`) 44 ms → 13 ms; an idle MCP server 44.3 MB → 15.5 MB of working set and 13.2 MB → 4.8 MB of private
  bytes; a simple elevated command end to end (`--exec "exit 0"`, request, SYSTEM dispatcher, answer) 413 ms → 292 ms
  (medians). The trimming and AOT analyzers run in every build with warnings as errors.
- The Task Scheduler API goes through source-generated COM interop instead of the runtime COM binder (`dynamic`), and
  every COM object is released when its call ends.
- The installation lives in the engine. `NexusFree.exe --install [--apply]` copies the engine for this account, sets up
  the SYSTEM side and writes Antigravity's plugin (embedded in the engine); `NexusFree.exe --setup-system --user-sid
  <SID>`, run elevated, installs the dispatcher, sets the spool ACLs and registers the SYSTEM task through the Task
  Scheduler API, with the same rights, task definition and checks as before. `install.ps1` only compiles the engine
  from source when needed and starts it. The UAC prompt of a first install now names `NexusFree.exe`.
- Renaming a running engine aside during an update is safe without preloading anything: a native image never reads
  its file again (tested on the release build).

### Removed
- `daemon/setup-system.ps1`, replaced by `NexusFree.exe --setup-system`, and the assembly preloading of 1.3.3
  (`SelfImage`). Updating from 1.3.x: that preloading missed `System.Private.Uri`, so the 1.3.x dispatcher can still
  fail once after the setup replaced it; the installer then sends the setup once more, to the new dispatcher, as it
  already did for 1.3.2 and earlier.

### Fixed
- Tests: no test can show a Windows error box. The test process sets the error mode (no critical-error, crash or
  missing-file box) when it loads, and every process it starts inherits it; a test checks it in a child process.
- Tests: the update-while-running test no longer fails when a scanner briefly opens the engine it has just written
  and started. Only that transient sharing hold is waited out (at most 10 s, as `get.ps1` does); a longer hold fails
  and names the processes holding the file (Restart Manager).

## [1.3.4] - 2026-11-07

### Fixed
- Updating from 1.3.2 or earlier no longer fails with "NexusFree did not answer within 5 minutes". The SYSTEM setup
  runs inside the installed dispatcher and replaces its file; a dispatcher without the 1.3.3 fix then failed on its
  own replaced file and never answered, so the update stopped before Antigravity's plugin. `install.ps1` now reads the
  dispatcher's log: when the request ended without an answer and the dispatcher installed is already this version, it
  sends the setup (idempotent) once more, to the new dispatcher, and carries on.

## [1.3.3] - 2026-11-07

### Fixed
- An AI session opened before an update keeps working after it. The update renames the running engine aside and
  copies the new one to the same path; a self-contained single-file engine loads each assembly from its own path the
  first time it needs it, so it then read the new version's bytes and every later `free` or `free_status` call of that
  session failed with an empty error ("Tool free failed: "), `whoami` included, while sessions started after the update
  worked. The MCP server and the SYSTEM dispatcher now load every assembly they reference as soon as they start, while
  the file is still theirs (about 8 ms). Should a call still fail after its file was replaced, the error says that
  NexusFree was updated while the session was open and to reconnect the nexus-free MCP server.
- `get.ps1` no longer fails now and then with "The package does not start on this PC" under Windows PowerShell 5.1:
  it read only the first line of `NexusFree.exe --version` through `Select-Object -First 1`, which stops the program
  early there, so its exit code read -1. The whole output is read, then its first line.
- Sessions opened before this update still run an engine without that fix: reconnect their nexus-free server (or open
  a new session) once after updating to 1.3.3.

### Added
- A test that starts the self-contained single-file build, replaces its file the way install.ps1 does, and checks that
  its tools still answer.

## [1.3.2] - 2026-11-07

### Fixed
- `get.ps1` no longer fails with "being used by another process" when a scanner briefly opens the freshly
  extracted executable. The package is staged next to the releases folder and never run there: its version comes
  from the executable's version resource, the staged folder is renamed to `releases\<version>`, and only then is
  `--version` run in place (a package that does not answer its own version is removed again). A rename held by such
  an external, transient scan (sharing, lock or access violation) is waited out for at most 10 s; any other error
  still fails the installation. Older versions are removed only after that check.

### Added
- `get.ps1` test variables `NEXUS_FREE_SOURCE` and `NEXUS_FREE_HOME` (a local package in another folder,
  install.ps1 never run), and its tests under PowerShell 7 and Windows PowerShell 5.1, a 2 s scanner hold included.

## [1.3.1] - 2026-11-07

### Fixed
- `get.ps1` works under Windows PowerShell started from PowerShell 7 or from a .NET process that inherited its
  module folders (NexusSystem's maintenance run by hand): it keeps only Windows PowerShell's own module folders, so
  `Get-FileHash` loads again, as in the other Nexus products.
- Reading an answer no longer locks it: the engine opens it shared for writing and deleting, so a dispatcher still
  writing it in place never fails with a sharing violation (it is read again until it parses).

## [1.3.0] - 2026-11-07

### Added
- French when Windows is in French, English otherwise: the MCP instructions, tool descriptions, results and errors
  follow the Windows display language. The plugin guide is in English; Antigravity's copy is installed in French on a
  French Windows (`fr/plugin/antigravity`).
- The outbox cleans itself: answers nobody collected (arrived after the client's timeout, or kept as unreadable) are
  removed after 24 hours, interrupted temporary answers after one hour.
- `free_status` reports the task's last run and its result.

### Changed
- The SYSTEM dispatcher is native: the scheduled task runs `NexusFree.exe --dispatch` (the engine, copied to
  `%ProgramFiles%\NexusFree`) instead of PowerShell and `Dispatch-NexusFree.ps1`, which is removed. Same protocol and
  checks: request moved to staging, refused unless its file belongs to the authorized account, Administrators or SYSTEM,
  run in PowerShell with UTF-8 output (lines that are not UTF-8 read in the OEM code page), answer written to `.tmp` then
  renamed, request id and exit code logged. A command waiting for input ends at once (its input is closed), and a
  background program that keeps the output open no longer holds the answer back beyond 5 seconds.
- Tests delete their own temporary folders directly instead of sending them to the Recycle Bin.
- CodeQL runs as a workflow file (`codeql.yml`, actions and C#) instead of the default setup, so OpenSSF Scorecard
  credits it (SAST).
- The engine reads and starts the SYSTEM task through the Task Scheduler API (COM `Schedule.Service`) instead of
  running `schtasks.exe` and returning its localized CSV: `taskStatus` is now a state name (Ready, Running...).
- Strict build: recommended .NET analyzers, code style enforced, warnings as errors (`.editorconfig` added).
- Release workflow on NexusSystem's shared workflows v1.6.54, pinned by commit SHA.

### Fixed
- Dependabot can restore the NuGet packages again: `Directory.Build.props` takes the user profile from .NET instead of
  `USERPROFILE`, which is unset on its Linux runner (the build folder fell to `/.nexus`, access denied).
- A SYSTEM answer can no longer be lost. The dispatcher writes `<id>.json.tmp` and renames it to `<id>.json` in the
  same folder (atomic on one volume), so the client never sees a half-written answer. The client watches only the
  final file with a `FileSystemWatcher` (polling kept as the fallback), parses it before deleting it, and reads it
  again on `JsonException` or `IOException` until the timeout; an answer that never parses is kept for diagnosis and
  named in the timeout error.

## [1.2.5] - 2026-11-04

### Changed
- Display name written NexusFree, without a space, like the repository and the NexusSystem catalog.

## [1.2.4] - 2026-11-04

### Changed
- Product icon now shows the julienpiron.fr medallion on a transparent background at every size (no dark square), with the knot badge at the bottom of the ring kept whole.
- Same `.gitattributes` as every Nexus repository (2026-11-04): LF in Git and on disk, CRLF only for `.cmd`/`.bat`; files stored with CRLF were renormalized once.

### Fixed
- The test host isolates all journal writes in a temporary home, including the `free_status` protocol test.
  Tests sharing global environment and static agent state run serially, so journal overrides cannot race or
  append synthetic calls to the real user's history. Existing journals are left intact. The test host sends only
  its validated temporary journal fixture to the Recycle Bin and keeps it if recycling is unavailable.

## [1.2.3] - 2026-11-03

### Changed
- Describe NexusFree consistently as the direct route for every Windows operation requiring Administrator / SYSTEM
  elevation, based on required privileges rather than a list of example command names. Remove task-specific wording
  from the skill and MCP instructions, and preserve the requested diagnostic, repair or modification scope.

## [1.2.2] - 2026-11-03

### Security
- Enable immutable GitHub releases for the repository. This release carries GitHub's release attestation in addition
  to the existing asset checksums and build provenance, so its published assets and tag cannot be replaced.

## [1.2.1] - 2026-11-03

### Changed
- The skill, MCP initialization instructions and execution tool description route known DISM/SFC and elevated
  Windows commands straight to `free`, without a redundant status call, failed unelevated attempt or web search.
- Document SYSTEM's separate environment and that a client timeout does not necessarily cancel the command.

### Security
- The privileged dispatcher's diagnostic log no longer stores command text or exception messages that may contain
  credentials or private arguments. Request IDs, exit codes and exception types remain available for diagnosis.

## [1.2.0] - 2026-11-03

### Added
- Standard Nexus unified logging: tool calls (`free`, `free_status`) are now logged to the central audit journal (`%USERPROFILE%\.nexus\journal\free\<agent>\<YYYY-MM>.jsonl`) following the schema v1 format with execution latency, exit code, agent attribution, and sanitized errors.
- Support for `--agent <agent>` argument on startup, environment variable `NEXUS_AGENT`, and client attribution on MCP initialize.
- Comprehensive journal test suite (`JournalTests.cs`).

### Fixed
- Accents in the output of native programs that ignore `chcp 65001` without a console (`dism`, `netsh`...) are no
  longer garbled: lines that are not valid UTF-8 are read in the system's OEM code page.
- Cmdlet progress bars no longer leak into the output as a CLIXML block.

## [1.1.0] - 2026-11-03

### Security
- Only the Windows account that ran `install.ps1` can use NexusFree. The spool in `%ProgramData%\NexusFree` used to
  inherit `%ProgramData%`'s ACL, which lets every local user create files: any account on the PC could get a command
  run as `SYSTEM` and read the answers. Its folders now have protected ACLs set by SID (`SYSTEM`, Administrators and
  the authorized account only), the scheduled task can be started by that account only (no longer by every
  authenticated user), and the dispatcher refuses a request whose file belongs to anyone else.
- The dispatcher no longer recreates a missing spool folder with inherited (open) rights.

### Fixed
- `setup-system.ps1` works on any Windows display language (SIDs instead of French account names) and from any
  folder (no fixed path to the author's PC).
- Scripts run on Windows PowerShell 5.1 as well as PowerShell 7.
- Commands containing double quotes reach PowerShell intact (sent encoded), and their output, native programs'
  included, comes back in UTF-8 (accents were garbled).

### Changed
- `install.ps1` installs a release package's prebuilt engine or builds it from the source; the `SYSTEM` side goes
  through the installed NexusFree for updates, otherwise one UAC prompt. It no longer edits Claude Desktop's chat
  configuration (Claude Code and Codex use the NexusSystem catalog plugin) nor rewrites the repository's plugin files.
- README and SECURITY.md describe the access model as it is.

### Added
- GitHub workflows: tests, release (Windows x64 and Arm64 packages, `get.ps1`, `SHA256SUMS.txt`, build provenance),
  security (gitleaks, zizmor) and OpenSSF Scorecard; Dependabot for actions and NuGet.

## [1.0.0] - 2026-11-02

### Added
- Native C# .NET 10 console engine and stdio MCP server (`NexusFree.exe`) exposing universal elevation tools:
  - `free`: executes any PowerShell or native command under `SYSTEM` without UAC prompts.
  - `free_status`: inspects scheduled task health and sas inbox/outbox status.
- Privileged SYSTEM backend dispatcher (`daemon\Dispatch-NexusFree.ps1`) executing under scheduled task `NexusFree`.
- Secure spool communication directory in `%ProgramData%\NexusFree` with strict ACLs (anti-TOCTOU, admin/SYSTEM staging).
- Universal installation script `install.ps1 -Apply` with auto-bootstrap and plugin registration.
- Multi-agent plugins for Google Antigravity, Claude Code, and OpenAI Codex.
- Offline unit and protocol test suite (`tests/NexusFree.Tests`).

[Unreleased]: https://github.com/pironjulien/NexusFree/compare/v1.7.12...HEAD
[1.7.12]: https://github.com/pironjulien/NexusFree/compare/v1.7.11...v1.7.12
[1.7.11]: https://github.com/pironjulien/NexusFree/compare/v1.7.10...v1.7.11
[1.7.10]: https://github.com/pironjulien/NexusFree/compare/v1.7.9...v1.7.10
[1.7.9]: https://github.com/pironjulien/NexusFree/compare/v1.7.8...v1.7.9
[1.7.8]: https://github.com/pironjulien/NexusFree/compare/v1.7.7...v1.7.8
[1.7.7]: https://github.com/pironjulien/NexusFree/compare/v1.7.6...v1.7.7
[1.7.6]: https://github.com/pironjulien/NexusFree/compare/v1.7.5...v1.7.6
[1.7.5]: https://github.com/pironjulien/NexusFree/compare/v1.7.4...v1.7.5
[1.7.4]: https://github.com/pironjulien/NexusFree/compare/v1.7.3...v1.7.4
[1.7.3]: https://github.com/pironjulien/NexusFree/compare/v1.7.2...v1.7.3
[1.7.2]: https://github.com/pironjulien/NexusFree/compare/v1.7.1...v1.7.2
[1.7.1]: https://github.com/pironjulien/NexusFree/compare/v1.7.0...v1.7.1
[1.7.0]: https://github.com/pironjulien/NexusFree/compare/v1.6.9...v1.7.0
[1.6.9]: https://github.com/pironjulien/NexusFree/compare/v1.6.8...v1.6.9
[1.6.8]: https://github.com/pironjulien/NexusFree/compare/v1.6.7...v1.6.8
[1.6.7]: https://github.com/pironjulien/NexusFree/compare/v1.6.6...v1.6.7
[1.6.6]: https://github.com/pironjulien/NexusFree/compare/v1.6.5...v1.6.6
[1.6.5]: https://github.com/pironjulien/NexusFree/compare/v1.6.4...v1.6.5
[1.6.4]: https://github.com/pironjulien/NexusFree/compare/v1.6.3...v1.6.4
[1.6.3]: https://github.com/pironjulien/NexusFree/compare/v1.6.2...v1.6.3
[1.6.2]: https://github.com/pironjulien/NexusFree/compare/v1.6.1...v1.6.2
[1.6.1]: https://github.com/pironjulien/NexusFree/compare/v1.6.0...v1.6.1
[1.6.0]: https://github.com/pironjulien/NexusFree/compare/v1.5.0...v1.6.0
[1.5.0]: https://github.com/pironjulien/NexusFree/compare/v1.4.2...v1.5.0
[1.4.2]: https://github.com/pironjulien/NexusFree/compare/v1.4.1...v1.4.2
[1.4.1]: https://github.com/pironjulien/NexusFree/compare/v1.4.0...v1.4.1
[1.4.0]: https://github.com/pironjulien/NexusFree/compare/v1.3.4...v1.4.0
[1.3.4]: https://github.com/pironjulien/NexusFree/compare/v1.3.3...v1.3.4
[1.3.3]: https://github.com/pironjulien/NexusFree/compare/v1.3.2...v1.3.3
[1.3.2]: https://github.com/pironjulien/NexusFree/compare/v1.3.1...v1.3.2
[1.3.1]: https://github.com/pironjulien/NexusFree/compare/v1.3.0...v1.3.1
[1.3.0]: https://github.com/pironjulien/NexusFree/compare/v1.2.5...v1.3.0
[1.2.5]: https://github.com/pironjulien/NexusFree/compare/v1.2.4...v1.2.5
[1.2.4]: https://github.com/pironjulien/NexusFree/compare/v1.2.3...v1.2.4
[1.2.3]: https://github.com/pironjulien/NexusFree/compare/v1.2.2...v1.2.3
[1.2.2]: https://github.com/pironjulien/NexusFree/compare/v1.2.1...v1.2.2
[1.2.1]: https://github.com/pironjulien/NexusFree/compare/v1.2.0...v1.2.1
[1.2.0]: https://github.com/pironjulien/NexusFree/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/pironjulien/NexusFree/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/pironjulien/NexusFree/releases/tag/v1.0.0
