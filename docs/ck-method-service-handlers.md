---
description: CK method service handlers and the REST facades over the methods hosted by the controller
applies_to: "**/Methods/Service/**, **/TenantApi/v1/Controllers/**, **/Services/PipelineDefinition*.cs"
---

### CK method service handlers (System.Communication 4.17.0 / 4.18.0 / 4.19.0)

System.Communication 4.17.0 declares the adapter, workload and adapter pool operations of the REST API as CK methods, 4.18.0
the pipeline, data flow and workload chart-version operations, 4.19.0 the deployment site, workload deploy /
undeploy, adapter pool scale and pipeline trigger schedule operations
(`handler: service`), and the controller handles them with the typed handler SDK of octo-common-services
(`AddCkMethodHandlers`): one shared queue per method, announcement, heartbeat, caller token validation, the declared
authorization and redaction are the host's. The REST endpoints are facades of these methods (next
section); routes, bodies and status codes are unchanged.
Code: `src/CommunicationControllerServices/Methods/Service/`. User guide: `octo-documentation` ->
`octo-documentation/src/octo-mesh-documentation/docs/technologyGuide/communication/methods.md` (en + de).

| Method | Kind | REST endpoint it mirrors | Handler | Timeout / idempotent |
|---|---|---|---|---|
| `Adapter.DeployUpdate-1` | instance | `POST Adapter/deployUpdate?adapterRtEntityId=` | `AdapterDeployUpdateHandler` | 90 s / yes |
| `DeployableWorkload.Wake-1` | instance (adapter, application, pool) | `POST Adapter/{workloadRtId}/wake` | `DeployableWorkloadWakeHandler` | 90 s / yes |
| `Adapter.ReconcileServiceAccount-1` | instance | `POST Adapter/{adapterRtId}/serviceAccount/reconcile` | `AdapterReconcileServiceAccountHandler` | 60 s / yes |
| `Adapter.RotateServiceAccountSecret-1` | instance | `POST Adapter/{adapterRtId}/serviceAccount/rotateSecret` | `AdapterRotateServiceAccountSecretHandler` | 60 s / no |
| `AdapterPool.RefreshMirrors-1` | static | `POST AdapterPool/mirrors/refresh` | `AdapterPoolRefreshMirrorsHandler` | 120 s / yes |
| `AdapterPool.PublishMirrors-1` | static | `POST AdapterPool/mirrors/publish` | `AdapterPoolPublishMirrorsHandler` | 120 s / yes |
| `AdapterPool.GrantLease-1` | instance | `POST AdapterPool/{adapterPoolRtId}/lease` | `AdapterPoolGrantLeaseHandler` | 30 s / no |
| `AdapterPool.CancelQueuedExecution-1` | instance | `DELETE AdapterPool/{adapterPoolRtId}/queue/{executionId}` | `AdapterPoolCancelQueuedExecutionHandler` | 15 s / no |
| `Pipeline.Deploy-1` | instance | `POST Pipeline/deploy?adapterRtEntityId=&pipelineRtEntityId=` (body: definition) | `PipelineDeployHandler` | 200 s / yes |
| `Pipeline.Execute-1` | instance | `POST Pipeline/execute?pipelineRtId=&isDryRun=` (body: input) | `PipelineExecuteHandler` | 30 s / no |
| `Pipeline.SetDebugging-1` | instance | `PATCH Pipeline/{pipelineRtId}/debug` | `PipelineSetDebuggingHandler` | 300 s / yes |
| `Pipeline.MoveToAdapter-1` | instance (one pipeline) | `PATCH Pipeline/move-to-adapter` | `PipelineMoveToAdapterHandler` | 200 s / yes |
| `DataFlow.Deploy-1` | instance | `POST DataFlow/deploy?dataFlowRtId=` | `DataFlowDeployHandler` | 300 s / yes |
| `DataFlow.Undeploy-1` | instance | `POST DataFlow/undeploy?dataFlowRtId=` | `DataFlowUndeployHandler` | 300 s / yes |
| `DeployableWorkload.SetChartVersion-1` | instance (adapter, application, pool) | `PATCH Workload/{workloadRtId}/chart-version` | `DeployableWorkloadSetChartVersionHandler` | 15 s / yes |
| `DeploymentSite.Deploy-1` | instance | `POST DeploymentSite/deploy?deploymentSiteRtId=` | `DeploymentSiteDeployHandler` | 60 s / yes |
| `DeploymentSite.Undeploy-1` | instance | `POST DeploymentSite/undeploy?deploymentSiteRtId=` | `DeploymentSiteUndeployHandler` | 120 s / no |
| `DeployableWorkload.Deploy-1` | instance (adapter, application, pool) | `POST DeploymentSite/workloads/deploy?workloadRtId=` | `DeployableWorkloadDeployHandler` | 90 s / yes |
| `DeployableWorkload.Undeploy-1` | instance (adapter, application, pool) | `POST DeploymentSite/workloads/undeploy?workloadRtId=` | `DeployableWorkloadUndeployHandler` | 60 s / no |
| `AdapterPool.Scale-1` | instance | `POST DeploymentSite/workloads/adapter-pool/scale?workloadRtId=&replicas=` | `AdapterPoolScaleHandler` | 30 s / yes |
| `PipelineTrigger.DeployAll-1` | static | `POST PipelineTrigger/deploy` | `PipelineTriggerDeployAllHandler` | 120 s / yes |
| `PipelineTrigger.UndeployAll-1` | static | `POST PipelineTrigger/undeploy` | `PipelineTriggerUndeployAllHandler` | 120 s / yes |

- **Adding a method.** Declare it in the model (`handler: service` is the default), add a handler class in
  `Methods/Service/` that calls the same service as the REST endpoint, and add one row to `CommunicationMethodHost.Handlers`.
  The unit test `Methods/Service/CommunicationMethodHostTests` fails until every declared method of the three types has a row
  and its contract (role, timeout, idempotency) is listed; extend its `Expected` table and the integration test
  `Methods/CommunicationMethodHostTests` (REST vs. method on the same substitutes).
- **Deployment methods.** `DeploymentSite.Deploy`, `DeployableWorkload.Deploy` and `AdapterPool.Scale` run the
  Communication-enabled gate (`CommunicationEnabledGate`, shared with the REST code) and answer
  `COMMUNICATION_DISABLED` (REST 409) while Communication is disabled; the undeploys and the trigger methods stay open. Only
  the service's own refusal (`DeploymentSiteServiceException`) becomes the declared error with the REST text; any other
  exception is `METHOD_HANDLER_FAILED` (REST 500 as before). The undeploys are declared not idempotent (a repeated call
  answers "not deployed"). `PipelineTrigger.DeployAll` / `UndeployAll` are static (every trigger of the calling tenant) and
  leave `Deploy-1` free for a later per-trigger method. Since System.Communication 4.24.0 (AB#9387) both take an optional
  selection - `triggerRtIds` (StringArray), `pipelineRtId` or `dataFlowRtId` (String), at most one - and then act on the
  selected triggers only (see "Trigger selection" below). The deploys are async candidates for F3.6 (the operator reports the
  rollout later in `DeploymentState`). Data beyond the target: `docs/rest-method-facades.md`, "Deployment endpoints".
- **Roles.** The REST policies ask only for the scope `octo_api`. A method without `roles` admits administrators only
  (default-deny of `CkMethodAuthorizationEvaluator`), so every method declares `roles: [CommunicationManagement]` - the role of
  the Studio's integration section and of every pipeline service account. Widening the list later is a Minor, narrowing it a
  Major. Since System.Communication 4.26.0 `DeployableWorkload.SetChartVersion-1` and `Deploy-1` (inherited by
  Adapter, Application and AdapterPool) declare `[ CommunicationManagement, WorkloadDeployment ]`: `WorkloadDeployment` is the
  narrow role of the CD clients (seeded by System.Identity.Bootstrap 1.14.0, held by TenantOwners). Every other method keeps
  `[ CommunicationManagement ]` (`SystemCommunicationCkLanguage2Tests`); the roles come from the tenant's model, so a tenant
  still on 4.25.0 or older refuses a token that carries only the new role (`METHOD_FORBIDDEN`) on the method path; the REST facades of the two operations serve it on their guarded direct path (`docs/rest-method-facades.md`). `ReconcileServiceAccount` materialises declared roles only when the validated caller also holds `UserManagement`
  (REST parity).
- **No secret in a result.** `RotateServiceAccountSecret` returns client id, well-known name, `wasCreated`,
  `requiresPipelineRedeploy` and the REST message (`AdapterController.BuildRotationMessage`), never the secret; the result is
  therefore not `sensitive`. Reconcile and rotation failures answer the declared error without the exception text (REST echoes
  it); the exception is logged with the invocation id. Redaction test: `Methods/Service/RotateServiceAccountSecretMethodRedactionTests`
  (real provisioning service: the generated secret is in no result, log line or event, on success and on failure).
- **Timeouts and async candidates.** All methods are synchronous; no method sets `execution.mode` (omitted =
  sync, the key alone would raise `minEngineVersion`). `Pipeline.Deploy` / `MoveToAdapter` budget one wake (60 s) plus one
  push (120 s). `DataFlow.Deploy` / `Undeploy` and `Pipeline.SetDebugging` (it re-pushes the data flow) wake and push
  adapter after adapter and use the maximum 300 s; they are the candidates for `execution.mode: async` once F3.6 is
  available - a Major per method (`Deploy-2`, row M19).
- **Sensitive parameters.** `Pipeline.Deploy.pipelineDefinition` (a definition can carry credentials) and
  `Pipeline.Execute.input` are `sensitive`: the host keeps them out of logs, audit and traces. The handlers never log them
  and pass every failure message through `CommunicationMethodSupport.Redact` (the value as a whole and each line of 8+
  characters, plus the caller token), so a validation message that quotes a line does not echo it. `Execute.input` of a
  non-dry-run execution on a **Leased** adapter is stored in the tenant's `PipelineExecution` (`InputData`) and stays there
  after the run (a retry copies it), as with REST.
- **Failure messages.** Every Pipeline / DataFlow error the model declares with "Parameter message" always
  carries `message` (`CommunicationMethodSupport.FailureMessage`). It is the text of the controller's own exceptions
  (`CallerSafeMessage`: `AdapterServiceException`, `AdapterHubCallbackException`, `CommunicationRepositoryException`,
  `WorkloadLifecycleServiceException`, `TriggerManagementServiceException` - the texts REST answers and the Studio shows),
  redacted; for any other exception a fixed text that names the operation and the invocation id (`"The execution could not
  be started; see the communication controller log (invocation <id>)."`) - its own text stays in the log. The redeploy
  `warning` of `MoveToAdapter` still uses `CallerSafeMessage` only. When the execute command gets no answer
  (`DistributionTimeoutException`), `TriggerManagementService` throws `AdapterDidNotAnswer`, which names the adapter as probably offline
  and the outcome as unknown (a timeout does not prove the start failed; also in the REST answer and the error event). Guard: `IntegrationTests/Methods/CommunicationMethodHostTests.FailureMessages`
  compares the errors with "Parameter message" in the model with the covered list and drives each failure path.
- **Parse failures.** `PipelineSchemaValidator` reports a definition that does not parse with a fixed text plus
  line/column (`ParseFailureMessage`), never the parser's text: a duplicate key or broken scalar could quote a credential into
  the logs, the REST answer and the method error. This also changes the REST error text of that case (position kept).
- **Bounded validation.** The definition of a deploy is caller-supplied, so `PipelineSchemaValidator` refuses what is
  too large with one finding `PIPELINE_DEFINITION_LIMIT_EXCEEDED: <limit>` instead of evaluating it
  (`PipelineDefinitionLimits`, the same limits as the MCP tool): more than 1,000,000 characters (before parsing), a YAML
  document the shared `YamlToJsonConverter` refuses (`YamlDocumentLimitExceededException`: more than 200,000 nodes once
  aliases are expanded, more than 256 levels, a recursive or forward alias - checked before the recursive YAML load, so
  a deep document cannot overflow the stack), JSON deeper than 64 levels (the default limit of `JsonDocument.Parse`,
  which would throw into the deploy path), node lists nested deeper than 24 levels, more than 2,000 nodes. At most 50
  schema findings are returned plus a "... and n more" line. The messages name the limit and never quote the definition.
  A level of If, ForEach or Group adds two JSON levels, a level of Switch four (`cases`, case, `transformations`, node),
  so about 16 nested Switch nodes get the JSON-depth finding before the node-list one; both refuse. 🔴 **The limits do
  not depend on `EnablePipelineSchemaValidation` or on an adapter schema**: the flag defaults to false and no deployment
  sets it, and the gates after the schema validation parse the same definition with YamlDotNet, which binds an alias to
  the shared instance, and walk its nodes recursively (a small document of nested aliases means an exponential walk). So
  `PipelineDefinitionLimits.CheckDefinition` (length, converter budget, node checks; malformed YAML is left to the
  caller) runs unconditionally: first in `AdapterService.ValidatePipelineDefinition` (finding as
  `PipelineSchemaValidationFailed`), on the stored definition of a deploy without a supplied one and of every pipeline
  of a data-flow deploy (`PipelineDefinitionLimitExceeded`), fail-closed in the elevation gate (a refused definition
  must not read as "nothing to authorize"), in `PipelineDefinitionService` before every YamlDotNet parse (a refused
  definition answers like an unparsable one, which bounds the REST endpoints `parse-node` and `parse-all-nodes`;
  `update-node` edits lines and parses no definition), and in `CommunicationRepository.ParseTargetPipelineRtIds`. A new
  reader of a caller-supplied definition calls it first. Tests:
  `Services/AdapterServiceTests/DeployPipelineDefinitionLimitsTests` (flag off, flag on without schema, stored
  definition, data-flow deploy, too many nodes) and `Services/PipelineDefinitionServiceLimitsTests`. 🔴 **The schema
  evaluation is the MCP's, ported** (JsonSchema.Net, draft 2020-12; `validate_pipeline_definition` of octo-mcp-service
  gives the same verdict, except against a schema with a self-referencing union and against a schema that uses
  `propertyDependencies` or `contentSchema`, both below; the MCP has its own copy of the compiler, which builds such
  schemas). `PipelineSchemaCompiler` builds
  the schema into a registry of its own per call (no process-wide retention) and rewrites the generator's node `oneOf`
  (`$defs/TransformationNode`, `TriggerNode`) into a dispatch on the node's `type` (`Discriminate`), so only the schema
  of the node's own type is evaluated and the cost stays linear in the nesting of control nodes. Against a schema that
  still holds a self-referencing union after the rewrite, or that applies a definition to itself twice on the same part
  of the definition through any other keyword (`allOf`, `if`/`then`/`else`, `not`, `dependentSchemas`, a property next
  to a `patternProperties` or `additionalProperties` entry, `items` next to `contains`; the branches of the type
  dispatch exclude each other only because each `if` also requires `"type": "object"`, so an array or a scalar fails
  every `if`, and `then` excludes `else`), or that refers to itself without descending (`allOf: [$ref
  self]`, a cycle of plain `$ref`s, or a reference to a missing definition on its own instance, which would recurse
  until the stack overflows), or that embeds a resource or anchor below the root (`$id`, `$anchor`, `$dynamicAnchor`,
  `$recursiveAnchor`: its references resolve against that resource, not the root definitions the check follows), or that
  holds a reference naming no definition of the root (anything but `#/$defs/<name>` and `#/definitions/<name>`: a
  pointer into a subschema, an anchor, `#`, `$dynamicRef`, `$recursiveRef`; its target lies where the check does not
  look) (`HasRecursiveUnions`; no SDK-generated schema does, pinned by `Services/SdkGeneratedPipelineSchemaTests` on the
  simulation plug's generated schema) every definition is refused with `PIPELINE_DEFINITION_LIMIT_EXCEEDED`: its cost
  grows exponentially with the nesting (of node lists or of a node configuration type) and with the number of nodes, so
  no depth limit bounds it (2,000 nodes with an 8-level configuration union allocated 7.8 GB). This differs from the
  MCP's `validate_pipeline_definition`, which evaluates such a schema up to two levels of node lists. Every node list
  the schema refers to `$defs/TransformationNode` is followed (`transformations` of a control node; Switch@1
  `cases[].transformations` and `default` from the SDK version that generates them that way), and so are `$ref`s between
  `$defs` entries (an enum or a record of a node configuration): NJsonSchema, used before, threw on such a reference, so
  every definition with such a node failed once `EnablePipelineSchemaValidation` was on, and nested nodes were never
  validated. The verdict comes from the flag output; only an invalid definition is evaluated again for the findings,
  each `<instance location>: <message>` (the node path, e.g. `/transformations/1/keys`), without the failing `if` of the
  dispatch and without applicator summaries (`IncludeApplicatorErrors = false`: no "some properties did not match" on
  every level above a failing keyword, which also keeps 500 invalid nodes within the allocation budget) and without a
  failing keyword below a union that passed (the failed branch of an `anyOf` / `oneOf` another branch satisfied, e.g.
  `countPath` of a Take@1 that sets `count`, is no finding even when another node is invalid). A `oneOf` that more than
  one branch satisfied (a Fail@1 with both `message` and `messagePath`) has no error in that output, so it gets a finding
  of its own at its instance location: `Value matches <n> alternatives of the schema keyword 'oneOf', exactly one is
  allowed`, listed before the other findings so the cap of 50 never drops it (AB#9941). An invalid definition always gets at least one finding. A finding never quotes a value of the definition: only the keywords in
  `KeywordsWithAValueFreeMessage` (`type`, `enum`, `const`, `required`, `dependentRequired`, the length, item and
  property counts, `pattern`, `uniqueItems`, `contains`, a `false` schema) show JsonSchema.Net's message; every other
  keyword (`minimum`, `multipleOf`, `format`, `propertyNames`, which quotes property names, and any keyword a library
  update adds) gets a text that names the keyword only. The location names array indexes, the property names the schema
  declares (they follow `properties` in the evaluation path) and the unknown property a strict node refused (the last
  segment when the evaluation path ends in `additionalProperties` or `unevaluatedProperties`), so an unknown property of
  a strict node is named with its path; every other key (a key of a free-form map, matched by `patternProperties` or an
  `additionalProperties` schema, which the author chose and which may be a credential) is shown as `<property>`, as is a
  run of digits longer than six characters. A shown key longer than 64 characters is shown as its length, control
  characters are escaped, and the key a `propertyNames` subschema evaluated is shown as `<property name>`. An adapter
  schema that cannot be built or evaluated (malformed JSON, a duplicate key, a `$ref` that does not resolve, a `pattern`
  the non-backtracking engine cannot run) gives one fixed finding that names the exception type (never its message),
  never an exception or the library's text; so does a schema that refers to a document outside itself (a `$ref`,
  `$dynamicRef` or `$recursiveRef` that is not a fragment, a `$schema` other than the meta-schema of a dialect the
  library ships: draft-06, draft-07, 2019-09, 2020-12, v1/2026), refused before the build because the per-call registry
  still falls back to `SchemaRegistry.Global`, which downloads a missing schema when anything in the process set its
  `Fetch`. The schema is parsed once with duplicate keys refused and the analysed node is what is built, so the checks
  and the evaluation read the same document. A schema that uses `propertyDependencies` or `contentSchema` at any schema
  position is refused the same way (`NotSupportedException`): the recursion and fan-out checks below do not follow these
  keywords, and none of the admitted dialects of JsonSchema.Net 9.6.0 evaluates them (v1/2026 rejects
  `propertyDependencies` as unknown, `contentSchema` is only an annotation), so a library update cannot make these two
  keywords evaluated unchecked; other keywords the library does not know are still admitted as annotations in every
  admitted dialect except v1/2026 and are not covered by this refusal. A guard test
  (`EveryKeywordTheLibraryBuildsASubschemaFor_IsWalkedOrRefused`) builds every keyword the library has a handler for, with
  an object, array, map or two-level map value, in every admitted dialect and without `$schema`, and fails when the
  library builds a subschema at a position the keyword search does not reach, so a library update that turns such a
  keyword into an applicator of one of these shapes fails the build until the keyword search or the refusal covers it.
  The guard checks the keyword search, not the recursion check: a keyword added to the search must also be followed by
  the recursion check.
  A property, definition or enum value of either name is data and stays allowed.
  🔴 **The adapter's schema is bounded before any analysis**
  (`PipelineSchemaCompiler`, refusal `PIPELINE_DEFINITION_LIMIT_EXCEEDED`): at most 4,000,000 characters, 2,000
  definitions and 4,000 references (the largest generated schema, the mesh adapter's, has about 544,000 characters, 490
  definitions and 480 references; `SdkGeneratedPipelineSchemaTests` keeps a margin of four); a chain of at most 16
  definitions that refer to each other for the same instance (each link is one recursion of the evaluation on every
  instance level; the generated schemas have chains of one); and at most 10,000 definition applications when every
  reference is followed once, a definition referred to twice counting twice, definitions that refer to each other
  counting as one group (generated schemas: at most about 460), so `D0: allOf: [$ref D1, $ref D1]` ... `D40`, which
  evaluates 2^40 times, is refused. It overcounts references that apply to different children, which is safe. The
  recursion check reads whether a definition leads back to its owner from one set per owner, then compares the ways
  back of each owner pairwise (`HasOverlappingWaysBack`), so that step grows with the square of their number, bounded
  only by the 4,000 references. After the build every regex the schema holds (`pattern`, `patternProperties` and the copy of the
  `patternProperties` regexes `additionalProperties` keeps) is replaced by the same pattern for .NET's non-backtracking
  engine (`RegexOptions.NonBacktracking`, a 1 s timeout per match as a second guard), whose match time is linear in the
  length of the string, in every dialect: the library's own regexes use the backtracking engine with a 5 s timeout per
  match (the `additionalProperties` copy with none), so a pattern such as `^(([a-z])+.)+[A-Z]([a-z])+$` cost 5 s for
  every string it met. Replacing the keyword handlers instead breaks the library's dialect, which looks the handlers
  other keywords depend on up by type; the `additionalProperties` copy sits in a private class of JsonSchema.Net 9.6.0
  and is reached by reflection, and `Compile_EveryRegexTheBuiltSchemaHolds_UsesTheNonBacktrackingEngine` fails when an
  update of the library changes that shape. The regex work of a deploy is not linear in the definition: the 1,000,000-character
  limit (`PipelineDefinitionLimits.CheckLength`) bounds the raw definition text before its YAML aliases are expanded,
  and the converter bounds that expansion by node count only, so the expanded strings can total more; each string is
  matched in time linear in its length, but against every pattern that applies to it, and that number grows with the definition applications the schema allows, not with the
  string. The engine has no backreferences,
  lookarounds or atomic groups, so such a pattern refuses the schema (`NotSupportedException`); no generated schema has
  a `pattern` keyword, and `\d`, `\w` follow Unicode instead of ECMAScript. Strict node configurations (`additionalProperties:
  false`, the SDK's `[NodeSchemaStrict]`, e.g. Sort@1 and Take@1) are rejected here for an unknown property; every other
  node stays lenient. Keep `PipelineSchemaValidatorBoundsTests` (4 and 8 nested If@1, time and allocation budget) green.
  Tests: `Services/PipelineSchemaValidatorBoundsTests` (generator-shaped schema in `GeneratorShapedPipelineSchema`,
  copied from the MCP tests), `Services/PipelineSchemaValidatorNodeTests` (enum and record `$defs`, strict nodes, node
  paths, Switch cases and default, the refusal for a recursive union, findings without values, bounded locations, a
  broken adapter schema), `Services/PipelineSchemaCompilerTests` (`Discriminate`, `HasRecursiveUnions` per applicator,
  no retention in `SchemaRegistry.Global`, nothing fetched for a remote reference) and
  `Services/SdkGeneratedPipelineSchemaTests` (the SDK-generated schema is neither refused nor remote; a nested strict
  node is rejected with its path).
- **Move retries.** `MoveToAdapter` with `redeploy: true` redeploys also when the move is a no-op (REST skips it),
  so a retry after a timed-out first call does not report success without the deploy. Tests:
  `CommunicationMethodHostTests.Pipeline` (integration, `AssertNeverEchoed`), `PipelineMethodSupportTests` (unit).
- **What stays REST.** The tenant-level endpoints of `CommunicationController` are no type operations:
  `enable` / `disable` toggle the communication capability of the tenant (role `TenantManagement`; they install or remove
  the very model the method would be declared in), `GET`/`PUT lifecycle` is tenant configuration, `validate-expression` is
  a stateless utility without an entity, and `encrypt-value` is deprecated (use `ValueOverride.SecretValue`) and
  takes a secret, so it gets no new surface.
- **Execute caller.** `Pipeline.Execute` passes the validated principal (`PipelineMethodInvoker.BuildCaller`, trust level 2)
  and the caller token for delegation like REST; it passes no method-invocation marker (that is for `handler: pipeline`).
  Both require `octo_api`: the method by the host's scope rule, REST by the write policy since AB#10479 (before, REST
  accepted the read-only scope for execute). REST requires the role only under `CommunicationWriteAuthorization:Mode=Enforce`.
- **Audit texts.** The REST controllers and the handlers share the audit text builders
  (`PipelineController.BuildMoveAuditMessage` / `BuildDebugAuditMessage`, `WorkloadController.BuildChartVersionAuditMessage`);
  the methods write `source: User via CK method` or `source: CI/CD via CK method` (chart version).
- **Differences to REST, all stricter:** an id that names no adapter is `METHOD_TARGET_NOT_FOUND` for `DeployUpdate`,
  `Reconcile...` and `Rotate...`; invalid lease parameters are `METHOD_VALIDATION_FAILED` (`adapterRtId`, `ttlSeconds` 1-3600,
  `borrowerTenantId`); the audit events say `source: User via CK method`. A pipeline that does not exist is
  `METHOD_TARGET_NOT_FOUND` for `Pipeline.Deploy` / `Execute` / `SetDebugging` (REST 400/404), an unknown or malformed
  `adapterRtId` / `targetAdapterRtId` and an invalid `chartVersion` are `METHOD_VALIDATION_FAILED`; `SetChartVersion` checks
  the workload first (`METHOD_TARGET_NOT_FOUND`) and answers a failed write with `WORKLOAD_CHART_VERSION_UPDATE_FAILED` (REST
  answers 404 for both); `Pipeline.Deploy` without
  `adapterRtId` deploys to the assigned adapter (`PIPELINE_ADAPTER_NOT_ASSIGNED` when there is none).
- **Token.** `AddControllerCkMethodCallerTokenValidation` (shared with the pipeline handler, registered once) validates the
  forwarded token against `CommunicationController:AuthorityUrl` (`Methods:Token` overrides).
- **Startup.** The SDK validates the registrations at order 15 against the CK cache of the **system tenant** (filled by the
  default configuration at order 10, which applies the System.Communication blueprint to it). A system tenant without
  System.Communication fails the startup naming the method. Switch: `Methods:Communication:Enabled=false`
  (`OCTO_METHODS__COMMUNICATION__ENABLED`) - no handler, no queue; the REST endpoints keep working and calls answer
  `METHOD_HANDLER_NOT_AVAILABLE`. The REST endpoints then take the guarded direct path (next section).

### REST facades over the methods (F5.3)

The 22 endpoints of the table above (15 other endpoints, 7 deployment endpoints) call their method through `ICommunicationMethodFacade.ServeAsync`
(`Methods/Service/CommunicationMethodFacade.cs`; envelope to REST answer: `CommunicationRestFacade.cs`). Full description and
the parity table: `docs/rest-method-facades.md`.

- **Method path.** Hosted + declared in the tenant's model + the caller passes the declared authorization (evaluated with the
  pipeline's own `ICkMethodAuthorizationEvaluator`): `ICkMethodDispatcher` -> in-process transport, detached from the
  request, one Method audit event (transport `in-process`). Cancellation token = `IHostApplicationLifetime.ApplicationStopping`,
  never `RequestAborted`: a client that disconnects never stops a started operation (execute, deploy).
- **Guarded direct path** (`Reason=role-missing|scope-missing|switch-off|method-not-declared|input-not-routable`): the endpoint's
  previous code behind `CkMethodCallerTenantCheck`, one audit event (transport `fallback`, outcome `SUCCESS` or
  `REST_<status>`) and one WARN line without target id. There is no unguarded direct path; no principal is refused.
- 🔴 **Rights (decision B, 2026-11-18).** REST authorizes on the scope (`TenantCommunicationApiReadWritePolicy`; its role
  half is staged by `CommunicationWriteAuthorization:Mode`, `LogOnly` by default; the two CD endpoints carry
  `TenantCommunicationWorkloadDeployPolicy`, which also admits `WorkloadDeployment`); the methods declare
  `CommunicationManagement`. A caller with the scope but without the role keeps REST on the direct path
  (`Reason=role-missing`, measure it before requiring the role - follow-up story). Do not "fix" this by routing every caller
  through the method: that narrows REST for callers such as CD clients.
- 🔴 **Caller inside a handler** (found in review of the REST facades). A handler has no `HttpContext`; services that judge "the
  caller" through `IHttpContextAccessor` (the elevation gate `AdapterService.EnsurePipelineElevationAuthorizedAsync`,
  and `IdentityClientReader`) would take their system path. Every handler opens `CommunicationMethodCaller.Begin(context)`
  first and those services fall back to `CommunicationMethodCaller.Current`. A new handler must open it too; a new service
  that reads `HttpContext.User` or the bearer must fall back to it. Tests: `DeployPipelineElevationGateTests` (method caller),
  `CommunicationRestFacadeTests.ADeployInsideTheHandler_SeesTheCaller_NotTheSystemPath`.
- **Deprecation.** The 22 facade endpoints carry `[OctoRestDeprecated(Wave = CommunicationRestDeprecation.Wave3,
  Link = CommunicationRestDeprecation.MethodsLink)]` (wave `CommunicationWave3`, `TenantApi/v1/CommunicationRestDeprecation.cs`):
  `Link` header, OpenAPI `deprecated`, counter `octo.rest.deprecated.calls`; `Deprecation` only once
  `RestDeprecation:Waves:CommunicationWave3:Since` is set at rollout; never `Sunset` until Gerald decides it. A new facade endpoint
  gets the attribute and a row in `CommunicationRestDeprecationTests` (it pins exactly the marked routes); an endpoint that stays
  REST gets none (list with reasons: `docs/rest-method-facades.md`, "Deprecation").
- **Registration.** `AddCommunicationCkMethodHost` registers the facade, `AddCkMethodAudit`, the evaluator and the CK-cache
  definition source always (switch off: direct path only) and `AddCkMethodDispatcher` when hosted;
  `AddCommunicationMethodDiscovery` adds the registry feed. A test that builds the host needs an `IDistributionEventHubService`
  (the dispatcher's startup service) - see `CommunicationRestFacadeTests`.
- **Status codes.** The deploy / debug / data-flow failures carry the additive error parameter `reason`
  (`adapter-rejected` 422, `adapter-service` 404, `unexpected` 400, `CommunicationMethodSupport.FailureParameters`), so the
  facade keeps the REST status codes. A move list is one method call per pipeline; a refusal of the caller ends it with 403.
- **Controller unit tests** attach the real facade with the switch off (`DirectRestFacade.Attach`, both test projects), so they
  keep testing the REST code itself; `CommunicationMethodHostTests` compares that REST code with the method.

## Trigger selection (AB#9387)

`PipelineTrigger.DeployAll-1` / `UndeployAll-1` (System.Communication 4.24.0) and REST `POST PipelineTrigger/deploy` /
`undeploy` (optional JSON body `PipelineTriggerSelectionDto` of octo-sdk `Communication.Contracts`) take the same selection:
`triggerRtIds`, `pipelineRtId` or `dataFlowRtId`. Both paths build a `PipelineTriggerSelection` and call
`ITriggerManagementService.UpdateScheduleAsync` / `RemoveScheduleAsync(tenantId, selection)`; without a selection they call the
tenant-wide overloads exactly as before (`PipelineTriggerSelectionSupport`). On REST only a request without a body is the
tenant-wide call; an unknown member, a body without any member or a body that is no JSON object answers 400 before
anything runs (`docs/rest-method-facades.md`, AB#5701). On the method path the same holds for the raw parameters
(`PipelineTriggerSelectionSupport.RawSelectionRefusal`, AB#5701): the parameter record ignores unknown members, so a
parameter other than the three (`triggerIds`), a parameter named twice (case-insensitive; the host binds the last
value) or parameters that are all `null` are refused with the declared
`PIPELINE_TRIGGERS_DEPLOY_FAILED` / `_UNDEPLOY_FAILED`, reason `selection-invalid`, before the service is called. Only
parameters without any member (`{}`, as the 4.19 document and the generated clients send them) act on every trigger; the
REST facade sends `{}` for a request without a body (`NoSelectionParameters`). GraphQL already refuses an unknown field;
the check covers the bus, in-process and pipeline transports.

- **Validation before any write** (`TriggerManagementService.ResolveSelectionAsync`): more than one kind, an empty
  `triggerRtIds`, a malformed id, an id that is no trigger / pipeline / data flow of the calling tenant (an id of another
  tenant is unknown here) is refused (`PipelineTriggerSelectionException`, reason `selection-invalid`); a pipeline or data
  flow without triggers is reported (`selection-empty`). Both answer the declared `PIPELINE_TRIGGERS_DEPLOY_FAILED` /
  `PIPELINE_TRIGGERS_UNDEPLOY_FAILED` with parameters `message` and `reason`, REST 400 with the same text. No new error
  code: the compile gate rates a new code a Major (OCTO-CK200, row M8). The selection is resolved against
  `ICommunicationRepository.GetTriggerTopologyAsync` (every trigger with its data flow and pipelines, enabled or not).
- **Only the selected schedules change.** A limited call never sends `RemoveRecurringJobsByScheduleGroup` (it would remove
  the jobs of every trigger of the tenant). It sets the selected triggers `Pending` on a deploy and `Paused` on an undeploy
  (System.Communication 4.25.0, AB#10362; a blueprint update keeps that pause) and cancels their recurring sends by
  schedule id (`IDistributionEventHubService.CancelScheduledRecurringSendAsync`): `{trigger}-pipeline-{pipeline}`,
  `{trigger}-lease-{pipeline}`, `{trigger}-wake-{pipeline}` for the pipelines the trigger triggers now and every pipeline of
  its data flow (so a schedule left from an earlier association is removed too). A deploy then schedules the enabled
  selected triggers through the same code as the tenant-wide deploy (`ScheduleTriggersAsync`, same schedule ids, same group);
  a disabled selected trigger is set `Undeployed` on a deploy (as the tenant-wide deploy does, AB#10359) and `Paused` on
  an undeploy. A trigger that fails to schedule is set `Error` with its error event, the others are still scheduled, and
  the call fails once at the end (AB#10167). Every other trigger keeps its deployment state, rtVersion and Hangfire job.
- **A cancel that fails** fails the call (`RemoveScheduleFailed`), and so does a failed read of a data flow's pipelines
  (only "not found" counts as a data flow without pipelines). A selected trigger no cancel of which returned yet
  gets its state from before the call back (as the tenant-wide removal: `Paused` would read as paused while its job
  still runs, AB#10359). A trigger all of whose cancels returned stays `Paused` on an undeploy, `Pending` on a deploy
  (`Deployed` would claim a schedule that is gone). The trigger whose cancels were under way is set `Error` with an error event (as AB#10167): a cancel that
  returned may have hit an id without a job (a lease-routed trigger has no `-pipeline-` job), so some of its sends may
  still fire. A retry of the call heals all of them.
- **Known limit.** A schedule of a pipeline that was detached from the trigger AND moved to another data flow since the
  trigger's last deploy is not among the candidates; the next tenant-wide deploy or undeploy removes it.
- **Rights** are those of the tenant-wide call: `roles: [CommunicationManagement]`, the token's tenant must be the route
  tenant (tests `CommunicationMethodHostTests.TriggerSelection`).
