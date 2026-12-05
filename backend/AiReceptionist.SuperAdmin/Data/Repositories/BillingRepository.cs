using AiReceptionist.SuperAdmin.Models;
using Dapper;

namespace AiReceptionist.SuperAdmin.Data.Repositories;

public interface IBillingRepository
{
    Task<Subscription?> GetSubscriptionAsync(int orgId);
    Task UpsertSubscriptionAsync(Subscription subscription, int? userId);
    Task<IReadOnlyList<Payment>> ListPaymentsAsync(int orgId, int take = 24);
    Task AddPaymentAsync(Payment payment);

    /// <summary>Moves the billing period forward by one cycle. Called when a payment is recorded
    /// with "extend the period" ticked.</summary>
    Task AdvancePeriodAsync(int orgId, DateTime newPeriodStart, DateTime newPeriodEnd, int? userId);

    /// <summary>Total subscription income actually collected since <paramref name="since"/>.</summary>
    Task<decimal> CollectedSinceAsync(DateTime since);

    /// <summary>Organizations that are still enabled, opted into auto-suspend, and past their
    /// grace period. Used by the nightly sweep.</summary>

    // ---- read-only views of what the tenant API owns ----
    // Tiers, closed periods and invoices are written by the API (it holds the Stripe key); this
    // console reads them directly for display and drives every change through the platform
    // endpoints, the same way it already does for LiveKit.

    Task<IReadOnlyList<PricingPlan>> ListPlansAsync(bool activeOnly = false);

    /// <summary>The periods that have closed, newest first — the evidence behind each charge.</summary>
    Task<IReadOnlyList<UsagePeriod>> ListUsagePeriodsAsync(int orgId, int take = 12);

    Task<IReadOnlyList<OrganizationInvoice>> ListInvoicesAsync(int orgId, int take = 12);
}

public class BillingRepository : IBillingRepository
{
    private readonly IDbConnectionFactory _db;
    public BillingRepository(IDbConnectionFactory db) => _db = db;

    public async Task<Subscription?> GetSubscriptionAsync(int orgId)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<Subscription>(
            "SELECT * FROM OrganizationSubscriptions WHERE OrganizationId = @orgId", new { orgId });
    }

    public async Task UpsertSubscriptionAsync(Subscription s, int? userId)
    {
        using var conn = _db.Create();
        // StartedAt is set when the row is first created and never moved by an edit.
        await conn.ExecuteAsync(@"
            INSERT INTO OrganizationSubscriptions
                (OrganizationId, PlanName, BillingCycle, Amount, Currency, StartedAt,
                 CurrentPeriodStart, CurrentPeriodEnd, GraceDays, AutoSuspend, IncludedMinutes,
                 OverageRatePerMinute, Notes, ModifiedAt, ModifiedByUserId)
            VALUES (@OrganizationId, @PlanName, @BillingCycle, @Amount, @Currency, (now() AT TIME ZONE 'utc'),
                    @CurrentPeriodStart, @CurrentPeriodEnd, @GraceDays, @AutoSuspend, @IncludedMinutes,
                    @OverageRatePerMinute, @Notes, (now() AT TIME ZONE 'utc'), @userId)
            ON CONFLICT (OrganizationId) DO UPDATE
            SET PlanName = EXCLUDED.PlanName, BillingCycle = EXCLUDED.BillingCycle, Amount = EXCLUDED.Amount,
                Currency = EXCLUDED.Currency, CurrentPeriodStart = EXCLUDED.CurrentPeriodStart,
                CurrentPeriodEnd = EXCLUDED.CurrentPeriodEnd, GraceDays = EXCLUDED.GraceDays,
                AutoSuspend = EXCLUDED.AutoSuspend, IncludedMinutes = EXCLUDED.IncludedMinutes,
                OverageRatePerMinute = EXCLUDED.OverageRatePerMinute, Notes = EXCLUDED.Notes,
                ModifiedAt = EXCLUDED.ModifiedAt, ModifiedByUserId = EXCLUDED.ModifiedByUserId;",
            new
            {
                s.OrganizationId, s.PlanName, s.BillingCycle, s.Amount, s.Currency,
                s.CurrentPeriodStart, s.CurrentPeriodEnd, s.GraceDays, s.AutoSuspend,
                s.IncludedMinutes, s.OverageRatePerMinute, s.Notes, userId,
            });
    }

    public async Task<IReadOnlyList<Payment>> ListPaymentsAsync(int orgId, int take = 24)
    {
        using var conn = _db.Create();
        var rows = await conn.QueryAsync<Payment>(@"
            SELECT p.*, u.FullName AS RecordedByName
            FROM OrganizationPayments p
            LEFT JOIN Users u ON u.Id = p.RecordedByUserId
            WHERE p.OrganizationId = @orgId
            ORDER BY p.PaidAt DESC, p.Id DESC
            LIMIT @take", new { orgId, take });
        return rows.ToList();
    }

    public async Task AddPaymentAsync(Payment p)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            INSERT INTO OrganizationPayments
                (OrganizationId, Amount, Currency, PaidAt, PeriodStart, PeriodEnd, Method, Reference, Notes, RecordedByUserId)
            VALUES (@OrganizationId, @Amount, @Currency, @PaidAt, @PeriodStart, @PeriodEnd, @Method, @Reference, @Notes, @RecordedByUserId)",
            p);
    }

    public async Task AdvancePeriodAsync(int orgId, DateTime newPeriodStart, DateTime newPeriodEnd, int? userId)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            UPDATE OrganizationSubscriptions
            SET CurrentPeriodStart = @newPeriodStart, CurrentPeriodEnd = @newPeriodEnd,
                ModifiedAt = (now() AT TIME ZONE 'utc'), ModifiedByUserId = @userId
            WHERE OrganizationId = @orgId", new { orgId, newPeriodStart, newPeriodEnd, userId });
    }

    public async Task<decimal> CollectedSinceAsync(DateTime since)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<decimal>(
            "SELECT COALESCE(SUM(Amount),0) FROM OrganizationPayments WHERE PaidAt >= @since", new { since });
    }

    public async Task<IReadOnlyList<PricingPlan>> ListPlansAsync(bool activeOnly = false)
    {
        using var conn = _db.Create();
        var rows = await conn.QueryAsync<PricingPlan>($@"
            SELECT p.*,
                   (SELECT COUNT(*)::int FROM OrganizationSubscriptions s WHERE s.PlanId = p.Id) AS SubscriberCount
            FROM PricingPlans p
            WHERE p.IsDeleted = false {(activeOnly ? "AND p.IsActive = true" : "")}
            ORDER BY p.SortOrder, p.Amount, p.Name");
        return rows.ToList();
    }

    public async Task<IReadOnlyList<UsagePeriod>> ListUsagePeriodsAsync(int orgId, int take = 12)
    {
        using var conn = _db.Create();
        var rows = await conn.QueryAsync<UsagePeriod>(@"
            SELECT * FROM OrganizationUsagePeriods
            WHERE OrganizationId = @orgId ORDER BY PeriodEnd DESC
            LIMIT @take", new { orgId, take });
        return rows.ToList();
    }

    public async Task<IReadOnlyList<OrganizationInvoice>> ListInvoicesAsync(int orgId, int take = 12)
    {
        using var conn = _db.Create();
        var invoices = (await conn.QueryAsync<OrganizationInvoice>(@"
            SELECT * FROM OrganizationInvoices
            WHERE OrganizationId = @orgId
            ORDER BY COALESCE(IssuedAt, CreatedAt) DESC, Id DESC
            LIMIT @take", new { orgId, take })).ToList();

        if (invoices.Count == 0) return invoices;

        var ids = invoices.Select(i => i.Id).ToArray();
        var lines = await conn.QueryAsync<OrganizationInvoiceLine>(
            "SELECT * FROM OrganizationInvoiceLines WHERE InvoiceId = ANY(@ids) ORDER BY InvoiceId, SortOrder",
            new { ids });

        var byInvoice = lines.GroupBy(l => l.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var invoice in invoices)
            if (byInvoice.TryGetValue(invoice.Id, out var own)) invoice.Lines = own;

        return invoices;
    }
}
