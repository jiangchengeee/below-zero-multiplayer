using System;

namespace BelowZeroMultiplayer.WorldSync.Core
{
    // Arrival times use one receiver's monotonic clock. Never extrapolate
    // a passenger beyond the last confirmed train transform.
    public sealed class MotionTimeline
    {
        private double _last = -1, _mean = 0.033, _jitter = 0.006;
        private double _render = double.NegativeInfinity;
        public double Delay { get; private set; } = 0.060;

        public void Observe(double time)
        {
            if (time <= _last) return;
            double delta = time - _last;
            if (_last < 0 || delta > 1)
            {
                _mean = 0.033;
                _jitter = 0.006;
                Delay = 0.060;
            }
            else
            {
                double interval = Math.Min(0.120, delta);
                _jitter += (Math.Abs(interval - _mean) - _jitter) * 0.12;
                _mean += (interval - _mean) * 0.08;
                double target = Math.Max(0.035, Math.Min(0.105, _mean + 1.5 * _jitter + 0.004));
                Delay += Math.Max(-0.002, Math.Min(0.005, target - Delay));
            }
            _last = time;
        }

        public double RenderAt(double now)
        {
            _render = Math.Max(_render, now - Delay);
            return _render;
        }
    }
}
