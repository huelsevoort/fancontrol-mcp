# Connecting clients

The plugin serves MCP over HTTP at `http://127.0.0.1:48620/mcp` (port and address: see [Settings](configuration.md)).

| Client | How | Wizard experience |
|---|---|---|
| **Claude Code** | `claude mcp add --transport http fancontrol http://127.0.0.1:48620/mcp` | native **forms** (elicitation) |
| **Claude Desktop** | via [`mcp-remote`](https://www.npmjs.com/package/mcp-remote) (Node.js), see below | interactive **cards UI** (MCP Apps) |
| **Codex** (CLI/IDE/app) & **ChatGPT desktop** | `~/.codex/config.toml`, see below | conversation; forms if enabled |
| **VS Code (Copilot)**, **Cursor** | add an HTTP MCP server with the URL | cards UI and/or forms |
| ChatGPT in the browser | needs a public HTTPS endpoint: **not supported** on purpose (it would expose fan control to the internet) | – |

## Claude Desktop

`claude_desktop_config.json`. Claude Desktop reaches URL-based connectors from the cloud, so local servers go through a stdio bridge:

```json
{
  "mcpServers": {
    "fancontrol": { "command": "npx", "args": ["-y", "mcp-remote", "http://127.0.0.1:48620/mcp"] }
  }
}
```

## Codex / ChatGPT desktop

`~/.codex/config.toml`:

```toml
[mcp_servers.fancontrol]
url = "http://127.0.0.1:48620/mcp"
# optional, to allow wizard forms in Codex:
# [approval_policy.granular]
# mcp_elicitations = true
```

## With a token

When `authToken` is set in the [settings](configuration.md):

- Claude Code: `--header "Authorization: Bearer <token>"`
- mcp-remote: `"--header", "Authorization: Bearer <token>"`
- Codex: `bearer_token_env_var = "FANCONTROL_MCP_TOKEN"`
