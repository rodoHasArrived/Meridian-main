using System.Globalization;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Tools.FinancialConnectionCheck;

/// <summary>One explicitly chosen provider. Never resolve an application's saved or fallback credentials.</summary>
internal sealed class VerificationTarget
{
    internal static readonly IReadOnlyList<string> Names =
    [
        "plaid-bank:sandbox", "plaid-bank:production",
        "plaid-transactions:sandbox", "plaid-transactions:production",
        "plaid-investments:sandbox", "plaid-investments:production",
        "alpaca:paper", "alpaca:live", "snaptrade:live", "schwab:live",
        "ibkr-web:gateway", "ibkr:paper", "ibkr:live", "robinhood:bridge"
    ];

    internal string Provider { get; }
    internal string Environment { get; }
    internal string[] Accounts { get; }
    internal string Account => Accounts.Single();
    internal string Item { get; } = "";
    internal string Key { get; } = "";
    internal string Secret { get; } = "";
    internal string Token { get; } = "";
    internal int Port { get; }
    internal int ClientId { get; }
    internal bool IsPlaid => Provider.StartsWith("plaid-", StringComparison.Ordinal);

    internal VerificationTarget(string name, Func<string, string?> read)
    {
        if (!Names.Contains(name, StringComparer.Ordinal))
            throw new InvalidConfigurationException();
        var parts = name.Split(':');
        Provider = parts[0];
        Environment = parts[1];
        var prefix = IsPlaid ? "PLAID" : Provider.Replace('-', '_').ToUpperInvariant();

        string Required(string suffix)
        {
            var value = read($"MERIDIAN_VERIFY_{prefix}_{suffix}");
            if (value is not { Length: > 0 and <= 16384 } || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                throw new InvalidConfigurationException();
            return value;
        }

        int Number(string suffix)
        {
            return int.TryParse(Required(suffix), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                && value is > 0 and <= 65535 ? value : throw new InvalidConfigurationException();
        }

        Accounts = IsPlaid ? Required("ACCOUNT_IDS").Split(',') : [Required("ACCOUNT_ID")];
        if (Accounts.Any(id => !Identifier(id)) || Accounts.Distinct(StringComparer.Ordinal).Count() != Accounts.Length)
            throw new InvalidConfigurationException();

        if (IsPlaid)
        {
            Item = Required("ITEM_ID");
            Key = Required("CLIENT_ID");
            Secret = Required("SECRET");
            Token = Required("ACCESS_TOKEN");
            var marker = $"access-{Environment}-";
            if (!Identifier(Item) || !Token.StartsWith(marker, StringComparison.Ordinal) || Token.Length == marker.Length
                || (Provider == "plaid-investments" && Accounts.Length != 1))
                throw new InvalidConfigurationException();
            return;
        }

        switch (Provider)
        {
            case "alpaca":
                Key = Required("KEY_ID");
                Secret = Required("SECRET_KEY");
                if (string.Equals(Account, "unknown", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidConfigurationException();
                break;
            case "snaptrade":
                if (!Guid.TryParseExact(Account, "D", out var guid) || guid == Guid.Empty)
                    throw new InvalidConfigurationException();
                Token = Required("ACCESS_TOKEN");
                break;
            case "schwab":
                if (Required("CURRENCY") != "USD")
                    throw new InvalidConfigurationException();
                Token = Required("ACCESS_TOKEN");
                break;
            case "ibkr-web":
                if (Account.StartsWith("DU", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidConfigurationException();
                break;
            case "ibkr":
                Port = Number("PORT");
                ClientId = Number("CLIENT_ID");
                var paper = Environment == "paper";
                var start = paper ? "DU" : "U";
                if (Required("READ_ONLY") != "1" || !Account.StartsWith(start, StringComparison.Ordinal)
                    || Account.Length == start.Length || !Account.Skip(start.Length).All(char.IsAsciiDigit)
                    || (paper ? Port is not (7497 or 4002) : Port is not (7496 or 4001)))
                    throw new InvalidConfigurationException();
                break;
            case "robinhood":
                Port = Number("BRIDGE_PORT");
                if (Port < 1024 || Port == 5000)
                    throw new InvalidConfigurationException();
                Token = Required("ACCESS_TOKEN");
                break;
            default:
                throw new InvalidConfigurationException();
        }

        if (Provider is "snaptrade" or "schwab" or "robinhood" && !BrokerageSnapshotReader.ValidToken(Token))
            throw new InvalidConfigurationException();
    }

    internal static bool Identifier(string value) => value is { Length: > 0 and <= 128 }
        && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}

internal sealed class InvalidConfigurationException : Exception;
