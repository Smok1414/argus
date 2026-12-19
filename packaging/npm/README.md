# argus-windows-mcp

Starts [Argus](https://github.com/@OWNER@/@REPO@), a computer-use MCP server for Windows, from npm.

```json
{ "mcpServers": { "argus": { "command": "npx", "args": ["-y", "argus-windows-mcp"] } } }
```

On first use the launcher downloads the release `argus.exe` (about 53 MB) into
`%LOCALAPPDATA%\argus-windows-mcp\<version>\`, checks it against the SHA-256 pinned in this package, and refuses to
run anything that does not match. Later starts check the cached file again and run it. Nothing runs at install time.
Some MCP clients give a server only a few seconds to answer; run `npx -y argus-windows-mcp --version` once to fetch it
before the first session.

The launcher needs Node.js 18 or later; Argus itself has no runtime dependencies. Windows x64 only. The browser
extension's native host is set up with `argus --register-browser` (see the Argus README).
