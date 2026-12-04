# Tasks: one Caravana app per Aspire resource

Spec: [spec.md](spec.md) · Plan: [plan.md](plan.md). Each task leaves the build green and the existing suite
passing. Tests go in the same commit as the code they cover.

- [X] P001 `CaravanaLayout`, `CaravanaSettings.Layout`, `CaravanaResource.Layout`; the project defaults to the
  AppHost name with `AppPerResource`; validation (`AppName` is an error, `DisplayName` a warning). Tests.
- [X] P002 `WithCaravanaSkipRedeploy` + annotation + `CaravanaServiceSettings.SkipRedeploy`; the Compose
  layout refuses it. XML docs on `WithCaravanaExclude` per layout. Tests.
- [X] P003 `TransformInput.AppPerResource` (no excluded-reference warning when true). Tests.
- [X] P004 `CaravanaComposeSplitter.Split` + `Waves` (pure). Tests on both fixtures.
- [X] P005 API client: `AppInfo.Services` / `Conflicts` (optional parsing), `ListAppsAsync`. Tests with the
  fake handler.
- [X] P006 Refactor `CaravanaDeployFlow` into `CheckServerAsync` / `EnsurePlaceAsync` / `DeployAndWaitAsync`
  with no behaviour change; `CaravanaVersions.MinForAppPerResource = 0.25.2`. Existing `DeployFlowTests`
  are untouched and green.
- [X] P007 `CaravanaPerResourceFlow` (refusal, list, waves, skip/exclude, stale, conflicts, summary,
  `Wait = false`). Tests per the plan.
- [ ] P008 `CaravanaDeployer` branch on layout; name and length validation; completion text. Tests.
- [ ] P009 README section, CHANGELOG `### Added`, and a commented line in the example AppHost.
- [ ] P010 End to end against the lab's Caravana (main session): SC-001 to SC-003.
