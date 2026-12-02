using System.Text.Json.Nodes;
using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Methods.PipelineMethodTestSupport;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Methods;

/// <summary>
///     AB#6879: a method with <c>handler: pipeline</c> is executed by its pipeline and the pipeline's execution
///     outcome becomes the method envelope. The pipeline runtime itself runs in the adapter; these tests play the
///     adapter's part by writing the execution the way the adapter hub does (status, OutputData).
/// </summary>
internal class PipelineMethodInvokerTests
{
    private readonly IPipelineMethodCatalog _catalog = Substitute.For<IPipelineMethodCatalog>();
    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly ITriggerManagementService _trigger = Substitute.For<ITriggerManagementService>();
    private readonly CapturingLogger<PipelineMethodInvoker> _logger = new();
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset FakeStart = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    ///     The invoker's clock. It moves only when a test advances it, so no deadline passes while a test runs unless
    ///     the test lets it.
    /// </summary>
    private readonly FakeTimeProvider _clock = new(FakeStart);

    private readonly IOptions<PipelineMethodOptions> _options = Options.Create(new PipelineMethodOptions
    {
        PollInterval = TimeSpan.Zero, MaxPollInterval = TimeSpan.Zero
    });
    private readonly PipelineMethodHandlerInstance _instance;
    private readonly PipelineMethodInvoker _invoker;
    private readonly Guid _executionId = Guid.NewGuid();
    private readonly RtPipeline _pipeline = RtEntityCreator.CreatePipeline();

    public PipelineMethodInvokerTests()
    {
        _instance = new PipelineMethodHandlerInstance(_options, _clock);
        _invoker = CreateInvoker(_clock);

        _catalog.IsTenantEnabled(TenantId).Returns(true);
        ArrangeMethod(Method());
        _repository.GetPipelineByWellKnownNameAsync(TenantId, MethodId).Returns(_pipeline);
        _trigger.StartExecutePipelineAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<ExecutePipelineCaller?>(), Arg.Any<string?>(),
                Arg.Any<RtPipelineTriggerTypeEnum>(), Arg.Any<ExecutePipelineMethodInvocation?>())
            .Returns(_ => Task.FromResult(new PipelineExecutionDataDto { Id = _executionId, DateTime = DateTime.UtcNow }));
    }

    private PipelineMethodInvoker CreateInvoker(TimeProvider timeProvider,
        IOptions<PipelineMethodOptions>? options = null)
    {
        var services = new ServiceCollection().AddSingleton(_trigger).BuildServiceProvider();
        return new PipelineMethodInvoker(_catalog, _repository, services, _instance, options ?? _options,
            timeProvider, Kit.Validator, _logger);
    }

    /// <summary>A request whose deadline is <paramref name="deadlineSeconds" /> after the fake clock's now.</summary>
    private CkMethodRequest Request(string parametersJson = "{\"version\":\"1.2.3\"}", int deadlineSeconds = 5,
        string? token = ValidToken, Guid? invocationId = null, string methodId = MethodId) =>
        PipelineMethodTestSupport.Request(parametersJson, deadlineSeconds, token, invocationId, methodId) with
        {
            DeadlineUtc = _clock.GetUtcNow().UtcDateTime.AddSeconds(deadlineSeconds)
        };

    private void ArrangeMethod(PipelineMethodDefinition method) => _catalog.Find(TenantId, MethodId).Returns(method);

    /// <summary>The adapter reports the execution: first nothing (not yet written), then Running, then the end.</summary>
    private void ArrangeExecution(RtPipelineExecutionStatusEnum finalStatus, string? output, string? error = null,
        int runningPolls = 2, RtPipelineExecutionFailureKindEnum? failureKind = null)
    {
        var polls = 0;
        _repository.GetPipelineExecutionAsync(TenantId, _executionId.ToString()).Returns(_ =>
        {
            polls++;
            if (polls == 1)
            {
                return Task.FromResult<RtPipelineExecution?>(null);
            }

            var execution = RtEntityCreator.CreatePipelineExecution(_executionId.ToString(),
                polls <= runningPolls ? RtPipelineExecutionStatusEnum.Running : finalStatus);
            if (polls > runningPolls)
            {
                execution.OutputData = output;
                execution.ErrorMessage = error;
                execution.FailureKind = failureKind;
            }

            return Task.FromResult<RtPipelineExecution?>(execution);
        });
    }

    [Test]
    public async Task ThePipelineResultIsReturnedAsTheBareValue()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Completed, "{\"value\": 7}");
        var request = Request();

        var response = await _invoker.InvokeAsync(request);

        await Assert.That(response.Success).IsTrue();
        await Assert.That(response.ResultJson).IsEqualTo("7");
        await Assert.That(response.InvocationId).IsEqualTo(request.InvocationId);
        await Assert.That(response.HandlerInstanceId).IsEqualTo(_instance.InstanceId);
    }

    [Test]
    public async Task TheMethodParametersTargetAndMethodReachThePipelineAsInput()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Completed, "{\"value\": 1}");
        string? input = null;
        _trigger.StartExecutePipelineAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(), Arg.Do<string?>(i => input = i),
                Arg.Any<bool>(), Arg.Any<ExecutePipelineCaller?>(), Arg.Any<string?>(),
                Arg.Any<RtPipelineTriggerTypeEnum>(), Arg.Any<ExecutePipelineMethodInvocation?>())
            .Returns(_ => Task.FromResult(new PipelineExecutionDataDto { Id = _executionId, DateTime = DateTime.UtcNow }));
        var request = Request("{\"version\":\"2.0\",\"force\":true}");

        await _invoker.InvokeAsync(request);

        var json = JsonNode.Parse(input!)!;
        await Assert.That(json["parameters"]!["version"]!.GetValue<string>()).IsEqualTo("2.0");
        await Assert.That(json["parameters"]!["force"]!.GetValue<bool>()).IsTrue();
        await Assert.That(json["target"]!["ckTypeId"]!.GetValue<string>()).IsEqualTo(PipelineMethodTestSupport.CkTypeId);
        await Assert.That(json["target"]!["rtId"]!.GetValue<string>()).IsEqualTo(request.TargetRtId);
        await Assert.That(json["method"]!["id"]!.GetValue<string>()).IsEqualTo(MethodId);
        await Assert.That(json["method"]!["invocationId"]!.GetValue<string>()).IsEqualTo(request.InvocationId.ToString());
    }

    /// <summary>
    ///     AB#7460: the invoker is the only producer of the method-invocation marker. It carries the qualified method id,
    ///     the invocation id and the CK type id of the request it accepted and the RtId of the bound pipeline.
    /// </summary>
    [Test]
    public async Task TheMarkerCarriesMethodInvocationCkTypeAndBoundPipeline()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Completed, "{\"value\": 1}");
        ExecutePipelineMethodInvocation? marker = null;
        _trigger.StartExecutePipelineAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<ExecutePipelineCaller?>(), Arg.Any<string?>(),
                Arg.Any<RtPipelineTriggerTypeEnum>(), Arg.Do<ExecutePipelineMethodInvocation?>(m => marker = m))
            .Returns(_ => Task.FromResult(new PipelineExecutionDataDto { Id = _executionId, DateTime = DateTime.UtcNow }));
        var request = Request();

        await _invoker.InvokeAsync(request);

        await Assert.That(marker).IsNotNull();
        await Assert.That(marker!.MethodId).IsEqualTo(MethodId);
        await Assert.That(marker.InvocationId).IsEqualTo(request.InvocationId);
        await Assert.That(marker.CkTypeId).IsEqualTo(PipelineMethodTestSupport.CkTypeId);
        await Assert.That(marker.PipelineRtId).IsEqualTo(_pipeline.RtId.ToString());
    }

    [Test]
    public async Task ThePipelineRunsAsTheCallerAndGetsTheForwardedToken()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Completed, "{\"value\": 1}");
        ExecutePipelineCaller? caller = null;
        string? token = null;
        string? tenant = null;
        OctoObjectId? pipelineId = null;
        _trigger.StartExecutePipelineAsync(Arg.Do<string>(t => tenant = t), Arg.Do<OctoObjectId>(p => pipelineId = p),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Do<ExecutePipelineCaller?>(c => caller = c),
                Arg.Do<string?>(t => token = t), Arg.Any<RtPipelineTriggerTypeEnum>(), Arg.Any<ExecutePipelineMethodInvocation?>())
            .Returns(_ => Task.FromResult(new PipelineExecutionDataDto { Id = _executionId, DateTime = DateTime.UtcNow }));

        await _invoker.InvokeAsync(Request());

        await Assert.That(tenant).IsEqualTo(TenantId);
        await Assert.That(pipelineId).IsEqualTo(_pipeline.RtId);
        // the identity of the validated token, not the forged Caller member of the request (user-42, TenantAdmin)
        await Assert.That(caller!.SubjectId).IsEqualTo(CallerTokenKit.TokenSubject);
        await Assert.That(caller.TenantId).IsEqualTo(TenantId);
        await Assert.That(caller.Name).IsNull();
        await Assert.That(caller.Roles).Contains("Reporting");
        await Assert.That(caller.Roles).DoesNotContain("TenantAdmin");
        // validated here, like a bearer request of the HTTP API: strong
        await Assert.That(caller.TrustLevel).IsEqualTo(2);
        await Assert.That(token).IsEqualTo(Token);
    }

    [Test]
    public async Task ADeclaredErrorOfThePipelineIsTheErrorOfTheMethod()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Completed,
            "{\"error\": {\"code\": \"FIRMWARE_LOCKED\", \"parameters\": {\"reason\": \"maintenance window\"}}}");

        var response = await _invoker.InvokeAsync(Request());

        await Assert.That(response.Success).IsFalse();
        await Assert.That(response.Error!.Code).IsEqualTo("FIRMWARE_LOCKED");
        await Assert.That(response.Error.Parameters["reason"]).IsEqualTo("maintenance window");
    }

    [Test]
    public async Task AFailingPipelineIsHandlerFailedWithACorrelationIdAndItsMessageStaysInTheLog()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Failed, null, "Node ApplyChanges failed: duplicate key 'abc'");
        var request = Request();

        var response = await _invoker.InvokeAsync(request);

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodHandlerFailed);
        await Assert.That(response.Error.Parameters["correlationId"]).IsEqualTo(request.InvocationId.ToString());
        await Assert.That(response.Error.Parameters.Values.Any(v => v.Contains("duplicate key"))).IsFalse();
        await Assert.That(_logger.All).Contains("duplicate key 'abc'");
        await Assert.That(_logger.All).Contains(request.InvocationId.ToString());
    }

    /// <summary>
    ///     AB#8037, rule R3: the adapter reported that the pipeline failed on a write the database did not acknowledge; the
    ///     caller gets METHOD_OUTCOME_UNKNOWN with the correlation id, and the error text stays in the log.
    /// </summary>
    [Test]
    public async Task APipelineThatFailedOnAnUnacknowledgedWriteIsOutcomeUnknownWithACorrelationId()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Failed, null,
            "Node ApplyChanges failed: waiting for replication timed out",
            failureKind: RtPipelineExecutionFailureKindEnum.OutcomeUnknown);
        var request = Request();

        var response = await _invoker.InvokeAsync(request);

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodOutcomeUnknown);
        await Assert.That(response.Error.Parameters["correlationId"]).IsEqualTo(request.InvocationId.ToString());
        await Assert.That(response.Error.Parameters.Values.Any(v => v.Contains("replication"))).IsFalse();
        await Assert.That(_logger.All).Contains("waiting for replication timed out");
    }

    /// <summary>
    ///     AB#8037: no free-text markers - the same error text without the structured kind stays METHOD_HANDLER_FAILED.
    /// </summary>
    [Test]
    public async Task AWriteConcernErrorTextWithoutTheStructuredKindStaysHandlerFailed()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Failed, null,
            "Node ApplyChanges failed: waiting for replication timed out");

        var response = await _invoker.InvokeAsync(Request());

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodHandlerFailed);
    }

    [Test]
    public async Task APipelineThatOutlivesTheDeadlineIsAMethodTimeout()
    {
        var deadline = TimeSpan.FromSeconds(1);
        var justBeforeDeadline = deadline - TimeSpan.FromMilliseconds(1);
        var fakeClock = new FakeTimeProvider(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var recordingClock = new TimerRecordingTimeProvider(fakeClock);
        var pollWithoutDelay = Options.Create(new PipelineMethodOptions
        {
            PollInterval = TimeSpan.Zero, MaxPollInterval = TimeSpan.Zero
        });
        var invoker = CreateInvoker(recordingClock, pollWithoutDelay);
        var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPollResult =
            new TaskCompletionSource<RtPipelineExecution?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterPollResult =
            new TaskCompletionSource<RtPipelineExecution?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollCount = 0;
        _repository.GetPipelineExecutionAsync(TenantId, _executionId.ToString()).Returns(_ =>
        {
            pollCount++;
            if (pollCount == 1)
            {
                firstPoll.TrySetResult();
                return firstPollResult.Task;
            }

            secondPoll.TrySetResult();
            return laterPollResult.Task;
        });
        var request = Request() with { DeadlineUtc = fakeClock.GetUtcNow().UtcDateTime.Add(deadline) };

        var invocation = invoker.InvokeAsync(request);
        await firstPoll.Task.WaitAsync(HangGuard);
        fakeClock.Advance(justBeforeDeadline);
        firstPollResult.SetResult(RtEntityCreator.CreatePipelineExecution(_executionId.ToString()));
        await secondPoll.Task.WaitAsync(HangGuard);
        await Assert.That(invocation.IsCompleted).IsFalse()
            .Because("the invoker must still be polling 1 ms before the deadline");
        await Assert.That(recordingClock.CreatedTimerDueTimes).Contains(deadline)
            .Because("the deadline must be a timer on the fake clock, not on the wall clock");
        fakeClock.Advance(deadline - justBeforeDeadline);
        var response = await invocation.WaitAsync(HangGuard);

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodTimeout);
        await Assert.That(response.Error.Parameters["timeoutSeconds"]).IsEqualTo("5");
        await Assert.That(_logger.All).Contains("may still finish");
    }

    [Test]
    public async Task ARequestThatArrivesAfterItsDeadlineIsNotExecuted()
    {
        var response = await _invoker.InvokeAsync(Request(deadlineSeconds: -1));

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodTimeout);
        await _trigger.DidNotReceiveWithAnyArgs().StartExecutePipelineAsync(default!, default!, default);
    }

    [Test]
    public async Task ADeadlineThatPassesDuringThePipelineLookupIsAMethodTimeoutAndNothingIsStarted()
    {
        // a slow store with a short deadline: the call must neither throw nor start the pipeline
        _repository.GetPipelineByWellKnownNameAsync(TenantId, MethodId).Returns(_ =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(400));
            return Task.FromResult<RtPipeline?>(_pipeline);
        });
        var request = Request() with { DeadlineUtc = _clock.GetUtcNow().UtcDateTime.AddMilliseconds(150) };

        var response = await _invoker.InvokeAsync(request);

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodTimeout);
        await Assert.That(response.Error.Parameters["timeoutSeconds"]).IsEqualTo("5");
        await _trigger.DidNotReceiveWithAnyArgs().StartExecutePipelineAsync(default!, default!, default);
    }

    [Test]
    public async Task WithoutADeployedPipelineTheAnswerIsHandlerNotAvailableAtOnce()
    {
        _repository.GetPipelineByWellKnownNameAsync(TenantId, MethodId).Returns((RtPipeline?)null);

        // the fake clock never reaches the deadline, so an invoker that waited for it would hang here
        var response = await _invoker.InvokeAsync(Request()).WaitAsync(HangGuard);

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodHandlerNotAvailable);
        await Assert.That(response.Error.Parameters["reason"]).IsEqualTo("pipeline-not-deployed");
        await _trigger.DidNotReceiveWithAnyArgs().StartExecutePipelineAsync(default!, default!, default);
        await _repository.DidNotReceiveWithAnyArgs().GetPipelineExecutionAsync(default!, default!);
    }

    [Test]
    public async Task AnUndeployedPipelineIsNotRun()
    {
        _pipeline.DeploymentState = RtDeploymentStateEnum.Undeployed;

        var response = await _invoker.InvokeAsync(Request());

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodHandlerNotAvailable);
        await Assert.That(response.Error.Parameters["reason"]).IsEqualTo("pipeline-not-deployed");
        await _trigger.DidNotReceiveWithAnyArgs().StartExecutePipelineAsync(default!, default!, default);
    }

    [Test]
    public async Task AMethodWithSensitiveParametersIsRefusedAndNeverReachesAPipeline()
    {
        // OD-3, OD-4, OD-9: the pipeline execution stores its input and output.
        ArrangeMethod(Method(sensitiveParameter: true));
        var request = Request("{\"version\":\"1\",\"signingKey\":\"TOP-SECRET-KEY-VALUE\"}");

        var response = await _invoker.InvokeAsync(request);

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodHandlerNotAvailable);
        await Assert.That(response.Error.Parameters["reason"]).IsEqualTo("sensitive-parameters-not-supported");
        await _trigger.DidNotReceiveWithAnyArgs().StartExecutePipelineAsync(default!, default!, default);
        await _repository.DidNotReceiveWithAnyArgs().GetPipelineByWellKnownNameAsync(default!, default!);
        await Assert.That(_logger.All).DoesNotContain("TOP-SECRET-KEY-VALUE");
        await Assert.That(_logger.All).Contains("signingKey");
    }

    [Test]
    public async Task AMethodWithASensitiveResultIsRefusedAndNeverReachesAPipeline()
    {
        // AB#7007: second gate behind compiler rule 134; the pipeline execution stores its output.
        ArrangeMethod(Method(sensitiveResult: true));

        var response = await _invoker.InvokeAsync(Request());

        await Assert.That(response.Success).IsFalse();
        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodHandlerNotAvailable);
        await Assert.That(response.Error.Parameters["reason"]).IsEqualTo("sensitive-result-not-supported");
        await _trigger.DidNotReceiveWithAnyArgs().StartExecutePipelineAsync(default!, default!, default);
        await _repository.DidNotReceiveWithAnyArgs().GetPipelineByWellKnownNameAsync(default!, default!);
    }

    [Test]
    public async Task AMethodWithBothKeepsTheExistingSensitiveParameterToken()
    {
        ArrangeMethod(Method(sensitiveParameter: true, sensitiveResult: true));

        var response = await _invoker.InvokeAsync(Request("{\"version\":\"1\",\"signingKey\":\"x\"}"));

        await Assert.That(response.Error!.Parameters["reason"]).IsEqualTo("sensitive-parameters-not-supported");
    }

    [Test]
    public async Task AResultThatIsNotSensitiveIsStillServed()
    {
        var definition = Method(sensitiveResult: false);

        await Assert.That(definition.RefusalReason).IsNull();
        await Assert.That(definition.HasSensitiveResult).IsFalse();
    }

    [Test]
    public async Task ASecretTypedParameterIsRefusedLikeASensitiveOne()
    {
        var method = Method();
        method.Definition.Parameters!.Add(new CkMethodParameterDto
            { Name = "apiKey", ValueType = AttributeValueTypesDto.Secret });
        ArrangeMethod(method);

        var response = await _invoker.InvokeAsync(Request("{\"version\":\"1\",\"apiKey\":\"x\"}"));

        await Assert.That(response.Error!.Parameters["reason"]).IsEqualTo("sensitive-parameters-not-supported");
    }

    [Test]
    public async Task AMethodThatIsNotPipelineHandledIsNotAnsweredByTheController()
    {
        ArrangeMethod(Method(handler: CkMethodHandlers.Service));

        var response = await _invoker.InvokeAsync(Request());

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodHandlerNotAvailable);
        await Assert.That(response.Error.Parameters["reason"]).IsEqualTo("method-not-pipeline-handled");
        await _trigger.DidNotReceiveWithAnyArgs().StartExecutePipelineAsync(default!, default!, default);
    }

    [Test]
    public async Task AnUnknownTenantOrMethodIsHandlerNotAvailable()
    {
        _catalog.IsTenantEnabled(TenantId).Returns(false);
        var tenantResponse = await _invoker.InvokeAsync(Request());

        _catalog.IsTenantEnabled(TenantId).Returns(true);
        _catalog.Find(TenantId, MethodId).Returns((PipelineMethodDefinition?)null);
        var methodResponse = await _invoker.InvokeAsync(Request());

        await Assert.That(tenantResponse.Error!.Parameters["reason"]).IsEqualTo("tenant-not-enabled");
        await Assert.That(methodResponse.Error!.Parameters["reason"]).IsEqualTo("method-not-pipeline-handled");
    }

    [Test]
    public async Task AMissingRequiredParameterIsAValidationFailureAndTheValueIsNeverEchoed()
    {
        var response = await _invoker.InvokeAsync(Request("{\"force\":true}"));

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodValidationFailed);
        await Assert.That(response.Error.Parameters["field"]).IsEqualTo("version");
        await _trigger.DidNotReceiveWithAnyArgs().StartExecutePipelineAsync(default!, default!, default);
    }

    [Test]
    [Arguments("not json")]
    [Arguments("[1]")]
    public async Task ParametersThatAreNoJsonObjectAreAValidationFailure(string parametersJson)
    {
        var response = await _invoker.InvokeAsync(Request(parametersJson));

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodValidationFailed);
        await Assert.That(response.Error.Parameters["field"]).IsEqualTo("$");
    }

    [Test]
    public async Task AResultThatDoesNotMatchTheResultRecordIsHandlerFailedWithAValidationParameter()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Completed, "{\"value\": \"seven\"}");

        var response = await _invoker.InvokeAsync(Request());

        await Assert.That(response.Success).IsFalse();
        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodHandlerFailed);
        await Assert.That(response.Error.Parameters["field"]).IsEqualTo("value");
        await Assert.That(response.Error.Parameters["reason"]).IsEqualTo("invalid-result");
    }

    [Test]
    public async Task APipelineThatCannotBeStartedIsHandlerNotAvailableAndTheTokenIsNotLogged()
    {
        _trigger.StartExecutePipelineAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<ExecutePipelineCaller?>(), Arg.Any<string?>(),
                Arg.Any<RtPipelineTriggerTypeEnum>(), Arg.Any<ExecutePipelineMethodInvocation?>())
            .Returns<Task<PipelineExecutionDataDto>>(_ =>
                throw new InvalidOperationException($"adapter offline (bearer {Token})"));

        var response = await _invoker.InvokeAsync(Request());

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodHandlerNotAvailable);
        await Assert.That(response.Error.Parameters["reason"]).IsEqualTo("pipeline-start-failed");
        await Assert.That(_logger.All).DoesNotContain(Token);
        await Assert.That(_logger.All).DoesNotContain(CallerTokenKit.PayloadMarker);
    }

    [Test]
    public async Task ATransientStoreErrorWhileWaitingDoesNotFailTheCall()
    {
        var polls = 0;
        _repository.GetPipelineExecutionAsync(TenantId, _executionId.ToString()).Returns(_ =>
        {
            polls++;
            if (polls == 1)
            {
                throw new InvalidOperationException("mongo hiccup");
            }

            var done = RtEntityCreator.CreatePipelineExecution(_executionId.ToString(),
                RtPipelineExecutionStatusEnum.Completed);
            done.OutputData = "{\"value\": 3}";
            return Task.FromResult<RtPipelineExecution?>(done);
        });

        var response = await _invoker.InvokeAsync(Request());

        await Assert.That(response.Success).IsTrue();
        await Assert.That(response.ResultJson).IsEqualTo("3");
    }

    [Test]
    public async Task ANewerWireContractVersionIsNotExecuted()
    {
        var request = Request() with { ContractVersion = CkMethodContract.CurrentVersion + 1 };

        var response = await _invoker.InvokeAsync(request);

        await Assert.That(response.Error!.Code).IsEqualTo(CkMethodErrorCodes.MethodContractVersionUnsupported);
        await _trigger.DidNotReceiveWithAnyArgs().StartExecutePipelineAsync(default!, default!, default);
    }

    [Test]
    public async Task TheCallersOwnCancellationSurfacesAsCancellation()
    {
        using var cts = new CancellationTokenSource();
        _repository.GetPipelineExecutionAsync(TenantId, _executionId.ToString()).Returns(_ =>
        {
            cts.Cancel();
            return Task.FromResult<RtPipelineExecution?>(RtEntityCreator.CreatePipelineExecution(_executionId.ToString()));
        });

        await Assert.That(async () => await _invoker.InvokeAsync(Request(deadlineSeconds: 30), cts.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task NeitherTheTokenNorTheParametersAreEverLogged()
    {
        ArrangeExecution(RtPipelineExecutionStatusEnum.Failed, null, $"boom {Token}");
        var request = Request("{\"version\":\"PARAMETER-VALUE-1234\"}");

        await _invoker.InvokeAsync(request);

        await Assert.That(_logger.All).DoesNotContain(Token);
        await Assert.That(_logger.All).DoesNotContain(CallerTokenKit.PayloadMarker);
        await Assert.That(_logger.All).DoesNotContain("PARAMETER-VALUE-1234");
    }
}
