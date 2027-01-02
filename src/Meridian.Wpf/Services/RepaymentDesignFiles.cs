using System.Text;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Storage.Archival;
using Meridian.Wpf.ViewModels.CashFlows;

namespace Meridian.Wpf.Services;

internal sealed class RepaymentDesignFiles : IRepaymentDesignFiles
{
    public async Task<string?> OpenAsync(CancellationToken ct)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Repayment packet|*.json", Title = "Verify and reopen a repayment packet" };
        if (dialog.ShowDialog() != true)
            return null;
        using var file = File.OpenRead(dialog.FileName);
        if (file.Length > RepaymentDesign.MaxPacketBytes)
            throw new IOException("Packet too large.");
        var bytes = new byte[file.Length];
        await file.ReadExactlyAsync(bytes, ct);
        return new UTF8Encoding(false, true).GetString(bytes);
    }

    public async Task<bool> SaveAsync(string filename, string content, CancellationToken ct)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = filename, Filter = "JSON files|*.json", OverwritePrompt = true };
        if (dialog.ShowDialog() != true)
            return false;
        await AtomicFileWriter.WriteAsync(dialog.FileName, content, ct);
        return true;
    }
}
