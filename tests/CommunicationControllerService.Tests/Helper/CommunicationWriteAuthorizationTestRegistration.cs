using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;

/// <summary>
///     The host's registration of the write policy's handler (as in <c>Program.cs</c>), with the mode set directly instead of
///     bound from configuration.
/// </summary>
internal static class CommunicationWriteAuthorizationTestRegistration
{
    public static IServiceCollection AddCommunicationWriteAuthorizationForTests(this IServiceCollection services,
        CommunicationWriteAuthorizationMode mode = CommunicationWriteAuthorizationMode.LogOnly)
    {
        return services
            .AddCommunicationWriteAuthorization(new ConfigurationBuilder().Build())
            .Configure<CommunicationWriteAuthorizationOptions>(o => o.Mode = mode);
    }
}
