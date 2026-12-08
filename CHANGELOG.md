# Changelog

What changed in each release, for people who use the package in their AppHost. Newest first. A
release's notes on GitHub are its section here: `tools/release.sh notes <version>` prints it, and
the release workflow turns "Unreleased" into the version's section when it has none yet. A preview
release (a `-suffix` version such as `0.2.0-preview.1`) leaves this file alone.

Each section lists the changes that matter to a user, under `### Added`, `### Changed`,
`### Fixed` and `### Security`, only those needed, then **Upgrade** when upgrading takes more than
bumping the package version. Add to "Unreleased" as you go, in the same commit as the change; a
release renames it.

## Unreleased

## 17.0.3 - 2026-12-07

### Changed
- With `Layout = AppPerResource` and a project deploy token, the line saying the step couldn't check for an earlier
  Compose app (in project `default`, outside the token's scope) is information, no longer a warning: every CI run
  printed it. Any other refusal to read that app is still a warning.
- The package description on NuGet mentions the one-app-per-resource layout, and the README links to Caravana's docs.
- README: secret templates need Caravana 0.23.0 (named instead of "the release with API 0.59.0"); an older
  Caravana refuses the unknown field rather than dropping it, as the README said; how to send a change to a
  resource with `WithCaravanaSkipRedeploy`; and, when switching from one Compose app, that a project deploy token
  can't see an old app in another project such as `default`.

## 17.0.2 - 2026-12-07

### Added
- `Layout = CaravanaLayout.AppPerResource` in `PublishToCaravana` deploys each Aspire resource as a Caravana app of
  its own, in one project (by default named after the AppHost), instead of one Compose app. Each app has one service
  named after the resource and its own deployments, status, rollback and promotion; the apps reach each other by the
  names Aspire wrote. They are deployed in `depends_on` waves, independent apps at the same time, and a failure stops
  the apps that come after it. An app the AppHost no longer has is warned about and never deleted. It needs Caravana
  0.25.2 or later and a token that covers the whole project: a project deploy token, which Caravana 0.27.0 added (a
  token for one app can't make the other apps). A token for one environment that brings a new secret reference into
  it is refused by Caravana, and the step says to deploy that reference once with a token for the whole project. The
  Compose layout stays the default and doesn't change. See "One app per resource" in
  the README.
- `WithCaravanaSkipRedeploy(caravana)`: with `AppPerResource`, creates the resource's app if it doesn't exist and sends
  nothing for it if it does, so a moved upstream tag can't replace Postgres or Redis. The Compose layout refuses it.
  `WithCaravanaExclude` now sends nothing for the resource with `AppPerResource` and leaves its app as it is.
- The step refuses `AppPerResource`, before sending anything, while an app with more than one service exists at the ID the
  Compose layout uses, because its volumes and domains would be left behind. The README's "Switching from one Compose
  app" says how to migrate.

## 17.0.1 - 2026-12-03

### Added
- The package has an icon: Caravana's mark on a dark tile, so nuget.org and IDE package managers show it in
  both light and dark themes. The logo is © Cosmic Chimps S.L. and isn't covered by the MIT licence.

## 17.0.0 - 2026-11-28

### Changed
- Builds on Aspire 17.0.0 (`Aspire.Hosting.Docker` 17.0.0). The example AppHost moved off the deprecated
  `Aspire.AppHost.Sdk` to `Microsoft.NET.Sdk` with `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`, and adds
  its web project with `AddDotnetProject`; a project added that way publishes and deploys like one added with
  `AddProject`. Running `aspire deploy` needs the Aspire 17 CLI, and `aspire deploy --project` is now `--apphost`.

### Fixed
- The Aspire dashboard is dropped again (with the `OTEL_*` entries that point at it) on Aspire 17, whose Compose
  output uses the image `mcr.microsoft.com/aspire/nightly/dashboard` instead of `aspire-dashboard`. Mirrored
  copies and digest-pinned references are recognised too.

**Upgrade** from the 13.6 line: move your AppHost to Aspire 17 first (see the Aspire 17 breaking changes), install the
Aspire 17 CLI, and use `--apphost` where you passed `--project`.

## 13.6.6 - 2026-11-24

### Added
- `AsCaravanaProviderSecret(provider, path)` on a parameter: the secret stays in a Caravana secret provider
  (Bella Baxter) and the publisher sends a reference, never a value. An environment value that is the parameter
  becomes `{name, from: {provider, path}}`; one that holds it among other text, such as a connection string,
  becomes `{name, template: "...Password=${db_password}...", refs: {...}}`. The parameter has a random
  per-run stand-in value while Aspire publishes, whatever your configuration says, so Aspire never prompts for
  it and a real value you set is never sent; the stand-in is replaced before anything is sent. A value that
  mixes it with a typed secret, or a use in a command, label or other field, fails the deploy naming where.
  "Refresh secrets" in Caravana's console rotates the values without a deploy.
  It needs Caravana 0.21.0 (secret providers) and, for a parameter inside a longer value, the release with
  secret templates (API 0.59.0): the publisher reads Caravana's version from `/v1/health` and refuses before
  sending anything when it is older, since Caravana's API ignores fields it doesn't know.

## 13.6.5 - 2026-11-16

### Added
- `WithCaravanaScheduledRestore(caravana, from, schedule)`: Caravana restores the service's backup pinned
  under the label `from` on `schedule`, for instance to reset a demo to a configured state every night. It
  needs `WithCaravanaBackup` on the same service (publishing says so otherwise) and a Caravana with
  scheduled restores (API 0.39.0): an older one refuses the deploy, naming the unknown field.
- `WithCaravanaIdentity(caravana, name, audience, ttl?)`: Caravana gives each copy of the service a Nomad
  workload identity, a signed token for the audience in `/secrets/nomad_<name>.jwt` that Nomad renews, so the
  service can prove who it is to another system without a stored secret. Up to 4 identities per service,
  each with its own name (publishing says so when a name repeats or a fifth is added). It needs a Caravana
  with workload identities (API 0.41.0, Caravana spec 038): an older one refuses the deploy, naming the
  unknown field. The publisher never reads or stores the token.
- `WithCaravanaBellaIdentity(caravana, environmentId, ttl?)`: the same with the name `bella` and the audience
  `bella-spiffe/<environmentId>`, which Bella Baxter recommends for its environment.

## 13.6.4 - 2026-11-06

### Changed
- Builds on Aspire.Hosting.Docker 13.6.4 (was 13.6.1).
- The package's version now follows Aspire's: 13.6.x builds on Aspire 13.6, and the last number
  counts this package's own releases on that line (the previous release was 0.2.0).

## 0.2.0 - 2026-10-22

### Added
- When the deployment the step waits for ends `superseded`, the step reads the app's deployments and
  says which one replaced it: its ID, job version, where it came from (the console, the API, a
  webhook, or CI with the commit) and its status. That deployment has usually only just started, so
  the step waits for it, within `DeploymentTimeout`, and follows it if something newer replaces it
  in turn. It passes with a warning when the newest is healthy, and fails when it isn't, can't be
  read or is still in progress when the wait ends. The new `FailOnSuperseded` setting (default
  `false`) fails the step at once, without waiting, whatever the newer deployment is.

### Fixed
- The README says what to do when the app name equals one of the AppHost's resources (give the
  Caravana resource another name and set `AppName`), and its GitHub Actions example installs the
  Aspire CLI as a pinned local tool (`.config/dotnet-tools.json`, `dotnet tool restore`,
  `dotnet aspire deploy`) instead of piping a remote script into a shell.

## 0.1.0 - 2026-10-19

### Added
- `aspire deploy` can publish an AppHost to Caravana. Add `builder.PublishToCaravana(name, ...)`
  to the AppHost and the deploy builds and pushes the images as Aspire always does, sends the
  AppHost as one Caravana app (each resource a service), and updates that same app on every
  later run.
- The deploy waits until the app is healthy, prints Caravana's warnings, and fails the step with
  Caravana's reason when it can't deploy. `WaitForDeployment` and `DeploymentTimeout` (10 minutes
  by default) control the wait.
- Deployment settings are Aspire parameters. `Url` and `Token` take a literal or a parameter
  through `.AsCaravanaValue()`, and `Project`, `Environment`, `AppName`, `DisplayName` and
  `DeployDashboard` choose where the app goes and what it is called.
- Secret parameters travel as Caravana secrets: they are moved out of the Compose file, never
  appear in a log line or the console, and the deploy refuses a secret it would otherwise send in
  the clear, naming the field.
- Per-resource calls say what Compose can't: `WithCaravanaDomain`, `WithCaravanaHealthCheck`,
  `WithCaravanaBackup` (Postgres or volume), `WithCaravanaMemory` and `WithCaravanaExclude`.
- Volumes get valid, stable Caravana names, so the same AppHost keeps its data across redeploys.
- Inside GitHub Actions the deploy tells Caravana which commit, ref, actor and run it came from, so
  Caravana's history shows the deploy as coming from CI.
- A deploy token (scoped to one app of one project) works as well as a full token. When the project
  or environment doesn't exist and the token can't create it, the step says so.
