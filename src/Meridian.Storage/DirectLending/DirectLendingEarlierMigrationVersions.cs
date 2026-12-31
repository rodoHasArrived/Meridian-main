using System.Collections.Frozen;

namespace Meridian.Storage.DirectLending;

/// <summary>
/// Closed list of historical Direct Lending receipts and the replacements they may install.
/// Each pair covers LF and CRLF. All future changes require a new migration.
/// </summary>
internal static class DirectLendingEarlierMigrationVersions
{
    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> Checksums { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["002_direct_lending_projections.sql"] = Set(
                "0056d3a93b49e218818a97eb8fb561c6908ed3ddef6e726f06e970cc83381111",
                "e1d8cbf9afaa99e83860051a421d6125d713728ef356fa49d88753d0404a66f2"),
            ["005_direct_lending_operations.sql"] = Set(
                "3b0f464594e9417b1e32f70e53554edb6a5992bb2ef63d9d204a97c1dc93cb46",
                "aba98be6a9ce1baefc4cc6215166e2a427ac4d0f043a9a38f83314aacb1f6136",
                "e15d7a6be45bfa33838c64050fce278ef70de86015a29f35b8568c2628e86a7b",
                "d08af300c737448e8af06dc85d1a0c85bf7e6fcb72b8be15a41caa0bee9458d6"),
            ["005_direct_lending_workflows.sql"] = Set(
                "25ed3b53073feed13b6ffa515858163aa4ef27fb054e25b3f5273e2239fc7566",
                "4cd2963e9351b5a5a8a60636ddb48e69bb47fadc121dadaac2b85f0bff71f269"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> Targets { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["002_direct_lending_projections.sql"] = Set(
                "f5f39f2ebf9405ff16ce44adb987fa005bc1a93c1a0826c487032b9d1354ef3b",
                "bb013d222fa872f8c0f6e30aae941bfa66cb0f36e33c63176442fa860073555a"),
            ["005_direct_lending_operations.sql"] = Set(
                "22078da260f2ed29cb9844f02e6f8f5fcad2c778df1e3cf26b0d48a9b32b009b",
                "fe4fc6cb3905993785971dff2e6cbb01dcfac87a1901c092230429e204cc262e"),
            ["005_direct_lending_workflows.sql"] = Set(
                "532f6bf881455a8b2233bbdaa3b8b61251a5927ab20b14bf56e73a10aa5e11fb",
                "286aff096f411428040e95b994869951f34fc9cacf2404803c0d54b25e739221"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static IReadOnlySet<string> Set(params string[] checksums) => checksums.ToFrozenSet(StringComparer.Ordinal);
}
