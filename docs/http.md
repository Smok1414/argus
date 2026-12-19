# Argus over HTTP

Most clients start Argus themselves over stdio, and that remains the default. `argus --http` is for:

- clients that can only connect to a URL;
- several clients sharing one long-lived daemon;
- clients running in WSL (see [WSL](#wsl)).

The daemon speaks MCP Streamable HTTP (protocol 2025-11-25) on `http://127.0.0.1:8377/mcp`.

## Start it

```powershell
argus --http                      # http://127.0.0.1:8377/mcp
argus --http --port 9000
argus install-service             # start it at every sign-in (see "At sign-in" below)
```

## The token

Every request must carry `Authorization: Bearer <token>`.

- **Where it lives:** `%LOCALAPPDATA%\Argus\http-token`, or the file named by `--token-file <path>`.
- **How it is made:** the daemon (or `install-service`) creates it the first time it is needed: 32 random bytes, base64url, 43 characters.
- **Who can read it:** the file is created with a protected ACL that has a single entry, full control for your Windows account. It inherits nothing from the folder, so other accounts on the PC cannot open it.
- **How it is checked:** the server compares it in constant time.
- **Where it never appears:** the daemon does not write the token to the console, the log, the audit journal or `argus doctor`.

Print it when a client asks for it:

```powershell
argus http-token
argus http-token --token-file D:\keys\argus-token
```

To change the token, delete the file and restart the daemon; it creates a new one. A file whose token is shorter than 32 characters is refused.

## Connect a client

Claude Code ([`claude mcp add` reference](https://code.claude.com/docs/en/mcp)):

```powershell
claude mcp add --transport http argus http://127.0.0.1:8377/mcp --header "Authorization: Bearer $(argus http-token)"
```

VS Code `mcp.json`. The `http` server type, `headers` and a `promptString` input with `password: true` are documented in the [VS Code MCP configuration reference](https://code.visualstudio.com/docs/copilot/reference/mcp-configuration):

```json
{
  "servers": {
    "argus": {
      "type": "http",
      "url": "http://127.0.0.1:8377/mcp",
      "headers": { "Authorization": "Bearer ${input:argus-token}" }
    }
  },
  "inputs": [
    { "type": "promptString", "id": "argus-token", "description": "Argus HTTP token (argus http-token)", "password": true }
  ]
}
```

Any other client works if it supports Streamable HTTP and can send a custom `Authorization` header.

A client keeps the header in its own configuration, and anyone who can read that configuration can use the daemon. Treat that file the way you treat the token file.

## What every request must pass

The checks run in this order, before the request reaches MCP:

| Check | Refused with | Stops |
|---|---|---|
| `Host` is `127.0.0.1:<port>`, `localhost:<port>` or `[::1]:<port>` | 403 | DNS rebinding: a page on another name that resolves to 127.0.0.1 still sends its own name |
| `Origin`, when present, is a local address | 403 | other web pages (the [transport spec](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports#security-warning) requires this check) |
| `Authorization: Bearer <token>` matches | 401 with `WWW-Authenticate: Bearer realm="argus"` | other programs and other accounts on the PC |

The daemon listens on 127.0.0.1 only. `tests/http-transport.mjs` covers each refusal.

## Why no TLS and no OAuth

**No TLS.** The daemon only accepts connections on 127.0.0.1, so requests never cross a network. The token keeps out other Windows accounts and web pages. It does not keep out programs running under your own account: they can read the token file, just as they can read your other files. That is true of every local automation tool.

**No OAuth.** MCP makes authorization optional: "Authorization is **OPTIONAL** for MCP implementations" ([MCP authorization](https://modelcontextprotocol.io/specification/2025-11-25/basic/authorization#protocol-requirements)). OAuth 2.1 needs an authorization server and a sign-in flow in a browser. Here the resource is one PC and the only user is one Windows account. A random token in a file that only that account can open answers the same question, "is this caller allowed?", with nothing extra to run.

The 401 carries no `resource_metadata`, so an OAuth-capable client finds no authorization server and stops. Configure the header instead.

## Remote access through a reverse proxy

Do not expose Argus beyond this PC unless you mean to: whoever reaches it controls this desktop. Approvals still appear on this PC's screen, so a person has to be sitting at it anyway.

If you need it, put a reverse proxy in front of the daemon. The proxy must:

- terminate TLS and authenticate its own users;
- forward to `http://127.0.0.1:<port>/mcp`;
- set `Host` to `127.0.0.1:<port>`, or the daemon answers 403;
- add the `Authorization: Bearer` header;
- drop any `Origin` that is not local.

This setup has not been tested with Argus.

## At sign-in: `argus install-service`

```powershell
argus install-service [--port N] [--token-file <path>]
argus uninstall-service
```

`install-service` registers a Scheduled Task named `Argus HTTP (<your user name>)`. The task:

- starts at your sign-in, in your own session (`InteractiveToken`), without elevation;
- stores no password;
- has no time limit;
- ignores a second start while one is running;
- also runs on battery.

The task runs `argus --http --port N --background`. With `--background`, Argus detaches from the console window that Task Scheduler opens for it ([FreeConsole](https://learn.microsoft.com/en-us/windows/console/freeconsole)), so that window closes, and messages go to the log only.

It is a task, not a Windows service, on purpose: services run in session 0, which has no desktop to see or drive.

- **Start it now:** `schtasks /Run /TN "Argus HTTP (<your user name>)"`
- **Check it:** `argus doctor` → "HTTP daemon" says whether the task is installed, whether it starts an exe that still exists, whether the daemon is running and listening, and whether the token file is private.
- **Remove it:** `uninstall-service` stops the daemon and deletes the task. The token file stays.

Not measured yet:

- how long the console window is visible at sign-in;
- how the task behaves when Windows Terminal is the default terminal.

`tests/http-service.mjs` registers and removes a task and starts the `--background` daemon directly, but it does not run the task itself.

## WSL

There are two routes. Neither has been measured here: this PC has no Linux distribution installed.

**stdio through interop (simplest).** WSL can run Windows programs directly, with stdin and stdout piped as for Linux programs ([Run Windows tools from Linux](https://learn.microsoft.com/en-us/windows/wsl/filesystems#run-windows-tools-from-linux)). A client inside WSL can start the Windows exe as a stdio server:

```bash
claude mcp add argus -- /mnt/c/Users/<you>/AppData/Local/Programs/Argus/argus.exe
```

Arguments reach the exe unmodified. Write Windows paths, for example `--config 'C:\Users\<you>\argus.json'`.

**HTTP with mirrored networking.** In mirrored mode (Windows 11 22H2 and later, `networkingMode=mirrored` under `[wsl2]` in `.wslconfig`), Linux reaches Windows servers at `127.0.0.1` ([WSL networking](https://learn.microsoft.com/en-us/windows/wsl/networking#mirrored-mode-networking)). Then the HTTP setup above works unchanged.

In the default NAT mode, Linux reaches Windows at the host's IP address, and the Windows server must accept LAN connections. Argus listens on 127.0.0.1 only and checks `Host`, so NAT mode is not supported. Use mirrored mode or the stdio route.
