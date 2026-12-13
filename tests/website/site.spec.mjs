// Website checks in Chromium, Firefox, WebKit and a mobile viewport. No analytics, external fonts or third-party requests.
import { test, expect } from '@playwright/test';
import { readFile } from 'node:fs/promises';

const pages = ['/', '/license/'];
const release = JSON.parse(await readFile(new URL('../../website/release.json', import.meta.url), 'utf8'));

for (const url of pages) {
  test(`${url} loads without errors or third-party requests`, async ({ page }) => {
    const errors = [];
    const foreign = [];
    page.on('pageerror', (e) => errors.push(e.message));
    page.on('console', (m) => { if (m.type() === 'error') errors.push(m.text()); });
    page.on('request', (r) => { if (!r.url().startsWith('http://127.0.0.1:4173/') && !r.url().startsWith('data:')) foreign.push(r.url()); });
    await page.goto(url);
    await page.evaluate(async () => {
      for (const img of document.images) img.loading = 'eager';
      await Promise.all([...document.images].map((i) => (i.complete ? null : new Promise((r) => { i.onload = i.onerror = r; }))));
    });
    expect(errors).toEqual([]);
    expect(foreign).toEqual([]);
    const broken = await page.evaluate(() => [...document.images].filter((i) => i.naturalWidth === 0).map((i) => i.currentSrc || i.src));
    expect(broken).toEqual([]);
    await expect(page.locator('h1')).toHaveCount(1);
    expect(await page.locator('html').getAttribute('lang')).toBe('en');
  });

  test(`${url} has no horizontal overflow from 320 px to 1440 px`, async ({ page }) => {
    for (const width of [320, 390, 768, 1024, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      await page.goto(url);
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
      expect(overflow, `width ${width}`).toBeLessThanOrEqual(0);
    }
  });

  test(`${url} anchors point at existing ids`, async ({ page }) => {
    await page.goto(url);
    const missing = await page.evaluate(() => [...document.querySelectorAll('a[href*="#"]')]
      .map((a) => new URL(a.href))
      .filter((u) => u.origin === location.origin && u.hash.length > 1)
      .filter((u) => u.pathname === location.pathname && !document.getElementById(decodeURIComponent(u.hash.slice(1))))
      .map((u) => u.hash));
    expect(missing).toEqual([]);
  });
}

test('the skip link is the first stop and moves focus to the main content', async ({ page, browserName }) => {
  test.skip(browserName === 'webkit', 'WebKit only tabs to links with Option+Tab by default');
  await page.goto('/');
  await page.keyboard.press('Tab');
  await expect(page.locator('a.skip')).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/#main$/);
});

test('every control can be reached with the keyboard and shows a focus outline', async ({ page, browserName }) => {
  test.skip(browserName === 'webkit', 'WebKit only tabs to links with Option+Tab by default');
  await page.goto('/');
  // number every visible control, then Tab through the page and report the ones never reached or without an outline
  const total = await page.evaluate(() => {
    const els = [...document.querySelectorAll('a[href], button, summary, [tabindex="0"]')].filter((el) => el.checkVisibility());
    els.forEach((el, i) => { el.dataset.kb = String(i); });
    return els.length;
  });
  const seen = new Set();
  for (let i = 0; i < total + 10; i++) {
    await page.keyboard.press('Tab');
    const info = await page.evaluate(() => {
      const el = document.activeElement;
      if (!el || el === document.body) return null;
      const style = getComputedStyle(el);
      return { kb: el.dataset.kb, key: el.outerHTML.slice(0, 120), outline: style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) > 0 };
    });
    if (!info) continue;
    expect(info.outline, info.key).toBe(true);
    if (info.kb !== undefined) seen.add(info.kb);
  }
  const missed = await page.evaluate((seenList) => [...document.querySelectorAll('[data-kb]')]
    .filter((el) => !seenList.includes(el.dataset.kb)).map((el) => el.outerHTML.slice(0, 120)), [...seen]);
  expect(missed).toEqual([]);
});

test('the theme switch cycles System, Light and Dark and is remembered', async ({ page }) => {
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.goto('/');
  const toggle = page.locator('#theme-toggle');
  await expect(toggle).toBeVisible();
  await expect(toggle).toHaveAccessibleName('Theme: System. Change theme');
  const bg = () => page.evaluate(() => getComputedStyle(document.body).backgroundColor);
  const dark = await bg();
  await toggle.click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
  expect(await bg()).not.toBe(dark);
  await page.reload();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
  await toggle.click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
  await toggle.click();
  await expect(page.locator('html')).not.toHaveAttribute('data-theme', /./);
  await page.emulateMedia({ colorScheme: 'light' });
  expect(await bg()).not.toBe(dark); // System follows the operating system
});

test('gallery counts come from the screenshots and the filters work', async ({ page }) => {
  await page.goto('/');
  const figures = await page.locator('.gitem').count();
  expect(figures).toBeGreaterThan(30);
  await expect(page.locator('[data-filter="all"] span')).toHaveText(String(figures));
  const button = page.locator('[data-filter="calculators"]');
  const n = Number(await button.locator('span').textContent());
  await button.click();
  await expect(button).toHaveAttribute('aria-pressed', 'true');
  await expect(page.locator('.gitem:visible')).toHaveCount(n);
  await expect(page.locator('#gallery-status')).toHaveText(`${n} screenshots shown`);
});

test('download links and metadata come from the published release', async ({ page }) => {
  await page.goto('/');
  const links = await page.locator('a[href*="/releases/download/"]').evaluateAll((as) => as.map((a) => a.href));
  const allowed = new Set([...release.assets.map((a) => a.url), release.checksums, release.sbom].filter(Boolean));
  expect(links.length).toBeGreaterThanOrEqual(release.assets.length);
  for (const href of links) expect(allowed.has(href), href).toBe(true);
  for (const a of release.assets) expect(links).toContain(a.url);
  const ld = JSON.parse(await page.locator('script[type="application/ld+json"]').textContent());
  expect(ld['@type']).toBe('SoftwareApplication');
  expect(ld.softwareVersion).toBe(release.version);
  await expect(page.locator('link[rel="canonical"]')).toHaveAttribute('href', 'https://getipmaster.xyz/');
});

test('reduced motion turns the entrance animation off', async ({ page }) => {
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await page.goto('/');
  const name = await page.locator('.hero-shot').evaluate((el) => getComputedStyle(el).animationName);
  expect(name).toBe('none');
});

test('external links answer', async ({ page, request }, testInfo) => {
  test.skip(testInfo.project.name !== 'chromium' || !process.env.WEBSITE_CHECK_EXTERNAL, 'set WEBSITE_CHECK_EXTERNAL=1 (CI does) to request every external link once');
  test.setTimeout(240_000);
  const urls = new Set();
  for (const url of pages) {
    await page.goto(url);
    for (const href of await page.locator('a[href^="http"]').evaluateAll((as) => as.map((a) => a.href.split('#')[0]))) urls.add(href);
  }
  const failed = [];
  const { existsSync } = await import('node:fs');
  const repoFile = /^https:\/\/github\.com\/muratbulat\/ipmaster\/(?:blob|tree)\/main\/(.+)$/;
  for (const u of urls) {
    // files of this repository's main branch: checked in the checkout (the site is deployed with the merge that adds them)
    const local = repoFile.exec(u);
    if (local) {
      if (!existsSync(new URL(`../../${decodeURIComponent(local[1])}`, import.meta.url))) failed.push(`missing in the repository: ${u}`);
      continue;
    }
    // HEAD first: release assets are large; fall back to GET for servers that refuse HEAD
    const get = (method) => request.fetch(u, { method, maxRedirects: 5, timeout: 30_000, failOnStatusCode: false }).catch((e) => ({ status: () => e.message }));
    let s = (await get('HEAD')).status();
    if (s === 405 || s === 403) s = (await get('GET')).status();
    // a timeout or network error (a third-party site down for a while): one GET after a pause; a site that still cannot be
    // reached is reported as unverified, while an error status (404, 500…) always fails
    if (typeof s !== 'number') {
      await new Promise((r) => setTimeout(r, 5000));
      s = (await get('GET')).status();
    }
    // GitHub limits bursts (429): back off and retry; a link that stays limited is reported as unverified, not broken
    for (let attempt = 1; s === 429 && attempt <= 4; attempt++) {
      await new Promise((r) => setTimeout(r, attempt * 5000));
      s = (await get('HEAD')).status();
    }
    if (s === 429) testInfo.annotations.push({ type: 'unverified', description: `rate limited: ${u}` });
    else if (typeof s !== 'number') testInfo.annotations.push({ type: 'unverified', description: `unreachable (${String(s).split('\n')[0]}): ${u}` });
    else if (s >= 400) failed.push(`${s} ${u}`);
  }
  for (const a of testInfo.annotations) if (a.type === 'unverified') console.warn(`unverified link: ${a.description}`); // visible in the CI log
  expect(failed).toEqual([]);
});
