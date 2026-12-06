# Contributing

Every command here is one CI runs, or the local form of one. A change is ready
when all of them pass.

## Prerequisites

- .NET SDK 11.0.100 or a later 11.0.x feature band. `global.json` pins it with
  `rollForward: latestFeature`, so an SDK 10 does not build the repository. The
  app and the tests target `net10.0` (LTS) and run on the SDK's own runtime:
  `Directory.Build.props` sets `RollForward` to `LatestMajor`.
- Docker, to build and smoke-test the image.
- [hadolint](https://github.com/hadolint/hadolint) and
  [editorconfig-checker](https://github.com/editorconfig-checker/editorconfig-checker)
  for the two lint gates.

## Build, test, lint

```bash
dotnet restore --locked-mode
# must report no vulnerable packages
dotnet list package --vulnerable --include-transitive
# warnings are errors
dotnet build --configuration Release --no-restore
dotnet test --configuration Release --no-build
dotnet format --verify-no-changes
hadolint Dockerfile
git ls-files -z | xargs -0 editorconfig-checker
```

`Directory.Build.props` sets `TreatWarningsAsErrors`, `AnalysisLevel latest` and
`EnforceCodeStyleInBuild`, so an analyzer or style warning fails the build.
`.editorconfig` governs every file, including the contents of raw string
literals, which `dotnet format` does not check. Indent in steps of four.

## Image

CI starts the built image before it publishes anything, because the unit tests
run on the runner's .NET and cannot tell whether the image boots. Do the same
for any change to the `Dockerfile`, the TargetFramework or a package:

```bash
docker build -t gh-pr-api:local .
docker run --rm -d --name gh-pr-api-local -e GitHub__Token=dummy -p 8080:8080 gh-pr-api:local
curl -fsS --max-time 5 --retry 30 --retry-delay 1 \
  --retry-max-time 30 --retry-all-errors \
  http://localhost:8080/health/live
docker rm -f gh-pr-api-local
```

CI's image smoke test runs this same `curl` command. `docker run -d` returns
before the app listens, so `curl` retries for up to 30 seconds.
`--retry-all-errors` is the flag that covers it: until the app listens, Docker's
port proxy accepts the connection and resets it, which `--retry-connrefused`
does not retry. `--max-time` bounds each attempt, which `--retry` does not, so a
container that accepts the connection and never answers fails the check instead
of hanging it.

## Dependencies

Package versions are managed centrally: projects name their packages, and the
versions live in `Directory.Packages.props` (the app's) and
`tests/Directory.Packages.props` (test-only, imports the root one).

Restore runs in locked mode, and only `src/GhPrApi` has a lockfile
(`Directory.Build.props` records why). After changing a version in the root
`Directory.Packages.props` or a `PackageReference` in
`src/GhPrApi/GhPrApi.csproj`, regenerate the lockfile and commit it with the
change:

```bash
dotnet restore src/GhPrApi/GhPrApi.csproj --force-evaluate
```

If the change adds a package that ships in the image, or changes a shipped
package's license, update `THIRD-PARTY-NOTICES.txt`. The image redistributes
those binaries, and their licenses require the notices to travel with them.

Renovate opens dependency updates (`renovate.json`, extending
`ivuorinen/renovate-config`), and waits 7 days after a release before proposing
it.

## Versions that move together

These couplings are not visible from any single file.

- The SDK in `global.json`, `dotnet-version` in the `Setup .NET` step of
  `.github/workflows/ci.yml`, the build-stage image
  (`mcr.microsoft.com/dotnet/sdk`) and the runtime image
  (`mcr.microsoft.com/dotnet/aspnet`). `global.json` is copied into the build
  stage, so the SDK image has to carry the SDK it names. Renovate's `dotnet`
  group updates all four in one pull request, together with the Microsoft
  packages released alongside them. The runtime image may be a newer major than
  the `TargetFramework`, because the app runs on the newest runtime installed
  (`RollForward` is `LatestMajor`). The tests then run on the SDK's runtime, the
  major the image moves to with it.

The rest wait for the project to move to `net11.0`. Renovate blocks major
updates of the packages among them:

- `Microsoft.Extensions.*` and `Microsoft.AspNetCore.*` stay on the
  TargetFramework's major. A higher `Microsoft.Extensions.*` major ships
  app-local copies of shared-framework assemblies that override the runtime's
  serviced ones; a higher `Microsoft.AspNetCore.*` major targets the next
  framework. `Microsoft.Data.Sqlite` is not bound: it depends only on
  SQLitePCLRaw.
- `src/GhPrApi/OpenApi/TextResponseBodies.cs` exists only because
  `Microsoft.AspNetCore.OpenApi` 10.x documents one `Produces` declaration per
  status code. The 11.x package documents them all, so replace the transformer
  with `Produces` declarations on the route in `Program.cs`.

Move all of these together, in one change, when the project moves to `net11.0`.

## Commits and pull requests

Write commit messages in [Conventional
Commits](https://www.conventionalcommits.org/) form: `feat:`, `fix:`, `docs:`,
`ci:`, `chore:`, `test:`, `refactor:`. Pull requests are squash-merged and the
PR title becomes the commit subject, so the `PR title` workflow checks the title
against the same convention.

Type a change by what it does to the shipped service. A dependency bump that
changes the runtime or the image is `fix`, not `chore`.

## Audit findings

`docs/audit/findings/` holds the findings store of the nitpicker audit tooling:
one file per finding under `<auditor>/open/`, and the generated `INDEX.md`. When
a change fixes a finding, resolve it through the tooling, not by editing or
deleting the file by hand.
