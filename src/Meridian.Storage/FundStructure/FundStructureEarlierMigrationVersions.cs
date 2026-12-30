using System.Collections.Frozen;

namespace Meridian.Storage.FundStructure;

/// <summary>
/// Closed list of historical Fund Structure receipts and the replacements they may install.
/// Each pair covers LF and CRLF. All future changes require a new migration.
/// </summary>
internal static class FundStructureEarlierMigrationVersions
{
    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> Checksums { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["001_fund_structure.sql"] = Set(
                "09181b17a18ebc900452786f958e27e2e85f7903c1ef560b822709c866ad91cf",
                "95eddfec390ca37df75bd2b3d5791c844f48de567f0ee1f03c42a54abecb09c6"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> Targets { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["001_fund_structure.sql"] = Set(
                "b32453b0d8ae1b531316ec7017ef5ea928d787e2e9edb52a12febbbde45d5ae8",
                "3c7ff147b2d5a53303f405b78abf7554ad041ef2eb4043e7e895aae80b680d3d"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static IReadOnlySet<string> Set(params string[] checksums) => checksums.ToFrozenSet(StringComparer.Ordinal);
}
