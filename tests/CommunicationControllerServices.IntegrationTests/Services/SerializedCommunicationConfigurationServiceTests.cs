using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands.Payloads;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Services;

/// <summary>
///     The Communication flag of a starter tenant was stored twice when the blueprint capability reconciler and an explicit
///     enable ran at the same moment, and disabling Communication then failed with HTTP 500 ("Entity filter returns not
///     exactly one entity"), so the tenant could not be deleted. Against a real MongoDB: the race that duplicates the flag,
///     the repair, and the serialized enable and disable of <see cref="SerializedCommunicationConfigurationService" />.
/// </summary>
[Collection("CommunicationController")]
public class SerializedCommunicationConfigurationServiceTests(CommunicationControllerFixture fixture) : IAsyncLifetime
{
    private string Tenant => fixture.TestTenantId;

    public async ValueTask InitializeAsync() => await RemoveFlagsAsync();

    public async ValueTask DisposeAsync() => await RemoveFlagsAsync();

    /// <summary>
    ///     The root cause, reproduced: two enables that each read "no flag" in their own transaction both insert one, and
    ///     the base disable's delete-one then fails. After the repair exactly one flag is left and the delete succeeds.
    /// </summary>
    [Fact]
    public async Task ConcurrentFlagWrites_DuplicateTheFlag_AndTheRepairLetsTheDeleteSucceed()
    {
        await WriteFlagInTwoConcurrentTransactionsAsync();
        var tenantContext = await fixture.GetSystemContext().FindTenantContextAsync(Tenant);

        var deleteWithDuplicates = async () =>
        {
            using var session = await tenantContext.GetAdminSessionAsync();
            session.StartTransaction();
            await tenantContext.DeleteConfigurationAsync(session, Constants.CommunicationControllerServiceEnabledKey);
            await session.CommitTransactionAsync();
        };
        await deleteWithDuplicates.Should().ThrowAsync<Exception>().WithMessage("*not exactly one entity*",
            "this is the HTTP 500 of the disable");

        var erased = await SerializedCommunicationConfigurationService.CollapseDuplicateFlagsAsync(
            fixture.GetSystemContext(), Tenant, NullLogger.Instance);

        erased.Should().Be(1);
        await deleteWithDuplicates.Should().NotThrowAsync();
    }

    /// <summary>
    ///     Abuse case 1, through the real <see cref="DefaultConfigurationCreatorService" />: on a tenant with a duplicated
    ///     flag its own disable fails ("not exactly one entity") and changes nothing; the registered service disables it
    ///     and leaves no flag behind.
    /// </summary>
    [Fact]
    public async Task RealDisable_WithADuplicatedFlag_FailsAlone_AndSucceedsThroughTheSerializedService()
    {
        await WriteFlagInTwoConcurrentTransactionsAsync();
        var creator = CreateRealCreator(NoDeployments());

        await creator.Invoking(c => c.DisableAsync(Tenant)).Should().ThrowAsync<Exception>()
            .WithMessage("*not exactly one entity*");
        (await creator.IsEnabledAsync(Tenant)).Should().BeTrue("the failed disable changed nothing");

        var service = Serialized(creator);
        await service.Invoking(s => s.DisableAsync(Tenant)).Should().NotThrowAsync();

        (await service.IsEnabledAsync(Tenant)).Should().BeFalse();
        (await CountFlagsAsync()).Should().Be(0);
    }

    /// <summary>Abuse case 3: one flag, nothing duplicated - the disable behaves exactly as the base disable.</summary>
    [Fact]
    public async Task Disable_WithASingleFlag_DisablesAsBefore()
    {
        await WriteFlagAsync();
        var service = Serialized(CreateRealCreator(NoDeployments()));

        await service.DisableAsync(Tenant);

        (await service.IsEnabledAsync(Tenant)).Should().BeFalse();
        (await CountFlagsAsync()).Should().Be(0);
    }

    /// <summary>
    ///     Abuse case 3: the pre-disable blocker still refuses with a conflict (409 at the controller) while workloads are
    ///     deployed, on a tenant with a duplicated flag too; Communication stays enabled.
    /// </summary>
    [Fact]
    public async Task Disable_WhileAWorkloadIsDeployed_IsStillRefusedAsAConflict_AndCommunicationStaysEnabled()
    {
        await WriteFlagInTwoConcurrentTransactionsAsync();
        var sites = Substitute.For<IDeploymentSiteService>();
        sites.GetActiveDeploymentsAsync(Tenant).Returns(new List<ActiveDeployment>
        {
            new(ActiveDeployment.AdapterKind, "mesh-adapter", RtDeploymentStateEnum.Deployed)
        });
        var service = Serialized(CreateRealCreator(sites));

        var refusal = await service.Invoking(s => s.DisableAsync(Tenant)).Should().ThrowAsync<ConfigurationException>();

        refusal.Which.IsConflict.Should().BeTrue();
        refusal.Which.Message.Should().Contain("mesh-adapter");
        (await service.IsEnabledAsync(Tenant)).Should().BeTrue();
        (await CountFlagsAsync()).Should().Be(1, "the repair kept one flag, the refused disable removed none");
    }

    /// <summary>Abuse case 4: disabling an already disabled tenant keeps the "already disabled" answer (400).</summary>
    [Fact]
    public async Task Disable_OnADisabledTenant_KeepsTheAlreadyDisabledAnswer()
    {
        var service = Serialized(CreateRealCreator(NoDeployments()));

        var refusal = await service.Invoking(s => s.DisableAsync(Tenant)).Should().ThrowAsync<ConfigurationException>();

        refusal.Which.IsConflict.Should().BeFalse();
        refusal.Which.Message.Should().Contain("disabled");
    }

    /// <summary>
    ///     Abuse case 2: two enables of the same tenant at the same moment - the second waits for the first and, finding
    ///     Communication enabled, succeeds without enabling again (one inner enable, one flag).
    /// </summary>
    [Fact]
    public async Task TwoConcurrentEnables_RunTheInnerEnableOnce_StoreOneFlag_AndBothSucceed()
    {
        var inner = new GatedFlagWritingInner(fixture.GetSystemContext(), Tenant);
        var service = Serialized(inner);

        var first = service.EnableAsync(Tenant);
        await inner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var second = service.EnableAsync(Tenant);
        second.IsCompleted.Should().BeFalse("the second enable waits for the first");

        inner.Release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        inner.Enables.Should().Be(1);
        (await CountFlagsAsync()).Should().Be(1);
    }

    /// <summary>An enable that did not wait keeps the base contract: an already enabled tenant is refused.</summary>
    [Fact]
    public async Task Enable_WithoutAConcurrentEnable_PassesTheAlreadyEnabledRefusalThrough()
    {
        await WriteFlagAsync();
        var service = Serialized(CreateRealCreator(NoDeployments()));

        await service.Invoking(s => s.EnableAsync(Tenant)).Should().ThrowAsync<ConfigurationException>()
            .WithMessage("*enabled*");
        (await CountFlagsAsync()).Should().Be(1);
    }

    /// <summary>
    ///     Abuse case 5, the production registration: <see cref="IConfigurationService" /> (what the blueprint capability
    ///     reconciler, the enable/disable endpoints and the method handlers take) resolves to
    ///     <see cref="SerializedCommunicationConfigurationService" /> over the same scoped
    ///     <see cref="DefaultConfigurationCreatorService" /> that <see cref="IDefaultConfigurationCreatorService" /> resolves to.
    /// </summary>
    [Fact]
    public void Registration_ResolvesIConfigurationServiceToTheSerializedService_OverTheCreator()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(fixture.GetSystemContext());
        services.AddCommunicationConfigurationService();
        // The creator's own dependencies are not wired here; the same type as in production is built by hand.
        services.AddScoped(_ => CreateRealCreator(NoDeployments()));

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var configuration = scope.ServiceProvider.GetRequiredService<IConfigurationService>();
        configuration.Should().BeOfType<SerializedCommunicationConfigurationService>();
        var serialized = (SerializedCommunicationConfigurationService)configuration;
        serialized.Inner.Should().BeOfType<DefaultConfigurationCreatorService>();
        serialized.Inner.Should().BeSameAs(scope.ServiceProvider.GetRequiredService<IDefaultConfigurationCreatorService>());
        services.Count(d => d.ServiceType == typeof(IConfigurationService)).Should().Be(1);
    }

    private IDeploymentSiteService NoDeployments()
    {
        var sites = Substitute.For<IDeploymentSiteService>();
        sites.GetActiveDeploymentsAsync(Tenant).Returns(Array.Empty<ActiveDeployment>());
        return sites;
    }

    private SerializedCommunicationConfigurationService Serialized(IConfigurationService inner) =>
        new(inner, fixture.GetSystemContext(), NullLogger<SerializedCommunicationConfigurationService>.Instance);

    private async Task WriteFlagAsync()
    {
        var tenantContext = await fixture.GetSystemContext().FindTenantContextAsync(Tenant);
        using var session = await tenantContext.GetAdminSessionAsync();
        session.StartTransaction();
        await tenantContext.SetConfigurationAsync(session, Constants.CommunicationControllerServiceEnabledKey,
            new DefaultConfigurationEnabled { IsEnabled = true });
        await session.CommitTransactionAsync();
    }

    private async Task WriteFlagInTwoConcurrentTransactionsAsync()
    {
        var tenantContext = await fixture.GetSystemContext().FindTenantContextAsync(Tenant);
        using var a = await tenantContext.GetAdminSessionAsync();
        using var b = await tenantContext.GetAdminSessionAsync();
        a.StartTransaction();
        b.StartTransaction();
        await tenantContext.SetConfigurationAsync(a, Constants.CommunicationControllerServiceEnabledKey,
            new DefaultConfigurationEnabled { IsEnabled = true });
        await tenantContext.SetConfigurationAsync(b, Constants.CommunicationControllerServiceEnabledKey,
            new DefaultConfigurationEnabled { IsEnabled = true });
        await a.CommitTransactionAsync();
        await b.CommitTransactionAsync();
        (await CountFlagsAsync()).Should().Be(2, "the race stores the flag twice");
    }

    private async Task<int> CountFlagsAsync()
    {
        var tenantContext = await fixture.GetSystemContext().FindTenantContextAsync(Tenant);
        var repository = tenantContext.GetTenantRepositoryAsAdmin();
        using var session = await tenantContext.GetAdminSessionAsync();
        session.StartTransaction();
        var query = RtEntityQueryOptions.Create()
            .FieldFilter(nameof(RtTenantConfiguration.RtWellKnownName), FieldFilterOperator.Equals,
                Constants.CommunicationControllerServiceEnabledKey);
        var result = await repository.GetRtEntitiesByTypeAsync<RtTenantConfiguration>(session, query);
        await session.CommitTransactionAsync();
        return result.Items.Count();
    }

    private async Task RemoveFlagsAsync()
    {
        await SerializedCommunicationConfigurationService.CollapseDuplicateFlagsAsync(fixture.GetSystemContext(), Tenant,
            NullLogger.Instance);
        if (await CountFlagsAsync() == 0)
        {
            return;
        }

        var tenantContext = await fixture.GetSystemContext().FindTenantContextAsync(Tenant);
        using var session = await tenantContext.GetAdminSessionAsync();
        session.StartTransaction();
        await tenantContext.DeleteConfigurationAsync(session, Constants.CommunicationControllerServiceEnabledKey);
        await session.CommitTransactionAsync();
    }

    private DefaultConfigurationCreatorService CreateRealCreator(IDeploymentSiteService deploymentSites) =>
        new(NullLogger<DefaultConfigurationCreatorService>.Instance,
            Substitute.For<IDiagnosticsService>(),
            MsOptions.Create(new CommunicationControllerOptions()),
            Substitute.For<ITriggerManagementService>(),
            Substitute.For<INotificationScheduleService>(),
            Substitute.For<ICommandClient<CreateIdentityDataCommandRequest>>(),
            fixture.GetSystemContext(),
            deploymentSites,
            Substitute.For<IAdapterCachePublish>(),
            Substitute.For<IAdapterService>(),
            Substitute.For<IPipelineServiceAccountProvisioningService>(),
            Substitute.For<IAdapterPoolMirrorProvisioningService>(),
            Substitute.For<ISecretDefaultProvisioningService>(),
            new FailedTenantRegistry(),
            new TenantSetupRetryTracker(),
            Substitute.For<ICommunicationEventService>(),
            Substitute.For<IWorkloadHostnameIndexRefreshSignal>(),
            Substitute.For<IBlueprintService>(),
            Array.Empty<IBlueprintEmbeddedSource>());

    /// <summary>
    ///     An inner service whose enable blocks until <see cref="Release" /> and then writes the flag as the base enable
    ///     does (read, insert when missing); its <see cref="IsEnabledAsync" /> reads the stored flag.
    /// </summary>
    private sealed class GatedFlagWritingInner(ISystemContext systemContext, string tenantId) : IConfigurationService
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Enables { get; private set; }
        public bool DeferTenantStart { get; set; }

        public async Task EnableAsync(string tenant)
        {
            Enables++;
            Entered.TrySetResult();
            await Release.Task;
            var tenantContext = await systemContext.FindTenantContextAsync(tenantId);
            using var session = await tenantContext.GetAdminSessionAsync();
            session.StartTransaction();
            await tenantContext.SetConfigurationAsync(session, Constants.CommunicationControllerServiceEnabledKey,
                new DefaultConfigurationEnabled { IsEnabled = true });
            await session.CommitTransactionAsync();
        }

        public async Task<bool> IsEnabledAsync(string tenant)
        {
            var tenantContext = await systemContext.FindTenantContextAsync(tenantId);
            using var session = await tenantContext.GetAdminSessionAsync();
            session.StartTransaction();
            var flag = await tenantContext.GetConfigurationAsync(session, Constants.CommunicationControllerServiceEnabledKey,
                new DefaultConfigurationEnabled { IsEnabled = false });
            await session.CommitTransactionAsync();
            return flag?.IsEnabled == true;
        }

        public Task InitializeAsync() => Task.CompletedTask;
        public Task SetupAsync(string tenant) => Task.CompletedTask;
        public Task StartDeferredTenantsAsync() => Task.CompletedTask;
        public Task RetryFailedTenantsAsync() => Task.CompletedTask;
        public Task DisableAsync(string tenant) => Task.CompletedTask;
        public bool CanBeEnabled() => true;
    }
}
