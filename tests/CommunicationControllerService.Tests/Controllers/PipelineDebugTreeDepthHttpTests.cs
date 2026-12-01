using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Asp.Versioning;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using NSubstitute;
using MvcJsonOptions = Microsoft.AspNetCore.Mvc.JsonOptions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Controllers;

/// <summary>
///     The debug tree route (<c>GET {tenantId}/v1/pipelineDebug/{pipeline}/{execution}</c>) driven through a real
///     TestServer with MVC registered as <c>Program.cs</c> does (<c>AddControllers()</c> without JSON options), so the
///     response goes through the real result executors and the configured serializer options. Every tree level is two
///     JSON levels; the MVC default depth of 32 broke the response at tree level 17 (HTTP 500, truncated body).
/// </summary>
internal class PipelineDebugTreeDepthHttpTests
{
    private const string TenantId = "acme";

    [Test]
    public async Task Harness_MvcDefaultDepthCannotSerialiseASeventeenLevelChain()
    {
        // Proves the host below really carries the MVC default limit the fix works around.
        await using var host = await DebugTreeHost.StartAsync(Chain(17));

        var mvcOptions = host.Services.GetRequiredService<IOptions<MvcJsonOptions>>().Value.JsonSerializerOptions;

        await Assert.That(mvcOptions.MaxDepth).IsEqualTo(32);
        await Assert.That(() => JsonSerializer.SerializeToUtf8Bytes(Chain(17), mvcOptions)).Throws<JsonException>();
    }

    [Test]
    public async Task SeventeenLevelChain_Returns200WithTheCompleteTree()
    {
        await using var host = await DebugTreeHost.StartAsync(Chain(17));

        var (response, body) = await host.GetTreeAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await AssertCompleteJsonAsync(response, body);
        await Assert.That(ChainLength(body)).IsEqualTo(17);
    }

    [Test]
    public async Task HundredLevelChain_Returns200WithTheCompleteTree()
    {
        await using var host = await DebugTreeHost.StartAsync(Chain(100));

        var (response, body) = await host.GetTreeAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await AssertCompleteJsonAsync(response, body);
        await Assert.That(ChainLength(body)).IsEqualTo(100);
    }

    [Test]
    public async Task ChainDeeperThanTheLimit_Returns500WithACompleteErrorBody_AndLogsOnce()
    {
        // 200 tree levels = 400 JSON levels, above PipelineDebugController.DebugTreeMaxDepth.
        await using var host = await DebugTreeHost.StartAsync(Chain(200));

        var (response, body) = await host.GetTreeAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await AssertCompleteJsonAsync(response, body);
        using var json = JsonDocument.Parse(body);
        var message = json.RootElement.GetProperty("errorMessage").GetString();
        await Assert.That(message).IsNotNull();
        await Assert.That(message!).Contains(PipelineDebugController.DebugTreeMaxDepth.ToString());

        var errors = host.Logs.Collector.GetSnapshot().Where(r => r.Level >= LogLevel.Error).ToList();
        await Assert.That(errors.Count).IsEqualTo(1);
        await Assert.That(errors[0].Exception).IsTypeOf<JsonException>();
    }

    [Test]
    public async Task ResponseShape_IsTheMvcShape()
    {
        // Property names, casing and escaping stay those of the MVC output formatter: camelCase, nulls written,
        // HTML-sensitive characters not escaped (the formatter's relaxed encoder).
        var tree = new List<DebugPointNode>
        {
            new()
            {
                NodeId = "root", SequenceNumber = 0, Name = "root", FullPath = new NodePath("root"),
                Description = "a&b <c> 'd'",
                Children =
                [
                    new DebugPointNode
                    {
                        NodeId = "root/child", SequenceNumber = 1, Name = "child", FullPath = new NodePath("root/child")
                    }
                ]
            }
        };
        await using var host = await DebugTreeHost.StartAsync(tree);

        var (response, body) = await host.GetTreeAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        await Assert.That(response.Content.Headers.ContentType!.CharSet).IsEqualTo("utf-8");
        const string expected =
            "[{\"nodeId\":\"root\",\"sequenceNumber\":0,\"fullPath\":\"root\",\"name\":\"root\",\"description\":\"a&b <c> 'd'\"," +
            "\"children\":[{\"nodeId\":\"root/child\",\"sequenceNumber\":1,\"fullPath\":\"root/child\",\"name\":\"child\"," +
            "\"description\":null,\"children\":null}]}]";
        await Assert.That(body).IsEqualTo(expected);

        // The same bytes the host's MVC output formatter writes (its effective options) for a tree it can handle.
        var formatter = host.Services.GetRequiredService<IOptions<MvcOptions>>().Value.OutputFormatters
            .OfType<SystemTextJsonOutputFormatter>().Single();
        await Assert.That(body).IsEqualTo(JsonSerializer.Serialize(tree, formatter.SerializerOptions));
    }

    [Test]
    public async Task DebugTreeOptions_KeepTheMvcSettings_AndRaiseOnlyTheDepth()
    {
        var mvc = new MvcJsonOptions().JsonSerializerOptions;

        var tree = PipelineDebugController.DebugTreeSerializerOptions(mvc);

        await Assert.That(tree.MaxDepth).IsEqualTo(PipelineDebugController.DebugTreeMaxDepth);
        await Assert.That(tree.PropertyNamingPolicy).IsEqualTo(mvc.PropertyNamingPolicy);
        await Assert.That(mvc.Encoder).IsNull();
        await Assert.That(tree.Encoder).IsEqualTo(JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
        await Assert.That(PipelineDebugController.DebugTreeSerializerOptions(mvc)).IsSameReferenceAs(tree);
    }

    private static async Task AssertCompleteJsonAsync(HttpResponseMessage response, string body)
    {
        await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        var length = response.Content.Headers.ContentLength;
        if (length is not null)
        {
            await Assert.That(length.Value).IsEqualTo(System.Text.Encoding.UTF8.GetByteCount(body));
        }

        using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 1024 });
        await Assert.That(json.RootElement.ValueKind).IsNotEqualTo(JsonValueKind.Undefined);
    }

    private static List<DebugPointNode> Chain(int levels)
    {
        var path = "n0";
        var root = Node(path, 0);
        var current = root;
        for (var i = 1; i < levels; i++)
        {
            path += "/n" + i;
            var child = Node(path, (uint)i);
            current.Children = [child];
            current = child;
        }

        return [root];
    }

    private static DebugPointNode Node(string path, uint sequence) =>
        new()
        {
            NodeId = path, SequenceNumber = sequence, Name = path[(path.LastIndexOf('/') + 1)..],
            FullPath = new NodePath(path)
        };

    private static int ChainLength(string body)
    {
        using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 1024 });
        var levels = 0;
        var nodes = json.RootElement;
        while (nodes.ValueKind == JsonValueKind.Array && nodes.GetArrayLength() == 1)
        {
            levels++;
            var node = nodes[0];
            if (node.GetProperty("nodeId").GetString()!.Split('/').Length != levels)
            {
                return -1;
            }

            nodes = node.GetProperty("children");
        }

        return levels;
    }

    /// <summary>
    ///     TestServer with only <see cref="PipelineDebugController" /> as controller, MVC as <c>Program.cs</c> registers
    ///     it, the tenant route constraint and API versioning. Authentication and authorization are not part of this
    ///     test: a stand-in scheme authenticates every request and every policy name resolves to an allow-all policy.
    /// </summary>
    private sealed class DebugTreeHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private DebugTreeHost(WebApplication app, HttpClient client, FakeLogger<PipelineDebugController> logs)
        {
            _app = app;
            _client = client;
            Logs = logs;
        }

        public FakeLogger<PipelineDebugController> Logs { get; }

        public IServiceProvider Services => _app.Services;

        public static async Task<DebugTreeHost> StartAsync(IEnumerable<DebugPointNode> tree)
        {
            var debugService = Substitute.For<IPipelineDebugService>();
            debugService.GetPipelineExecutionDebugPointNodesAsync(Arg.Any<string>(), Arg.Any<RtEntityId>(),
                Arg.Any<Guid>()).Returns(Task.FromResult(tree));
            var logs = new FakeLogger<PipelineDebugController>();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(debugService);
            builder.Services.AddSingleton(Substitute.For<ICommunicationRepository>());
            builder.Services.AddSingleton<ILogger<PipelineDebugController>>(logs);
            builder.Services.AddOctoTenantIdRouteConstraint();
            builder.Services.AddAuthentication(AllowAllHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, AllowAllHandler>(AllowAllHandler.SchemeName, _ => { });
            builder.Services.AddSingleton<IAuthorizationPolicyProvider, AllowAllPolicyProvider>();
            builder.Services.AddControllers()
                .ConfigureApplicationPartManager(manager =>
                {
                    manager.ApplicationParts.Clear();
                    manager.ApplicationParts.Add(new AssemblyPart(typeof(PipelineDebugController).Assembly));
                    foreach (var provider in manager.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                    {
                        manager.FeatureProviders.Remove(provider);
                    }

                    manager.FeatureProviders.Add(new OnlyPipelineDebugController());
                });
            builder.Services.AddApiVersioning().AddMvc();

            var app = builder.Build();
            app.MapControllers();
            await app.StartAsync();
            return new DebugTreeHost(app, app.GetTestClient(), logs);
        }

        public async Task<(HttpResponseMessage response, string body)> GetTreeAsync()
        {
            var pipeline = new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, OctoObjectId.GenerateNewId());
            var path = $"/{TenantId}/v1/pipelineDebug/{Uri.EscapeDataString(pipeline.ToString())}/{Guid.NewGuid()}";
            var response = await _client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();
            return (response, body);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        private sealed class AllowAllHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
        {
            public const string SchemeName = "Bearer";

            protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
                Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                    new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user-1")], SchemeName)), SchemeName)));
        }

        private sealed class AllowAllPolicyProvider : IAuthorizationPolicyProvider
        {
            private static readonly AuthorizationPolicy AllowAll =
                new AuthorizationPolicyBuilder().RequireAssertion(_ => true).Build();

            public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => Task.FromResult(AllowAll);

            public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => Task.FromResult<AuthorizationPolicy?>(null);

            public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName) =>
                Task.FromResult<AuthorizationPolicy?>(AllowAll);
        }

        private sealed class OnlyPipelineDebugController : ControllerFeatureProvider
        {
            protected override bool IsController(System.Reflection.TypeInfo typeInfo) =>
                typeInfo.AsType() == typeof(PipelineDebugController);
        }
    }
}
