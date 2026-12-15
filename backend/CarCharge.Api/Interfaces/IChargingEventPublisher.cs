using CarCharge.Api.Models;

namespace CarCharge.Api.Interfaces;

public interface IChargingEventPublisher
{
    void ChargingStarted(ActiveSession session);
    void ChargingFinished(ChargingEntry entry);
    void CostChanged(decimal costPerKwh);
}
