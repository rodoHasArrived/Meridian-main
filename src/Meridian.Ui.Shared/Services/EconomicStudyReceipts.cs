using System.Security.Cryptography;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Microsoft.AspNetCore.DataProtection;

namespace Meridian.Ui.Shared.Services;

/// <summary>Immutable advisory evidence. The current actor, tenant and account link must still match on read.</summary>
internal sealed class EconomicStudyReceipts(string root, IDataProtectionProvider keys)
{
    private readonly string _directory = Path.Combine(root, "economic-studies");
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    private static string Binding(ReviewOwner owner, WorkstationBrokerageSyncStatusDto link, Guid id)
    {
        if (string.IsNullOrWhiteSpace(owner.Actor) || string.IsNullOrWhiteSpace(owner.Scope.TenantId) ||
            string.IsNullOrWhiteSpace(owner.Scope.CompanyId) || owner.Account == Guid.Empty ||
            link.LinkId is null || link.LinkId == Guid.Empty || owner.Account != link.FundAccountId || !link.IsLinked || string.IsNullOrWhiteSpace(link.ProviderId) ||
            string.IsNullOrWhiteSpace(link.ExternalAccountId) || id == Guid.Empty)
            throw new InvalidDataException("An authenticated account link is required.");
        return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            owner,
            link.ProviderId,
            link.ExternalAccountId,
            link.LinkId,
            link.Environment,
            id
        }));
    }

    public async Task<Guid> SaveAsync(ReviewOwner owner, WorkstationBrokerageSyncStatusDto link,
        StudyPortfolio portfolio, CancellationToken ct)
    {
        if (portfolio.Economics == null || portfolio.Result != null || portfolio.Provider != link.ProviderId ||
            portfolio.Scope.ScopeId != owner.Account.ToString("D"))
            throw new InvalidDataException("Only a matching advisory comparison can be retained.");
        var id = Guid.NewGuid();
        var protector = keys.CreateProtector("Meridian.EconomicStudies.v1", Binding(owner, link, id));
        var bytes = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(portfolio, Options));
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, $"{id:N}.bin");
        var temporary = path + ".partial";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: false);
            return id;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public async Task<StudyPortfolio?> ReadAsync(ReviewOwner owner, WorkstationBrokerageSyncStatusDto link,
        Guid id, CancellationToken ct)
    {
        var protector = keys.CreateProtector("Meridian.EconomicStudies.v1", Binding(owner, link, id));
        var path = Path.Combine(_directory, $"{id:N}.bin");
        if (!File.Exists(path))
            return null;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<StudyPortfolio>(protector.Unprotect(bytes), Options);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
