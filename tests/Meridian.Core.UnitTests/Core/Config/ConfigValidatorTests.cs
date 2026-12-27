using FluentAssertions;
using Meridian.Core.Config;
using Xunit;

namespace Meridian.Tests.Core.Config;

public class ConfigValidatorTests
{
    private readonly AppConfigValidator _validator;

    public ConfigValidatorTests()
    {
        _validator = new AppConfigValidator();
    }

    [Fact]
    public void Validate_DefaultConfig_IsValid()
    {
        var config = new AppConfig();

        var result = _validator.Validate(config);

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(12, true)]
    [InlineData(-2, false)]
    public void Validate_StreamingReconnectLimit_AcceptsMinusOneAndUp(int? limit, bool valid)
    {
        var config = new AppConfig(DataSources: new DataSourcesConfig { MaxReconnectAttempts = limit });

        _validator.Validate(config).IsValid.Should().Be(valid);
    }

    [Fact]
    public void Validate_EmptyDataRoot_IsInvalid()
    {
        var config = new AppConfig(DataRoot: "");

        var result = _validator.Validate(config);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == "DataRoot");
    }

    [Fact]
    public void Validate_AlpacaWithoutApiKeys_IsInvalid()
    {
        var config = new AppConfig(
            DataSource: DataSourceKind.Alpaca,
            Alpaca: new AlpacaOptions
            {
                KeyId = "",
                SecretKey = ""
            });

        var result = _validator.Validate(config);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName.Contains("KeyId"));
    }

    [Fact]
    public void Validate_AlpacaWithPlaceholderKeys_IsInvalid()
    {
        var config = new AppConfig(
            DataSource: DataSourceKind.Alpaca,
            Alpaca: new AlpacaOptions
            {
                KeyId = "__SET_ME__",
                SecretKey = "__SET_ME__"
            });

        var result = _validator.Validate(config);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName.Contains("KeyId"));
    }

    [Fact]
    public void Validate_AlpacaWithValidKeys_IsValid()
    {
        var config = new AppConfig(
            DataSource: DataSourceKind.Alpaca,
            Alpaca: new AlpacaOptions
            {
                KeyId = "AKXXXXXXXXXXXXXXXX",
                SecretKey = "secretxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx",
                Feed = "iex"
            });

        var result = _validator.Validate(config);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_AlpacaWithInvalidFeed_IsInvalid()
    {
        var config = new AppConfig(
            DataSource: DataSourceKind.Alpaca,
            Alpaca: new AlpacaOptions
            {
                KeyId = "AKXXXXXXXXXXXXXXXX",
                SecretKey = "secretxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx",
                Feed = "invalid"
            });

        var result = _validator.Validate(config);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName.Contains("Feed"));
    }

    [Fact]
    public void Validate_IB_DoesNotRequireAlpacaConfig()
    {
        var config = new AppConfig(
            DataSource: DataSourceKind.IB,
            IB: new IBOptions(),
            Alpaca: null);

        var result = _validator.Validate(config);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void IBOptions_Defaults_ArePaperSafe()
    {
        var options = new IBOptions();

        options.Port.Should().Be(7497);
        options.ClientId.Should().Be(1);
        options.UsePaperTrading.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(17)]
    public void IBOptions_DefaultClientIds_KeepBrokerageOnTheBaseIdAndAreDistinct(int clientId)
    {
        var options = new IBOptions(ClientId: clientId);

        options.ResolveClientIds().Should().Be(
            new IBClientIdAssignments(clientId, clientId + 1, clientId + 2, clientId + 3));
        ConfigValidationPipeline.CreateDefault()
            .Validate(new AppConfig(DataSource: DataSourceKind.IB, IB: options))
            .Should().NotContain(result => result.IsError);
    }

    [Theory]
    [InlineData(7, 7, null, "Brokerage and Data share client ID 7")]
    // An override can also collide with a role left on its default: base 1 puts Data on 2.
    [InlineData(null, null, 2, "Data and Backfill share client ID 2")]
    public void ConfigValidationPipeline_RejectsSharedIbClientIds(int? brokerage, int? data, int? backfill, string conflict)
    {
        var config = new AppConfig(
            DataSource: DataSourceKind.IB,
            IB: new IBOptions(ClientIds: new IBClientIdOptions(brokerage, data, backfill)));

        var error = ConfigValidationPipeline.CreateDefault().Validate(config)
            .Should().ContainSingle(result => result.IsError).Subject;

        error.Property.Should().Be("IB.ClientIds");
        error.Message.Should().StartWith(IBOptionsValidator.DuplicateClientIdErrorCode).And.Contain(conflict);
        error.Suggestion.Should().NotBeNullOrWhiteSpace();
        _validator.Validate(config).Errors.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(IBOptionsValidator.DuplicateClientIdErrorCode);
    }

    [Fact]
    public void ConfigValidationPipeline_RejectsNegativeIbRoleClientId()
    {
        var config = new AppConfig(
            DataSource: DataSourceKind.IB,
            IB: new IBOptions(ClientIds: new IBClientIdOptions(Backfill: -1)));

        ConfigValidationPipeline.CreateDefault().Validate(config)
            .Should().ContainSingle(result => result.IsError)
            .Which.Property.Should().Be("IB.ClientIds");
    }

    [Fact]
    public void ConfigValidationPipeline_WarnsWhenIbIsSetToLiveTrading()
    {
        var pipeline = ConfigValidationPipeline.CreateDefault();
        var config = new AppConfig(
            DataSource: DataSourceKind.IB,
            IB: new IBOptions(UsePaperTrading: false));

        var results = pipeline.Validate(config);

        results.Should().Contain(r =>
            r.Property == "IB.UsePaperTrading" &&
            r.Severity == ConfigValidationSeverity.Warning);
    }

    [Fact]
    public void ConfigValidationPipeline_WarnsWhenLocalClientPortalHttpsDisablesSelfSignedCertificates()
    {
        var pipeline = ConfigValidationPipeline.CreateDefault();
        var config = new AppConfig(
            IBClientPortal: new IBClientPortalOptions(
                Enabled: true,
                BaseUrl: "https://localhost:5000",
                AllowSelfSignedCertificates: false));

        var results = pipeline.Validate(config);

        results.Should().Contain(r =>
            r.Property == "IBClientPortal.AllowSelfSignedCertificates" &&
            r.Severity == ConfigValidationSeverity.Warning);
    }

    [Fact]
    public void Validate_ValidSymbolConfig_IsValid()
    {
        var config = new AppConfig(
            Symbols:
            [
                new SymbolConfig(
                    Symbol: "SPY",
                    SubscribeTrades: true,
                    SubscribeDepth: true,
                    DepthLevels: 10,
                    SecurityType: "STK",
                    Exchange: "SMART",
                    Currency: "USD")
            ]);

        var result = _validator.Validate(config);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_EmptySymbol_IsInvalid()
    {
        var config = new AppConfig(
            Symbols:
            [
                new SymbolConfig(Symbol: "")
            ]);

        var result = _validator.Validate(config);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName.Contains("Symbol"));
    }

    [Fact]
    public void Validate_InvalidDepthLevels_IsInvalid()
    {
        var config = new AppConfig(
            Symbols:
            [
                new SymbolConfig(
                    Symbol: "SPY",
                    DepthLevels: 100)
            ]);

        var result = _validator.Validate(config);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName.Contains("DepthLevels"));
    }

    [Fact]
    public void Validate_InvalidSecurityType_IsInvalid()
    {
        var config = new AppConfig(
            Symbols:
            [
                new SymbolConfig(
                    Symbol: "SPY",
                    SecurityType: "INVALID")
            ]);

        var result = _validator.Validate(config);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName.Contains("SecurityType"));
    }

    [Theory]
    [InlineData("STK")]
    [InlineData("ETF")]
    [InlineData("OPT")]
    [InlineData("IND_OPT")]
    [InlineData("FOP")]
    [InlineData("FUT")]
    [InlineData("SSF")]
    [InlineData("CASH")]
    [InlineData("FOREX")]
    [InlineData("FX")]
    [InlineData("IND")]
    [InlineData("CMDTY")]
    [InlineData("CRYPTO")]
    [InlineData("CFD")]
    [InlineData("BOND")]
    [InlineData("FUND")]
    [InlineData("WAR")]
    [InlineData("BAG")]
    [InlineData("MARGIN")]
    public void Validate_ValidSecurityTypes_AreValid(string securityType)
    {
        var config = new AppConfig(
            Symbols:
            [
                new SymbolConfig(
                    Symbol: "TEST",
                    SecurityType: securityType)
            ]);

        var result = _validator.Validate(config);

        result.Errors.Should().NotContain(e => e.PropertyName.Contains("SecurityType"));
    }
}
