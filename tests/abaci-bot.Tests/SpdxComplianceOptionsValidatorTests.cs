using abaci_bot.Options;
using Xunit;

namespace abaci_bot.Tests;

public class SpdxComplianceOptionsValidatorTests
{
    private readonly SpdxComplianceOptionsValidator _validator = new();

    [Fact]
    public void Validate_Defaults_Succeeds()
    {
        var result = _validator.Validate(null, new SpdxComplianceOptions());

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_NonPositiveMaxDegreeOfParallelism_Fails(int parallelism)
    {
        var options = new SpdxComplianceOptions
        {
            MaxDegreeOfParallelism = parallelism
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failures);
        Assert.Contains(result.Failures, f => f.Contains(nameof(SpdxComplianceOptions.MaxDegreeOfParallelism), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(8761)]
    [InlineData(1e300)]
    [InlineData(double.NaN)]
    public void Validate_InvalidAutoUpdateIntervalHours_Fails(double hours)
    {
        var options = new SpdxComplianceOptions
        {
            AutoUpdateIntervalHours = hours
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failures);
        Assert.Contains(result.Failures, f => f.Contains(nameof(SpdxComplianceOptions.AutoUpdateIntervalHours), StringComparison.Ordinal));
    }
}
