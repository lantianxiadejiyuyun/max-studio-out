using System;
using System.Threading;

namespace AudioDsp.Core;

internal sealed class ClockRecovery(int targetMs)
{
    private const double MaxCorrectionPpm = 1500;
    private const double SlewPpmPerSecond = 80;
    private const double ProportionalPpmPerMs = 50;
    private const double AcquisitionSeconds = 8;
    private const double TrackingSeconds = 90;

    private double startupSeconds;
    private double trackingSeconds;
    private double startupOffsetMs;
    private double predictedErrorMs;
    private double estimatedPpm;
    private double correctionPpm;

    public double DriftPpm => Volatile.Read(ref estimatedPpm);
    public double CorrectionPpm => correctionPpm;

    public double ReserveMs(double packetMs) => targetMs - Math.Min(packetMs * 0.5, targetMs * 0.25);

    public void Reset()
    {
        startupSeconds = 0;
        trackingSeconds = 0;
        startupOffsetMs = 0;
        predictedErrorMs = 0;
        Volatile.Write(ref estimatedPpm, 0);
        correctionPpm = 0;
    }

    public void Update(double bufferedMs, double durationSeconds, double timeErrorMs)
    {
        double packetMs = durationSeconds * 1000;
        double remainingMs = bufferedMs - packetMs;
        double errorMs = remainingMs - ReserveMs(packetMs);
        if (startupSeconds < 1)
        {
            startupSeconds += durationSeconds;
            startupOffsetMs += (errorMs - startupOffsetMs) * durationSeconds / startupSeconds;
            return;
        }

        double limitMs = Math.Min(8, targetMs * 0.2);
        double observed = errorMs - Math.Clamp(startupOffsetMs, -limitMs, limitMs);
        if (double.IsFinite(timeErrorMs) && Math.Abs(timeErrorMs) < 25 &&
            remainingMs >= Math.Max(6, targetMs * 0.25) && remainingMs <= targetMs + 25)
            observed = timeErrorMs;
        double innovation = observed - predictedErrorMs;
        if (remainingMs < Math.Max(4.5, targetMs * 0.2) || remainingMs > targetMs + 20)
            trackingSeconds = 0;
        else
            trackingSeconds = Math.Min(trackingSeconds + durationSeconds, TrackingSeconds * 6);
        double horizon = Math.Max(trackingSeconds / 6, AcquisitionSeconds);
        double gain = 1 - Math.Exp(-durationSeconds / horizon);
        predictedErrorMs += gain * (2 - gain) * innovation;
        double estimate = estimatedPpm + gain * gain * innovation * 1000 / durationSeconds;
        Volatile.Write(ref estimatedPpm, Math.Clamp(estimate, -MaxCorrectionPpm, MaxCorrectionPpm));

        double requested = Math.Clamp(estimatedPpm + ProportionalPpmPerMs * predictedErrorMs,
            -MaxCorrectionPpm, MaxCorrectionPpm);
        double maxChange = SlewPpmPerSecond * durationSeconds;
        double change = Math.Clamp(requested - correctionPpm, -maxChange, maxChange);
        double appliedPpm = correctionPpm + change * 0.5;
        predictedErrorMs += (estimatedPpm - appliedPpm) * durationSeconds / 1000;
        correctionPpm += change;
    }
}
