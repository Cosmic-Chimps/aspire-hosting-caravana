# Plan: one Caravana app per Aspire resource

Spec: [spec.md](spec.md). Code paths are under `src/CosmicChimps.Aspire.Hosting.Caravana/`.

## Approach

Split the transformed Compose file and keep everything else. The Compose layout's pipeline already does the
hard parts: substitution, dropping the dashboard, volume names, secrets, provider secrets, and the overlay
per service. The new layout runs the same transform, then splits its result into one single-service Compose
file plus that service's overlay per resource. Each piece is deployed with the call the Compose layout
already uses (`POST /v1/apps/{id}/compose`, `If-Match`). Caravana keeps doing the Compose translation, and
no `App` JSON is built by hand.

Hostnames need no rewriting. An app with one service, named after the resource, answers to the bare
resource name across the project and environment (Caravana 0.25.2), which is what Aspire wrote.

## Pieces

### 1. Settings and API surface

- `CaravanaLayout` enum: `Compose` (default) and `AppPerResource`. `CaravanaSettings.Layout`, copied onto
  `CaravanaResource.Layout` in `PublishToCaravana`.
- `CaravanaResource.ResolveConfigurationAsync`: with `AppPerResource` and no `Project` setting, the project
  is the AppHost's name (`DefaultAppName`). An explicit `Project` wins. The Compose layout is unchanged.
- `WithCaravanaSkipRedeploy<T>(this IResourceBuilder<T>, IResourceBuilder<CaravanaResource> caravana)` adds
  an internal `CaravanaSkipRedeployAnnotation : CaravanaServiceAnnotation`, following
  `WithCaravanaExclude`. `CaravanaServiceSettings.SkipRedeploy` is set in
  `CaravanaDeployer.CollectSettingsAsync`.
- XML docs on `WithCaravanaExclude` state its meaning in each layout.

### 2. Transform flag

`TransformInput` gets `bool AppPerResource = false`. When true, the transformer doesn't warn "still refers
to the excluded service", because in this layout the excluded resource is a separate app that may well
exist. The deploy flow checks that instead. Nothing else in the transform changes. Existing callers pass
nothing and behave as today.

### 3. Splitter (pure, new file `CaravanaComposeSplitter.cs`)

`Split(string composeYaml, IReadOnlyDictionary<string, ComposeOverlay> overlays) -> IReadOnlyList<ResourceApp>`

`ResourceApp(string Name, string ComposeYaml, ComposeOverlay? Overlay, IReadOnlyList<string> DependsOn)`

For each service of the transformed file, in file order:
- A new document: `services:` with only that service, its `depends_on` removed (list or map form) and
  recorded in `DependsOn`; top-level `volumes:` with only the volumes that service mounts; top-level
  `networks:` with only the networks it names; any other top-level key (`name:`, `x-*`) copied as is.
- `Overlay` is that service's entry in `overlays`, or null.
- Serialised the same way the transformer serialises (reuse its emitter helper), so the output is stable.

### 4. Waves (pure, in the splitter file or `DeployWaves.cs`)

`Waves(IReadOnlyList<ResourceApp>) -> IReadOnlyList<IReadOnlyList<ResourceApp>>`: a topological layering by
`DependsOn`, keeping file order inside each wave. A dependency that isn't in the list is ignored, because
the transformer already removed `depends_on` entries for dropped services. A cycle throws
`CaravanaDeployException` naming the services.

### 5. API client additions (`CaravanaApiClient.cs`)

- `AppInfo` grows optional fields, parsed when present: `IReadOnlyList<string> Services` (from
  `app.services[].name`) and `IReadOnlyList<NameConflict> Conflicts` (from
  `addresses[].conflicts[] {name, app, service}`, flattened with the service name). Existing callers only
  use `Revision`.
- `ListAppsAsync(string project, string environment, ct) -> IReadOnlyList<string>` returns the app names,
  from `GET /v1/apps?project=&environment=` and `{apps:[{appName}]}`.

### 6. Deploy flow refactor (`CaravanaDeployFlow.cs`)

Extract from `RunAsync` without changing behaviour:
- `internal Task CheckServerAsync(Version? extraMinimum, string? extraWhat, IEnumerable<ComposeRequest> bodies, ct)`.
  The version check takes the strictest of the bodies' needs (`RequiredVersion`) and the layout's need.
- `internal Task<bool> EnsurePlaceAsync(project, environment, ct)`
- `internal Task<DeploymentInfo> DeployAndWaitAsync(DeployPlan plan, bool placeIsGuaranteed, ct)`: the rest
  of today's `RunAsync` (deploy, wait, superseded handling).

`RunAsync` becomes check, place, then `DeployAndWaitAsync`, with identical behaviour. All existing
`DeployFlowTests` must pass untouched.

### 7. Per-resource flow (new `CaravanaPerResourceFlow.cs`)

Input: project, environment, Compose-layout app ID (for the refusal), the `ResourceApp`s, the skip and
exclude name sets, and the shared wait, timeout, poll and origin settings.

1. `CheckServerAsync` with `CaravanaVersions.MinForAppPerResource = 0.25.2` and every app's body.
2. `EnsurePlaceAsync`.
3. Refusal: `GetAppAsync(composeLayoutAppId)`. If it exists with more than one service, throw (FR-006),
   naming the app and the README section "Switching from one Compose app".
4. `ListAppsAsync(project, environment)` gives the existing names.
5. For each wave, run every app concurrently:
   - In the skip set and existing: outcome `Skipped`, nothing sent.
   - Otherwise: `DeployAndWaitAsync` with a `DeployPlan` whose `AppName` is the resource name and whose
     `Body` is `ComposeRequest(app.ComposeYaml, null, overlay-as-dictionary)`. Outcome `Deployed` (with
     `replacedServices` if the client reads it; otherwise just the deployment id and status) or `Failed`.
   - When a wave has a failure, every later app is `NotReached`. Throw after the wave, with the summary.
   - With `Wait = false`, every wave is sent without waiting (documented: the ordering promise doesn't hold).
6. Excluded names: warn for each one that isn't in the existing names, since its dependents won't reach it.
7. Stale: warn for each existing name that is in none of the split apps, skip set or exclude set.
8. Conflicts: `GetAppAsync` on each deployed app; log each conflict as a warning.
9. Log a summary line per app: name, outcome, deployment id.

### 8. Deployer (`CaravanaDeployer.cs`)

`RunStepAsync` branches on `resource.Layout`:
- **Compose:** today's path, except that a `SkipRedeploy` setting is an error (US2 #5).
- **AppPerResource:**
  - Validation: `AppNameSource` set is an error. `DisplayNameSource` set is a warning. Each split app's name
    must pass `CaravanaPlace.Validate`, and `len(appId) + 1 + len(name) <= 63`. Errors are collected and
    thrown before any write.
  - `BuildRequestAsync` with `AppPerResource: true`, then `Split`, then `Waves`, then
    `CaravanaPerResourceFlow`.
  - The compose-layout app ID uses the Compose-layout project (`Project` setting, else `default`) and app
    (`AppName`, else the AppHost name). `CaravanaResource` keeps what it needs to compute it.
  - The step's completion text summarises the outcomes.

### 9. Docs

- README: a new section "One app per resource" covering:
  - `Layout`, how the project defaults, and the hostnames;
  - `WithCaravanaSkipRedeploy` vs `WithCaravanaExclude`, a table per layout;
  - the token: a CI person with `maintain` on the project, and why a deploy token doesn't fit;
  - "Switching from one Compose app": back up, restore the data into the new app (dump and load), move the
    domains, delete the old app;
  - switching back: delete the per-resource apps first;
  - the Caravana 0.25.2 minimum.
- CHANGELOG `## Unreleased` → `### Added`.
- The example AppHost stays on the Compose layout. A commented line shows the switch.

## Tests (xunit, `tests/CosmicChimps.Aspire.Hosting.Caravana.Tests/`)

- `ComposeSplitterTests`, on `Fixtures/example-docker-compose.yaml` and the `docker-compose.yaml` fixture
  after the transform:
  - one piece per service, each with exactly one service;
  - `depends_on` removed and recorded;
  - only the volumes and networks the service uses;
  - the overlay matched by name;
  - deterministic output.
- `DeployWavesTests`: independent services share one wave; a chain makes ordered waves; a missing
  dependency is ignored; a cycle throws, naming the services.
- `PerResourceFlowTests`, with the existing fake HTTP harness (`TestHarness.cs`), covering:
  - creating every app;
  - skip on an existing app sends no request;
  - skip on a missing app deploys it;
  - exclude sends nothing and warns only when the app is missing;
  - refusal when a multi-service Compose-layout app exists, with no POST made;
  - no refusal for a single-service app at that ID;
  - a failure in wave 1 leaves wave 2 not reached and throws with the summary;
  - the stale-app warning;
  - the conflict warning;
  - Caravana 0.25.1 refused and 0.25.2 accepted;
  - no secret value in any log line or exception (reuse the redaction assertions).
- `ResourceSettingsTests` / `DeployStepDependencyTests`:
  - the project defaults to the AppHost name only with the new layout;
  - an explicit `Project` wins;
  - `AppName` with the new layout errors;
  - `SkipRedeploy` with the Compose layout errors;
  - an app ID that's too long errors.
- The whole existing suite passes unchanged (SC-004).

End to end against the lab's Caravana (main session, after review): SC-001 to SC-003.

## Risks

- **`depends_on` with `condition: service_completed_successfully`** (Aspire's `WaitForCompletion`, e.g. a
  migration job): such a resource becomes a long-running app that exits. That's no different from the
  Compose layout today, but the dependent now waits for that app's deployment outcome. Document it; don't
  special-case it in this feature.
- **Concurrent deploys of several apps:** Caravana handles each app independently, and `superseded`
  handling stays per app.
- **Caravana `0.x` API:** unknown error codes are already surfaced generically by `CaravanaApiException`.
