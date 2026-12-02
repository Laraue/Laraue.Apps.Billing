namespace Laraue.Apps.Billing.DataAccess.Entities;

/// <summary>
/// Materialized token balances for service subscriptions.
/// </summary>
public class BalanceSubscriptionToken
{
    public Guid SubscriptionId { get; set; }

    public long FreeTokensCount { get; set; }
    public long SubscriptionTokensCount { get; set; }

    /// <summary>
    /// UTC date the daily free allowance (<c>IncludedDailyFreeTokensCount</c>, currently
    /// MarkdownTranslator-only) was last topped up - <see langword="null"/> if it never has been.
    /// Used to reset (not accumulate) <see cref="FreeTokensCount"/> once per day. A date, not an
    /// instant - only "which day" ever matters here, never a time within it.
    /// </summary>
    public DateOnly? LastDailyGrantAt { get; set; }

    /// <summary>
    /// UTC date the free monthly allowance (a free tariff's <c>IncludedTokensCount</c>) was last
    /// topped up - <see langword="null"/> if it never has been. Used to reset (not accumulate)
    /// <see cref="FreeTokensCount"/> once per calendar month. A date, not an instant - only "which
    /// month" ever matters here.
    /// </summary>
    public DateOnly? LastMonthlyGrantAt { get; set; }

    /// <summary>
    /// When the current month of a paid plan's tokens ends. The first read after it, while the plan is paid
    /// beyond it, resets <see cref="SubscriptionTokensCount"/> to the tariff's monthly amount (unused tokens do not
    /// carry over) and moves this by a month. So a payment that extends the plan only extends its date, and the
    /// tokens of a new period arrive when that period starts, not when it is paid for. Null for a Free plan.
    /// </summary>
    public DateTime? TokensPeriodEndsAt { get; set; }
}