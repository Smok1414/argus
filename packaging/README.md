# Distribution drafts

Nothing here is published. `release.ps1` builds the files a release needs; `stamp.mjs` fills these drafts with one
release's version, URLs and checksums so a person can review and submit them.

| Channel | Source here | Built / filled by | Status |
|---|---|---|---|
| MCP Bundle (`.mcpb`) | `mcpb/manifest.json` (MCPB manifest 0.3) | `release.ps1` → `release/argus-<v>-win-x64.mcpb` | built and checked by `tests/packaging.mjs` |
| npm launcher `argus-windows-mcp` | `npm/` | `stamp.mjs` → `release/packaging/npm/` | `npm pack --dry-run` checked; not published |
| winget | `winget/*.yaml` (manifest 1.12.0, zip + portable `argus`) | `stamp.mjs` → `release/packaging/winget/manifests/…` | `winget validate` passes; not submitted |
| MCP Registry | `server.json` (schema 2025-12-11) | `stamp.mjs` → `release/packaging/server.json` | not published |

```powershell
powershell -ExecutionPolicy Bypass -File release.ps1
node packaging/stamp.mjs --owner <github-owner> --repo <repo> --publisher "<Publisher>" --publisher-id <PublisherId> --license <SPDX id>
node tests/packaging.mjs
```

## Decisions only the maintainer can make

- **A license.** The repository has no license file. winget requires `License`; npm and the MCP Registry expect one.
  `stamp.mjs` refuses to run without `--license`.
- **Where releases live.** All URLs point to `https://github.com/<owner>/<repo>/releases/download/v<version>/…`. The
  MCP Registry accepts `.mcpb` packages only from GitHub or GitLab releases, and the URL must contain "mcp" (the
  `.mcpb` extension does) — [package types](https://github.com/modelcontextprotocol/registry/blob/main/docs/modelcontextprotocol-io/package-types.mdx).
- **Names.** `argus-mcp` is taken on npm (another project); `argus-windows-mcp` was free when checked
  (2026-12-16, `npm view`). The registry name `io.github.<owner>/argus` needs `mcp-publisher login github` as that
  owner; the npm package proves it with `mcpName` in `package.json`.
- **Code signing.** `release.ps1 -SignCertThumbprint <thumbprint> -TimestampUrl <url>` signs `argus.exe` with
  signtool before anything is packaged. Without a certificate the release says it is unsigned; SmartScreen warns.
- **The `.mcpb` author.** `mcpb/manifest.json` says `"author": { "name": "Argus" }`; put the real name there.

## Submitting (by a person, after review)

- GitHub release `v<version>`: upload `argus-<v>-win-x64.zip`, `.exe`, `.mcpb` and `SHA256SUMS` from `release/`.
- npm: `cd release/packaging/npm; npm publish` (the pinned SHA-256 must match the uploaded `.exe`).
- winget: open a pull request to `microsoft/winget-pkgs` with `release/packaging/winget/manifests/…`.
- MCP Registry: `mcp-publisher login github`, then `mcp-publisher publish` with `release/packaging/server.json`.

Once the npm package is public, these generic install links work for everyone (no local path in them):

- VS Code: `vscode:mcp/install?` + URL-encoded `{"name":"argus","type":"stdio","command":"npx","args":["-y","argus-windows-mcp"]}`
- Cursor: `cursor://anysphere.cursor-deeplink/mcp/install?name=argus&config=` + base64 of `{"command":"npx","args":["-y","argus-windows-mcp"]}`

Until then, `install.ps1` prints the same links with the installed `argus.exe` path.
