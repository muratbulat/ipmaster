// Renders tests/website/social-preview.html to website/public/images/branding/social-preview.png (1280×640).
import { chromium } from '@playwright/test';
import { fileURLToPath, pathToFileURL } from 'node:url';
import path from 'node:path';

const here = path.dirname(fileURLToPath(import.meta.url));
const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1280, height: 640 }, deviceScaleFactor: 1 });
await page.goto(pathToFileURL(path.join(here, 'social-preview.html')).href);
await page.waitForLoadState('networkidle');
await page.screenshot({ path: path.join(here, '..', '..', 'website', 'public', 'images', 'branding', 'social-preview.png') });
await browser.close();