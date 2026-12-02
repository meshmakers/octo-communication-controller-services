using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     Registers the workload allow-list options and its guard.
/// </summary>
/// <remarks>
///     Only a missing <c>Mode</c> means Audit. Any other value than <c>Audit</c> or <c>Enforce</c> (a typo, an empty
///     text, <c>0</c>, <c>false</c>, a number outside the enum) stops the controller at start with a configuration
///     error naming the key, so a mistyped switch shows at deploy time instead of quietly auditing. The guard itself
///     still enforces every mode other than Audit, should a value reach it some other way.
/// </remarks>
internal static class WorkloadAllowListRegistration
{
    internal const string InvalidModeMessage =
        "WorkloadAllowList:Mode (OCTO_WORKLOADALLOWLIST__MODE) must be Audit or Enforce; leave it unset for Audit";

    /// <summary>Adds the options (validated at start) and the guard.</summary>
    internal static IServiceCollection AddWorkloadAllowList(this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(WorkloadAllowListOptions.SectionName);
        services.AddOptions<WorkloadAllowListOptions>()
            .Bind(section)
            .Validate(_ => IsValidModeText(section[nameof(WorkloadAllowListOptions.Mode)]), InvalidModeMessage)
            .ValidateOnStart();
        services.AddSingleton<IWorkloadAllowListGuard, WorkloadAllowListGuard>();
        return services;
    }

    /// <summary>True for a missing value and for the exact names Audit and Enforce (any case, surrounding blanks).</summary>
    internal static bool IsValidModeText(string? raw)
    {
        if (raw == null)
        {
            return true;
        }

        var text = raw.Trim();
        return text.Equals(nameof(WorkloadAllowListMode.Audit), StringComparison.OrdinalIgnoreCase) ||
               text.Equals(nameof(WorkloadAllowListMode.Enforce), StringComparison.OrdinalIgnoreCase);
    }
}
