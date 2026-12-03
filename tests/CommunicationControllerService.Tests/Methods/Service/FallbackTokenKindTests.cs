using System.Security.Claims;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Methods.Service;

/// <summary>
///     AB#10054: the token kind of the fallback's WARN line and audit event follows TenantAuthorizationMiddleware - a token
///     is a service token only when it carries neither a <c>sub</c> nor a <see cref="ClaimTypes.NameIdentifier" /> claim.
///     The presence of the claim decides, not its value, so the line and the <c>token_kind</c> label of
///     <c>octo.tenant_auth.decisions</c> never disagree.
/// </summary>
internal class FallbackTokenKindTests
{
    [Test]
    public async Task ATokenWithoutSubject_IsAServiceToken()
    {
        var user = Principal(new Claim("client_id", "mesh-bot-job"));

        await Assert.That(CommunicationMethodFacade.TokenKindOf(user)).IsEqualTo(CommunicationMethodFacade.ServiceTokenKind);
    }

    [Test]
    [Arguments("sub")]
    [Arguments(ClaimTypes.NameIdentifier)]
    public async Task ATokenWithASubject_IsAUserToken(string claimType)
    {
        var user = Principal(new Claim(claimType, "user-7"));

        await Assert.That(CommunicationMethodFacade.TokenKindOf(user)).IsEqualTo(CommunicationMethodFacade.UserTokenKind);
    }

    [Test]
    [Arguments("sub")]
    [Arguments(ClaimTypes.NameIdentifier)]
    public async Task ATokenWithAnEmptySubjectClaim_IsAUserToken_AsInTheTenantAuthorizationMiddleware(string claimType)
    {
        var user = Principal(new Claim(claimType, string.Empty));

        await Assert.That(CommunicationMethodFacade.TokenKindOf(user)).IsEqualTo(CommunicationMethodFacade.UserTokenKind);
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "Bearer"));
}
