using System.Reflection;
using System.Text;
using System.Text.Json;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;

/// <summary>
///     AB#5701 / AB#9387: fail-closed check of the optional selection body of REST <c>POST PipelineTrigger/deploy</c> and
///     <c>/undeploy</c>, before model binding. Model binding ignores unknown members, so a misspelled member
///     (<c>{"triggerIds":[...]}</c>) would bind to a selection without any member, and that would act on every trigger of the
///     tenant. The only way to act on every trigger is a request <b>without a body</b>; this guard answers 400 for
///     <list type="bullet">
///         <item>a body that is not valid JSON or not a JSON object (<c>null</c>, an array, a string, ...),</item>
///         <item>a member that <see cref="PipelineTriggerSelectionDto" /> does not have (names compare case-insensitively, as
///         model binding does),</item>
///         <item>an object that sets no member to a value (<c>{}</c>, all members <c>null</c>).</item>
///     </list>
///     A body that passes is handed to model binding unchanged (the request body is buffered and rewound).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PipelineTriggerSelectionBodyGuardAttribute : Attribute, IAsyncResourceFilter
{
    /// <summary>The names of the members of <see cref="PipelineTriggerSelectionDto" /> (case-insensitive).</summary>
    internal static readonly IReadOnlySet<string> KnownMembers = typeof(PipelineTriggerSelectionDto)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Select(p => p.Name)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal const string NotAnObjectMessage =
        "The selection body must be a JSON object with one of triggerRtIds, pipelineRtId or dataFlowRtId. To act on every " +
        "trigger of the tenant, send the request without a body.";

    internal const string UnknownMemberMessage =
        "The selection body has a member other than triggerRtIds, pipelineRtId and dataFlowRtId; nothing was changed. To " +
        "act on every trigger of the tenant, send the request without a body.";

    internal const string NoMemberMessage =
        "The selection body sets none of triggerRtIds, pipelineRtId and dataFlowRtId; nothing was changed. To act on every " +
        "trigger of the tenant, send the request without a body.";

    /// <inheritdoc />
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        request.EnableBuffering();
        string body;
        // An encoding without preamble: StreamReader would otherwise drop a leading byte order mark silently, and a body that
        // is only a BOM would read as "no body", the tenant-wide call.
        using (var reader = new StreamReader(request.Body, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false,
                   bufferSize: 4096, leaveOpen: true))
        {
            body = await reader.ReadToEndAsync(context.HttpContext.RequestAborted);
        }

        request.Body.Position = 0;

        // No body at all (no byte, whatever Content-Length says): the documented way to act on every trigger of the tenant.
        if (body.Length == 0)
        {
            await next();
            return;
        }

        // A leading BOM is allowed before a selection; a body that is only a BOM is no JSON object (Check refuses "").
        var refusal = Check(body.TrimStart('﻿'));
        if (refusal is not null)
        {
            context.Result = new BadRequestObjectResult(new ErrorResponse { ErrorMessage = refusal });
            return;
        }

        await next();
    }

    /// <summary>The refusal text for a non-empty body, or <c>null</c> when the body is a selection model binding may read.</summary>
    internal static string? Check(string body)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return NotAnObjectMessage;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return NotAnObjectMessage;
            }

            var setsAMember = false;
            foreach (var member in document.RootElement.EnumerateObject())
            {
                if (!KnownMembers.Contains(member.Name))
                {
                    return UnknownMemberMessage;
                }

                setsAMember |= member.Value.ValueKind != JsonValueKind.Null;
            }

            return setsAMember ? null : NoMemberMessage;
        }
    }
}
