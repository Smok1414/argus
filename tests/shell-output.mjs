// Real MCP shell regression test. Requires Python on PATH; set ARGUS_EXE to a development build.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { McpClient } from './client.mjs';

const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-shell-output-'));
const config = path.join(work, 'config.json');
fs.writeFileSync(config, JSON.stringify({ browser: { extension: false }, audit: { enabled: false }, recording: { enabled: false }, overlay: { enabled: false, tray: false } }));
const env = { LOCALAPPDATA: path.join(work, 'local'), APPDATA: path.join(work, 'roaming'), PYTHONIOENCODING: undefined };
const client = new McpClient({ args: ['--config', config], env, elicit: () => true });
let explicit;
async function check(c, command, code, fragments, shell = 'powershell') {
  const result = await c.call('shell', { command, shell });
  assert.match(result.text, new RegExp(`^exit ${code} in \\d+ ms\\n`), result.text);
  assert.equal(result.isError, code !== 0, result.text);
  for (const fragment of fragments) assert.ok(result.text.includes(fragment), `${fragment}: ${result.text}`);
  assert.ok(!result.text.includes('\ufffd'), result.text);
  assert.ok(!result.text.includes('#< CLIXML') && !result.text.includes('<Objs'), result.text);
  console.log(`PASS ${shell}: ${command}`);
}
try {
  await client.init();
  await check(client, "Write-Error 'Ошибка: ёж'; exit 7", 7, ['Ошибка: ёж']);
  await check(client, "Write-Output 'Проверка: ёж'; Write-Error 'Ошибка: ёж'; exit 7", 7, ['Проверка: ёж', 'Ошибка: ёж']);
  await check(client, "Write-Output 'первая'; Write-Output 'вторая'", 0, ['первая\nвторая']);
  await check(client, "Write-Error 'ошибка'; Write-Output 'после'", 0, ['ошибка', 'после']);
  await check(client, `Write-Output 'одинарная "кавычка"'\nWrite-Output "двойная 'кавычка'"`, 0, ['одинарная "кавычка"', "двойная 'кавычка'"]);
  await check(client, `python -c "import sys; print('вывод'); print('ошибка', file=sys.stderr); sys.exit(3)"; exit $LASTEXITCODE`, 3, ['вывод', 'ошибка']);
  await check(client, `python -c "raise ConnectionAbortedError('Соединение прервано')"`, 1, ['ConnectionAbortedError: Соединение прервано']);
  const missing = await client.call('shell', { command: 'where.exe argus-definitely-missing-823749.exe' });
  assert.equal(missing.isError, true, missing.text);
  assert.match(missing.text, /^exit 1 in \d+ ms\n\S/);
  assert.doesNotMatch(missing.text, /#< CLIXML|<Objs|\ufffd/);
  console.log('PASS powershell: missing where.exe target');
  await check(client, `python -c "print('строка')"`, 0, ['строка'], 'cmd');
  explicit = new McpClient({ args: ['--config', config], env: { ...env, PYTHONIOENCODING: 'ascii' }, elicit: () => true });
  await explicit.init();
  await check(explicit, `python -c "import sys; print(sys.stdout.encoding)"`, 0, ['ascii']);
} finally {
  await client.close();
  if (explicit) await explicit.close();
  fs.rmSync(work, { recursive: true, force: true });
}
