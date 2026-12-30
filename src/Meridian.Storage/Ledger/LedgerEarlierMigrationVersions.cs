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

    /// <summary>Only these shipped targets may replace historical content, with LF or CRLF.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> Targets { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["V_ledger_010__accounting_configuration.sql"] = Set(
                "68f187cc913628f8d1563fc48138893362f3cb1ee889a9238b2174bf7f9c4318",
                "0f58b2491f0be66586a41f0057978e5b572d9b20a0277d2dcb458c6afc808982"),
            ["V_ledger_019__fund_profile_tenancy.sql"] = Set(
                "42526fe8fdf51c76b6ef38faa86d12c0c82327e0384377db3c84550dcbece925",
                "6f3d74ae0678d6e99bac6fd94ce660d8e4cf72e139248aa0a5a5f0a4b67fb91d"),
            ["V_ledger_020__fund_scope_tenant_columns.sql"] = Set(
                "86ebafeaecbc2b7f3543068958db27f3c12c6565ebdefa02ac0db5c5ea7a9ece",
                "5b1062ae640fabdc2cc0e33bfa0a89a5a4fa2de159e58070eeba573292a95d3b"),
            ["V_ledger_021__operations_continuity_tenant_column.sql"] = Set(
                "22e8142bc9c1344507b940304edb1abb7aea7ad2069e7a795c0958e231cf8f2d",
                "76de95c28c6a75df13825adbdd1e74bbd880e2f746a4c13b0ce5b0cc94e23e0f"),
            ["V_ledger_028__wash_sale_activation.sql"] = Set(
                "e61c5802322fe591aa8892d5a3ac476a11f03f90fad42e5ed75eb5d56dd030ff",
                "a7448a43ec733459eae9d7f8e97b19a1afc1f7d34ea8c95a61810821bc5daa1c"),
            ["V_ledger_029__journal_leg_currency_backfill.sql"] = Set(
                "15d77e46ad9cbce7728ed988170c9d70a2c5491b53c937b145171b983d39b1f8",
                "223dc0703763557ef7c74c7ffae420e8bc7c7e2f6237bbae57d55167e71faee5"),
            ["V_ledger_032__accounting_audit_chain.sql"] = Set(
                "7a0163183148291a1e056d35c0c47eb755e9e78f09e1527c4a3ee463dd36e881",
                "020159bf9e193e833213774d7c9429b1960c5e55437cee51ce872c7aef437e2f"),
            ["V_ledger_033__tax_lot_face_terms.sql"] = Set(
                "17fb537af0419bf8794fd3b2aa5aafbfd2329ba3836d1a71ab132b04ed1bf36a",
                "00fe15dc7aeb831d833cd94152084d02eb9482a2b4fd0aa06ee3321e84c516b6"),
            ["V_ledger_035__open_lot_backfill.sql"] = Set(
                "c93bed68afbf0f861cbe570568348b6f9df3ec2c7fbdca8ddd6a95d43c0bb5a6",
                "c7b126feb1c58ed06696c5fcf23cb1d6748c8ac551c4281611dcb20f38eb9b4e"),
            ["V_ledger_036__ledger_event_audit_chain.sql"] = Set(
                "c085d7e99a17c3d2c12d1e5e6dd937aca7b1fa7d5bd9cd1d471fd1af539178f9",
                "00c0c99ff6ccd7f6c77a0e08307189860bc2af78123d302f541ba6a028deabf5"),
            ["V_ledger_043__amortization_reversal_basis_restoration.sql"] = Set(
                "4f5a50c25dfe6fa1e323936f86d05fe2d990fd98f74881c28f384fa441394869",
                "cb37c1198269ba57be04aaf7f0e011115fc0b0ccae5dc20e49ea5eaa9ab5c40a"),
            ["V_ledger_053__atomic_lot_factor_paydown.sql"] = Set(
                "b9c89bdcb138c7de59d9b2e89e2f504a1be8d5102a31378796bbce7b59e8c32a",
                "90047220d8149c97b8b710ec1062f1420abd45f07e65ea9d225cf7b1786349d5"),
            ["V_ledger_054__private_capital_authority.sql"] = Set(
                "ffd9c31c13791ac9f7e2c36f3b9f81d1c80cbc5ec81a13571a9eb2e9d310ee5b",
                "0e439e864ee6565cff0bd42ee448c58848518b95eaf49b069456fca184280f73"),
            ["V_ledger_067__period_balance_checkpoints.sql"] = Set(
                "90849042c6bf0b6f2ee2a1adbe8aff5951cc7faa41485a4ee9804a449b63b47f",
                "f2fd5cc585ac8abdc2c397bd1fa4a9ecb4f6de99ad9f1a9a51e1a0e1f859a955"),
            ["V_ledger_094__intercompany_settlement_instructions.sql"] = Set(
                "fc80004c0e4303e07d143b57fda987ca26d841903303c83211fddfe55cf82221",
                "ae730189c3ed957984bcfa4c7fe5c5f8435c51ec46c9faa0b1f723180dee8fd4"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static IReadOnlySet<string> Set(params string[] checksums) => checksums.ToFrozenSet(StringComparer.Ordinal);
}
