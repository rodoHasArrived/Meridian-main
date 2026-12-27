using System.Collections.Frozen;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Content that ledger migrations had in earlier builds, before edits to applied scripts were
/// refused. A database last started on such a build records one of these checksums and must still
/// upgrade. The list is closed: put a change in a new migration instead of adding to it.
/// </summary>
internal static class LedgerEarlierMigrationVersions
{
    /// <summary>For each version, the checksum with LF and then with CRLF line endings.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> Checksums { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["V_ledger_010__accounting_configuration.sql"] = Set(
                "b84d80d7bece1acf3bcbeb99882e89f63ce1a2ffafd032cd9247c5026371c467",
                "8831c0fb47cc412a790737b51d0d3825ccf4f4ced50f390280c25f7e2e5a672f"),
            ["V_ledger_019__fund_profile_tenancy.sql"] = Set(
                "e7698417d6dc7b4feaa9bd4e6637ba53311ca8f1f4da8517278ca327862c3f36",
                "a15b62815e03fb597b5169dd4ee9bd48291f58c657e803d2d00d645e6ba47053",
                "92fc15b20b62965a1a76078b3410acaddf3acc5663d5981f8f10fcdf93dbbaa1",
                "e94d3d17fc7169a0f27228cb6aeb7f0149b8150343cc81fc027bb8766c3c5263",
                "ab21c6ca0bfef2c045c3705f97bf50bc0e23ae3bb7414fbbcc6fa1c800f34159",
                "1dc0ed96f495e73b26ae6323998c06ada5d0dfd178eca59a00959259e20773d4",
                "42d8c58dfde17e87c77e21bb03bb887d358bc241a7da0fdb250c3b3f708ef4a9",
                "3fbd7944fb2aabec1ed1c87c03b07da12b850c38a8d17194ccf93ed7a9c9c65a"),
            ["V_ledger_020__fund_scope_tenant_columns.sql"] = Set(
                "1b46d0d6f11c381c2ad7f475dc60af3bc2ba5294e4fbf6cfa65cd0edd3171b71",
                "08136147925fdb6975e918418d7d2b4a1402926c77b9af04a01a6629bf405fbe"),
            ["V_ledger_021__operations_continuity_tenant_column.sql"] = Set(
                "8874cf56eead1a203d602d28a5aca2eab6e917b2eb175303cfe9dd2ef05575ab",
                "6738552b7ab2ddb1980da9ea74e95e4ab547ea5738dee93ccee79575c37f453d"),
            ["V_ledger_028__wash_sale_activation.sql"] = Set(
                "caeda84f48407606c1957062a4f4265c374c9e52db5f22008c165679c9cd082d",
                "f103a5834385b13aa12c3b31489900a59660ad7ac79c5f71a49ee26e3d40cf52"),
            ["V_ledger_029__journal_leg_currency_backfill.sql"] = Set(
                "92354d2f0dc4816e0db60ef091e69cd1662057f289664043b8e7a325e404d74f",
                "db2721fd52b00fd8f07c200b3ebdbaa880807669ad6f8f05e8c7edccb10c251a"),
            ["V_ledger_032__accounting_audit_chain.sql"] = Set(
                "390359bbf14135354fb98f5618abdf3db5f91c78eadcae4da69b1516b696c07c",
                "ade65bb56e6d453cff583315e6c1cfd49f12268731e6e1dbefba282cf4b059e9"),
            ["V_ledger_033__tax_lot_face_terms.sql"] = Set(
                "e5f25275fcf1c8c8c09141032a2dee556c587230c2769764961dc860be6df252",
                "6cfe5df9d8f907ec1f4383fefd131a8a2d5b11eb08c62e1563f969ef09374745"),
            ["V_ledger_035__open_lot_backfill.sql"] = Set(
                "372db1e97a0aa6882ce5cb926f9315583a56f6cddc188ffeaaadc88dec35dc06",
                "e5e8781b2a21c66de8b78bf63f747e373e16d23bff5860a7ae3c656986668b5f",
                "3c0728fa0eecc2c15cacfca082a637f576bc1755d8f780f2fe93f002f03fa1c3",
                "e6909349a6abf70e26ab8de73ae271ec8c048f7e104100521b3cc0daa43c8869"),
            ["V_ledger_036__ledger_event_audit_chain.sql"] = Set(
                "3e07218558a5a492d06b2ac125744ab97697e310a128537733072ba694b4041f",
                "a39bddc6c74ac7264c96a05c23bc05172dd6c246a408083bec99ba79b5064396",
                "7ec87340d7c28ffe255bad41e0e9de8cc8f33e2d4c2dcb7f419efdb845141591",
                "00c36bc3f224c78bf9662b82c3925c382ac61e323cbfbb0cc72fc48125aea256"),
            ["V_ledger_043__amortization_reversal_basis_restoration.sql"] = Set(
                "29f166ae59c9e62e269fcb33365cfc3681e500731a8efd956d3d8b0ae2528f35",
                "54bfbb9dab3fba978151a89f1c36d79c680be7da36fc9b2fd5855de95a71fcd7"),
            ["V_ledger_053__atomic_lot_factor_paydown.sql"] = Set(
                "98dc730d90da89a09f322ed254a1f7cf371e71fc1de49815f90fe5fd2503425f",
                "7f2998cf03394c6ce1afd3f85da69443963b89b98de5239df9dadaf316d16022"),
            ["V_ledger_054__private_capital_authority.sql"] = Set(
                "d967d0bc46679ffe2b0d1a037497f9b2cc29b7f477f172d0a83cd86687d3e573",
                "fa9c9389d48d4ef648440ef90ce8ed6516c5717c421c7dcab94d21cb226339cc"),
            ["V_ledger_067__period_balance_checkpoints.sql"] = Set(
                "dd97d8769f6666a904a323cb103b06a8d7953c8ab13be98c1d2510a690da07b8",
                "5dd61c2e4bae19d5ae8e358980aac7d4b25eb33c94ce1c5e9c01869c6b42ed21"),
            ["V_ledger_094__intercompany_settlement_instructions.sql"] = Set(
                "2de2df09037dd5df5f0c20c99176321a7f9b90a6f9755692c3ce518d89acbde2",
                "291bf3f92a4fea3dcfe422596ea3d79a476f148ad92b91a501747be58ab1cac1"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static IReadOnlySet<string> Set(params string[] checksums) => checksums.ToFrozenSet(StringComparer.Ordinal);
}
