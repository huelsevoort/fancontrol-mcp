```text
.---------------------.
| o                 o |    ┌─┐┌─┐┌┐┌┌─┐┌─┐┌┐┌┌┬┐┬─┐┌─┐┬
|      _.-----._      |    ├┤ ├─┤││││  │ ││││ │ ├┬┘│ ││
|    .-'\  |  /'-.    |    └  ┴ ┴┘└┘└─┘└─┘┘└┘ ┴ ┴└─└─┘┴─┘
|   /   \  |  /   \   |    ███╗   ███╗ ██████╗██████╗
|  |-----( @ )-----|  |    ████╗ ████║██╔════╝██╔══██╗   AI-tuned fan curves
|   \   /  |  \   /   |    ██╔████╔██║██║     ██████╔╝   for FanControl
|    '-./  |  \.-'    |    ██║╚██╔╝██║██║     ██╔═══╝
|      '-.___.-'      |    ██║ ╚═╝ ██║╚██████╗██║        v1.2.0 · open source
| o                 o |    ╚═╝     ╚═╝ ╚═════╝╚═╝
'---------------------'
```

**Open Source FanControl plugin that allows your AI models to find the ideal fan settings for your setup.**

A [FanControl](https://getfancontrol.com) plugin that runs a **Model Context Protocol (MCP) server inside FanControl**, so AI assistants
(Claude, ChatGPT/Codex, Copilot, Cursor …) can read temperatures and fan speeds, tune fan curves with built-in expert knowledge,
and walk you through a complete fan setup.

```
AI client ──HTTP──▶ http://127.0.0.1:48620/mcp ──▶ FanControl.MCP.dll (inside FanControl) ──▶ FanControl engine
```

- One DLL, no dependencies; works in FanControl's **desktop** and **Windows service** mode
- **[Guided setup wizard](docs/setup-wizard.md)**: interviews you about goal, room, case, fan layout, coolers and GPU, then proposes a baseline configuration
- **[Built-in best practices](docs/tools.md#built-in-knowledge)**: research-backed guide (thermal limits, airflow, noise, pumps, FanControl specifics) plus an automatic setup analyzer
- **[Measure, don't guess](docs/tools.md#measurements)**: A/B measurements under your real workload, including CPU/GPU clocks, load, power and GPU limit reasons,
  with a temperature guard that restores the previous settings automatically; optionally any [HWiNFO](docs/tools.md#hwinfo-optional) reading
- Every change is applied in memory first, with [restore points](docs/tools.md#restore-points); nothing is written to your config until you agree
- Local only: binds to `127.0.0.1`, checks `Origin`, optional bearer token, optional read-only mode
- Tested with FanControl **V289** (.NET 10) on Windows 11, desktop app and Windows service

> [!WARNING]
> **Unofficial integration.** FanControl's official plugin API can only *add* sensors. To read and change fans, curves and
> configs, this plugin reaches into FanControl's internals, which is why FanControl lists it under *experimental unofficial integrations*.
> A FanControl update can therefore break most tools until a plugin release supports that version. FanControl itself keeps running,
> and so do your fans and curves. Check the [compatibility table](#compatibility) before updating FanControl, and
> **report plugin problems [here](https://github.com/huelsevoort/fancontrol-mcp/issues), not to FanControl.**

## Quick start

Requirements: FanControl **V289 .NET 10 edition** (other versions: see [Compatibility](#compatibility)), [.NET 10 SDK](https://dotnet.microsoft.com/download) to build.

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

The script builds the plugin, copies `FanControl.MCP.dll` into `C:\Program Files (x86)\FanControl\Plugins` (asks for admin rights)
and restarts FanControl. Options: `-FanControlDir <path>`, `-NoRestart`, `-Uninstall`.
FanControl's `log.txt` then shows `[FanControl.MCP] MCP server listening on http://127.0.0.1:48620/mcp`.

Connect your AI client, e.g. Claude Code:

```powershell
claude mcp add --transport http fancontrol http://127.0.0.1:48620/mcp
```

Other clients (Claude Desktop, Codex/ChatGPT desktop, VS Code, Cursor): see [Connecting clients](docs/clients.md).
Then say *"Set up my fans"* or run the `setup_fan_control` prompt.

> [!NOTE]
> - **.NET Framework edition is not supported.** FanControl's .NET Framework 4.8 build cannot load this plugin, and the failed load
>   aborts FanControl's whole sensor initialization (no fans, no temperatures). `install.ps1` detects that edition (and any .NET edition
>   older than .NET 10) and refuses to install; switch to the .NET 10 build of FanControl first.
> - **Smart App Control:** the plugin DLL is not code-signed. With Windows *Smart App Control* on, Windows can refuse to load a
>   freshly built or downloaded `FanControl.MCP.dll` (error `0x800711C7`, the plugin is missing from `log.txt`). Smart App Control
>   can only be switched off, not told to trust one file; decide yourself whether you want that.

## Compatibility

| FanControl | Plugin release | Notes |
|---|---|---|
| V289 (.NET 10) | 1.2.0 | tested in desktop and service mode |
| V285–V288 (.NET 10) | [1.1.0](https://github.com/huelsevoort/fancontrol-mcp/releases/tag/v1.1.0) | V289 changed an internal type the plugin reads |
| newer than V289 | untested | may work; if not, see below |
| .NET Framework 4.8 edition | none | cannot load the plugin, see above |

**After a FanControl update**, ask your assistant for `get_status`. `engineAttached: true` means everything works.
With `engineAttached: false`, `engineError` says why, and only the tools that use FanControl's internals fail (see
[What uses which API](docs/how-it-works.md#what-uses-which-api)). Nothing else breaks: FanControl keeps controlling your fans with your saved curves,
and the plugin changes nothing. Then:

1. Run `install.ps1` again. A rebuild against the new FanControl is enough when only minor internal details changed.
2. If the build fails or `engineAttached` stays `false`, go back to the last FanControl version in the table or wait for a
   plugin release, and [open an issue](https://github.com/huelsevoort/fancontrol-mcp/issues) with the FanControl version and `engineError`.
3. To take the plugin out completely: `install.ps1 -Uninstall`.

## Documentation

| Topic | |
|---|---|
| [Connecting clients](docs/clients.md) | Claude Code/Desktop, Codex & ChatGPT desktop, VS Code, Cursor; using a token |
| [Setup wizard](docs/setup-wizard.md) | interview steps, forms and cards UI, baseline planner, listening test, structured test series |
| [Tools](docs/tools.md) | all tools, measurements and CSV files, restore points, curve types, sensor classification, HWiNFO, virtual sensors, built-in knowledge |
| [Settings](docs/configuration.md) | `FanControl.MCP.json` options, update notice |
| [How it works](docs/how-it-works.md) | official API vs. FanControl internals, engine access, MCP server, limitations |
| [Development](docs/development.md) | build, smoke tests, logging scripts, source layout |
| [Research](docs/research/README.md) | background notes with sources and confidence levels |
| [Glossary](docs/glossary.md) | terms used in code, docs, issues and PRs |
| [Contributing](CONTRIBUTING.md) | what issues and pull requests need |

## Contributing

Issues and pull requests are welcome, AI-assisted ones included. Read [CONTRIBUTING.md](CONTRIBUTING.md) first: it lists what a
bug report must contain and what a PR needs (tests, a run against a real FanControl, no weakened safety checks). Reports and PRs
that do not meet it are closed.

## Safety

Anyone who can reach the endpoint can slow down or stop fans. The server therefore binds to `127.0.0.1`, rejects foreign browser
origins, and supports a token, a read-only mode and a minimum-speed floor (see [Settings](docs/configuration.md)).
Measurements run with a temperature guard by default.
Keep a sane BIOS fan fallback: it is what protects the PC if FanControl is not running.

## License

MIT, see [LICENSE](LICENSE). FanControl is a separate product by Rem0o; this repository contains no FanControl binaries.
