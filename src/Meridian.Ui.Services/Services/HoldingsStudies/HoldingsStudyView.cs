namespace Meridian.Ui.Services.Services;

/// <param name="Width">Suggested width in device-independent pixels.</param>
public sealed record HoldingsStudyColumn(string Label, double Width);

/// <summary>One row of text. Cells are in step with the table's columns.</summary>
public sealed record HoldingsStudyRow(string[] Cells);

/// <summary>A titled table of finished text.</summary>
/// <param name="Id">Stable name for automation, such as <c>Holdings</c>.</param>
/// <param name="Note">What to know when reading it; empty when nothing.</param>
public sealed record HoldingsStudyTable(string Id, string Title, IReadOnlyList<HoldingsStudyColumn> Columns, IReadOnlyList<HoldingsStudyRow> Rows, string Note = "");

/// <param name="After">The value after the trades; null when none were tried.</param>
public sealed record HoldingsStudyPoint(DateOnly Date, double Now, double? After);

/// <summary>
/// A scenario, a replay or a comparison with today, worded and formatted. It calculates no money figure:
/// everything shown comes from the host.
/// </summary>
/// <param name="Coverage">What the figures start from and what they leave out; empty when there are none.</param>
/// <param name="ProposalProblem">Why the trades could not be included; empty when they were, or none were tried.</param>
/// <param name="Path">Change in value over time, for charting; empty when the study has no path.</param>
/// <param name="PathTitle">What the chart shows.</param>
/// <param name="Notes">How the figures were calculated and what they leave out.</param>
/// <param name="Provenance">Model and input digest.</param>
public sealed record HoldingsStudyView(
    string Summary,
    string Coverage,
    string ProposalProblem,
    IReadOnlyList<string> Checks,
    IReadOnlyList<HoldingsStudyTable> Tables,
    IReadOnlyList<HoldingsStudyPoint> Path,
    string PathTitle,
    IReadOnlyList<string> Notes,
    string Provenance);

/// <summary>A parsed request, or every problem that stops the study from running.</summary>
public sealed record HoldingsStudyParse<TRequest>(TRequest? Request, IReadOnlyList<string> Problems) where TRequest : class;

/// <summary>What the host answered, or why there is nothing to show.</summary>
/// <param name="Error">Empty exactly when <paramref name="Value"/> is set.</param>
public sealed record HoldingsStudyReply<T>(T? Value, string Error) where T : class;

/// <summary>A kept study in the list. <paramref name="Request"/> asks for it again.</summary>
public sealed record KeptHoldingsStudyRow<TRequest>(string RecordId, string Name, string Kept, string Assumptions, string Change, string Note, TRequest Request);

/// <param name="Note">Files that could not be read and older ones not listed; empty when neither.</param>
public sealed record KeptHoldingsStudyList<TRequest>(IReadOnlyList<KeptHoldingsStudyRow<TRequest>> Rows, string Note);

/// <summary>A kept study opened as it was, or compared with today.</summary>
/// <param name="Detail">When, by whom and from which holdings.</param>
public sealed record KeptHoldingsStudyView(string RecordId, string Title, string Detail, HoldingsStudyView Result);
