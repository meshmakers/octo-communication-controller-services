using System.Reflection;
using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Controllers;

/// <summary>
///     Every write action of the tenant API is behind the write policy (or the stricter capability toggle policy), so the
///     writer-role check reaches all of them; every read action is behind the read-only policy, so it does not. A new
///     action that picks the wrong policy fails here.
/// </summary>
internal class CommunicationWriteEndpointInventoryTests
{
    /// <summary>
    ///     Non-GET actions that are reads by decision: the two parse actions only parse a posted definition. Every other
    ///     POST, PUT, PATCH or DELETE must carry a write policy. <c>PipelineController.ExecutePipeline</c> left this list with
    ///     AB#10479: it starts a pipeline under its service account and is a write.
    /// </summary>
    private static readonly HashSet<string> NonGetReads =
    [
        "PipelineDefinitionController.ParseNode",
        "PipelineDefinitionController.ParseAllNodes"
    ];

    /// <summary>
    ///     The only actions behind <see cref="Constants.TenantCommunicationWorkloadDeployPolicy" />, which admits
    ///     the narrow CD role <c>WorkloadDeployment</c> besides the writer roles. Any other action with that policy would
    ///     open more than the two CD operations to the CD clients.
    /// </summary>
    private static readonly HashSet<string> WorkloadDeployActions =
    [
        "WorkloadController.UpdateChartVersion",
        "DeploymentSiteController.DeployWorkloadAsync"
    ];

    private static IEnumerable<(string Name, HttpMethodAttribute Verb, string? Policy, bool Anonymous)> Actions()
    {
        var controllers = typeof(Constants).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract &&
                        t.Namespace?.EndsWith(".TenantApi.v1.Controllers", StringComparison.Ordinal) == true);
        foreach (var controller in controllers)
        {
            foreach (var method in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var verb = method.GetCustomAttributes<HttpMethodAttribute>().FirstOrDefault();
                if (verb == null)
                {
                    continue;
                }

                var policy = method.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy)
                                 .FirstOrDefault(p => p != null)
                             ?? controller.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy)
                                 .FirstOrDefault(p => p != null);
                var anonymous = method.GetCustomAttribute<AllowAnonymousAttribute>() != null;
                yield return ($"{controller.Name}.{method.Name}", verb, policy, anonymous);
            }
        }
    }

    [Test]
    public async Task EveryWriteAction_IsBehindTheWritePolicy()
    {
        var writePolicies = new[]
        {
            Constants.TenantCommunicationApiReadWritePolicy, Constants.TenantCommunicationCapabilityTogglePolicy,
            Constants.TenantCommunicationWorkloadDeployPolicy
        };
        var offenders = Actions()
            .Where(a => !a.Verb.HttpMethods.Contains("GET") && !NonGetReads.Contains(a.Name))
            .Where(a => a.Anonymous || !writePolicies.Contains(a.Policy))
            .Select(a => $"{a.Name} ({a.Policy ?? "no policy"})")
            .ToList();

        await Assert.That(offenders).IsEmpty();
        await Assert.That(Actions().Count(a => a.Policy == Constants.TenantCommunicationApiReadWritePolicy))
            .IsGreaterThanOrEqualTo(30);
    }

    // Abuse case: the CD role must not reach any other write action through the deploy policy.
    [Test]
    public async Task OnlyTheTwoCdActions_AreBehindTheWorkloadDeployPolicy()
    {
        var withDeployPolicy = Actions()
            .Where(a => a.Policy == Constants.TenantCommunicationWorkloadDeployPolicy)
            .Select(a => a.Name)
            .ToList();

        await Assert.That(withDeployPolicy).IsEquivalentTo(WorkloadDeployActions);
    }

    [Test]
    public async Task EveryReadAction_IsNotBehindTheWritePolicy()
    {
        var offenders = Actions()
            .Where(a => a.Verb.HttpMethods.Contains("GET") || NonGetReads.Contains(a.Name))
            .Where(a => a.Policy == Constants.TenantCommunicationApiReadWritePolicy ||
                        a.Policy == Constants.TenantCommunicationWorkloadDeployPolicy)
            .Select(a => a.Name)
            .ToList();

        await Assert.That(offenders).IsEmpty();
    }

    // Abuse case (AB#10479): POST Pipeline/execute behind the read-only policy let any token with either scope start a
    // pipeline under its service account, whatever its roles, also under Enforce.
    [Test]
    public async Task ExecutePipeline_IsBehindTheWritePolicy_AndIsNoAllowListedRead()
    {
        var execute = Actions().Single(a => a.Name == "PipelineController.ExecutePipeline");

        await Assert.That(execute.Policy).IsEqualTo(Constants.TenantCommunicationApiReadWritePolicy);
        await Assert.That(execute.Anonymous).IsFalse();
        await Assert.That(NonGetReads).DoesNotContain("PipelineController.ExecutePipeline");
    }

    // The allow list of non-GET reads stays exactly the two parse actions; a new entry is a decision, not a convenience.
    [Test]
    public async Task NonGetReads_AreExactlyTheTwoParseActions()
    {
        var nonGetBehindReadPolicy = Actions()
            .Where(a => !a.Verb.HttpMethods.Contains("GET") && a.Policy == Constants.TenantCommunicationApiReadOnlyPolicy)
            .Select(a => a.Name)
            .ToList();

        await Assert.That(nonGetBehindReadPolicy).IsEquivalentTo(NonGetReads);
        await Assert.That(NonGetReads.Count).IsEqualTo(2);
    }

    [Test]
    public async Task NonGetReads_StillExist()
    {
        var names = Actions().Select(a => a.Name).ToHashSet();

        foreach (var read in NonGetReads)
        {
            await Assert.That(names).Contains(read);
        }
    }
}
