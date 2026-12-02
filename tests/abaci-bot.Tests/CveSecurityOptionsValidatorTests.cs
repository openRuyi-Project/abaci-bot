using abaci_bot.Options;
using Xunit;

namespace abaci_bot.Tests;

public class CveSecurityOptionsValidatorTests
{
    private readonly CveSecurityOptionsValidator _validator = new();

    [Fact]
    public void Validate_Defaults_Succeeds()
    {
        var result = _validator.Validate(null, new CveSecurityOptions());

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.05)]
    [InlineData(-1)]
    [InlineData(301)]
    [InlineData(1e300)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Validate_OutOfRangeOrNonFiniteRequestTimeout_Fails(double timeoutSeconds)
    {
        var options = new CveSecurityOptions
        {
            RequestTimeoutSeconds = timeoutSeconds
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failures);
        Assert.Contains(result.Failures, f => f.Contains(nameof(CveSecurityOptions.RequestTimeoutSeconds), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-0.5)]
    [InlineData(8761)]
    [InlineData(1e300)]
    [InlineData(double.NaN)]
    public void Validate_OutOfRangeOrNonFiniteCacheDurations_Fails(double hours)
    {
        var options = new CveSecurityOptions
        {
            CacheExpirationHours = hours,
            UnknownCacheExpirationHours = hours
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failures);
        Assert.Contains(result.Failures, f => f.Contains(nameof(CveSecurityOptions.CacheExpirationHours), StringComparison.Ordinal));
        Assert.Contains(result.Failures, f => f.Contains(nameof(CveSecurityOptions.UnknownCacheExpirationHours), StringComparison.Ordinal));
    }
}
