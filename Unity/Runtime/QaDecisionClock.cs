using System;

namespace Kcccr.QaFramework
{
    // A decision boundary can be a few nanoseconds ahead due to float rounding.
    // Consume it exactly once, retaining only genuine overshoot for non-integral periods.
    public struct QaDecisionClock
    {
        private double elapsed;

        public bool Tick(float step, float interval)
        {
            elapsed += step;
            if (elapsed + 1e-7 < interval) return false;
            elapsed = Math.Max(0, elapsed - interval) % interval;
            return true;
        }
    }
}
