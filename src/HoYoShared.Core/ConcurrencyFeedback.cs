using System.Diagnostics;

namespace HoYoShared.Core;

// Compare aggregate work per wall-clock interval, including overlapping operations.
internal sealed class ConcurrencyFeedback(int maximum, int initial, double latencyTarget, Func<double>? milliseconds = null)
{
    readonly object gate = new();
    readonly int maximumLimit = maximum;
    readonly Func<double> clock = milliseconds ?? (() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
    int limit = Math.Clamp(initial, 1, maximum), ceiling = maximum, active, peak, samples, cooldown;
    int baselineLimit, direction, nextDirection = 1;
    double start, work, normalizedLatency, tail, baselineRate, baselineTail;
    public int Limit { get { lock (gate) return limit; } }
    public int Constrain(int value)
    {
        lock (gate)
        {
            ceiling = Math.Clamp(value, 1, maximumLimit);
            if (limit > ceiling)
            { limit = ceiling; Reset(); }
            return limit;
        }
    }
    public void Started()
    {
        lock (gate)
        {
            if (active == 0 && samples == 0)
                start = clock();
            peak = Math.Max(peak, ++active);
        }
    }
    public int Backoff()
    {
        lock (gate)
        { limit = Math.Max(1, limit - 1); Reset(); cooldown = 4; return limit; }
    }
    public int Completed(long bytes, double elapsed, bool success)
    {
        lock (gate)
        {
            active--;
            if (!success)
                return Backoff();
            work += Math.Max(0, bytes);
            normalizedLatency += elapsed / Math.Max(1, bytes / 1048576.0);
            tail = Math.Max(tail, elapsed);
            double duration = clock() - start;
            if (++samples < 16 || duration < 50)
                return limit;
            double rate = work / Math.Max(1, duration), latency = normalizedLatency / samples;
            bool saturated = work > 0 && peak >= limit;
            if (direction != 0)
            {
                bool accepted = direction > 0
                    ? rate >= baselineRate * 1.05 && tail <= Math.Max(1, baselineTail) * 1.5
                    : rate >= baselineRate * 0.97 && tail <= Math.Max(1, baselineTail) * 1.5;
                if (!accepted)
                    limit = Math.Min(ceiling, baselineLimit);
                nextDirection = accepted ? direction : -direction;
                direction = 0;
                cooldown = accepted ? 1 : 4;
                baselineRate = accepted ? rate : baselineRate;
                baselineTail = accepted ? tail : baselineTail;
            }
            else if (cooldown > 0)
                cooldown--;
            else if (saturated)
            {
                int step = limit > 1 && (latency > latencyTarget * 4 || nextDirection < 0) ? -1 : 1;
                int next = Math.Clamp(limit + step, 1, ceiling);
                if (next == limit && limit > 1)
                    next = limit - 1;
                if (next != limit)
                {
                    baselineLimit = limit;
                    baselineRate = rate;
                    baselineTail = tail;
                    direction = Math.Sign(next - limit);
                    limit = next;
                }
            }
            samples = 0;
            work = normalizedLatency = tail = 0;
            peak = active;
            start = clock();
            return limit;
        }
    }
    void Reset()
    {
        direction = 0;
        baselineRate = baselineTail = 0;
        samples = 0;
        work = normalizedLatency = tail = 0;
        peak = active;
        start = clock();
    }
}
