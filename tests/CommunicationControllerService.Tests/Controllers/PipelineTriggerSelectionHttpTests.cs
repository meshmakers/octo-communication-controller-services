using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Asp.Versioning;
using Duende.IdentityModel;
using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Controllers;

/// <summary>
///     AB#5701 (Tyr, review app on PR 147): REST <c>POST PipelineTrigger/deploy|undeploy</c> through a real MVC pipeline
///     (routing, the body guard, model binding, <c>[ApiController]</c>, the action) with the real
///     <see cref="PipelineTriggerController" />. Abuse cases the guard alone does not decide: a known member of the wrong JSON
///     type (<c>{"pipelineRtId":123}</c>) and duplicate keys whose last value is <c>null</c>. Each answers 400 and the trigger
///     service is never called. Positive controls (a selection, no body) prove the pipeline reaches the service at all.
///     Only the authentication handler and the method facade are stand-ins: the facade runs the action's direct path.
/// </summary>
internal class PipelineTriggerSelectionHttpTests
{
    private const string Id = "65a1f0c2e4b0a1b2c3d4e5f6";

    [Test]
    [Arguments("deploy", """{"pipelineRtId":123}""")]
    [Arguments("undeploy", """{"pipelineRtId":123}""")]
    [Arguments("deploy", """{"triggerRtIds":"65a1f0c2e4b0a1b2c3d4e5f6"}""")]
    [Arguments("undeploy", """{"dataFlowRtId":{"id":"65a1f0c2e4b0a1b2c3d4e5f6"}}""")]
    [Arguments("deploy", """{"triggerRtIds":[1,2]}""")]
    [Arguments("undeploy", """{"pipelineRtId":true}""")]
    public async Task AKnownMemberOfTheWrongJsonType_Is400_AndNoServiceIsCalled(string action, string body)
    {
        await using var host = await TriggerHost.StartAsync();

        var response = await host.PostAsync(action, body);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(host.Trigger.ReceivedCalls()).IsEmpty();
    }

    [Test]
    [Arguments("deploy", """{"pipelineRtId":"65a1f0c2e4b0a1b2c3d4e5f6","pipelineRtId":null}""")]
    [Arguments("undeploy", """{"pipelineRtId":"65a1f0c2e4b0a1b2c3d4e5f6","pipelineRtId":null}""")]
    [Arguments("deploy", """{"triggerRtIds":["65a1f0c2e4b0a1b2c3d4e5f6"],"TRIGGERRTIDS":null}""")]
    [Arguments("undeploy", """{"dataFlowRtId":"65a1f0c2e4b0a1b2c3d4e5f6","dataFlowRtId":null}""")]
    public async Task ADuplicateKeyWhoseLastValueIsNull_Is400_AndNeverActsOnEveryTrigger(string action, string body)
    {
        await using var host = await TriggerHost.StartAsync();

        var response = await host.PostAsync(action, body);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(host.Trigger.ReceivedCalls()).IsEmpty();
    }

    [Test]
    [Arguments("deploy", """{"triggerIds":["65a1f0c2e4b0a1b2c3d4e5f6"]}""")]
    [Arguments("undeploy", "{}")]
    [Arguments("deploy", """{"triggerRtIds":null,"pipelineRtId":null,"dataFlowRtId":null}""")]
    public async Task AChunkedBodyWithoutContentLength_IsCheckedTheSameWay(string action, string body)
    {
        await using var host = await TriggerHost.StartAsync();

        var response = await host.PostAsync(action, body, chunked: true);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(host.Trigger.ReceivedCalls()).IsEmpty();
    }

    [Test]
    [Arguments("deploy")]
    [Arguments("undeploy")]
    public async Task ABodyThatIsOnlyAByteOrderMark_Is400_AndNotTheTenantWideCall(string action)
    {
        await using var host = await TriggerHost.StartAsync();

        var response = await host.PostAsync(action, "﻿");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(host.Trigger.ReceivedCalls()).IsEmpty();
    }

    [Test]
    [Arguments("deploy")]
    [Arguments("undeploy")]
    public async Task ASelection_ReachesTheServiceAsThatSelection(string action)
    {
        await using var host = await TriggerHost.StartAsync();

        var response = await host.PostAsync(action, $$"""{"pipelineRtId":"{{Id}}"}""", chunked: true);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        if (action == "deploy")
        {
            await host.Trigger.Received(1).UpdateScheduleAsync(TriggerHost.Tenant,
                Arg.Is<PipelineTriggerSelection>(s => s.PipelineRtId == Id && s.TriggerRtIds == null && s.DataFlowRtId == null));
        }
        else
        {
            await host.Trigger.Received(1).RemoveScheduleAsync(TriggerHost.Tenant,
                Arg.Is<PipelineTriggerSelection>(s => s.PipelineRtId == Id && s.TriggerRtIds == null && s.DataFlowRtId == null));
        }
    }

    [Test]
    [Arguments("deploy")]
    [Arguments("undeploy")]
    public async Task NoBody_IsTheTenantWideCall(string action)
    {
        await using var host = await TriggerHost.StartAsync();

        var response = await host.PostAsync(action, null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        if (action == "deploy")
        {
            await host.Trigger.Received(1).UpdateScheduleAsync(TriggerHost.Tenant);
        }
        else
        {
            await host.Trigger.Received(1).RemoveScheduleAsync(TriggerHost.Tenant);
        }
    }

    /// <summary>Runs the action's direct path (the method path is covered by CommunicationMethodHostTests).</summary>
    private sealed class DirectFacade : ICommunicationMethodFacade
    {
        public Task<T> ServeAsync<T>(string tenantId, CommunicationMethodCall call, ClaimsPrincipal user,
            string? accessToken, Func<CkMethodResponse, T> map, Func<Task<T>> direct, Func<T, string?> failureOf) =>
            direct();
    }

    private sealed class OnlyTheTriggerController : ControllerFeatureProvider
    {
        protected override bool IsController(System.Reflection.TypeInfo typeInfo) =>
            typeInfo.AsType() == typeof(PipelineTriggerController);
    }

    private sealed class TestBearerHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim("sub", "user-1")], "Bearer");
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class TriggerHost : IAsyncDisposable
    {
        public const string Tenant = "httptenant";
        private readonly WebApplication _app;
        private HttpClient? _client;

        private TriggerHost(WebApplication app, ITriggerManagementService trigger)
        {
            _app = app;
            Trigger = trigger;
        }

        public ITriggerManagementService Trigger { get; }

        public static async Task<TriggerHost> StartAsync()
        {
            var trigger = Substitute.For<ITriggerManagementService>();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddControllers()
                .ConfigureApplicationPartManager(manager =>
                {
                    manager.ApplicationParts.Clear();
                    manager.ApplicationParts.Add(new AssemblyPart(typeof(PipelineTriggerController).Assembly));
                    manager.FeatureProviders.Clear();
                    manager.FeatureProviders.Add(new OnlyTheTriggerController());
                });
            builder.Services.AddApiVersioning(o =>
            {
                o.AssumeDefaultVersionWhenUnspecified = true;
                o.DefaultApiVersion = new ApiVersion(1);
            }).AddMvc();
            builder.Services.AddOctoTenantIdRouteConstraint();
            builder.Services.AddAuthentication(OidcConstants.AuthenticationSchemes.AuthorizationHeaderBearer)
                .AddScheme<AuthenticationSchemeOptions, TestBearerHandler>(
                    OidcConstants.AuthenticationSchemes.AuthorizationHeaderBearer, null);
            builder.Services.AddAuthorization(o => o.AddPolicy(Constants.TenantCommunicationApiReadWritePolicy,
                p => p.RequireAuthenticatedUser()));
            builder.Services.AddSingleton(trigger);
            builder.Services.AddSingleton<ICommunicationMethodFacade, DirectFacade>();

            var app = builder.Build();
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            await app.StartAsync();

            var host = new TriggerHost(app, trigger) { _client = app.GetTestClient() };
            return host;
        }

        public Task<HttpResponseMessage> PostAsync(string action, string? body, bool chunked = false)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/{Tenant}/v1/PipelineTrigger/{action}");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer not-a-real-token");
            if (body != null)
            {
                HttpContent content = chunked
                    ? new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body)))
                    : new ByteArrayContent(Encoding.UTF8.GetBytes(body));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                if (chunked)
                {
                    request.Headers.TransferEncodingChunked = true;
                }

                request.Content = content;
            }

            return _client!.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
