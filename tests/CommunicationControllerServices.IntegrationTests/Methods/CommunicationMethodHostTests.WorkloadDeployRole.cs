using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Methods;

/// <summary>
///     the narrow CD role <c>WorkloadDeployment</c>.
///     <para>
///         Invariant: a caller whose only role is <c>WorkloadDeployment</c> may call exactly
///         <c>DeployableWorkload.SetChartVersion-1</c> and <c>Deploy-1</c> (on an Adapter, an Application and an AdapterPool),
///         in the tenant its token names, and nothing else; <c>CommunicationManagement</c> keeps every method. The roles come
///         from the tenant's System.Communication (4.26.0 here); a tenant on 4.25.0 or older declares
///         <c>[ CommunicationManagement ]</c> on both methods and refuses the role, as every other method does below.
///     </para>
///     The tokens are real client-credentials tokens (no <c>sub</c>, <c>client_id</c> of a CD client), validated by the
///     real validator of the method host over the fake identity service.
/// </summary>
public sealed partial class CommunicationMethodHostTests
{
    private const string WorkloadDeployment = CommonConstants.WorkloadDeploymentRole;
    private const string CdClientId = "ci-deploy-test-2";

    private static readonly string[] CdMethods =
    [
        SystemCommunicationCkIds.DeployableWorkloadSetChartVersionMethodId,
        SystemCommunicationCkIds.DeployableWorkloadDeployMethodId
    ];

    public static TheoryData<string> MethodsTheCdRoleMustNotReach()
    {
        var data = new TheoryData<string>();
        foreach (var handler in CommunicationMethodHost.Handlers.Where(h => !CdMethods.Contains(h.MethodId)))
        {
            data.Add(handler.MethodId);
        }

        return data;
    }

    public static TheoryData<string> WorkloadTypes() =>
    [
        "System.Communication/Adapter", "System.Communication/Application", "System.Communication/AdapterPool"
    ];

    [Fact]
    public void TheCdRoleIsAcceptedByExactlyTwoHostedMethods()
    {
        CommunicationMethodHost.Handlers.Select(h => h.MethodId).Should().Contain(CdMethods);
        MethodsTheCdRoleMustNotReach().Count().Should().Be(CommunicationMethodHost.Handlers.Count - 2);
        // the abuse cases named by the story are among the refused ones
        MethodsTheCdRoleMustNotReach().Select(row => row.Data).Should().Contain(
        [
            SystemCommunicationCkIds.AdapterRotateServiceAccountSecretMethodId,
            SystemCommunicationCkIds.AdapterReconcileServiceAccountMethodId,
            SystemCommunicationCkIds.PipelineExecuteMethodId,
            SystemCommunicationCkIds.PipelineMoveToAdapterMethodId,
            SystemCommunicationCkIds.AdapterPoolGrantLeaseMethodId,
            SystemCommunicationCkIds.DeployableWorkloadUndeployMethodId,
            SystemCommunicationCkIds.DeploymentSiteUndeployMethodId
        ]);
    }

    // Abuse case: a leaked CD secret (only WorkloadDeployment) calls any other method - rotate or reconcile a service
    // account, execute or move a pipeline, grant a pool lease, undeploy a workload or a site, and the rest.
    [Theory]
    [MemberData(nameof(MethodsTheCdRoleMustNotReach))]
    public async Task ACdClientWithOnlyWorkloadDeployment_IsRefusedByEveryOtherMethod_AndNoServiceIsCalled(string methodId)
    {
        var response = await InvokeAsync(methodId, OctoObjectId.GenerateNewId().ToString(), ValidParameters(methodId),
            ServiceToken([WorkloadDeployment]));

        response.Success.Should().BeFalse();
        response.Error!.Code.Should().Be(CkMethodErrorCodes.MethodForbidden);
        NoServiceWasCalled();
    }

    [Theory]
    [MemberData(nameof(WorkloadTypes))]
    public async Task ACdClientWithOnlyWorkloadDeployment_SetsTheChartVersion(string workloadType)
    {
        var workloadRtId = ArrangeWorkload();
        _repository.UpdateWorkloadChartVersionAsync(TenantId, workloadRtId, "2.1.0").Returns("2.0.0");

        var response = await InvokeAsync(SystemCommunicationCkIds.DeployableWorkloadSetChartVersionMethodId,
            workloadRtId.ToString(), new { chartVersion = "2.1.0" }, ServiceToken([WorkloadDeployment]),
            ckTypeId: workloadType);

        response.Success.Should().BeTrue(response.Error?.Code);
        await _repository.Received(1).UpdateWorkloadChartVersionAsync(TenantId, workloadRtId, "2.1.0");
    }

    [Theory]
    [MemberData(nameof(WorkloadTypes))]
    public async Task ACdClientWithOnlyWorkloadDeployment_DeploysTheWorkload(string workloadType)
    {
        var workload = OctoObjectId.GenerateNewId();
        _deploymentSites.DeployWorkloadAsync(TenantId, workload).Returns((string?)null);

        var response = await InvokeAsync(SystemCommunicationCkIds.DeployableWorkloadDeployMethodId, workload.ToString(),
            token: ServiceToken([WorkloadDeployment]), ckTypeId: workloadType);

        response.Success.Should().BeTrue(response.Error?.Code);
        await _deploymentSites.Received(1).DeployWorkloadAsync(TenantId, workload);
    }

    // Regression: CommunicationManagement keeps both CD methods (any-of), with a client-credentials token too.
    [Theory]
    [MemberData(nameof(WorkloadTypes))]
    public async Task ACommunicationManagementClient_KeepsDeploy(string workloadType)
    {
        var workload = OctoObjectId.GenerateNewId();
        _deploymentSites.DeployWorkloadAsync(TenantId, workload).Returns((string?)null);

        var response = await InvokeAsync(SystemCommunicationCkIds.DeployableWorkloadDeployMethodId, workload.ToString(),
            token: ServiceToken([CommunicationManagement]), ckTypeId: workloadType);

        response.Success.Should().BeTrue(response.Error?.Code);
        await _deploymentSites.Received(1).DeployWorkloadAsync(TenantId, workload);
    }

    [Theory]
    [MemberData(nameof(WorkloadTypes))]
    public async Task ACommunicationManagementClient_KeepsSetChartVersion(string workloadType)
    {
        var workloadRtId = ArrangeWorkload();
        _repository.UpdateWorkloadChartVersionAsync(TenantId, workloadRtId, "2.1.0").Returns("2.0.0");

        var response = await InvokeAsync(SystemCommunicationCkIds.DeployableWorkloadSetChartVersionMethodId,
            workloadRtId.ToString(), new { chartVersion = "2.1.0" }, ServiceToken([CommunicationManagement]),
            ckTypeId: workloadType);

        response.Success.Should().BeTrue(response.Error?.Code);
        await _repository.Received(1).UpdateWorkloadChartVersionAsync(TenantId, workloadRtId, "2.1.0");
    }

    // Abuse case: the role granted in tenant A is used against tenant B (the CD client of one tenant rolls another).
    [Theory]
    [MemberData(nameof(CdMethodIds))]
    public async Task ACdClientOfAnotherTenant_IsRefused_AndNoServiceIsCalled(string methodId)
    {
        var response = await InvokeAsync(methodId, OctoObjectId.GenerateNewId().ToString(), ValidParameters(methodId),
            ServiceToken([WorkloadDeployment], tenant: "another-tenant"));

        response.Success.Should().BeFalse();
        response.Error!.Code.Should().Be(CkMethodErrorCodes.MethodForbidden);
        response.Error.Parameters[CkMethodErrorParameters.Reason].Should().Be("tenant-not-allowed");
        NoServiceWasCalled();
    }

    // Abuse case: the read-only scope (octo_api_read) with the role, a token issued without octo_api.
    [Theory]
    [MemberData(nameof(CdMethodIds))]
    public async Task ACdClientWithoutTheFullAccessScope_IsRefused(string methodId)
    {
        var response = await InvokeAsync(methodId, OctoObjectId.GenerateNewId().ToString(), ValidParameters(methodId),
            ServiceToken([WorkloadDeployment], scopes: [CommonConstants.OctoApiReadOnly]));

        response.Success.Should().BeFalse();
        response.Error!.Code.Should().Be(CkMethodErrorCodes.MethodForbidden);
        NoServiceWasCalled();
    }

    public static TheoryData<string> CdMethodIds() => [.. CdMethods];

    /// <summary>A client-credentials token: <c>client_id</c>, no <c>sub</c>.</summary>
    private string ServiceToken(string[] roles, string tenant = "", string[]? scopes = null)
    {
        var payload = new Dictionary<string, object>
        {
            ["client_id"] = CdClientId,
            ["role"] = roles,
            ["tenant_id"] = string.IsNullOrEmpty(tenant) ? TenantId : tenant,
            ["scope"] = scopes ?? ["octo_api"]
        };
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Authority,
            Claims = payload,
            NotBefore = DateTime.UtcNow.AddMinutes(-5),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_rsa) { KeyId = KeyId },
                SecurityAlgorithms.RsaSha256)
        });
    }
}
