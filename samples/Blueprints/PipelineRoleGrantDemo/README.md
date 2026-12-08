# PipelineRoleGrantDemo: a blueprint grants its own role to the adapter's service account

Test fixture of AB#6550 (`docs/blueprint-pipeline-role-grants.md`). The blueprint seeds:

- its own role `RoleGrantDemoReader`, a data permission and an **Enforce** data policy on `Basic/Employee` that only
  this role holds;
- three employees;
- a data flow with a pipeline on the Mesh Adapter (`670000000000000000000002`, well-known name `MeshAdapter`):
  `GET /rolegrantdemo/employees` (and `FromExecutePipelineCommand@1`) reads the employees with
  `identity: ServiceAccount`, i.e. as the adapter's pipeline service account;
- a `PipelineRoleGrant` (`ListedAdapters`, `MeshAdapter`) that hands `RoleGrantDemoReader` to that account.

Install only on development or test tenants.

**Basic pin.** The blueprint needs `Basic-[2.7,3.0)`: Basic 2.0.x to 2.4.x were compiled with an exact `System`
dependency (2.0.2 / 2.5.0) and do not install on a tenant with a newer System (2.11 and later); 2.7.0 retains the
range `System-[2.7,3.0)`.

## Run it on a local (lane) stack

Publish the folder into the stack's local blueprint catalog as `PipelineRoleGrantDemo/1.0.0`, then with an octo-cli
context of a test tenant that has Communication enabled and the Mesh Adapter running:

```bash
octo-cli -c RefreshBlueprintCatalogs
octo-cli -c InstallBlueprint -b PipelineRoleGrantDemo-1.0.0
octo-cli -c DeployDataFlow -id 655000000000000000000130
octo-cli -c GetClientRoles -id octo-pipeline-sa-670000000000000000000002   # RoleGrantDemoReader is listed
```

`GET {communication controller}/{tenant}/v1/serviceAccount/roleGrants` shows the grant `Active` and the role under the
account's `materializedGrantedRoles`. `GET {mesh adapter}/{tenant}/rolegrantdemo/employees` (any caller of the tenant)
answers `{ "employees": { "TotalCount": 3, ... } }`; without the role it answers `TotalCount: 0`. A running adapter
caches the account's roles until its token refresh: restart the adapter to see a grant or revoke at once.

`octo-cli -c UninstallBlueprint -n PipelineRoleGrantDemo -y` takes the role away again.
