using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

// Coordinates are explicit half-open unit ranges within the same fungible pool.
public sealed record Claim(string Transaction, string Source, string Kind, long? Start, long Quantity,
    long Released, DateOnly? Expires, string[] Blocks, bool AlreadyNetted);

public sealed record Inventory(string Owner, string Custody, string Location, string Pool,
    long Settled, long PendingReceipts, long? ProviderAvailable, string Basis, Claim[] Claims,
    int? Deliverable, bool SingleStock, string[] Permissions, DateTimeOffset ValidUntil)
{
    private static long Union(IEnumerable<Claim> claims)
    {
        long end = 0, count = 0;
        foreach (var c in claims.OrderBy(x => x.Start))
        {
            var start = c.Start!.Value;
            var next = checked(start + (c.Quantity - c.Released));
            count = checked(count + Math.Max(0, next - Math.Max(end, start)));
            end = Math.Max(end, next);
        }
        return count;
    }

    public void Project(Review r, DateOnly date, DateTimeOffset cutoff, CancellationToken ct)
    {
        Require(Settled >= 0 && PendingReceipts >= 0 && ProviderAvailable is not < 0);
        r.Add("Settled", Settled, "shares", Pool);
        r.Add("Pending receipts excluded", PendingReceipts, "shares", Pool);
        var active = new Dictionary<string, Claim>(StringComparer.Ordinal);
        foreach (var c in Claims)
        {
            ct.ThrowIfCancellationRequested();
            Require(c.Quantity >= c.Released && c.Released >= 0 && c.Blocks.Length > 0 &&
                c.Blocks.All(x => x is "sale" or "pledge" or "cover"));
            if (c.Start is null or < 0 || string.IsNullOrWhiteSpace(c.Transaction))
            {
                r.State("Capacity", "Unknown overlap", c.Source);
                return;
            }
            if (active.TryGetValue(c.Transaction, out var prior))
            {
                Require(prior.Blocks.SequenceEqual(c.Blocks) &&
                    prior == (c with { Source = prior.Source, Blocks = prior.Blocks }));
                continue;
            }
            active.Add(c.Transaction, c);
        }
        var current = active.Values.Where(x => !(x.Expires < date) && x.Quantity > x.Released).ToArray();
        foreach (var c in current.OrderBy(x => x.Transaction, StringComparer.Ordinal))
            r.Add($"{c.Kind} blocks {string.Join(", ", c.Blocks)}", c.Quantity - c.Released, "shares", c.Transaction);
        var netted = Union(current.Where(x => x.AlreadyNetted));
        if (Basis is not ("gross" or "net") || (Basis == "gross" && netted != 0) ||
            (Basis == "net" && ProviderAvailable == null) || (ProviderAvailable.HasValue && ProviderAvailable != Settled - netted))
        {
            r.State("Capacity", "Provider basis unresolved", Custody);
            return;
        }
        var permission = Permissions.Contains("denied") ? "Blocked" :
            cutoff >= ValidUntil || Permissions.Length != 6 || Permissions.Any(x => x is not ("allowed" or "conditional"))
                ? "Unverified" : Permissions.Contains("conditional") ? "Conditional" : "Supported";
        r.State("Permission evidence", permission, Custody);
        r.State("Preview expiry", ValidUntil.ToString("O"), Custody);
        string[] checks = ["Account", "Instrument", "Broker", "Market", "Mandate", "Freshness"];
        if (Permissions.Length == checks.Length)
        {
            for (int i = 0; i < checks.Length; i++)
                r.State(checks[i], Permissions[i], Custody);
        }
        foreach (var action in new[] { "sale", "pledge", "cover" })
        {
            var unavailable = Union(current.Where(x => x.Blocks.Contains(action)));
            var residual = Settled - unavailable;
            var free = Math.Max(0, residual);
            r.Add($"{action} unavailable", unavailable, "shares", Pool);
            r.Add($"{action} free", free, "shares", Pool);
            if (residual < 0)
                r.Add($"{action} deficit", -residual, "shares", Pool);
            if (action != "cover")
                continue;
            if (!SingleStock || Deliverable is not > 0)
            {
                r.State("Additional calls", "Unsupported deliverable", Pool);
                continue;
            }
            r.Add("Additional calls", free / Deliverable.Value, "contracts", Pool);
            r.Add("Remainder", free % Deliverable.Value, "shares", Pool);
        }
    }
}
