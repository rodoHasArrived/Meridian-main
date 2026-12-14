using Meridian.Core.Exceptions;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>
/// Why an Alpaca historical response was refused instead of being admitted as data.
/// </summary>
public enum AlpacaHistoricalRejection
{
    /// <summary>The HTTP response was not a complete 200 answer (for example 206 or a Content-Range).</summary>
    PartialResponse,

    /// <summary>The body was not JSON, or lacked a field the API declares required.</summary>
    MalformedEnvelope,

    /// <summary>The response named an instrument that was not requested.</summary>
    InstrumentMismatch,

    /// <summary>An observation lacked a required field, or a required field had the wrong type.</summary>
    MissingRequiredField,

    /// <summary>An observation's values cannot be a market observation (for example a non-positive price).</summary>
    InvalidObservation,

    /// <summary>An observation fell outside the requested window.</summary>
    OutsideRequestedWindow,

    /// <summary>Two different observations were returned for the same daily session.</summary>
    ConflictingObservation,

    /// <summary>Pagination could not be completed (a missing continuation page or too many pages).</summary>
    IncompletePagination
}

/// <summary>
/// Raised when an Alpaca historical response cannot be admitted. Nothing fetched by the failed
/// retrieval is returned, so a defective page can never yield an apparently complete dataset.
/// </summary>
public sealed class AlpacaHistoricalAdmissionException : DataProviderException
{
    public AlpacaHistoricalAdmissionException(
        AlpacaHistoricalRejection rejection,
        string dataset,
        string symbol,
        string detail)
        : base($"Alpaca {dataset} response for {symbol} was not admitted ({rejection}): {detail}", provider: "alpaca", symbol: symbol)
    {
        Rejection = rejection;
        Dataset = dataset;
    }

    /// <summary>Why the response was refused.</summary>
    public AlpacaHistoricalRejection Rejection { get; }

    /// <summary>The dataset that was being retrieved (for example "daily bars" or "trades").</summary>
    public string Dataset { get; }
}
