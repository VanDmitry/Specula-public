# Build the SPECULA project site

Run PowerShell 7.5 or later from the repository root in the documentation revision. The application tag alone predates this site. The builder uses the built-in `ConvertFrom-Markdown` command. It needs no package install, application build, tokens or network access.

```powershell
./tools/pages/build.ps1 -Destination ./artifacts/preview/Specula-public
```

Open `artifacts/preview/Specula-public/index.html` in a browser. Keep the whole directory together. For a second build use a new empty destination. Serving the parent as a local web root also exercises the `/Specula-public/` prefix. The source `site/index.html` depends on generated guide pages, so review the build output.

## What gets shipped

- `site/index.html`, `site/style.css` and two public 0.1.42 WPF captures. The Precision and history images are the unchanged `fixture-only` and `fixture-history` outputs from `tests/Specula.Pilot.Tests/ReviewTest.cs`. They show synthetic samples. No production journal or profile is needed to view them.
- Original inline SVG illustrations, CSS textures and system fonts. No external fonts, analytics, scripts or forms. The small diagrams illustrate scenarios rather than measured data.
- Fifteen HTML guides generated from [English sources](../../docs/en/index.md), [Contributing](../../CONTRIBUTING.md) and [Dependencies](../../docs/DEPENDENCIES.md). When adding a guide, update the page map and check both Markdown and rendered links.
- The [code license](../../LICENSE), original [artwork and mark terms](../../ASSETS-LICENSE.md), their referenced inventory and an empty `.nojekyll`. Keep the original legal text with the artwork.

## Review and publish

1. Check the build log, all four visitor routes, keyboard focus, a narrow viewport and the full-size images. The builder checks local links, fragment identifiers and path case.
2. After owner approval and merge, build from a clean approved `main` checkout into a new empty directory. Review the output before publishing. Do not copy repository files, application packages or test results into the website.
3. For the first deployment, create a separate `gh-pages` branch containing only the output at its root, including `.nojekyll`. If a publishing branch already exists, review it first. Avoid rewriting history.
4. In repository Settings → Pages, select **Deploy from a branch**, **gh-pages**, **/(root)** and save. Leave the domain unchanged. Follow the Pages build in Actions.
5. Check the public project path `/Specula-public/` without signing in. Test the guide pages, both images, the release and issue links. For subsequent deployments use a new commit on the publishing branch so a previous site revision can be restored.
