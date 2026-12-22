#!/usr/bin/env node
// PostToolUse check for Edit/Write on Web .razor/.cs files: every literal T("a.b") key must exist in UiTexts.cs.
// Missing keys render as raw identifiers in the UI. Exit 2 = feed the problem back to Claude (the edit is kept).
'use strict';

const fs = require('fs');
const path = require('path');

let raw = '';
process.stdin.setEncoding('utf8');
process.stdin.on('data', (c) => (raw += c));
process.stdin.on('end', () => {
  let input;
  try {
    input = JSON.parse(raw || '{}');
  } catch {
    process.exit(0);
  }
  const file = String((input.tool_input || {}).file_path || '');
  const norm = file.replace(/\\/g, '/');
  if (!/\/src\/HisobNavo\.Web\/.*\.(razor|cs)$/i.test(norm) || /UiTexts\.cs$/i.test(norm)) process.exit(0);

  const root = process.env.CLAUDE_PROJECT_DIR || input.cwd || process.cwd();
  const textsPath = path.join(root, 'src', 'HisobNavo.Web', 'Services', 'UiTexts.cs');
  let source, texts;
  try {
    source = fs.readFileSync(file, 'utf8');
    texts = fs.readFileSync(textsPath, 'utf8');
  } catch {
    process.exit(0);
  }

  const known = new Set([...texts.matchAll(/\["([A-Za-z0-9_.]+)"\]\s*=\s*new\(/g)].map((m) => m[1]));
  const used = new Set([...source.matchAll(/\bT\("([A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+)"\)/g)].map((m) => m[1]));
  const missing = [...used].filter((k) => !known.has(k));
  if (missing.length > 0) {
    process.stderr.write(
      `Localization: ${path.basename(file)} uses keys missing from UiTexts.cs: ${missing.join(', ')}. ` +
        'Add each key with tg/ru/en/uz translations (LocalizationTests will fail otherwise).\n',
    );
    process.exit(2);
  }
  process.exit(0);
});
