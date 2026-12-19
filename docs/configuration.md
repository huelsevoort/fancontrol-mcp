# Settings

`Plugins\FanControl.MCP.json` (created on first start):

| Setting | Default | Meaning |
|---|---|---|
| `port` | `48620` | TCP port |
| `bindAddress` | `127.0.0.1` | keep on loopback unless you secure access otherwise |
| `authToken` | empty | when set, every request needs `Authorization: Bearer <token>` (client setup: [Connecting clients](clients.md#with-a-token)) |
| `allowWrite` | `true` | `false` = read-only, all changing tools are rejected |
| `minimumManualPercent` | `0` | safety floor for manual speeds and minimum % |
| `virtualSensorCount` | `4` | number of virtual sensors (0–16) |
| `checkForUpdates` | `true` | look up the newest release on GitHub once a day (see below) |

## Update notice

About a minute after FanControl starts, and then once a day, the plugin asks GitHub's public API for the newest release
(`api.github.com/repos/huelsevoort/fancontrol-mcp/releases/latest`; the request carries only the plugin version as User-Agent).
It never downloads or installs anything. When a newer version exists:

- `get_status` shows it under `update`, and the MCP instructions mention it, so your AI client can tell you;
- FanControl's `log.txt` gets one line per new version;
- in the desktop app, a Windows notification appears once per new version (click it to open the release page); if Windows
  notifications are not available, FanControl shows the notice in its own dialog. The Windows service has no desktop, so there
  only `get_status`, the instructions and the log carry it.

Set `"checkForUpdates": false` to turn it off.
