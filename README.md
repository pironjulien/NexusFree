<div align="center">

<a href="https://julienpiron.fr/nexusfree/"><img src="https://julienpiron.fr/nexusfree/assets/nexusfree-mark.svg" width="112" alt="NexusFree"></a>

# NexusFree

**Admin rights for your AI. Without the UAC prompt.**

Administrator and `SYSTEM` commands for your AI coding agents on Windows: one MCP server shared by Claude Code, Codex
and Antigravity, after a single elevation at install time.

[![Tests](https://github.com/pironjulien/NexusFree/actions/workflows/tests.yml/badge.svg)](https://github.com/pironjulien/NexusFree/actions/workflows/tests.yml)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/pironjulien/NexusFree/badge)](https://scorecard.dev/viewer/?uri=github.com/pironjulien/NexusFree)
[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/16437/badge)](https://www.bestpractices.dev/projects/16437)
[![release](https://img.shields.io/github/v/release/pironjulien/NexusFree?style=flat-square&label=release)](https://github.com/pironjulien/NexusFree/releases/latest)
[![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square)](#-install)
[![MCP](https://img.shields.io/badge/MCP-stdio-6E56CF?style=flat-square)](#-tools)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

[🌐 Website](https://julienpiron.fr/nexusfree/) · [📦 Get it with NexusSystem](https://github.com/pironjulien/NexusSystem) · [▶️ Watch the video](https://media.julienpiron.fr/videos/nexusfree.h264.mp4) · [📝 Changelog](CHANGELOG.md)

</div>

An agent working in the background cannot answer a UAC prompt, so `sfc`, `dism`, services, `HKLM` keys, drivers or
installers fail. NexusFree runs those commands under `SYSTEM` for **one Windows account, the one that installed it**,
after a single elevation at install time.

> [!WARNING]
> **What this means.** Installing NexusFree turns that account into one that can act as `SYSTEM` without confirming
> each time: any program running under it, not only your AI agents, can use it. Install it only on a PC you own, for
> an account you already use as an administrator, and treat the agents' commands as you would your own. Other Windows
> accounts on the PC get no access. See [SECURITY.md](SECURITY.md).

<div align="center">
<a href="https://media.julienpiron.fr/videos/nexusfree.h264.mp4"><img src="https://julienpiron.fr/nexusfree/assets/nexusfree-video-poster.webp" width="820" alt="▶ Watch the NexusFree video (subtitled)"></a>
<br><sub>▶ Click to watch the video · <a href="https://julienpiron.fr/nexusfree/">more on julienpiron.fr</a></sub>
</div>

## ✨ Why NexusFree

<table>
<tr>
<td width="33%">🛡️ <b>One UAC prompt, at install</b><br>Later runs, updates included, go through NexusFree itself.</td>
<td width="33%">👤 <b>One authorized account</b><br>Only the account that installed it can queue commands; other accounts get no access.</td>
<td width="33%">📜 <b>Every request logged</b><br>Each request run under <code>SYSTEM</code> is written to <code>logs\elevation.log</code> (time, id, exit code; never the command's text).</td>
</tr>
<tr>
<td>🤝 <b>One server, three AI apps</b><br>The same three tools in Claude Code, Codex and Antigravity.</td>
<td>🌍 <b>Any Windows language</b><br>Access rights are set by SID, so the install works whatever the system language.</td>
<td>⚡ <b>Native engine</b><br>A C# (.NET 11) stdio MCP server, x64 and ARM64.</td>
</tr>
</table>

## 🧰 Tools

- `free(command, as_user=false, timeout_seconds=600)`: runs a PowerShell command line under `SYSTEM`, or with
  `as_user=true` elevated as the signed-in user (`winget`, `HKCU`, the user profile; that account must be signed in,
  and this mode is not available under Administrator Protection), and returns its exit code and
  output, standard error apart. The exit code is that of the last statement, a program's own code kept (an installer's 3010 stays 3010),
  and a command that ends with 0 after writing to standard error says so. Cancelling the call stops the command and the processes it started; a wait that times
  out leaves it running, 24 hours at most. The wait ends before the AI app's own limit on a tool call (3 minutes in
  Antigravity), which would stop the command. In an app with MCP background tasks (Claude Code), a command that ends within
  10 seconds is answered directly; a longer one goes on as a task that ends with the command.
- `free_result(id)`: after a wait that timed out, the result of that request by its id (kept 24 hours), or its state
  while it still runs. Runs nothing.
- `free_status(id?)`: whether the `SYSTEM` task and the spool are installed, with the last lines of the `SYSTEM` log,
  or only those of request `id`. Runs nothing.

### Logs

- `%ProgramData%\NexusFree\logs\elevation.log`, written under `SYSTEM`, read-only for the authorized account: one line
  per step of a request, by its id (started, finished with its exit code and duration, stopped, refused with its cause
  such as the request file's owner, failed with the exception). Never the command. Renamed `elevation.log.1` at 1 MB
  (one previous file kept). `free_status` shows its last 30 lines, or a request's lines with `id`.
- `%USERPROFILE%\.nexus\journal\free\<agent>\<YYYY-MM>.jsonl`, the Nexus tools' shared journal: one line per tool
  call, the request id as `appel`, the executable but never the command. A wait that times out is `~` (`délai
  dépassé`), not a failure: the command keeps running, and the `free_result` call that reads its end journals its real
  outcome. Exit codes 3010 and 1641 are `~` too (`redémarrage nécessaire`). `--exec` and `--result` are journaled too, under `NEXUS_AGENT` or `unknown`. A client other than Claude, Codex or Antigravity is journaled as `unknown`; `NEXUS_JOURNAL=0` turns it off.

## 🚀 Install

Windows 10 or 11 (including with Windows 11 **Administrator Protection** enabled: after the single elevation at first
install, updates and `free` commands run through the `SYSTEM` task with no further prompt, verified on Windows 11 24H2
with `TypeOfAdminApprovalMode=2` where the caller stays at medium integrity with `Administrators` deny-only), as the
account that will use it (not another account's elevated prompt).

> [!TIP]
> **Let your AI install it.** NexusFree is opt-in in NexusSystem: it is installed only when you name it. Paste into
> Claude Code, Codex or Antigravity:
>
> ```text
> Install NexusFree for me by following https://raw.githubusercontent.com/pironjulien/NexusSystem/main/INSTALL-AI.md
> ```
>
> Or with the [NexusSystem](https://github.com/pironjulien/NexusSystem) pack script: `get-nexus.ps1 -Only free`.

<details>
<summary><b>Manual install (verified)</b></summary>

From the latest release, as a file, never from memory (read [SECURITY.md](SECURITY.md) first):

```powershell
$r = 'https://github.com/pironjulien/NexusFree/releases/latest/download'
Invoke-WebRequest "$r/get.ps1" -OutFile get.ps1
Invoke-WebRequest "$r/SHA256SUMS.txt" -OutFile SHA256SUMS.txt
(Get-FileHash get.ps1 -Algorithm SHA256).Hash    # must equal the get.ps1 line of SHA256SUMS.txt
gh attestation verify get.ps1 --repo pironjulien/NexusFree --signer-repo pironjulien/NexusSystem   # optional: provenance
powershell -NoProfile -ExecutionPolicy Bypass -File .\get.ps1
```

get.ps1 downloads `NexusFree-win-x64.zip` or `NexusFree-win-arm64.zip` (this PC's architecture), checks its SHA-256
against the release's `SHA256SUMS.txt` before extracting anything, unpacks it into
`%USERPROFILE%\.nexus\nexus-free\releases\<version>`, then runs its `install.ps1 -Apply`.

From the source:

```powershell
git clone https://github.com/pironjulien/NexusFree
powershell -NoProfile -ExecutionPolicy Bypass -File NexusFree\install.ps1 -Apply
```

From the source it compiles the engine (Native AOT: the .NET 11 SDK and Visual Studio's C++ build tools); from a release package (`NexusFree-win-x64.zip`,
`NexusFree-win-arm64.zip`, checked against the release's `SHA256SUMS.txt`), the engine is already built. The `SYSTEM`
side needs one UAC prompt; later runs (updates) go through NexusFree itself. Claude Code and Codex get the plugin from
the [NexusSystem](https://github.com/pironjulien/NexusSystem) catalog; the engine declares it to Antigravity. `install.ps1` only starts
the engine's own installer (`NexusFree.exe --install --apply`).

</details>

## ⚙️ How it works

```mermaid
flowchart LR
    A["AI agent"] -- "stdio (MCP)" --> E["NexusFree.exe (your account)"]
    E -- "request file" --> I["%ProgramData%\NexusFree\inbox"]
    E -- "Task Scheduler API (run)" --> T["SYSTEM task NexusFree"]
    T --> D["NexusFree.exe --dispatch (SYSTEM)"]
    I --> D
    D -- "answer file" --> O["outbox"] --> E
```

- **Engine** (`src/NexusFree`): native C# (.NET 11, compiled ahead of time: one 4 MB `NexusFree.exe`) stdio MCP server,
  also `--help`, `--status`, `--exec "<command>" [--as-user]`, `--result <id>`, `--version`, `--install [--apply]` and `--setup-system --user-sid <SID>` (the
  elevated setup) and `--dispatch` (the SYSTEM side).
- **Dispatcher** (`NexusFree.exe --dispatch`, the same engine copied to `%ProgramFiles%\NexusFree`): the scheduled task's
  only action, under `SYSTEM`. It moves each request out of the inbox, checks that its file belongs to the authorized
  account, runs it (under `SYSTEM`, or with the elevated token of that account's open session), and writes the answer to the outbox (a temporary file renamed once complete). Every request is logged in `logs\elevation.log` (its id, exit code, duration and the cause of a refusal, never the command; rotated at 1 MB); the engine removes answers nobody collected after 24 hours. While a command runs, the dispatcher watches the inbox for its caller's stop request (`<id>.cancel`, checked like a request) and then ends the command's whole process tree (a Windows job object). A request that stayed in the inbox for more than 24 hours is refused, never run. A command still running after 24 hours is ended the same way and answered as such (exit code 137); the command runs from a script written to `staging`, never from a command line.

<details>
<summary><b>Access rights</b> (set by <code>NexusFree.exe --setup-system</code>, by SID so any Windows language works)</summary>

| Path | SYSTEM, Administrators | Authorized account | Other accounts |
|---|---|---|---|
| `%ProgramFiles%\NexusFree` (`NexusFree.exe`, `config.json`) | full | read | read |
| `%ProgramData%\NexusFree\inbox`, `outbox` | full | modify | none |
| `%ProgramData%\NexusFree\logs` | full | read | none |
| `%ProgramData%\NexusFree\staging` | full | none | none |
| Scheduled task `NexusFree` | full | read, run | none |

</details>

## 🗑️ Uninstall

From an elevated prompt:

```powershell
Unregister-ScheduledTask -TaskName NexusFree -Confirm:$false
Remove-Item -Recurse -Force "$env:ProgramFiles\NexusFree", "$env:ProgramData\NexusFree"
```

Then remove `%USERPROFILE%\.nexus\nexus-free`, `%USERPROFILE%\.nexus\journal\free`,
`%USERPROFILE%\.nexus\status\free.json` and the `nexus-free` plugin from your AI apps.

## 🛠️ Development

`test.ps1` runs the xUnit suite (MCP protocol, no elevation needed). Build outputs go to
`%USERPROFILE%\.nexus\build\nexusfree`. Changes are listed in [CHANGELOG.md](CHANGELOG.md).

## 🔐 Privacy & security

Everything runs on your PC; the only privileged path is the `SYSTEM` task above, limited to the authorized account.
GitHub releases are immutable and carry checksums and build provenance. To report a vulnerability, see
[SECURITY.md](SECURITY.md).

---

<div align="center">

### Part of the Nexus ecosystem

Your AIs (Claude, Codex, Antigravity) at work on your Windows apps, real Chrome and Android phone — in the background.

<table>
<tr>
<td align="center" width="96"><a href="https://github.com/pironjulien/NexusSystem"><img src="https://julienpiron.fr/nexussystem/assets/nexussystem-mark.svg" width="44" alt=""><br><sub><b>NexusSystem</b></sub></a></td>
<td align="center" width="96"><a href="https://github.com/pironjulien/NexusWindows"><img src="https://julienpiron.fr/nexuswindows/assets/nexuswindows-mark.svg" width="44" alt=""><br><sub><b>Windows</b></sub></a></td>
<td align="center" width="96"><a href="https://github.com/pironjulien/NexusBrowser"><img src="https://julienpiron.fr/nexusbrowser/assets/nexusbrowser-mark.svg" width="44" alt=""><br><sub><b>Browser</b></sub></a></td>
<td align="center" width="96"><a href="https://github.com/pironjulien/NexusAndroid"><img src="https://julienpiron.fr/nexusandroid/assets/nexusandroid-mark.svg" width="44" alt=""><br><sub><b>Android</b></sub></a></td>
<td align="center" width="96"><a href="https://github.com/pironjulien/NexusRelay"><img src="https://julienpiron.fr/nexusrelay/assets/nexusrelay-mark.svg" width="44" alt=""><br><sub><b>Relay</b></sub></a></td>
</tr>
<tr>
<td align="center" width="96"><a href="https://github.com/pironjulien/NexusKeypad"><img src="https://julienpiron.fr/nexuskeypad/assets/nexuskeypad-mark.svg" width="44" alt=""><br><sub><b>Keypad</b></sub></a></td>
<td align="center" width="96"><a href="https://github.com/pironjulien/NexusFree"><img src="https://julienpiron.fr/nexusfree/assets/nexusfree-mark.svg" width="44" alt=""><br><sub><b>Free</b></sub></a></td>
<td align="center" width="96"><a href="https://github.com/pironjulien/NexusWpp"><img src="https://julienpiron.fr/nexuswpp/assets/nexuswpp-mark.svg" width="44" alt=""><br><sub><b>Wpp</b></sub></a></td>
</tr>
</table>

**[Get them all with NexusSystem](https://github.com/pironjulien/NexusSystem)** · [Microsoft Store](https://apps.microsoft.com/detail/9NSH2P3QLWT1) · [julienpiron.fr](https://julienpiron.fr/) · [@julienpironfr](https://x.com/julienpironfr)

<sub>Built in France 🇫🇷 by <a href="https://github.com/pironjulien">Julien Piron</a></sub>

</div>

[MIT](LICENSE) © Julien Piron
