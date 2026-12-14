namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Options;

/// <summary>
///     What the workload allow-list does with a deploy that breaks it.
/// </summary>
internal enum WorkloadAllowListMode
{
    /// <summary>
    ///     A deploy without <c>ReceivesClusterSecrets</c> is not refused; every deploy an enforcing controller would
    ///     refuse is logged as a warning that names the rule. A deploy with the flag is held to every rule, as in
    ///     Enforce.
    ///     <b>The default</b>, and the enum's zero value: the log of one week per cluster is the list Enforce is armed
    ///     from.
    /// </summary>
    Audit = 0,

    /// <summary>
    ///     A deploy that breaks the allow-list is refused before anything reaches the operator; the error names the rule.
    ///     The workload's state is not changed.
    /// </summary>
    Enforce = 1
}

/// <summary>
///     The Helm repositories, image registries and cluster-secret charts tenant workloads may use on this cluster
///    .
/// </summary>
/// <remarks>
///     <para>
///         Invariant: a workload deploy reaches the operator only with a Helm repository URL on
///         <see cref="HelmRepositories" />, only with image identities in its tenant-set values (<c>ValuesYaml</c> and
///         <c>Values[]</c>) under an entry of <see cref="ImageRegistries" />, and with <c>ReceivesClusterSecrets</c> only
///         for a (repository, chart) pair on <see cref="ClusterSecretCharts" />. The lists are controller
///         configuration (helm values <c>services.communication.workloadAllowList</c>), never tenant data, so a
///         tenant's own <c>HelmRepositoryConfiguration</c> cannot widen them.
///     </para>
///     <para>
///         Environment variables: <c>OCTO_WORKLOADALLOWLIST__MODE</c> (<c>Audit</c> | <c>Enforce</c>),
///         <c>OCTO_WORKLOADALLOWLIST__HELMREPOSITORIES__0</c>, <c>OCTO_WORKLOADALLOWLIST__IMAGEREGISTRIES__0</c>,
///         <c>OCTO_WORKLOADALLOWLIST__CLUSTERSECRETCHARTS__0__REPOSITORYURL</c> and <c>…__0__CHARTNAME</c>.
///     </para>
/// </remarks>
internal class WorkloadAllowListOptions
{
    /// <summary>
    ///     Configuration section.
    /// </summary>
    public const string SectionName = "WorkloadAllowList";

    /// <summary>
    ///     Enforcement mode; <see cref="WorkloadAllowListMode.Audit" /> by default. Any value other than Audit enforces.
    /// </summary>
    public WorkloadAllowListMode Mode { get; set; } = WorkloadAllowListMode.Audit;

    /// <summary>
    ///     Helm repository URLs a workload chart may come from, e.g. <c>https://meshmakers.github.io/charts</c>.
    ///     Compared after normalisation (scheme and host lower case, default port and trailing slash dropped).
    /// </summary>
    public List<string> HelmRepositories { get; set; } = [];

    /// <summary>
    ///     Image registries, or registry/namespace prefixes, a tenant may name in a workload's values, e.g.
    ///     <c>docker.io/meshmakers</c> or <c>registry.example.test</c>. An entry must start with a registry host (it contains a
    ///     dot or a port, or is <c>localhost</c>).
    /// </summary>
    public List<string> ImageRegistries { get; set; } = [];

    /// <summary>
    ///     The (repository, chart) pairs whose workloads may receive the cluster's shared data-store credentials
    ///     (<c>ReceivesClusterSecrets</c>).
    /// </summary>
    public List<WorkloadAllowListChartOptions> ClusterSecretCharts { get; set; } = [];
}

/// <summary>
///     One Helm chart of one repository.
/// </summary>
internal class WorkloadAllowListChartOptions
{
    /// <summary>
    ///     Helm repository URL, compared after normalisation.
    /// </summary>
    public string RepositoryUrl { get; set; } = string.Empty;

    /// <summary>
    ///     Chart name, compared exactly.
    /// </summary>
    public string ChartName { get; set; } = string.Empty;
}
