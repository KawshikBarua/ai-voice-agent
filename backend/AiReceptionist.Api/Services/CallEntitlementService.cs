using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Shared;

namespace AiReceptionist.Api.Services;

/// <summary>Why an organization's agent is not allowed to take calls. Ordered from the most
/// deliberate to the most incidental, which is the order they are checked in — an account an
/// operator has switched off should say so, not blame the bill.</summary>
public enum CallBlock
{
    /// <summary>Nothing is wrong; the agent may answer.</summary>
    None,

    /// <summary>The whole account is suspended, so nobody can even sign in.</summary>
    AccountDisabled,

    /// <summary>The operator stopped the agent from the console while leaving the dashboard usable.</summary>
    AgentStopped,

    /// <summary>Never subscribed. There is no plan, no allowance, and nothing that would ever
    /// produce a bill for the minutes.</summary>
    NoPlan,

    /// <summary>The free trial the operator granted has run out, and no plan was taken out before
    /// it did. Separate from <see cref="NoPlan"/> because this account was given the service and
    /// has used it — which is what both the log and the customer's own billing page should say.</summary>
    TrialExpired,

    /// <summary>On a plan, but past the paid-through date plus the grace days the operator set (with
    /// auto-stop on) — or Stripe says the subscription is cancelled or unpaid.</summary>
    Unpaid,
}

/// <summary>
/// Whether an organization is entitled to have its AI agent answer calls, and what to say if not.
/// <see cref="Detail"/> is for the operator and the log; <see cref="CustomerMessage"/> is what the
/// account's own billing page may show, and is set only for the reasons the customer can act on.
/// </summary>
public sealed record CallEntitlement(CallBlock Block, string? Detail, string? CustomerMessage = null)
{
    public static readonly CallEntitlement Allowed = new(CallBlock.None, null);

    public bool IsAllowed => Block == CallBlock.None;

    /// <summary>What the agent is told to say when a tool is refused mid-call. Deliberately the
    /// same words for every reason: the caller is a member of the public who rang a business, and
    /// the state of that business's subscription is none of their concern.</summary>
    public const string SpokenRefusal =
        "This service is temporarily unavailable. Please apologise, tell the caller " +
        "someone will follow up, and end the call.";

    /// <summary>One line for the log and the audit trail, naming the real reason.</summary>
    public string Explain() => Block switch
    {
        CallBlock.None => "entitled",
        CallBlock.AccountDisabled => $"the account is suspended ({Detail ?? "no reason recorded"})",
        CallBlock.AgentStopped => $"the operator stopped the agent ({Detail ?? "no reason recorded"})",
        CallBlock.NoPlan => "no plan has ever been taken out on this account",
        CallBlock.TrialExpired => $"the free trial has ended ({Detail ?? "no end date recorded"})",
        CallBlock.Unpaid => $"the subscription is not paid up ({Detail ?? "past the grace period"})",
        _ => "not entitled",
    };
}

public interface ICallEntitlementService
{
    /// <summary>Decides whether this organization's agent may take a call right now.</summary>
    Task<CallEntitlement> EvaluateAsync(int orgId, CancellationToken ct = default);
}

/// <summary>
/// The one place that answers "may this organization's agent take a call".
///
/// It exists because nothing used to ask. The agent's live-call tools checked whether the account
/// was suspended or had been stopped by hand, and the inbound-call webhook — the only hook that
/// runs *before* the agent speaks — checked nothing at all: it answered every call and set the
/// clock. Neither of those flags is touched by the absence of a plan, and the overdue sweep
/// deliberately skips an organization that has never subscribed, so as not to lock a brand-new
/// customer out before they have got started. The three gaps met in the middle: an organization
/// could sign up, connect a number, never pay, and be answered indefinitely. Worse, with no
/// allowance on the account nothing was metered either, so the minutes were not even recorded as
/// a debt somebody could chase later.
///
/// The decision is deliberately not a stored flag. A flag has to be kept in step with payments,
/// cancellations, plan changes and the clock, and every one of those is a chance to leave an
/// account switched off after it has paid. Reading the answer from the subscription each time
/// cannot go stale.
/// </summary>
public class CallEntitlementService : ICallEntitlementService
{
    /// <summary>
    /// Stripe statuses that mean nobody is collecting for this subscription any more.
    ///
    /// <c>past_due</c> is deliberately absent: Stripe is still retrying the card, the customer has
    /// usually done nothing wrong, and the grace period below is the platform's own answer to a
    /// late payment. Cutting a business's phone line off the hour a renewal fails would be a far
    /// worse mistake than carrying them for a few more days.
    /// </summary>
    private static readonly HashSet<string> DeadStripeStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "cancelled", "unpaid", "incomplete_expired",
    };

    private readonly IBillingRepository _billing;
    private readonly ISettingsRepository _settings;

    public CallEntitlementService(IBillingRepository billing, ISettingsRepository settings)
    {
        _billing = billing;
        _settings = settings;
    }

    public async Task<CallEntitlement> EvaluateAsync(int orgId, CancellationToken ct = default)
    {
        // Read fresh, not from the cache: the console suspends accounts, stops agents and grants
        // trials by writing the row directly, and it cannot clear this API's cache — a cached copy
        // would keep answering a switched-off account's calls for up to five minutes.
        var org = await _settings.GetOrganizationFreshAsync(orgId);
        if (org is null)
            return new CallEntitlement(CallBlock.AccountDisabled, "no such organization");

        if (!org.IsActive)
            return new CallEntitlement(CallBlock.AccountDisabled, org.SuspendedReason);

        if (org.AgentRestricted)
            return new CallEntitlement(CallBlock.AgentStopped, org.AgentRestrictedReason,
                org.AgentRestrictedReason);

        // A trial the operator granted is the platform giving the service away deliberately, so it
        // answers on its own terms: no plan is needed, nothing is collected, and the bill is not
        // consulted. It is checked after the two switch-offs above so that suspending an account
        // or stopping its agent still holds during a trial.
        if (org.IsOnTrial)
            return CallEntitlement.Allowed;

        var sub = await _billing.GetSubscriptionAsync(orgId);

        // A subscription row can exist with nothing on it: one is created to hold the Stripe
        // customer link before Checkout, so a payment arriving by any route has somewhere to land.
        // That row is bookkeeping, not a plan (see SubscriptionRecord.HasPlan).
        if (sub is null || !sub.HasPlan)
            return org.TrialExpired
                ? new CallEntitlement(CallBlock.TrialExpired,
                    $"it ended on {org.TrialEndsAt:d MMM yyyy} and no plan was taken out")
                : new CallEntitlement(CallBlock.NoPlan, null);

        // Only while Stripe is still the one collecting. Once the subscription has ended its link
        // is dropped, and the status left behind ("canceled") used to block the account for good:
        // through the days it had already paid for, and even after the operator recorded a payment
        // by hand in the console. From then on the paid-through date below decides, exactly as for
        // any customer billed by hand.
        if (sub.IsStripeLinked && sub.StripeStatus is { } status && DeadStripeStatuses.Contains(status))
            return new CallEntitlement(CallBlock.Unpaid, $"Stripe reports the subscription as {status}",
                "Your subscription is no longer active.");

        // Running past the allowance never stops calls: the extra minutes are totalled when the
        // period closes and charged on the next invoice with the plan. What stops them is that
        // invoice going unpaid past the grace days the operator set — the same paid-through line
        // the billing page shows, so an account is never cut off before its own page says it is at
        // risk. AutoSuspend off is the operator choosing to carry this customer anyway.
        var paidThrough = sub.CurrentPeriodEnd.AddDays(sub.GraceDays);
        if (sub.AutoSuspend && DateTime.UtcNow > paidThrough)
            return new CallEntitlement(CallBlock.Unpaid,
                $"paid through {paidThrough:d MMM yyyy}, including {sub.GraceDays} day(s) of grace",
                $"Your payment is overdue: the grace period ended on {paidThrough:d MMM yyyy}.");

        return CallEntitlement.Allowed;
    }
}

