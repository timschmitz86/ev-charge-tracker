using CarCharge.Api.Models;

namespace CarCharge.Api.Interfaces;

public interface IMqttPublisher
{
    void PublishChargingStarted(ActiveSession session, decimal costPerKwh);
    void PublishChargingFinished(ChargingEntry entry, decimal costPerKwh);
    void PublishCostState(decimal costPerKwh);
}
