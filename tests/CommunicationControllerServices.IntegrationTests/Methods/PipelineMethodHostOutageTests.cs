using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.BackgroundServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Common.DistributionEventHub;
using Meshmakers.Octo.Common.DistributionEventHub.Configuration.Options;
using Meshmakers.Octo.Common.DistributionEventHub.Consumers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Meshmakers.Octo.Services.Methods;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Testcontainers.RabbitMq;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Methods;

/// <summary>
///     The pipeline methods of the controller after a broker outage, against a broker of this test alone: the controller
///     announces them again and a call through the CK method reaches the pipeline again, without a restart of the
///     controller. The moment that broke it: the broker closes the channel while an announcement waits for its publisher
///     confirm, a confirm the client library never fails, so that publish never returns by itself.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PipelineMethodHostOutageTests : IAsyncLifetime
{
    private const string TenantId = "tenant1";
    private const string MethodId = "Acme.Assets/Device.UpdateFirmware-1";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>Reconnecting takes MassTransit up to about 40 s; the announcement must follow it.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    /// <summary>
    ///     Bound for the first served call after the first new announcement. Right after a broker restart the first call
    ///     can still be refused or time out while the method queue and the reply path are bound again (measured: served
    ///     after up to 13 s, before that one METHOD_TIMEOUT). 30 s are two heartbeats of production (15 s) and stay below
    ///     the 45 s an announcement is valid; a method that does not recover fails here.
    /// </summary>
    private static readonly TimeSpan ServedWithin = TimeSpan.FromSeconds(30);

    private readonly string _prefix = $"pm-outage-{Guid.NewGuid():N}";
    private readonly IPipelineMethodInvoker _invoker = Substitute.For<IPipelineMethodInvoker>();
    private readonly ConcurrentQueue<CkMethodRequest> _invoked = new();
    private readonly AnnouncementSends _sends = new();
    private readonly ConcurrentQueue<DateTime> _received = new();
    private RabbitMqContainer _broker = null!;
    private int _port;
    private ServiceProvider? _controller;
    private ServiceProvider? _caller;
    private IHostedService? _heartbeat;

    public async ValueTask InitializeAsync()
    {
        _port = GetFreePort();
        // A fixed host port: Docker assigns a new random one when a container is stopped and started.
        _broker = new RabbitMqBuilder("rabbitmq:3-management")
            .WithUsername("guest")
            .WithPassword("guest")
            .WithPortBinding(_port, 5672)
            .Build();
        await _broker.StartAsync(TestContext.Current.CancellationToken);

        _invoker.InvokeAsync(Arg.Any<CkMethodRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var request = call.Arg<CkMethodRequest>();
            _invoked.Enqueue(request);
            return CkMethodResponse.Succeeded(request.InvocationId, "controller", "42");
        });

        _controller = BuildController();
        await StartAsync(_controller);
        _heartbeat = _controller.GetServices<IHostedService>().OfType<PipelineMethodHeartbeatService>().Single();
        await _heartbeat.StartAsync(CancellationToken.None);

        _caller = BuildCaller();
        await StartAsync(_caller);

        await WaitForNewAnnouncementAsync("before the outage");
        (await CallAsync()).Success.Should().BeTrue("the method must work before the outage");
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var provider in new[] { _controller, _caller })
        {
            if (provider == null)
            {
                continue;
            }

            try
            {
                if (provider == _controller && _heartbeat != null)
                {
                    await _heartbeat.StopAsync(timeout.Token);
                }

                await provider.GetRequiredService<IEventHubControl>().StopAsync(timeout.Token);
            }
            catch
            {
                // The broker may be gone; the container is removed anyway.
            }

            await provider.DisposeAsync();
        }

        await _broker.DisposeAsync();
    }

    [Fact]
    public async Task BrokerClosesTheChannelWhileAnAnnouncementWaitsForItsConfirm_TheMethodIsCalledAgain()
    {
        // The memory alarm is raised before the announcement leaves: the broker does not read it, so its confirm cannot
        // come, and the broker then closes the connection (320) under the waiting publish.
        await _sends.InterceptNextAsync(() => ControlAsync("set_vm_memory_high_watermark", "0"));
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        _sends.InterceptedState.Should().Be("not completed", "the announcement must still wait for its confirm");

        await ControlAsync("close_all_connections", "confirm pending test");
        await ControlAsync("set_vm_memory_high_watermark", "0.4");

        await WaitForNewAnnouncementAsync("after the channel was closed under a pending confirm");
        var invokedBefore = _invoked.Count;
        await CallUntilServedAsync("after the channel was closed under a pending confirm");
        _invoked.Count.Should().Be(invokedBefore + 1);
    }

    [Fact]
    public async Task BrokerRestarted_TheMethodIsCalledAgain()
    {
        await _broker.StopAsync(TestContext.Current.CancellationToken);
        await _broker.StartAsync(TestContext.Current.CancellationToken);
        await ControlAsync("await_startup");

        await WaitForNewAnnouncementAsync("after the restart");
        await CallUntilServedAsync("after the restart");
    }

    private ServiceProvider BuildController()
    {
        var catalog = Substitute.For<IPipelineMethodCatalog>();
        var method = new PipelineMethodDefinition(TenantId, MethodId, new CkMethodDto
        {
            MethodId = "UpdateFirmware-1",
            Parameters = [new CkMethodParameterDto { Name = "version", ValueType = AttributeValueTypesDto.String }],
            Result = new CkMethodResultDto { ValueType = AttributeValueTypesDto.Integer },
            Execution = new CkMethodExecutionDto { TimeoutSeconds = 5, Handler = CkMethodHandlers.Pipeline }
        });
        catalog.GetPipelineMethods().Returns([method]);
        catalog.Find(TenantId, MethodId).Returns(method);
        catalog.IsTenantEnabled(TenantId).Returns(true);

        var repository = Substitute.For<ICommunicationRepository>();
        repository.GetPipelineByWellKnownNameAsync(TenantId, MethodId).Returns(_ =>
            new RtPipeline { DeploymentState = RtDeploymentStateEnum.Deployed });

        var gate = Substitute.For<ITenantInitializationGate>();
        gate.WhenCompleted.Returns(Task.CompletedTask);

        var services = BaseServices();
        services.AddDistributionEventHub(c =>
        {
            c.UniqueServiceAddress = "communication-controller";
            c.AutomaticallyStartBusDuringStartup = false;
            c.AddPipelineMethodDiscovery();
        });
        services.AddPipelineMethodHandler(new ConfigurationBuilder().Build());
        _sends.DecorateEventHubService(services);
        services.Configure<PipelineMethodOptions>(o =>
        {
            o.HeartbeatInterval = Interval;
            o.Ttl = Interval * 3;
        });
        // the stores and the pipeline runtime are played; the host, its loop and the bus are real
        services.AddSingleton(catalog);
        services.AddSingleton(repository);
        services.AddSingleton(_invoker);
        services.AddSingleton(gate);
        return services.BuildServiceProvider();
    }

    private ServiceProvider BuildCaller()
    {
        var services = BaseServices();
        services.AddSingleton(_received);
        services.AddDistributionEventHub(c =>
        {
            c.UniqueServiceAddress = "Caller";
            c.AutomaticallyStartBusDuringStartup = false;
            c.AddCkMethodHandlerRegistryFeed();
            c.AddBroadcastEventConsumer<AnnouncementCapture, CkMethodHandlerAnnounced>();
        });
        services.AddCkMethodDispatcher();
        services.Configure<CkMethodDispatcherOptions>(o => o.RegistryWarmUp = TimeSpan.FromSeconds(2));
        return services.BuildServiceProvider();
    }

    private ServiceCollection BaseServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<DistributionEventHubOptions>(o =>
        {
            o.InstancePrefix = _prefix;
            o.BrokerHost = _broker.Hostname;
            o.BrokerPort = (ushort)_port;
            o.BrokerUser = "guest";
            o.BrokerPassword = "guest";
        });
        return services;
    }

    private static async Task StartAsync(ServiceProvider provider)
    {
        await provider.GetRequiredService<IEventHubControl>().StartAsync();
        using var scope = provider.CreateScope();
        foreach (var service in scope.ServiceProvider.GetServices<IAsyncInitializationService>().OrderBy(s => s.Order))
        {
            await service.InitializeAsync();
        }
    }

    private Task<CkMethodResponse> CallAsync() =>
        _caller!.GetRequiredService<ICkMethodDispatcher>().InvokeAsync(new CkMethodRequest(TenantId)
        {
            InvocationId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            MethodId = MethodId,
            CkTypeId = "Acme.Assets/Device",
            TargetRtId = "65f0c0ffee0000000000dead",
            ParametersJson = "{\"version\":\"1.2.3\"}",
            DeadlineUtc = DateTime.UtcNow.AddSeconds(10)
        }, TestContext.Current.CancellationToken);

    /// <summary>
    ///     Calls the method until a call is served, as a caller does after an outage. Right after the announcement the
    ///     method's queue may not be bound again yet: the broker returns that call and the dispatcher refuses it and asks
    ///     the handlers to announce again. A call must be served within <see cref="ServedWithin" /> of the announcement.
    /// </summary>
    private async Task CallUntilServedAsync(string when)
    {
        var since = DateTime.UtcNow;
        var attempts = new List<string>();
        while (true)
        {
            var response = await CallAsync();
            var at = (DateTime.UtcNow - since).TotalSeconds;
            if (response.Success)
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"Called {when} after {at:F1} s; refused before: {(attempts.Count == 0 ? "none" : string.Join("; ", attempts))}");
                return;
            }

            var reason = response.Error?.Parameters.GetValueOrDefault(CkMethodErrorParameters.Reason);
            attempts.Add($"{at:F1} s {response.Error?.Code} ({reason})");
            DateTime.UtcNow.Should().BeBefore(since + ServedWithin,
                $"the method must be called again {when} without a restart; refused: {string.Join("; ", attempts)}");
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        }
    }

    private async Task WaitForNewAnnouncementAsync(string when)
    {
        // Announcements received before this moment do not count, however late they were written.
        var since = DateTime.UtcNow;
        var deadline = since + Patience;
        while (!_received.Any(t => t > since))
        {
            DateTime.UtcNow.Should().BeBefore(deadline,
                $"the controller must announce its pipeline method {when} within {Patience}; sends: {_sends.Describe()}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Announced {when} after {(DateTime.UtcNow - since).TotalSeconds:F1} s. {_sends.Describe()}");
    }

    private async Task ControlAsync(params string[] arguments)
    {
        var result = await _broker.ExecAsync(["rabbitmqctl", .. arguments]);
        result.ExitCode.Should().Be(0, $"'rabbitmqctl {arguments[0]}' failed in the broker container: {result.Stderr}");
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Notes the arrival of every announcement of the controller at the caller.</summary>
    private sealed class AnnouncementCapture(ConcurrentQueue<DateTime> received)
        : IDistributedConsumer<CkMethodHandlerAnnounced>
    {
        public Task ConsumeAsync(IDistributedContext<CkMethodHandlerAnnounced> context)
        {
            if (context.Message.ServiceName == PipelineMethodHandlerInstance.ServiceName)
            {
                received.Enqueue(DateTime.UtcNow);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    ///     Follows every announcement on its way to the broker and can break the broker right before one leaves. It sits in
    ///     front of the event hub service of the controller host, so it sees the announcement whatever transport carries it.
    /// </summary>
    private sealed class AnnouncementSends : IDistributionEventHubService
    {
        private readonly ConcurrentDictionary<Guid, (DateTime Started, string State)> _sends = new();
        private IDistributionEventHubService _inner = null!;
        private Func<Task>? _interception;
        private Guid? _interceptedId;

        public string? InterceptedState =>
            _interceptedId is { } id && _sends.TryGetValue(id, out var send) ? send.State : null;

        /// <summary>Puts this observer in front of the hub service the registration of the host created.</summary>
        public void DecorateEventHubService(ServiceCollection services)
        {
            var descriptor = services.Last(d => d.ServiceType == typeof(IDistributionEventHubService));
            services.Remove(descriptor);
            services.AddSingleton<IDistributionEventHubService>(provider =>
            {
                _inner = (IDistributionEventHubService)ActivatorUtilities.CreateInstance(provider,
                    descriptor.ImplementationType!);
                return this;
            });
        }

        /// <summary>Completes when the next announcement has started and <paramref name="action" /> has run.</summary>
        public async Task InterceptNextAsync(Func<Task> action)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _interception, async () =>
            {
                await action();
                done.TrySetResult();
            });
            await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        public string Describe()
        {
            var sends = _sends.Values.OrderBy(s => s.Started).ToList();
            return $"{sends.Count} started, {sends.Count(s => s.State == "sent")} sent; " +
                   string.Join("; ", sends.TakeLast(3).Select(s =>
                       $"started {(DateTime.UtcNow - s.Started).TotalSeconds:F0} s ago: {s.State}"));
        }

        public async Task PublishAsync<T>(T message, CancellationToken? cancellationToken = null) where T : class
        {
            if (message is not CkMethodHandlerAnnounced announcement)
            {
                await _inner.PublishAsync(message, cancellationToken).ConfigureAwait(false);
                return;
            }

            var id = announcement.CorrelationId;
            _sends[id] = (DateTime.UtcNow, "not completed");
            try
            {
                if (Interlocked.Exchange(ref _interception, null) is { } action)
                {
                    _interceptedId = id;
                    await action().ConfigureAwait(false);
                }

                await _inner.PublishAsync(message, cancellationToken).ConfigureAwait(false);
                _sends[id] = _sends[id] with { State = "sent" };
            }
            catch (Exception e)
            {
                _sends[id] = _sends[id] with { State = $"failed ({e.GetType().Name})" };
                throw;
            }
        }

        public Task<Task> SendAsync<T>(Uri address, T message, CancellationToken? cancellationToken = null)
            where T : class => _inner.SendAsync(address, message, cancellationToken);

        public Task ScheduleRecurringSendAsync<T>(T message, string destinationQueueAddress,
            RecurringSchedulingOptions recurringSchedulingOptions) where T : class =>
            _inner.ScheduleRecurringSendAsync(message, destinationQueueAddress, recurringSchedulingOptions);

        public Task CancelScheduledRecurringSendAsync(string scheduleId, string scheduleGroup) =>
            _inner.CancelScheduledRecurringSendAsync(scheduleId, scheduleGroup);

        public Task SendToExchangeAsync<T>(string exchangeName, string routingKey, T message,
            CancellationToken? cancellationToken = null) where T : class =>
            _inner.SendToExchangeAsync(exchangeName, routingKey, message, cancellationToken);

        public Task<TResponse> GetCommandResponseAsync<TRequest, TResponse>(string commandAddress, TRequest request,
            CancellationToken cancellationToken = default, TimeSpan? timeout = default)
            where TRequest : class where TResponse : class =>
            _inner.GetCommandResponseAsync<TRequest, TResponse>(commandAddress, request, cancellationToken, timeout);

        public Task<TResponse> GetCommandResponseAsync<TRequest, TResponse>(string commandAddress, TRequest request,
            CommandSendOptions options, CancellationToken cancellationToken = default)
            where TRequest : class where TResponse : class =>
            _inner.GetCommandResponseAsync<TRequest, TResponse>(commandAddress, request, options, cancellationToken);
    }
}
