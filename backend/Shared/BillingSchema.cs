namespace AiReceptionist.Shared;

/// <summary>
/// How billing counts calls: the SQL every screen and every invoice uses to turn calls into minutes.
///
/// This file is compiled into <b>both</b> server applications (linked from each .csproj), so the
/// tenant API and the super admin console read usage with the same expressions. The billing tables
/// themselves are part of the shared schema (see <see cref="DatabaseSchema"/>).
/// </summary>
public static class BillingSchema
{
    /// <summary>
    /// The number of AI minutes a set of calls consumes: their exact talk time, added up in
    /// seconds, and rounded up to a whole minute once — for the whole set, never per call.
    ///
    /// It used to round every call up before adding (<c>SUM(CEILING(seconds / 60))</c>), so a
    /// 10-second call cost a full minute and a 61-second call cost two. The call list shows real
    /// seconds, so the minutes figure could never be reconciled with it and looked random. Now the
    /// minutes are the talk time the customer can see, to within one minute.
    ///
    /// Every screen and the invoice read this one expression. A copy of the arithmetic anywhere
    /// else is a second answer to "how many minutes have I used", and two answers to a number the
    /// customer is charged for is the one thing this must never produce.
    /// </summary>
    public const string MinutesExpression =
        "CAST(CEILING(COALESCE(SUM(DurationSeconds::bigint), 0) / 60.0) AS INT)";

    /// <summary>The exact talk time behind <see cref="MinutesExpression"/>, in seconds, for showing
    /// next to the minutes so the two can be checked against each other.</summary>
    public const string SecondsExpression = "CAST(COALESCE(SUM(DurationSeconds::bigint), 0) AS BIGINT)";

    /// <summary>
    /// The calls whose minutes are still owed to a bill: not deleted, not answered during a free
    /// trial (<c>CallLogs.IsTrial</c>), and not yet claimed by a period close
    /// (<c>CallLogs.BilledPeriodEnd</c>).
    ///
    /// This, rather than a date window, is what "used this period" means. A window answers "when
    /// did it happen"; the question a bill asks is "has this been charged for yet", and the two
    /// stop agreeing the moment a call is recorded after its own period has closed. Counting by
    /// the marker means the live figure a customer watches and the total the close charges are
    /// read from the same set of rows, so they cannot drift.
    /// </summary>
    public const string UnbilledPredicate = "NOT IsDeleted AND BilledPeriodEnd IS NULL AND NOT IsTrial";

    /// <summary>
    /// The calls counted as "used this period" on every screen, given <paramref name="countFrom"/>
    /// — a SQL expression that is NULL for an account on a plan and a start date for one without.
    ///
    /// On a plan: exactly what the next bill charges (<see cref="UnbilledPredicate"/>). Without one
    /// nothing is ever billed, so the figure is informational — every call since the start of the
    /// month-long window, trial calls included, so a customer on a free trial can see what they
    /// are using before choosing a plan. One definition, so the dashboard, the billing page and the
    /// console cannot count it differently.
    ///
    /// The value is cast to <c>timestamp</c> so the predicate means the same thing whether it is
    /// given a column or a parameter, and a parameter that is NULL still has a type.
    /// </summary>
    public static string UsagePredicate(string countFrom) =>
        $"NOT IsDeleted AND BilledPeriodEnd IS NULL " +
        $"AND ((CAST({countFrom} AS timestamp) IS NULL AND NOT IsTrial) OR StartedAt >= CAST({countFrom} AS timestamp))";
}
