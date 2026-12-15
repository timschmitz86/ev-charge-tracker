using CarCharge.Api.Interfaces;
using CarCharge.Api.Models;

namespace CarCharge.Api.Services;

// Keeps charging persistence independent of optional integrations when MQTT is disabled.
public sealed class NullChargingEventPublisher : IChargingEventPublisher
{
    public static readonly NullChargingEventPublisher Instance = new();

    private NullChargingEventPublisher()
    {
    }

    public void ChargingStarted(ActiveSession session)
    {
    }

    public void ChargingFinished(ChargingEntry entry)
    {
    }

    public void CostChanged(decimal costPerKwh)
    {
    }
}
