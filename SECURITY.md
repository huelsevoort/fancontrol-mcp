# Security

The plugin can change how fast fans spin. A problem that lets anyone other than the local user change fans, read data or
reach the MCP server (for example a way around the loopback bind, the `Origin` check, the token or read-only mode) is a
security problem.

**Report it privately**: [open a private security advisory](https://github.com/huelsevoort/fancontrol-mcp/security/advisories/new).
Do not open a public issue. Say which plugin and FanControl version you used and how to reproduce it.

Only the latest release gets fixes. The safety rules every change keeps are listed in [CONTRIBUTING.md](CONTRIBUTING.md#pull-requests).
