// Shared harness for browser scenarios: launches Chromium at a phone viewport, collects
// client errors and failed API calls, and turns any failure into a non-zero exit code.
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

const BASE = (process.env.E2E_BASE_URL || 'http://localhost:5101').replace(/\/$/, '');
const OUT = process.env.E2E_OUT || path.join(__dirname, 'artifacts');

const settle = async page => { await page.waitForLoadState('networkidle'); await page.waitForTimeout(400); };
const randomPhone = prefix => prefix + String(Math.floor(Math.random() * 1e7)).padStart(7, '0');

/**
 * Runs a scenario. `expectedHttp` lists API responses that are part of the flow
 * (e.g. 409 before a confirmation dialog) and must not count as errors.
 */
async function run(name, scenario, { expectedHttp = [] } = {}) {
  fs.mkdirSync(OUT, { recursive: true });
  const browser = await chromium.launch();
  const ctx = await browser.newContext({ viewport: { width: 360, height: 780 } });
  const page = await ctx.newPage();
  const errors = [];
  // Failed requests are reported by the response handler below (with the allowlist applied),
  // so the browser's generic "Failed to load resource" console duplicate is skipped.
  page.on('console', m => {
    if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) errors.push('console: ' + m.text());
  });
  page.on('pageerror', e => errors.push('pageerror: ' + e.message));
  page.on('response', r => {
    if (r.status() < 400) return;
    const line = `http ${r.status()} ${r.request().method()} ${new URL(r.url()).pathname}`;
    if (!expectedHttp.some(re => re.test(line))) errors.push(line);
  });

  const shot = (p, file) => p.screenshot({ path: path.join(OUT, `${name}-${file}.png`), fullPage: true });
  let failed = 0;
  const step = async (title, fn) => {
    try { await fn(); console.log('OK   ' + title); }
    catch (e) {
      failed++;
      console.log('FAIL ' + title + ': ' + e.message.split('\n')[0]);
      await shot(page, 'fail-' + title.replace(/[^\w-]+/g, '_')).catch(() => {});
    }
  };

  try { await scenario({ page, step, shot: file => shot(page, file), settle, BASE }); }
  finally { await browser.close(); }

  const unique = [...new Set(errors)];
  console.log(`\n${name}: failed steps ${failed}, client/API errors ${unique.length}`);
  for (const e of unique) console.log('  ' + e);
  console.log(`screenshots: ${OUT}`);
  if (failed > 0 || unique.length > 0) process.exitCode = 1;
}

module.exports = { run, settle, randomPhone, BASE };
