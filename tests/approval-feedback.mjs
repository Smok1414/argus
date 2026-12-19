// Real MCP approval checks with disposable files and policy. Set ARGUS_EXE to the build under test.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { McpClient } from './client.mjs';

const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-approval-feedback-'));
const config = path.join(work, 'config.json');
fs.writeFileSync(config, JSON.stringify({ shell: { confirm: ['APPROVAL_MARKER'] }, browser: { extension: false }, audit: { enabled: false }, recording: { enabled: false }, overlay: { enabled: false, tray: false } }));
try {
  for (const stateless of [false, true]) {
    for (const [label, answer, expected] of [
      ['decline', { action: 'decline' }, 'The MCP client declined this request.'],
      ['unticked', { action: 'accept', content: { approve: false } }, 'without ticking "Allow this action"'],
      ['cancel', { action: 'cancel' }, 'The MCP client cancelled the approval request.'],
      ['approved', { action: 'accept', content: { approve: true } }, null],
    ]) {
      const file = path.join(work, `${stateless}-${label}.txt`);
      const client = new McpClient({ args: ['--config', config], env: { LOCALAPPDATA: path.join(work, 'local'), APPDATA: path.join(work, 'roaming') }, stateless, elicit: () => answer });
      try {
        await client.init();
        const result = await client.call('shell', { command: `Set-Content -LiteralPath '${file.replaceAll("'", "''")}' -Value 'done' # APPROVAL_MARKER` });
        if (expected) {
          assert.equal(result.isError, true, result.text);
          assert.ok(result.text.includes(expected), result.text);
          assert.ok(result.text.includes('This action was not executed.'), result.text);
          assert.ok(result.text.includes('Do not retry it automatically'), result.text);
          assert.equal(fs.existsSync(file), false, result.text);
        } else {
          assert.equal(result.isError, false, result.text);
          assert.equal(fs.readFileSync(file, 'utf8').trim(), 'done');
        }
        console.log(`PASS ${stateless ? 'stateless' : 'handshake'} ${label}`);
      } finally { await client.close(); }
    }
  }
} finally { fs.rmSync(work, { recursive: true, force: true }); }
