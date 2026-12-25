using Meridian.QuantScript.Plotting;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>One table of a study, ready for the dense grid.</summary>
public sealed class HoldingsStudyTableDisplay
{
    public HoldingsStudyTableDisplay(HoldingsStudyTable table, string idPrefix)
    {
        ArgumentNullException.ThrowIfNull(table);
        Title = table.Title;
        Note = table.Note;
        GridId = $"{idPrefix}{table.Id}Grid";
        Table = new WorkstationTableModel<HoldingsStudyRow>(
            table.Rows,
            [.. table.Columns.Select(static (column, index) => new WorkstationTableColumnModel(column.Label, $"{nameof(HoldingsStudyRow.Cells)}[{index}]", column.Width))],
            table.Title);
    }

    public string Title { get; }
    public string Note { get; }
    public bool HasNote => Note.Length > 0;
    public string GridId { get; }
    public string EmptyId => $"{GridId}EmptyState";
    public WorkstationTableModel Table { get; }
}

/// <summary>A scenario, replay or comparison as the desktop shows it. It never changes; a new result is a new one.</summary>
/// <param name="idPrefix">Start of the automation ids of its tables.</param>
public sealed class HoldingsStudyDisplay(HoldingsStudyView view, string idPrefix)
{
    public HoldingsStudyView View { get; } = view ?? throw new ArgumentNullException(nameof(view));

    public IReadOnlyList<HoldingsStudyTableDisplay> Tables { get; } = [.. view.Tables.Select(table => new HoldingsStudyTableDisplay(table, idPrefix))];

    public bool HasCoverage => View.Coverage.Length > 0;
    public bool HasProposalProblem => View.ProposalProblem.Length > 0;
    public bool HasChecks => View.Checks.Count > 0;
    public bool HasNotes => View.Notes.Count > 0;
    public bool HasPath => Path is not null;

    public PlotRequest? Path { get; } = BuildPath(view);

    private static PlotRequest? BuildPath(HoldingsStudyView view)
    {
        if (view.Path.Count < 2)
            return null;
        var now = view.Path.Select(static point => (point.Date, point.Now)).ToArray();
        return view.Path.Any(static point => point.After is not null)
            ? new PlotRequest(view.PathTitle, PlotType.MultiLine, MultiSeries:
            [
                ("Holdings", now),
                ("After the trades", view.Path.Where(static point => point.After is not null).Select(static point => (point.Date, point.After!.Value)).ToArray())
            ])
            : new PlotRequest(view.PathTitle, PlotType.Line, Series: now);
    }
}
