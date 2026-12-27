using System.Data.Common;
using FluentAssertions;
using Meridian.Core.Config;
using Xunit;

namespace Meridian.Tests.Core.Config;

public sealed class SensitiveValueMaskerTests
{
    [Theory]
    [InlineData("Server=db;Password=synthetic-value", "Password", "********")]
    [InlineData("Server=db;pWd = 'synthetic;value';", "Pwd", "********")]
    [InlineData("Secret=synthetic-value;Server=db", "Secret", "********")]
    [InlineData("Server=db;AccountKey=synthetic+/=", "AccountKey", "****************")]
    public void MaskConnectionString_MasksCompleteField(string input, string key, string mask)
    {
        var masked = SensitiveValueMasker.MaskConnectionString(input);

        var parsed = new DbConnectionStringBuilder { ConnectionString = masked };
        parsed["Server"].Should().Be("db");
        parsed[key].Should().Be(mask);
    }

    [Fact]
    public void MaskConnectionString_RedactsMalformedInputInFull()
    {
        SensitiveValueMasker.MaskConnectionString("Server=db;Password='synthetic;value")
            .Should().Be("[REDACTED]");
    }
}
