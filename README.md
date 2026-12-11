# CosmicChimps.Aspire.Hosting.Caravana

[![NuGet version](https://img.shields.io/nuget/v/CosmicChimps.Aspire.Hosting.Caravana.svg?style=flat-square)](https://www.nuget.org/packages/CosmicChimps.Aspire.Hosting.Caravana/)

Publish an [Aspire](https://aspire.dev) AppHost to [Caravana](https://github.com/Cosmic-Chimps/caravana)
([docs](https://cosmic-chimps.github.io/caravana/)), a self-hosted PaaS on Nomad. Add one line to your AppHost and `aspire deploy` builds and pushes your
images (as Aspire always does), turns the AppHost into **one Caravana app** (each resource a service),
deploys it, waits until it is healthy and prints Caravana's warnings, or fails with Caravana's reason.
Run it again and the same app is updated. Or give each resource its own app, so a deploy can leave Postgres
alone and update only the web app: see [One app per resource](#one-app-per-resource).

- One AppHost, one app (or, if you ask for it, one app per resource). Services reach each other by name, as they do in Aspire's Compose output.
- Secret parameters travel as Caravana secrets: never in the Compose file, a log line or the console.
- Volumes get valid, stable names, so data survives redeploys.
- What Compose can't say (domain, health check, backup, memory) is a per-resource call.
- No hand-written definition next to your AppHost.

## Requirements

- .NET 10, Aspire 17.0 (this package builds on `Aspire.Hosting.Docker` 17.0.0). On Aspire 13.6, use the 13.6.x line of this package.
- The Aspire 17 CLI (`aspire`) to run `aspire deploy`. Aspire 17 no longer runs `aspire deploy` from an older CLI; install it from [get.aspire.dev](https://get.aspire.dev) or as a .NET tool (see [GitHub Actions](#github-actions)). Building the AppHost doesn't need it.
- Caravana 0.9.0 or later (its API 0.21 accepts what Aspire writes: a network and volumes with
  `driver`, and `entrypoint`).
- A container registry both `aspire deploy` can push to and Caravana can pull from.
- For `Layout = CaravanaLayout.AppPerResource`: Caravana 0.25.2 or later, and a token that covers the whole
  project: a project deploy token (Caravana 0.27.0 or later). See [One app per resource](#one-app-per-resource).
- For `AsCaravanaProviderSecret`: Caravana 0.21.0 or later with a secret provider set up, and Caravana 0.23.0
  or later (secret templates) when a parameter is used inside a longer value. See
  [Secrets from a Caravana secret provider](#secrets-from-a-caravana-secret-provider).

## Install

```bash
dotnet add package CosmicChimps.Aspire.Hosting.Caravana
```

The package's version follows Aspire's: 17.0.x builds on Aspire 17.0 (13.6.x on Aspire 13.6), and the last number counts
this package's own releases on that line, so it doesn't match Aspire's patch number. Pick the
line that matches your AppHost's Aspire version; [CHANGELOG.md](CHANGELOG.md) says which Aspire
version each release builds on. Releases before 13.6.4 were numbered 0.x.

## Quick start

```csharp
using CosmicChimps.Aspire.Hosting.Caravana;

var builder = DistributedApplication.CreateBuilder(args);

// Deployment settings are Aspire parameters: prompted for when missing, secret when marked.
var caravanaUrl = builder.AddParameter("caravana-url");                  // https://caravana.example.com
var caravanaToken = builder.AddParameter("caravana-token", secret: true); // cvat_...
var shopDomain = builder.AddParameter("shop-domain");                    // shop.example.com

// Where `aspire deploy` pushes the images. The push uses your ambient `docker login`.
var registryEndpoint = builder.AddParameter("registry-endpoint");        // ghcr.io
var registryRepository = builder.AddParameter("registry-repository");    // acme
builder.AddContainerRegistry("registry", registryEndpoint, registryRepository);

var caravana = builder.PublishToCaravana("shop", s =>
{
    s.Url = caravanaUrl.AsCaravanaValue();
    s.Token = caravanaToken.AsCaravanaValue();
    s.Project = "shop";            // default: "default"
    s.Environment = "production";  // default: "production"
});

var db = builder.AddPostgres("db")
    .WithDataVolume()
    .WithCaravanaBackup(caravana, CaravanaBackupEngine.Postgres, schedule: "0 3 * * *", keep: 7);

builder.AddDotnetProject("web", "../Shop.Web/Shop.Web.csproj")  // Aspire 17: a project by path (Aspire.Hosting.Dotnet)
    .WithExternalHttpEndpoints()
    .WithReference(db)
    .WaitFor(db)
    .WithCaravanaDomain(caravana, shopDomain)          // or a literal: "shop.example.com"
    .WithCaravanaHealthCheck(caravana, "/health");      // see "Health checks and ServiceDefaults" below

builder.Build().Run();
```

Then:

```bash
docker login ghcr.io
dotnet user-secrets set Parameters:caravana-url https://caravana.example.com   # or answer the prompts
aspire deploy
```

In Aspire 17 the AppHost is a plain `Microsoft.NET.Sdk` project with `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet` package references (the `Aspire.AppHost.Sdk` is deprecated), and a project is added by path with `AddDotnetProject`; a relative path is taken from the AppHost's directory. If the AppHost isn't the only one under the current directory, tell the CLI which with `aspire deploy --apphost path/to/AppHost.csproj`.

`example/` is a complete AppHost (a web project, Redis with a password parameter and a container with a
data volume) that builds in CI.

### Settings

`PublishToCaravana(name, configure)` returns an `IResourceBuilder<CaravanaResource>`. In `configure`:

| Setting | Default | |
| --- | --- | --- |
| `Url` | required | Caravana's address. Literal or parameter (`.AsCaravanaValue()`). |
| `Token` | required | An API token, `cvat_...`. Literal or parameter. |
| `Layout` | `Compose` | `Compose` is one app for the AppHost. `AppPerResource` is one app per resource: see [One app per resource](#one-app-per-resource). |
| `Project` | `default`; the `name` argument with `AppPerResource` | Created if it doesn't exist (full token). |
| `Environment` | `production` | Created if it doesn't exist (full token). |
| `AppName` | the `name` argument | The app's name in its environment. An error with `AppPerResource`: each app is named after its resource. |
| `DisplayName` | the app ID | What Caravana's console shows. Ignored, with a warning, with `AppPerResource`. |
| `DeployDashboard` | `false` | Deploy the Aspire dashboard too. It has no sign-in unless you configure one, so it is off. |
| `WaitForDeployment` | `true` | Wait until healthy and fail the step otherwise. |
| `DeploymentTimeout` | 10 minutes | How long to wait. |
| `FailOnSuperseded` | `false` | When a newer deployment replaced this one (a deploy from the console, say), the step names it, waits for it, and passes with a warning if it ends healthy. `true` fails the step at once instead. A newer deployment that isn't healthy, can't be read, or is still in progress when `DeploymentTimeout` ends, always fails the step. |

If the app name equals one of your AppHost's resources, give the Caravana resource another name and set
`AppName`: Aspire resource names are case-insensitive, so `PublishToCaravana("frunchy", ...)` collides
with a resource called `frunchy`. For example:
`PublishToCaravana("caravana", s => { s.AppName = "frunchy"; ... })`.

The app's ID in Caravana is its name in `default`/`production`, otherwise
`<project>--<environment>--<name>`. Names are lower-case letters, numbers and single dashes.

### Per-resource calls

All take the `caravana` builder and go on any resource (`T : IResource`).

| Call | Does |
| --- | --- |
| `WithCaravanaDomain(caravana, host, port?)` | Routes a public host over HTTPS. `host` is a string or a parameter. Leave `port` out when the service has one port. |
| `WithCaravanaHealthCheck(caravana, path?, port?)` | The check Nomad runs: HTTP on `path`, or TCP without it. With Aspire's ServiceDefaults, see [Health checks and ServiceDefaults](#health-checks-and-servicedefaults). |
| `WithCaravanaBackup(caravana, engine, schedule?, keep?)` | `Postgres` (a dump) or `Volume` (the volumes archived while the service is stopped for a few seconds). Needs a backup destination in Caravana. |
| `WithCaravanaScheduledRestore(caravana, from, schedule)` | Restores, on `schedule` (five-field cron, UTC), the service's backup pinned in Caravana under the label `from` (such as `golden`): for instance a demo reset every night. Needs `WithCaravanaBackup` on the same service and a Caravana with scheduled restores (API 0.39.0; an older one refuses the deploy). Until a backup is pinned under the label, the deploy warns and each restore is refused and shown on Caravana's needs-you list. |
| `WithCaravanaIdentity(caravana, name, audience, ttl?)` | Asks Caravana for a Nomad workload identity: each copy finds a signed token for `audience` (1 to 4 values) in `/secrets/nomad_<name>.jwt`, renewed by Nomad, to prove who it is to another system without a stored secret. `ttl` is whole seconds, 1 minute to 24 hours (Caravana's default is 1 hour). Up to 4 identities per service, each with its own name. Needs Caravana API 0.41.0 (an older one refuses the deploy). The publisher never reads or stores the token. |
| `WithCaravanaBellaIdentity(caravana, environmentId, ttl?)` | `WithCaravanaIdentity` with the name `bella` and the audience `bella-spiffe/<environmentId>`, the one Bella Baxter recommends for the environment. |
| `WithCaravanaMemory(caravana, reservedMB, maxMB?)` | Written as `mem_reservation` / `mem_limit`. |
| `WithCaravanaExclude(caravana)` | Sends nothing for the resource. With `Compose`, the resource is left out of the app (and its `depends_on` entries). With `AppPerResource`, its app is left as it is. |
| `WithCaravanaSkipRedeploy(caravana)` | `AppPerResource` only: creates the resource's app if it doesn't exist, and sends nothing for it if it does. Refused with `Compose`. See [Skip or exclude](#skip-or-exclude). |

A service with more than one port (the dashboard has three) needs to say which one is its front: the
publisher uses its first published port (else the first exposed one) for the health check and for a
domain without `port`.

### Health checks and ServiceDefaults

The `MapDefaultEndpoints()` of Aspire's ServiceDefaults project maps `/health` and `/alive` only when the app runs in
Development, and an app deployed to Caravana runs in Production: neither Aspire's Compose output nor the publisher sets
`ASPNETCORE_ENVIRONMENT`. An HTTP check on either path then always fails, and Nomad reverts the deploy. Either take the
two `MapHealthChecks` calls in the ServiceDefaults project's `Extensions.cs` out of their
`if (app.Environment.IsDevelopment())`, or leave the path out for a TCP check. The paths are then public on the app's
domains too; by default they answer only `Healthy` or `Unhealthy`.

## One app per resource

By default the AppHost is one Compose app, and a deploy resolves every image tag again, so `postgres:17.6` is
replaced whenever Docker republishes that tag. With `Layout = CaravanaLayout.AppPerResource` each resource is an
app of its own in one project: `web`, `postgres` and `cache` are three apps, each with one service named after
the resource and its own deployments, status, rollback and promotion in Caravana. A deploy can then leave the
database alone and update only the web app.

```csharp
var caravana = builder.PublishToCaravana("shop", s =>
{
    s.Url = caravanaUrl.AsCaravanaValue();
    s.Token = caravanaToken.AsCaravanaValue();   // a project deploy token (Caravana 0.27.0 or later)
    s.Layout = CaravanaLayout.AppPerResource;
    // s.Project defaults to "shop", the name given to PublishToCaravana
});

builder.AddPostgres("db").WithDataVolume().WithCaravanaSkipRedeploy(caravana);
```

- **What is sent.** The same transform as the Compose layout (variables, secrets, provider secrets, volume names,
  and every per-resource call). Its Compose file is then cut into one file with one service for each resource,
  and each is deployed to its own app with the same call as before. Every per-resource setting lands on that
  resource's app exactly as it lands on its service in the Compose layout.
- **Project.** `Project` defaults to the name given to `PublishToCaravana` (the Compose layout's default is
  `default`). An explicit `Project` wins. The project and environment are created when missing and the token's
  person may; otherwise the step fails saying to create them first. A project name has to be a Caravana name:
  lower-case letters, numbers and single dashes.
- **Names.** Apps in the same project and environment reach each other by name. An app with one service answers
  to its bare app name, so `Host=postgres` and `http://web:8080`, as Aspire wrote them, keep working with no
  rewriting. That needs **Caravana 0.25.2 or later**: the step reads Caravana's version first and refuses an older
  one before sending anything. If two apps answer to the same name, Caravana lists it on the app and the step warns,
  naming both.
- **Order.** Apps are deployed in waves by `depends_on` (`WaitFor`): every app of a wave waits for the
  deployments of the earlier waves to be healthy, and apps that don't depend on each other are deployed at the
  same time. If one fails, the apps that come after it are not deployed and the apps already deployed stay as
  they are. The step fails with Caravana's reason, naming the app, and lists which apps were deployed, skipped,
  excluded and not reached. A resource that others `WaitForCompletion` on (a migration job, say) becomes an app
  like any other, as it is in the Compose layout, and what waits for it waits for its deployment to be healthy.
  With `WaitForDeployment = false` every app is sent in dependency order without waiting, so the ordering above
  doesn't hold.
- **Limits.** Caravana needs the app ID, a dash and the service name to fit in 63 characters. The ID is
  `<project>--<environment>--<resource>`, so a long project or resource name can break it: the step refuses before
  sending anything, naming the resource. A resource name has to be a Caravana name too.
- **Apps the AppHost no longer has.** An app in the project and environment that no resource of the AppHost
  matches (you removed or renamed the resource) is never deleted: the step warns, naming it.
- **Not allowed here.** `AppName` is an error (each app is named after its resource), and `DisplayName` is ignored
  with a warning.

### Skip or exclude

| | `Compose` (one app) | `AppPerResource` |
| --- | --- | --- |
| `WithCaravanaSkipRedeploy` | Refused before anything is sent: one app can't skip one of its services. | Creates the resource's app if it doesn't exist, and sends nothing for it if it does. The apps that wait for it don't wait for a deploy of it. |
| `WithCaravanaExclude` | Leaves the service out of the one app, with its `depends_on` entries. | Sends nothing for the resource: its app, if there is one, stays as it is. The step warns only when no app of that name exists, since what uses it won't reach it. The apps that wait for it don't wait for it. |

Use `WithCaravanaSkipRedeploy` for Postgres and Redis, so a moved upstream tag can't replace them while you deploy
the web app. Use `WithCaravanaExclude` when something outside the AppHost decides, for example CI passes
`Deploy:Postgres=false` and the AppHost reads it:

```csharp
var db = builder.AddPostgres("db").WithDataVolume();
if (!builder.Configuration.GetValue("Deploy:Postgres", true))
    db.WithCaravanaExclude(caravana);
```

`WithCaravanaSkipRedeploy` only asks whether the app exists, so it also holds back changes you mean to send
(a new image tag, a variable, a volume). To send one, deploy once without the call, or make the call depend
on configuration the same way (`Deploy:RedeployPostgres=true`) and set it for that one deploy.

### The token

Use a **project deploy token** (Caravana 0.27.0 or later). In Caravana, make a "Deploy only" token for the
project and leave the app empty (`scope: {project}`, or `{project, environment}` for one environment). It
can read, create and deploy every app of that project, including apps added later, and nothing else: it
can't delete or stop apps, open a terminal, run commands, or change the project's settings. Tokens made
before 0.27.0 cover one app only, and so does a token made with an app name; neither fits this layout.

- **Create the project and environment once yourself.** A deploy token can't create them, so the first deploy
  fails asking you to create project `<name>` and its environment.
- **A token for one environment** may only use the secret references (`AsCaravanaProviderSecret`, and those
  inside templates) that the apps of that environment already have. The first deploy that brings a new
  reference into an environment needs a token for the whole project, or your own token. After that, the
  environment's token deploys it. The step says so when Caravana refuses (`403 not_allowed`).
- **Before Caravana 0.27.0**, make a person for CI in Caravana with the role `maintain` on the project only,
  and use a full API token of that person's. It can do more than deploy: delete and stop the project's apps,
  for example.

### Switching from one Compose app

Data and domains belong to the app. A volume is `<app-id>_<volume>` and can't be moved to another app, and a
domain belongs to one app (`409 domain_taken`). So an AppHost that is already deployed as one Compose app can't
just change layout: its Postgres data would stay in the old app's volume, where the new `postgres` app can't
see it.

While an app with more than one service exists at the ID the Compose layout uses (project from the `Project`
setting, else `default`; app name the name given to `PublishToCaravana`, or `AppName`), the step refuses
`AppPerResource` before sending anything, naming that app and pointing here.

That check needs to read the old app, and a project deploy token can only read its own project. When the old
app is in another project (`default`, the Compose layout's default), the token can't see it: the step logs that
it couldn't check and goes on, and the new apps start empty beside the old one. Look for the old app yourself
before the first `AppPerResource` deploy, or run that deploy with a token that can read both projects.

To switch:

1. **Back up, outside Caravana.** Dump each database yourself (`pg_dump` for Postgres) and copy out what the
   volumes hold, to somewhere of your own. A backup that `WithCaravanaBackup` made is no help here: Caravana
   restores a backup only into the app it came from, and deleting that app deletes its volumes.
2. **Delete the old app** in Caravana. This is when the old domains are freed and the downtime starts.
3. **Deploy with `Layout = CaravanaLayout.AppPerResource`.** The new apps are created, and the domains
   from `WithCaravanaDomain` are claimed by the new web app.
4. **Restore the data** into the new apps: load the dump into the new `postgres` app and put the files back into
   the new volumes. Then check the apps and remove what you no longer need.

To go back from `AppPerResource` to `Compose`, delete the per-resource apps first: their domains and volumes
belong to them, and the Compose deploy would make one app of its own beside them.

## How secrets travel

Every parameter marked `secret: true` is a secret. When `aspire deploy` runs, the publisher resolves each
one and moves every environment entry whose value contains it (`REDIS_PASSWORD`,
`ConnectionStrings__cache: "cache:6379,password=..."`, `CACHE_URI`) out of the Compose file and into the
request's per-service `secrets`. Caravana stores those only in Nomad Variables, and the container receives
them as environment variables. The Compose file Caravana keeps has no secret value in it.

- A secret inside a `command`, a label or any other field would travel in the clear, so the publisher
  refuses it, naming the field (not the value).
- The token only goes in the `Authorization` header. Error bodies are redacted before they are logged or
  thrown.
- `ToString()` of a value prints `<parameter:name>`, never the content.

## Secrets from a Caravana secret provider

A secret doesn't have to pass through the machine that runs `aspire deploy`. If Caravana has a secret
provider (Bella Baxter, under Settings > Secret providers), mark
the parameter with `AsCaravanaProviderSecret(provider, path)` and the publisher sends a **reference**, never a
value: Caravana reads the secret from the provider when it deploys.

```csharp
// "bella-prod" is the provider's name in Caravana; the path is the secret's name in Bella, given as it is
// there (Bella refuses '-', which Aspire parameter names use, so it is never taken from the parameter).
var dbPassword = builder.AddParameter("db-password", secret: true)
    .AsCaravanaProviderSecret("bella-prod", "DB_PASSWORD");

var db = builder.AddPostgres("postgres", password: dbPassword);

builder.AddContainer("keycloak", "quay.io/keycloak/keycloak", "26.4")
    .WithEnvironment("KC_DB_PASSWORD", dbPassword);          // the whole value

builder.AddDotnetProject("api", "../Banana.Api/Banana.Api.csproj")
    .WithReference(db);                                      // ConnectionStrings__postgres holds it inside a connection string
```

The Compose file Aspire writes uses the parameter in both ways. The request's overlay becomes:

```json
"keycloak": { "secrets": [
  { "name": "KC_DB_PASSWORD", "from": { "provider": "bella-prod", "path": "DB_PASSWORD" } } ] },
"api": { "secrets": [
  { "name": "ConnectionStrings__postgres",
    "template": "Host=postgres;Port=5432;Username=postgres;Password=${db_password};Database=banana",
    "refs": { "db_password": { "provider": "bella-prod", "path": "DB_PASSWORD" } } } ] }
```

- A value that is exactly the parameter is a `from` reference. A value that holds it among other text is a
  `template`, in which each use is `${name}` and every other dollar sign of the text is written `$$`.
- The parameter has no value in the publisher. While Aspire publishes it holds a random stand-in for the run,
  whatever your configuration, user secrets or environment say, so **Aspire never asks for it** and a value
  you set for it is never read or sent. While the AppHost runs locally (F5) the parameter is the one you set,
  as usual. The stand-in is replaced before anything is sent, and the deploy stops if one is left anywhere.
- A value that mixes the parameter with a typed secret (another `secret: true` parameter without
  `AsCaravanaProviderSecret`) fails, naming the service and the variable: make both references, or give the
  typed one its own variable. Using the parameter in a `command`, a label or any field that isn't an
  environment value fails too, naming where.
- **Needs Caravana 0.21.0 or later** for a whole-value reference, and Caravana 0.23.0 or later (secret
  templates) when the parameter is part of a longer value. An older Caravana would refuse the field it doesn't
  know, without saying which release you need: the publisher reads the version from `GET /v1/health` first and
  refuses the deploy, before anything is sent, naming the release to upgrade to. A `dev`
  build of Caravana can't be compared and is allowed, with a warning.
- When a value changes in Bella, **Refresh secrets** on the app's Variables page in Caravana's console (or
  `POST /v1/apps/{id}/secrets/refresh`) reads every reference again and rolls the running version out with
  the new values, without a deploy from here. The reference itself (provider and path) is what `aspire deploy`
  keeps up to date.

## Volumes

Aspire names a volume `<apphost>-<hash>-<name>` (`cosmicchimps.aspire.apphost-a6dba33c27-seq-data`).
Caravana's volume names are lower case, without dots. The publisher keeps the part after the hash
(`seq-data`), lowercases it, replaces other characters with `-`, trims to 63 characters and keeps names
unique, so the same AppHost gives the same volume on every run. On the host it is the Nomad volume
`<app-id>_<name>`. Renaming a volume in the AppHost makes a new, empty volume.

## Tokens

- A **full token** can create the project and environment when they don't exist.
- A **deploy token** (made with a scope in Caravana) can only deploy the apps in its scope: one app name of
  one project, or, from Caravana 0.27.0, every app of the project or of one of its environments. It can't
  read or create projects, so create the project and environment first. The publisher notices (403),
  carries on, and if Caravana then says the project or environment doesn't exist, tells you to create
  them or use a full token.
- With `Layout = AppPerResource`, use a deploy token for the whole project (Caravana 0.27.0 or later). A
  token for one app can't make the other apps. See [The token](#the-token).

## GitHub Actions

Pin the Aspire CLI as a local .NET tool, so CI runs the version you chose and no remote script. Once, in
the repository:

```bash
dotnet new tool-manifest
dotnet tool install Aspire.Cli --version 17.0.0   # the Aspire version this package builds on
```

Commit `.config/dotnet-tools.json`. Then the workflow restores the tool and runs it:

```yaml
name: deploy
on:
  push:
    branches: [main]

jobs:
  deploy:
    runs-on: ubuntu-latest
    permissions:
      contents: read
      packages: write
    steps:
      - uses: actions/checkout@v7
      - uses: actions/setup-dotnet@v6
        with:
          dotnet-version: '10.x'
      - name: Restore the Aspire CLI
        run: dotnet tool restore
      - uses: docker/login-action@v3
        with:
          registry: ghcr.io
          username: ${{ github.actor }}
          password: ${{ secrets.GITHUB_TOKEN }}
      - name: Deploy
        env:
          Parameters__caravana-url: ${{ secrets.CARAVANA_URL }}
          Parameters__caravana-token: ${{ secrets.CARAVANA_TOKEN }}
          Parameters__shop-domain: shop.example.com
          Parameters__registry-endpoint: ghcr.io
          Parameters__registry-repository: ${{ github.repository_owner }}
          Parameters__db-password: ${{ secrets.DB_PASSWORD }}
        run: dotnet aspire deploy
```

Inside GitHub Actions the publisher sends the commit, ref, actor, run address and repository as
`Caravana-Origin-*` headers, so Caravana's history shows "from CI" with a link to the run.

If a newer deployment replaces the one the step waits for (the owner deployed from the console during the
rollout), the step says which one it is, for example `superseded by deployment d2 (v7, from the console),
now healthy`. That deployment has usually only just started, so the step waits for it (within
`DeploymentTimeout`). It passes with a warning when it ends healthy, and fails when it doesn't, unless
`FailOnSuperseded` is `true`, which fails at once.

If the images are private, Caravana pulls them with credentials added under Settings > Registries. The
step says so when Caravana answers `image_not_found` or `registry_auth_failed`.

## Limitations

- One AppHost is one Caravana app, unless you choose [one app per resource](#one-app-per-resource). Then every
  resource is its own app: resources can't be grouped into an app, and the layout is not chosen per resource.
  Caravana's rules for an app apply (one volume belongs to one service, service names are DNS labels, and so on);
  anything it can't honor fails the deploy naming the field.
- The publisher never deletes an app, and doesn't move data or domains between layouts.
- Images are built and pushed by Aspire, not by Caravana.
- Service references work as Aspire writes them (`http://<service>:<port>`), which resolve by name inside
  one Caravana app, or between the apps of one project and environment with one app per resource (Caravana 0.25.2).
  Aspire's service discovery isn't rendered from Nomad.
- The Aspire dashboard isn't deployed unless asked, and the `OTEL_*` entries that point at it are removed
  from the other services when it isn't.
- Secrets are environment variables. Values that come from parameters not marked secret are plain
  environment values in the Compose file.
- Compose features Caravana warns about (networks, `depends_on` conditions) arrive as warnings in the
  step's output.
- The AppHost is the source of truth: each deploy sends the whole definition, so what someone changed in
  Caravana's console for things the AppHost describes is replaced on the next deploy.

## License

MIT.

The Caravana logo (the package icon) is © Cosmic Chimps S.L. and is not covered by the MIT licence.
