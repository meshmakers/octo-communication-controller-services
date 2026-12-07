using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;

/// <summary>
///     Connection gate of <c>/operatorHub</c> (AB#5059).
/// </summary>
/// <remarks>
///     <para>
///         🔴 AB#10133: the scope alone admits every tenant client. After the scope check the filter resolves the
///         connection's operator identity (<see cref="OperatorHubIdentityGuard" />), stores it in the connection's
///         <c>Items</c> for the hub's site binding, and refuses a connection without one when
///         <see cref="Options.OperatorHubIdentityOptions.Mode" /> is <c>Enforce</c>. See
///         <c>docs/hub-authorization-gates.md</c>.
///     </para>
///     Applies <see cref="Constants.SystemCommunicationApiPolicy" /> — the policy the service's own
///     <c>system/v{version}</c> routes already use — to every incoming operator connection. Why that
///     policy and not a new one: the hub is not tenant-scoped (one operator process, one connection,
///     any number of tenants and pools), and everything it does — claiming pools, reporting deploy and
///     scale outcomes, receiving tenant lifecycle events — is a system-level write. That is exactly
///     what <c>SystemCommunicationApiPolicy</c> describes (<c>RequireClaim(scope, octo_api)</c>).
///     <para>
///         🔴 It runs in <see cref="OperatorHubAuthorizationMode.LogOnly" /> by default. It was written
///         when the SDK sent the literal string <c>"Bearer your-access-token"</c>; AB#5062 has since
///         replaced that with an <c>AccessTokenProvider</c> and given the operator an
///         <c>OperatorAccessTokenService</c> that fills it, so the precondition named in
///         <see cref="OperatorHubAuthorizationOptions" /> may no longer hold. Whether this hub can be
///         armed is AB#5062's question — read the <c>LogOnly</c> inventory of an environment before
///         answering it there.
///     </para>
///     <para>
///         Registered per hub via <c>AddHubOptions&lt;OperatorHub&gt;</c> in <c>Program.cs</c>, not
///         globally: <c>AdapterHub</c> is tenant-addressed and needs a tenant-binding check this filter
///         does not make, plus its own consumer inventory. It has its own gate since AB#5063 — see
///         <see cref="AdapterHubAuthorizationFilter" />.
///     </para>
///     <para>
///         The filter resolves its dependencies from the connection's own
///         <see cref="HubLifetimeContext.ServiceProvider" /> rather than through its constructor,
///         because SignalR caches filter instances for the lifetime of the host while
///         <c>IAuthorizationService</c> is transient. Reading the caller — the principal fallback and
///         the shape of the inventory line — lives in <see cref="HubConnectionPrincipal" />, shared
///         with the adapter gate.
///     </para>
/// </remarks>
internal class OperatorHubAuthorizationFilter : IHubFilter
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var options = context.ServiceProvider
            .GetRequiredService<IOptions<OperatorHubAuthorizationOptions>>().Value;
        var enforcing = options.Mode == OperatorHubAuthorizationMode.Enforce;
        var authorizationService = context.ServiceProvider.GetRequiredService<IAuthorizationService>();
        // A missing or unresolvable metrics registration must cost the counter, never the
        // connection. Program_RegistersTheDecisionMetrics pins the registration.
        var metrics = HubAuthorizationMetrics.TryResolve(context.ServiceProvider);

        var user = await HubConnectionPrincipal.ResolveAsync(context);
        HubConnectionPrincipal.RefuseAgentToken(context, user, "/operatorHub");
        var authenticated = user?.Identity is { IsAuthenticated: true };
        var authorized = user != null &&
                         (await authorizationService.AuthorizeAsync(user, null,
                             Constants.SystemCommunicationApiPolicy)).Succeeded;

        // AB#10133: the operator identity of the connection, resolved once and kept for the hub's site binding.
        // Stored before any outcome so a connection that passes in LogOnly still carries "no operator identity".
        var identityGuard = OperatorHubIdentityGuard.FromServices(context.ServiceProvider);
        var identity = identityGuard.Resolve(user);
        context.Context.Items[OperatorIdentity.ItemKey] = identity;

        if (authorized)
        {
            await CheckOperatorIdentityAsync(context, next, identityGuard, identity, user, metrics);
            return;
        }

        var reason = authenticated ? HubAuthorizationReason.MissingScope : HubAuthorizationReason.Unauthenticated;
        var reasonCode = HubAuthorizationMetrics.ToTagValue(reason);
        var caller = $"{HubConnectionPrincipal.Describe(user, context.Context.ConnectionId)}, " +
                     HubConnectionPrincipal.DescribeOrigin(context, user);

        if (enforcing)
        {
            metrics?.Record(HubAuthorizationHub.Operator, true, HubAuthorizationOutcome.Refused, reason);
            Logger.Warn(
                "Refused an operator connection to /operatorHub that does not satisfy '{PolicyName}': {Caller} " +
                "(reason code {HubAuthorizationReason})",
                Constants.SystemCommunicationApiPolicy, caller, reasonCode);
            throw HubConnectionRefusal.Create(
                $"Operator connection refused: the caller does not satisfy '{Constants.SystemCommunicationApiPolicy}'.");
        }

        // AB#10133: a caller without the scope is never an operator identity. An enforcing identity check refuses it
        // even while the scope gate itself only logs, so the two switches cannot combine into an open hub. The
        // connection really is refused: one refusal line, and the counter says refused, not would_refuse.
        if (identityGuard.IsEnforcing)
        {
            metrics?.Record(HubAuthorizationHub.Operator, true, HubAuthorizationOutcome.Refused, reason);
            Logger.Warn(
                "Refused a connection to /operatorHub that is not an operator identity ({OperatorIdentity}): {Caller} " +
                "(reason code {HubAuthorizationReason})",
                identity.Describe(), caller, reasonCode);
            throw HubConnectionRefusal.Create(
                "Operator connection refused: the caller is not an operator identity of this cluster " +
                "(a listed client in the system tenant).");
        }

        metrics?.Record(HubAuthorizationHub.Operator, false, HubAuthorizationOutcome.WouldRefuse, reason);

        // LogOnly — this line IS the consumer inventory. Read it before arming Enforce anywhere.
        // The reason code is the octo.hub.authorization.reason value of the decision counter.
        Logger.Warn(
            "Operator connection to /operatorHub does not satisfy '{PolicyName}' and would be refused when " +
            "OperatorHubAuthorization:Mode is Enforce: {Caller} (reason code {HubAuthorizationReason})",
            Constants.SystemCommunicationApiPolicy, caller, reasonCode);

        await next(context);
    }

    /// <summary>
    ///     AB#10133: the second step after the scope gate. Scope <c>octo_api</c> alone admits every tenant client; the
    ///     connection must also be an operator identity (<see cref="OperatorHubIdentityOptions" />). Staged by
    ///     <see cref="OperatorHubIdentityOptions.Mode" />, independent of <see cref="OperatorHubAuthorizationOptions.Mode" />.
    ///     One decision is counted per connection: this step's when the scope gate passed.
    /// </summary>
    private static async Task CheckOperatorIdentityAsync(HubLifetimeContext context,
        Func<HubLifetimeContext, Task> next, OperatorHubIdentityGuard identityGuard, OperatorIdentity identity,
        System.Security.Claims.ClaimsPrincipal? user, HubAuthorizationMetrics? metrics)
    {
        var identityEnforcing = identityGuard.IsEnforcing;
        if (identity.IsOperator)
        {
            metrics?.Record(HubAuthorizationHub.Operator, identityEnforcing, HubAuthorizationOutcome.Allowed,
                HubAuthorizationReason.Authorized);
            // The inventory and forensics line of every admitted operator: identity kind, token kind, client id, token
            // tenant, roles and route; never a token or the sub.
            Logger.Info("Operator connection {ConnectionId} to /operatorHub admitted as {OperatorIdentity}",
                context.Context.ConnectionId, identity.Describe());
            await next(context);
            return;
        }

        metrics?.Record(HubAuthorizationHub.Operator, identityEnforcing,
            HubAuthorizationMetrics.RefusalOutcome(identityEnforcing), HubAuthorizationReason.NotOperatorIdentity);

        var caller = $"{HubConnectionPrincipal.Describe(user, context.Context.ConnectionId)}, " +
                     HubConnectionPrincipal.DescribeOrigin(context, user);

        if (identityEnforcing)
        {
            Logger.Warn(
                "Refused a connection to /operatorHub that is not an operator identity ({OperatorIdentity}): {Caller}",
                identity.Describe(), caller);
            throw HubConnectionRefusal.Create(
                "Operator connection refused: the caller is not an operator identity of this cluster " +
                "(a listed client in the system tenant).");
        }

        // LogOnly: this line is the inventory OperatorHubIdentity:Mode=Enforce is armed from.
        Logger.Warn(
            "Connection to /operatorHub is not an operator identity ({OperatorIdentity}) and would be refused when " +
            "OperatorHubIdentity:Mode is Enforce: {Caller}", identity.Describe(), caller);
        await next(context);
    }
}
