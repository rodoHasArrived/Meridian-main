namespace Meridian.Contracts.Workstation;

/// <summary>
/// One stage of an order's life as the retained evidence establishes it. A stage is never inferred
/// as complete: a stage with no retained evidence says so, and a broker outcome that is not
/// established is <c>Unknown</c>, never success or failure.
/// </summary>
/// <param name="Stage">
/// <c>Intent</c>, <c>Controls</c>, <c>Approval</c>, <c>Submission</c>, <c>BrokerAcknowledgement</c>,
/// <c>Fills</c> or <c>Booking</c>, always in that order.
/// </param>
/// <param name="Status">
/// <c>Recorded</c>, <c>InProgress</c>, <c>Refused</c>, <c>Unknown</c> (an outcome at the broker is not
/// established), <c>Failed</c> (booking only: a fill could not be posted), <c>NotRecorded</c> (no retained evidence),
/// <c>NotApplicable</c> or <c>NotChecked</c>
/// (this view does not read the source that would establish it).
/// </param>
/// <param name="At">When the stage's evidence was recorded; null when none is retained.</param>
/// <param name="Detail">What the retained evidence establishes for this stage, in words.</param>
/// <param name="EventIds">Execution journal event identities the stage rests on.</param>
public sealed record OrderTimelineStepDto(
    string Stage,
    string Status,
    DateTimeOffset? At,
    string Detail,
    IReadOnlyList<string> EventIds);

/// <summary>
/// The retained life of one order, from intent to booking, read from the execution journal and the
/// recovery state. Reading it changes nothing.
/// </summary>
/// <param name="OrderId">The order's identity.</param>
/// <param name="AccountId">The fund account the order belongs to.</param>
/// <param name="Symbol">The instrument's ticker as the order was entered.</param>
/// <param name="Side">Buy or sell.</param>
/// <param name="Quantity">Ordered quantity, as an exact decimal.</param>
/// <param name="FilledQuantity">Quantity filled as processed here, as an exact decimal.</param>
/// <param name="Status">The last processed order status.</param>
/// <param name="Outcome">
/// <c>OutcomeUnknown</c> whenever the broker outcome is not established (it is never shown as a
/// terminal state), <c>RefusedBeforeDispatch</c> when a local check refused it, <c>NotRecorded</c> when only
/// broker activity fills are retained, otherwise the last processed order status.
/// </param>
/// <param name="OutcomeDetail">Why the outcome is what it is, in words.</param>
/// <param name="Steps">The stages, always in the same order.</param>
/// <param name="Unresolved">What remains open, in words, for example an unconfirmed cancellation.</param>
/// <param name="AsOf">When this view was read.</param>
public sealed record OrderTimelineDto(
    string OrderId,
    Guid AccountId,
    string Symbol,
    string Side,
    string Quantity,
    string FilledQuantity,
    string Status,
    string Outcome,
    string OutcomeDetail,
    IReadOnlyList<OrderTimelineStepDto> Steps,
    IReadOnlyList<string> Unresolved,
    DateTimeOffset AsOf)
{
    /// <summary>
    /// How each fill stands in the ledger. Null when there is no fill to book or the ledger was not
    /// read; the <c>Booking</c> stage says which.
    /// </summary>
    public OrderBookingDto? Booking { get; init; }
}

/// <summary>What the ledger and the posting handoff retain for one order's fills.</summary>
/// <param name="LedgerBookId">The ledger book that was read.</param>
/// <param name="BookedQuantity">Filled quantity with a posted entry in effect, as an exact decimal.</param>
/// <param name="UnbookedQuantity">
/// Filled quantity with no posted entry in effect, as an exact decimal; null when it could not be established.
/// </param>
/// <param name="Fills">One row per fill, or one row for a remainder that cannot be tied to a single fill.</param>
public sealed record OrderBookingDto(
    Guid LedgerBookId,
    string BookedQuantity,
    string? UnbookedQuantity,
    IReadOnlyList<OrderFillBookingDto> Fills);

/// <summary>One fill's booking state.</summary>
/// <param name="FillId">The fill's identity; null for a remainder that cannot be tied to one fill.</param>
/// <param name="Quantity">Filled quantity this row covers, as an exact decimal.</param>
/// <param name="Status">
/// <c>Booked</c> (a posted entry is in effect), <c>HandedOff</c> (accepted for posting, not posted yet),
/// <c>Failed</c>, <c>NotBooked</c> or <c>NotChecked</c>.
/// </param>
/// <param name="Detail">Why, in words.</param>
/// <param name="Entries">The posted journal entries found for the fill.</param>
public sealed record OrderFillBookingDto(
    Guid? FillId,
    string Quantity,
    string Status,
    string Detail,
    IReadOnlyList<OrderFillPostedEntryDto> Entries);

/// <summary>A posted journal entry, with what a link to it needs.</summary>
/// <param name="ReversedBy">The entry that reversed it; null while it is in effect.</param>
public sealed record OrderFillPostedEntryDto(Guid JournalEntryId, Guid PeriodId, DateTimeOffset PostedAt, Guid? ReversedBy);
