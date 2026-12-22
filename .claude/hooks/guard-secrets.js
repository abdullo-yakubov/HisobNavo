#!/usr/bin/env node
// PreToolUse guard: blocks access to secret files and destructive commands.
// Input: hook JSON on stdin. Exit 2 = block (stderr is shown to Claude), exit 0 = allow.
'use strict';

const SECRET_PATH = [
  /(^|[\\/])\.env(\.(?!example$)[^\\/]*)?$/i,   // .env, .env.local, ... but not .env.example
  /\.(pem|pfx|p12|key)$/i,
  /(^|[\\/])secrets[\\/]/i,
  /(^|[\\/])appsettings\.[^\\/]*\.local\.json$/i,
  /(^|[\\/])\.ssh[\\/]/i,
  /(^|[\\/])\.aws[\\/]credentials$/i,
  /\.credentials\.json$/i,
];

const SECRET_IN_COMMAND = [
  /(^|[\s"'=<>|;&(])(\.\/)?\.env(\.(?!example\b)\w+)?(?=$|[\s"'|;&)])/i,
  /\bsecrets[\\/]/i,
  /\.(pem|pfx|p12)\b/i,
  /\buser-secrets\s+list\b/i,
  /\bprintenv\b|^\s*env\s*$/i,
];

const DESTRUCTIVE_COMMAND = [
  [/\bgit\s+push\b/i, 'git push requires explicit user approval'],
  [/\bgit\s+(reset\s+--hard|clean\s+-[a-z]*f)/i, 'destructive git operation'],
  [/\bdotnet[\s-]+ef\s+database\s+drop\b/i, 'dropping a database requires explicit user approval'],
  [/\bdrop\s+(database|schema|table)\b/i, 'DROP statements require explicit user approval'],
  [/\btruncate\s+table\b/i, 'TRUNCATE requires explicit user approval'],
  [/\bdocker\s+(rm|volume\s+rm|system\s+prune|compose\s+down\s+.*-v)\b/i, 'removing containers or volumes may delete user data'],
  [/\brm\s+-[a-z]*r[a-z]*f?\s+(\/|~|\.|\*)(\s|$)/i, 'recursive delete of a broad path'],
];

function block(reason) {
  process.stderr.write(`Blocked by .claude/hooks/guard-secrets.js: ${reason}\n`);
  process.exit(2);
}

let raw = '';
process.stdin.setEncoding('utf8');
process.stdin.on('data', (c) => (raw += c));
process.stdin.on('end', () => {
  let input;
  try {
    input = JSON.parse(raw || '{}');
  } catch {
    process.exit(0); // never break the session on malformed input
  }

  const tool = input.tool_name || '';
  const ti = input.tool_input || {};

  if (tool === 'Bash' || tool === 'PowerShell') {
    const cmd = String(ti.command || '');
    for (const re of SECRET_IN_COMMAND) {
      if (re.test(cmd)) block('the command touches a secret file or dumps the environment. Use .env.example or ask the user.');
    }
    for (const [re, why] of DESTRUCTIVE_COMMAND) {
      if (re.test(cmd)) block(`${why}. Ask the user first.`);
    }
    process.exit(0);
  }

  const paths = [ti.file_path, ti.path, ti.notebook_path, ti.pattern && tool === 'Glob' ? ti.pattern : null].filter(Boolean).map(String);
  for (const p of paths) {
    if (SECRET_PATH.some((re) => re.test(p))) block(`access to secret path "${p}" is not allowed.`);
  }
  if (tool === 'Grep' && ti.glob && /\.env\b(?!\.example)/i.test(String(ti.glob))) block('grepping .env files is not allowed.');
  process.exit(0);
});
