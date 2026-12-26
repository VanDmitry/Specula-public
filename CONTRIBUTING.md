# Contributing to SPECULA

Use a separate branch or a fork and open a pull request against the public repository. Describe the problem, the change, the checks performed and any limitations. Keep changes focused.

If you lack write access, fork [Specula-public](https://github.com/VanDmitry/Specula-public) on GitHub and clone your fork. Otherwise clone the public repository. Start from the current public default branch for a contribution. To reproduce a release result, use the tag from the [quick start](docs/en/quick-start.md) in a separate checkout.

1. Read the [developer guide](docs/en/developer.md), [build instructions](docs/en/build.md) and [status](docs/en/status.md).
2. Run `git switch -c feature/short-description`.
3. Make the change and run focused tests. Use the synthetic stand for runtime work and an isolated environment for local sockets.
4. Review `git diff` and exclude generated outputs, secrets, live profiles, personal data and journals.
5. Stage only the intended files. Check `git diff --cached --check` and `git diff --cached`, then commit with a short explanation of the change.
6. Push your branch to your fork or authorized remote with `git push -u origin feature/short-description`. On GitHub, choose `VanDmitry/Specula-public` and `main` as the base. Explain any unverified behavior and submit the pull request.

For website work, run `./tools/pages/build.ps1` from the documentation revision in PowerShell 7.5+. Open `artifacts/pages/index.html` and follow the four visitor routes. Use a fresh `-Destination` for another build.

The project's own code is AGPL-3.0-only. Preserve the [asset and mark terms](ASSETS-LICENSE.md) and [third-party notices](third-party/SOURCES.md). Obtain rights before adding new artwork, fonts or other dependencies.
