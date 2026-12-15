using CarCharge.Api.Interfaces;
using CarCharge.Api.Models;

namespace CarCharge.Api.Services;

public sealed class NullMqttPublisher : IMqttPublisher
{
    public static readonly NullMqttPublisher Instance = new();

    private NullMqttPublisher()
    {
    }

    public void PublishChargingStarted(ActiveSession session, decimal costPerKwh)
    {
    }

    public void PublishChargingFinished(ChargingEntry entry, decimal costPerKwh)
    {
    }

    public void PublishCostState(decimal costPerKwh)
    {
    }
}
