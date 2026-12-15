using CarCharge.Api.Services;
using Xunit;

namespace CarCharge.Api.Tests.Services;

public class MqttHostedServiceTests
{
    [Theory]
    [InlineData("0", "0")]
    [InlineData("0.42", "0.42")]
    [InlineData("+0.42", "0.42")]
    [InlineData(" 0.30000 ", "0.30000")]
    public void TryParseCostPayload_AcceptsValidDecimal(string payload, string expected)
    {
        Assert.True(MqttHostedService.TryParseCostPayload(payload, out var cost));
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), cost);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-0.01")]
    [InlineData("0,42")]
    [InlineData("1,000")]
    [InlineData("abc")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("0.42 kWh")]
    public void TryParseCostPayload_RejectsInvalidPayload(string payload)
    {
        Assert.False(MqttHostedService.TryParseCostPayload(payload, out _));
    }
}
