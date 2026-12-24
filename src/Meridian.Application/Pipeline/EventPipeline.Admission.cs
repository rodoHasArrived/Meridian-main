namespace Meridian.Application.Pipeline;

// Batch-admission helpers: identity-claim bookkeeping and the retryable faults raised when a
// dependency consulted during admission is unavailable.
public sealed partial class EventPipeline
{
    private static bool IsBatchLocalClaim(List<TracedMarketEvent> batchBuffer, string claimKey)
    {
        for (var i = 0; i < batchBuffer.Count; i++)
        {
            var reservation = batchBuffer[i].Reservation;
            if (reservation.IsHeld && string.Equals(reservation.Key, claimKey, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Raised during admission when an event's identity is held by an in-flight reservation
    /// outside the current batch. Retryable by design: the batch waits (with backoff) until the
    /// external claim commits or releases, so the delivery is never silently discarded while no
    /// durable copy of it exists.
    /// </summary>
    private sealed class PendingExternalDedupClaimException : InvalidOperationException
    {
        public PendingExternalDedupClaimException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Raised when a WAL append fails during batch admission. Retryable by design, even when no
    /// record in the batch was assigned a sequence: an unavailable WAL is an unavailable
    /// durability store, so the batch waits for it instead of being abandoned into silent loss.
    /// </summary>
    private sealed class WalAdmissionException : InvalidOperationException
    {
        public WalAdmissionException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// Raised when a dependency consulted before the WAL append (the dead-letter sink or the
    /// dedup store) fails during batch admission. Retryable by design: no event in the batch has
    /// been persisted on account of this step, so abandoning the batch would turn a transient
    /// dependency fault into the loss of every event in it.
    /// </summary>
    private sealed class AdmissionDependencyException : InvalidOperationException
    {
        public AdmissionDependencyException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private void ReleaseReservationAt(List<TracedMarketEvent> batchBuffer, int index)
    {
        if (_dedupLedger == null)
            return;

        var reservation = batchBuffer[index].Reservation;
        if (reservation.IsHeld)
        {
            _dedupLedger.Release(in reservation);
            batchBuffer[index] = batchBuffer[index] with { Reservation = default };
        }
    }

    private void ReleaseAllReservations(List<TracedMarketEvent> batchBuffer)
    {
        if (_dedupLedger == null)
            return;

        for (var i = 0; i < batchBuffer.Count; i++)
        {
            ReleaseReservationAt(batchBuffer, i);
        }
    }
}
