# Website

<https://getipmaster.xyz/> is the static site in `website/`: plain HTML, one stylesheet and a small script, no build step,
no framework, no analytics, tracking or external fonts. `.github/workflows/pages.yml` publishes the folder to GitHub Pages
on pushes to `main` only (D-139); it first checks that the release data is current. One-time setup: **Settings → Pages →
Source: GitHub Actions**, custom domain `getipmaster.xyz` (no `CNAME` file needed; the `canonical`, `og:` and sitemap URLs use
it).

## Generated parts

| Part | Source | Command |
|---|---|---|
| Download buttons, version, checksums, verification, Schema.org JSON-LD, `release.json` | the latest **published stable** GitHub release (never a draft, pre-release or dev build) | `./scripts/website-release.ps1` |
| Gallery filters and figures | `website/public/images/gallery/gallery.json` (written by the renderer) and `website/gallery-captions.json` | `./scripts/website-gallery.ps1 [-Source <render folder>]` |
| Screenshots | the real windows with synthetic murat.local demo data (`WebsiteGalleryTests`) | see below |
| Social preview (1280×640, GitHub and Open Graph) | `tests/website/social-preview.html` | `cd tests/website; node render-social.mjs` |

Each generated block sits between `<!-- release:NAME -->` or `<!-- gallery:items -->` markers in `website/index.html`; edit
the scripts, not the markers' contents. Both scripts have `-Check`, which CI runs.

After a release is published: on `dev`, run `./scripts/website-release.ps1`, commit `website/index.html` and
`website/release.json`, and merge them into `main` by pull request (D-139); Pages deploys that merge. From the moment a
release is published until then, the CI website job on `dev` fails its release-data check: that is the reminder. Pages
never deploys while `main`'s project version is ahead of the latest published release (between the release merge and its
publication), so the site never shows features of a version that cannot be downloaded yet (D-143). The script understands the asset names of 0.10 (ZIP, framework-dependent MSI)
and of 0.11+ (portable EXE, setup MSI), so links always point at files the release has.

New screenshots (every window, in the app's dark theme):

```powershell
$env:IPMASTER_WEBSITE_GALLERY = "$env:TEMP\ipm-gallery"
dotnet test --project tests/IPMaster.Tests -- --filter-method "*Renders_the_website_gallery*"
./scripts/website-gallery.ps1 -Source "$env:TEMP\ipm-gallery"   # copies PNG + 720 px WebP, writes the gallery markup
```

A new window needs a caption (title, caption, alt text) in `website/gallery-captions.json`; the script stops without one.
Full-size images stay PNG (lossless WebP of these flat UI renders was about twice as large); the grid and small screens use
the 720 px WebP. Category counts are computed by `site.js` from the figures.

## Themes and accessibility

Light, Dark and System (default; follows `prefers-color-scheme`) share one token set at the top of `styles.css`; the choice
is kept in `localStorage` only. Colour contrast of text tokens was computed against the page background (WCAG 2.2 AA:
4.5:1 for text); the app-window frame around screenshots stays dark in both themes. Animations stop with
`prefers-reduced-motion: reduce`. These checks are automated (below); they are evidence for the tested pages, not a
formal conformance claim.

## Quality gates

`tests/website/` (Node, pinned `@playwright/test`, `lighthouse`, `chrome-launcher`; nothing there is deployed):

```powershell
cd tests/website
npm ci
npx playwright install chromium firefox webkit
npx playwright test          # Chromium, Firefox, WebKit, mobile: errors, third-party requests, images, overflow 320–1440 px,
                             # anchors, keyboard reach and focus outlines, themes, gallery counts, release links, reduced motion
$env:WEBSITE_CHECK_EXTERNAL = 1; npx playwright test -g external   # every external link once (CI does this)
node lighthouse.mjs          # targets: Performance >= 95, Accessibility 100, Best Practices >= 95, SEO 100 (mobile, desktop, dark)
```

`serve.mjs` serves `website/` with gzip like GitHub Pages, so page weights match production. CI job: **Website** in
`.github/workflows/ci.yml` (reports uploaded as `website-reports`).

## Benchmarks on the site

The speed section shows `tools/IPMaster.Bench` results: the real scan engine with simulated responders on one computer,
median of three runs, with the command to reproduce them. They measure scheduler overhead, never a real network; keep that
wording and the method paragraph when the numbers are updated, and update the date and machine.
