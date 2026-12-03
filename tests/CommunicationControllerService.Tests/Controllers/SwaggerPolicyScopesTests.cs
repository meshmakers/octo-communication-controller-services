using System.Reflection;
using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Meshmakers.Octo.Communication.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Controllers;

/// <summary>
///     Every authorization policy a controller uses has an OpenAPI scope mapping. Without one the OpenAPI document
///     describes the action as needing no Bearer token and Swagger UI sends none (the
///     two CD endpoints behind the workload deploy policy had no entry).
/// </summary>
internal class SwaggerPolicyScopesTests
{
    private static IEnumerable<(string Name, string Policy)> ControllerPolicies()
    {
        var controllers = typeof(Constants).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract);
        foreach (var controller in controllers)
        {
            foreach (var attribute in controller.GetCustomAttributes<AuthorizeAttribute>())
            {
                if (attribute.Policy != null)
                {
                    yield return (controller.Name, attribute.Policy);
                }
            }

            foreach (var method in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                                                         BindingFlags.DeclaredOnly))
            {
                foreach (var attribute in method.GetCustomAttributes<AuthorizeAttribute>())
                {
                    if (attribute.Policy != null)
                    {
                        yield return ($"{controller.Name}.{method.Name}", attribute.Policy);
                    }
                }
            }
        }
    }

    [Test]
    public async Task EveryControllerPolicy_HasAScopeMapping()
    {
        var mapping = SwaggerPolicyScopes.Create();
        var offenders = ControllerPolicies()
            .Where(p => !mapping.ContainsKey(p.Policy))
            .Select(p => $"{p.Name} ({p.Policy})")
            .ToList();

        await Assert.That(offenders).IsEmpty();
        await Assert.That(ControllerPolicies().Count()).IsGreaterThanOrEqualTo(30);
    }

    [Test]
    public async Task WorkloadDeployPolicy_NeedsTheFullScope()
    {
        var mapping = SwaggerPolicyScopes.Create();

        await Assert.That(mapping[Constants.TenantCommunicationWorkloadDeployPolicy])
            .IsEquivalentTo(new[] { CommonConstants.OctoApiFullAccess });
    }
}
