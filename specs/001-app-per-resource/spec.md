# Feature Specification: one Caravana app per Aspire resource

**Feature Branch**: `feat/app-per-resource`

**Created**: 2026-12-04

**Status**: Draft

**Input**: the maintainer, 2026-12-04: "deploying directly the docker compose file is fine and we should keep
it, and we should add an option so the deploys are individual: a project with many apps, like the postgres
app and the web app, like we do with aspire_dokploy. Then when I deploy an Aspire app we can decide if we
redeploy postgres or not, and just update the web app." Decisions the same day: both skip options; the
project defaults to the AppHost's name; refuse to switch while the old Compose app exists.

Builds on Caravana's feature 026 (`../caravana/specs/026-publish-to-caravana`), which made the publisher
deploy an AppHost as one Compose app. That stays the default.

## Background (what Caravana already does)

- A deploy replaces only the services whose image, settings or secret values changed (`deployApp`,
  `replacedServices`). So in today's one-app layout, a web change already leaves Postgres running. What it
  can't do: every deploy resolves image tags again, so `postgres:17.6` is replaced when Docker republishes
  that tag, and there is no way to say "leave Postgres alone this time".
- Apps in the same project and environment reach each other by name (Caravana 0.23.4; port-less services
  0.25.2). An app with one service answers to its bare app name, so Aspire's `Host=postgres` and
  `http://web:8080` keep resolving when each resource is its own app with the resource's name.
- A volume belongs to its app (`<appId>_<volume>`). There is no API to move one between apps.
- A domain belongs to one app (`409 domain_taken`).
- Every API token acts as its person and is checked against that person's role per project and
  environment (Caravana 054). A token made by a CI person who has `maintain` on one project can list,
  create and deploy that project's apps and nothing outside it. A deploy token (scope `{project, app}`)
  covers one app only, so it doesn't fit this layout. A project-wide deploy-token scope has been proposed to
  Caravana but isn't scheduled.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Each resource is its own app (Priority: P1)

The owner sets `Layout = CaravanaLayout.AppPerResource` in `PublishToCaravana("shop", ...)`. `aspire deploy`
creates, or updates, one Caravana app per Aspire resource in project `shop`: `web`, `postgres`, `cache`. Each
app has one service with the resource's name. The apps reach each other by the names Aspire wrote, and each
has its own deployments, status, rollback and promotion in Caravana.

**Why this priority**: it is the feature. Per-app history and status, and the basis for the skip options.

**Independent Test**: the example AppHost deployed with the new layout to the lab's Caravana. Project
`caravanaexample` (or whatever the AppHost is named) holds one app per resource. The web app answers on its
domain and reaches Redis by name. A second run with only a web change gives a new deployment of `web` with
`replacedServices: [web]`, and leaves `cache` with no new job version.

**Acceptance Scenarios**:

1. **Given** an AppHost with the new layout, **When** `aspire deploy` runs, **Then** each resource that
   Aspire's Compose output has as a service (the dashboard only when asked for) becomes an app named after
   it in project `<AppHost name>` and the configured environment. Each app has one service of the same name.
   The step ends when every deployment is healthy.
2. **Given** the web app's connection string `Host=postgres;...` as Aspire wrote it, **When** deployed,
   **Then** the web app reaches the `postgres` app with no rewriting by the publisher.
3. **Given** every per-resource setting that exists today (domain, health check, backup, scheduled restore,
   identity, memory, secrets, provider secrets), **When** deployed, **Then** each lands on that resource's
   app exactly as it lands on that resource's service in the Compose layout.
4. **Given** a resource that waits for another (`WaitFor`, so `depends_on` in the Compose output), **When**
   deployed, **Then** the dependency's app is deployed and healthy before the dependent's app is deployed.
   Resources that don't depend on each other are deployed at the same time.
5. **Given** one app's deployment fails, **When** the step waits, **Then** apps that depend on it are not
   deployed. Apps already deployed stay as they are. `aspire deploy` fails with Caravana's reason, naming
   the app, and lists which apps were deployed, skipped and not reached.
6. **Given** the AppHost no longer has a resource that has an app in the project and environment, **When**
   deployed, **Then** the step warns, naming that app, and never deletes it.

---

### User Story 2 - Leave a resource alone (Priority: P1)

The owner marks resources the deploy must not replace. `WithCaravanaSkipRedeploy(caravana)` creates the app
if it doesn't exist, and otherwise sends nothing for it. It's meant for Postgres and Redis, so a moved
upstream tag can't replace them. `WithCaravanaExclude(caravana)`, which exists today, sends nothing for the
resource at all, for example when CI passes `Deploy:Postgres=false` and the AppHost reads it.

**Acceptance Scenarios**:

1. **Given** `WithCaravanaSkipRedeploy` on `postgres` and an existing app `postgres`, **When** deployed,
   **Then** nothing is sent for `postgres` (no deployment record), and the step logs that it was skipped.
2. **Given** `WithCaravanaSkipRedeploy` on `postgres` and no app `postgres` yet, **When** deployed, **Then**
   the app is created and deployed like any other.
3. **Given** `WithCaravanaExclude` on `postgres` in this layout, **When** deployed, **Then** nothing is sent
   for `postgres`, other apps' references to it are not warned about, and the step warns only if no app
   `postgres` exists, since its dependents won't reach it.
4. **Given** a skipped or excluded resource that others depend on, **When** deployed, **Then** its
   dependents are deployed without waiting for it.
5. **Given** `WithCaravanaSkipRedeploy` in the Compose layout, **When** deployed, **Then** the step fails
   before sending anything. The message says it applies only to `AppPerResource`, because one app can't
   skip one of its services.

---

### User Story 3 - Switching layout is refused, not lossy (Priority: P1)

An AppHost already deployed as one Compose app switches to the new layout. Its Postgres data is in the old
app's volume, which the new `postgres` app can't see, and its domain belongs to the old app. The step
refuses before sending anything and says how to migrate.

**Acceptance Scenarios**:

1. **Given** an app exists at the ID the Compose layout would use (project from the `Project` setting, else
   `default`; app from `AppName`, else the AppHost name) and it holds more than one service, **When**
   deployed with the new layout, **Then** the step fails before any write. It names that app and points to
   the README's migration steps: dump the data outside Caravana (a Caravana backup restores only into the
   app it came from, and deleting an app deletes its volumes), delete the old app, deploy the new layout,
   load the dump into the new apps. This means downtime.
2. **Given** no app at that ID, or one with a single service (as with an AppHost named like one of its
   resources), **When** deployed, **Then** the deploy goes on.

### Edge Cases

- The project doesn't exist: created when the token's person may (owner or admin). Otherwise the step fails
  saying to create project `<name>` first. The same goes for the environment.
- An app ID too long for Caravana (`len(appId) + 1 + len(service) > 63`): refused before any write, naming
  the resource and the limit.
- A resource name that isn't a valid Caravana name: refused before any write, naming it. Aspire's Compose
  names are lowercase with dashes, so this is rare.
- Caravana older than 0.25.2: refused before any write, because port-less resources wouldn't resolve by name.
- Two resources whose cross-app names collide: after deploying, Caravana's `addresses[].conflicts` on the
  app is logged as a warning naming both.
- `AppName` and `DisplayName` set with the new layout: `AppName` is an error, since each app is named after
  its resource. `DisplayName` is ignored with a warning.
- A deploy token used with the new layout: Caravana refuses the second app. The step's message explains
  that this layout needs a token from a person with `maintain` on the project (README).
- `WaitForDeployment = false`: every app is sent in dependency order without waiting. The ordering promise
  then doesn't hold, which is documented.

## Requirements *(mandatory)*

- **FR-001**: `CaravanaSettings.Layout` MUST choose between `Compose` (the default, today's behaviour,
  unchanged) and `AppPerResource`.
- **FR-002**: With `AppPerResource`, the publisher MUST deploy each service of the transformed Compose output
  as its own app with one service, named after the resource, in one project and environment. It MUST reuse
  the existing transform (substitution, dashboard, volumes, secrets, provider secrets, overlay) and the
  existing `POST /v1/apps/{id}/compose` deploy with `If-Match`, one single-service Compose file and its
  overlay per app.
- **FR-003**: The project MUST default to the AppHost's name (the name given to `PublishToCaravana`) with
  this layout. An explicit `Project` setting wins.
- **FR-004**: Apps MUST be deployed in `depends_on` order, each wave waiting for health before the next.
  Independent apps MUST be deployed at the same time. A failure MUST stop the apps that depend on it.
- **FR-005**: `WithCaravanaSkipRedeploy` MUST create a missing app and send nothing for an existing one.
  `WithCaravanaExclude` MUST send nothing with this layout. Its Compose-layout meaning (leave the service
  out of the one app) is unchanged.
- **FR-006**: The publisher MUST refuse the new layout, before any write, while an app with more than one
  service exists at the Compose layout's ID.
- **FR-007**: The publisher MUST warn, and never delete, for apps in the project and environment that the
  AppHost no longer has.
- **FR-008**: The publisher MUST refuse a Caravana older than 0.25.2 with this layout.
- **FR-009**: Secrets, the token and provider references MUST stay out of logs and errors, as today
  (feature 026 FR-005).
- **FR-010**: The step's summary MUST list each app with its outcome: deployed (with the replaced services),
  unchanged, skipped, excluded, failed, or not reached.

## Success Criteria *(mandatory)*

- **SC-001**: The example AppHost deploys to the lab's Caravana with the new layout, one app per resource,
  and the web app works.
- **SC-002**: With `WithCaravanaSkipRedeploy` on Redis, ten deploys of a web change give ten deployments of
  `web` and none of `cache`.
- **SC-003**: Switching an already-deployed Compose app to the new layout writes nothing and explains the
  migration.
- **SC-004**: Every existing test passes unchanged. The Compose layout's behaviour doesn't change.

## Assumptions

- Aspire 17.0, .NET 10, `Aspire.Hosting.Docker` 17.0.0 (this package's 17.0.x line).
- Caravana 0.25.2 or later for this layout. The Compose layout keeps its current minimum.
- CI uses a token from a CI person with `maintain` on the project. A project-wide deploy-token scope
  may come later from Caravana. When it does, the README is updated; no code change is expected, since the
  same calls are made.

## Out of Scope

- Deleting apps the AppHost no longer has (only warned about).
- Moving data or domains from a Compose app to per-resource apps (documented, not automated).
- Several services in one app (grouping resources), and choosing the layout per resource.
- Switching from the new layout back to Compose (documented as: delete the apps first).
