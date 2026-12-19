# MCP on Windows (On-device Agent Registry) and Argus

Status, December 2026: Windows' own MCP registry is in public preview. Every page of Microsoft's documentation for it
carries a pre-release notice, so Argus does not integrate with it yet: no code depends on a preview API. This note
records what the documentation says and what it would mean for Argus. Nothing here has been tried on a machine with
the feature enabled.

## What Windows offers

Microsoft announced MCP on Windows and the On-device Agent Registry (ODR) at Ignite on 2025-11-18
([Windows Developer Blog](https://blogs.windows.com/windowsdeveloper/2025/11/18/ignite-2025-furthering-windows-as-the-premier-platform-for-developers-governed-by-security/)).
Agents find MCP servers ("agent connectors") in a registry kept by Windows instead of each client's own configuration,
and their traffic goes through a Windows proxy that handles authentication, authorization and auditing. Documentation:
[overview](https://learn.microsoft.com/en-us/windows/ai/mcp/overview).

Ways to register a server:

| Route | How | Notes |
|---|---|---|
| Package identity | An MSIX app extension `com.microsoft.windows.ai.mcpServer` that points to an MCP Bundle manifest ([guide](https://learn.microsoft.com/en-us/windows/ai/mcp/servers/mcp-windows-identity)) | Registered on install, removed on uninstall. Signed package. |
| MCP Bundle | `.mcpb` file ([guide](https://learn.microsoft.com/en-us/windows/ai/mcp/servers/mcp-mcpb)) | Needs Developer Mode. Bundles cannot run in the agent session, so ODR's agents reach them only if the person turns on *Reduce protections for agent connectors*. |
| Manual | `odr.exe mcp add <manifest.json>` or `odr.exe mcp add --uri <url>` ([guide](https://learn.microsoft.com/en-us/windows/ai/mcp/servers/mcp-manual), [odr tool](https://learn.microsoft.com/en-us/windows/ai/mcp/odr-tool)) | The pages disagree on listing (`odr list` vs `odr mcp list`); the test page says the commands can differ by build. |

All routes need Windows 11 build 26220.7262 or later. The manifest must carry
`_meta["com.microsoft.windows"].static_responses` with the server's `initialize` and `tools/list` answers, matching
what the server returns at run time; the tool set must be static
([MCP Bundle guide](https://learn.microsoft.com/en-us/windows/ai/mcp/servers/mcp-mcpb)).

## Why Argus does not fit the contained model

Servers registered with package identity run **contained**: in a separate Windows session, as a separate agent user
account. A contained server has no direct access to the person's session, which includes the apps and windows the
person is using, their settings and registry, and their files unless a known folder is granted
([containment](https://learn.microsoft.com/en-us/windows/ai/mcp/servers/mcp-containment)).

Argus exists to see and operate the person's desktop. Its hooks, kill switch, overlay and input lock need the
person's interactive session. Contained, it could see only an empty agent desktop. The containment page itself says
that during the preview a server that must run in the person's session is deployed unpackaged, which is what Argus is
today: `install.ps1` per user, configured in each client.

The parts that could still apply later:

- **Manual or `.mcpb` registration of the uncontained server.** Argus already builds an `.mcpb` (`release.ps1`). Adding
  the `static_responses` block would let `odr mcp add` list it. Reaching it from ODR's agents would require the person
  to lower a Windows protection, and Argus documentation will not tell people to do that.
- **The Windows proxy as a second audit trail.** Argus keeps its own journal, kill switch and approvals either way;
  none of them would move to Windows.

## Decision

No code. Revisit when the documentation drops the pre-release notice, or when Windows documents a supported way for
an MCP server to run in the person's own session with the proxy in front of it. Until then the supported routes stay
stdio per client and `argus --http` (docs/http.md).
