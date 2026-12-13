// Lighthouse gate for the website (local server, Playwright's Chromium). Targets from the website brief:
// Performance >= 95, Accessibility 100, Best Practices >= 95, SEO 100, for each page in mobile and desktop modes.
// Also records Core Web Vitals lab values (LCP, CLS, TBT) and the page weight in lighthouse/summary.json.
import { spawn } from 'node:child_process';
import { mkdir, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from '@playwright/test';
import lighthouse from 'lighthouse';
import * as chromeLauncher from 'chrome-launcher';

const here = path.dirname(fileURLToPath(import.meta.url));
const out = path.join(here, 'lighthouse');
const base = process.argv[2] ?? 'http://127.0.0.1:4174';
const targets = { performance: 95, accessibility: 100, 'best-practices': 95, seo: 100 };
const pages = ['/', '/license/'];

const server = process.argv[2] ? null : spawn(process.execPath, [path.join(here, 'serve.mjs'), '4174'], { stdio: 'ignore' });
process.on('exit', () => server?.kill()); // also when a run throws
for (let i = 0; server && i < 100; i++) { // wait until serve.mjs answers (at most 10 s)
  if (await fetch(base).then((r) => r.ok, () => false)) break;
  await new Promise((r) => setTimeout(r, 100));
}
const launch = (extra = []) => chromeLauncher.launch({ chromePath: chromium.executablePath(), chromeFlags: ['--headless=new', '--no-sandbox', ...extra] });
await mkdir(out, { recursive: true });
const summary = [];
let failed = false;
// one Chrome at a time (two launched together sometimes failed to connect); dark: prefers-color-scheme: dark
for (const [scheme, flags, modes] of [['light', [], ['mobile', 'desktop']], ['dark', ['--force-dark-mode'], ['desktop-dark']]]) {
  const chrome = await launch(flags);
  try {
  for (const page of pages) {
    for (const mode of modes) {
      const config = mode.startsWith('desktop') ? (await import('lighthouse/core/config/desktop-config.js')).default : undefined;
      const { lhr } = await lighthouse(base + page, { port: chrome.port, output: 'json', logLevel: 'error' }, config);
      const scores = Object.fromEntries(Object.keys(targets).map((k) => [k, Math.round(lhr.categories[k].score * 100)]));
      const row = {
        page, mode, ...scores,
        lcpMs: Math.round(lhr.audits['largest-contentful-paint'].numericValue),
        cls: Number(lhr.audits['cumulative-layout-shift'].numericValue.toFixed(3)),
        tbtMs: Math.round(lhr.audits['total-blocking-time'].numericValue),
        kb: Math.round(lhr.audits['total-byte-weight'].numericValue / 1024),
      };
      const misses = Object.entries(targets).filter(([k, min]) => scores[k] < min).map(([k, min]) => `${k} ${scores[k]} < ${min}`);
      if (misses.length) {
        failed = true;
        const audits = Object.values(lhr.audits).filter((a) => a.score !== null && a.score < 1 && ['binary', 'numeric', 'metricSavings'].includes(a.scoreDisplayMode));
        row.misses = misses;
        row.failingAudits = audits.map((a) => `${a.id}: ${a.score}${a.displayValue ? ' ' + a.displayValue : ''}`);
      }
      summary.push(row);
      console.log(`${page} ${mode}: ${Object.entries(scores).map(([k, v]) => `${k} ${v}`).join(', ')}; LCP ${row.lcpMs} ms, CLS ${row.cls}, TBT ${row.tbtMs} ms, ${row.kb} KB${misses.length ? '  FAILED: ' + misses.join('; ') : ''}`);
      for (const a of row.failingAudits ?? []) console.log(`   ${a}`);
    }
  }
  } finally {
    await chrome.kill();
  }
}
server?.kill();
await writeFile(path.join(out, 'summary.json'), JSON.stringify(summary, null, 2));
process.exit(failed ? 1 : 0);
