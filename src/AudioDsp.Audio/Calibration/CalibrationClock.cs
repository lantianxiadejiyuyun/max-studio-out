namespace AudioDsp.Audio;

internal readonly record struct CalibrationClock(double OriginMs, double Rate, double JitterMs)
{
    public double ToCounter(double streamMs) => OriginMs + Rate * streamMs;
    public double ToStream(double counterMs) => (counterMs - OriginMs) / Rate;

    public static CalibrationClock Fit(IReadOnlyList<(double StreamMs, double CounterMs)> stamps, int durationMs)
    {
        if (stamps.Count < 30 || stamps[0].StreamMs > 500 || stamps[^1].StreamMs < durationMs - 400)
            throw new InvalidOperationException("设备时间戳不足，无法对齐两路播放和麦克风。");

        double meanStream = stamps.Average(point => point.StreamMs);
        double meanCounter = stamps.Average(point => point.CounterMs);
        double covariance = 0;
        double variance = 0;
        foreach (var point in stamps)
        {
            double delta = point.StreamMs - meanStream;
            covariance += delta * (point.CounterMs - meanCounter);
            variance += delta * delta;
        }

        double rate = covariance / variance;
        double origin = meanCounter - meanStream * rate;
        double squaredError = 0;
        double maxError = 0;
        foreach (var point in stamps)
        {
            double error = point.CounterMs - (origin + point.StreamMs * rate);
            squaredError += error * error;
            maxError = Math.Max(maxError, Math.Abs(error));
        }

        double jitter = Math.Sqrt(squaredError / stamps.Count);
        if (!double.IsFinite(jitter) || Math.Abs(rate - 1) > 0.002 || jitter > 0.5 || maxError > 2)
            throw new InvalidOperationException("设备时钟跳动或时间戳不稳定，无法可靠校准。请使用有线设备重试。");

        return new CalibrationClock(origin, rate, jitter);
    }
}
