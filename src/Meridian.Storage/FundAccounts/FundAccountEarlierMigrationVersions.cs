using System.Collections.Frozen;

namespace Meridian.Storage.FundAccounts;

/// <summary>
/// Closed list of historical Fund Accounts receipts and the replacements they may install.
/// Each pair covers LF and CRLF. All future changes require a new migration.
/// </summary>
internal static class FundAccountEarlierMigrationVersions
{
    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> Checksums { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["001_fund_accounts.sql"] = Set(
                "69bbb55dd39085d04636bf5ffbd4c3108264b0c65786c0c221afd1161001b9b4",
                "dd6eb331894680bc133ae98ab710f6e33cb5024797a97f80b98d54ca24e01e32",
                "15a92dff3d24675041de6512e5979c2f75be383b49b7d137df217f957b7e3204",
                "3ae2abb07963e1f1d0d764e655ea4ebc19cf5cc732259578cedeeb0f75aee017",
                "faa792676604787a22fc313d99dae858199739c84d951f495f8d5614899c8ba5",
                "7505ee01a30819328118819adaeaeb5c84866cfbe10202795d5a30a40c599d79",
                "44ccad1bb001957dad3c724bd17a92a15cc07d7b82a160044113318ec43e714c",
                "c3f60e2191fd85c1fd6ac3e7ab8f8dbc755e11a1ec6babbc0fe4e5dfc8196e6f"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> Targets { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["001_fund_accounts.sql"] = Set(
                "99f1013e4c93ba32833cde8420d70d99508a4e7e20415e1e1ce997405ea0ade4",
                "94b28a01a28608e6434e99cd0c9d3683424c8ab1caa67709a430fea2a18e3c7d"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static IReadOnlySet<string> Set(params string[] checksums) => checksums.ToFrozenSet(StringComparer.Ordinal);
}
