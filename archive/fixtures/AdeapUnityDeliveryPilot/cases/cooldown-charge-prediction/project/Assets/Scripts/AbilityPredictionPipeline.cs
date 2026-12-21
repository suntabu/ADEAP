using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class AbilityPredictionPipeline : MonoBehaviour
    {
        public AbilityCooldownForecast Forecast { get; set; }
        public AbilityChargePool Charges { get; set; }

        public bool TryPredictCast(int sequence, int tick, int duration)
        {
            if (tick < Forecast.ReadyAt || duration < 0 || tick > int.MaxValue - duration ||
                !Charges.TryReserve(sequence)) return false;
            if (Forecast.Predict(sequence, tick, duration)) return true;
            Charges.Resolve(sequence, false);
            return false;
        }

        public bool RecordResult(int sequence, bool spent, int authoritativeReadyTick)
        {
            if (authoritativeReadyTick < 0 || !Charges.Resolve(sequence, spent)) return false;
            Forecast.Reconcile(sequence, authoritativeReadyTick);
            return true;
        }
    }
}
