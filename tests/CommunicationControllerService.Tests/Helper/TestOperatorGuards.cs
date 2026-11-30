using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;

/// <summary>
///     AB#10133: identity guards for tests that construct an <see cref="OperatorConnectionManager" /> directly.
/// </summary>
internal static class TestOperatorGuards
{
    /// <summary>
    ///     <c>LogOnly</c> with nobody listed: every connection still receives every broadcast, the behaviour the
    ///     tests written before the broadcast scope expect.
    /// </summary>
    public static OperatorHubIdentityGuard LogOnly()
    {
        return new OperatorHubIdentityGuard(() => new OperatorHubIdentityOptions(), "octosystem");
    }
}
