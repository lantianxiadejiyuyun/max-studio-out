namespace AudioDsp.Audio;

public sealed record MicrophoneCheckResult(float Peak, bool Detected, string Message);

internal sealed class MicrophoneCheck(int sampleRate)
{
    private readonly int window = sampleRate / 50;
    private int frames;
    private int signalWindows;
    private float peak;
    private float minLeft, maxLeft, minRight, maxRight;

    internal void Add(float left, float right)
    {
        if (frames == 0)
        {
            minLeft = maxLeft = left;
            minRight = maxRight = right;
        }
        peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
        minLeft = Math.Min(minLeft, left);
        maxLeft = Math.Max(maxLeft, left);
        minRight = Math.Min(minRight, right);
        maxRight = Math.Max(maxRight, right);
        if (++frames < window) return;
        if (Math.Max(maxLeft - minLeft, maxRight - minRight) >= 0.002f)
            signalWindows++;
        frames = 0;
    }

    internal MicrophoneCheckResult Result()
    {
        if (peak >= 0.99f)
            return new(peak, false, "输入过载。请降低麦克风音量，按正常音量说话后再测。");
        if (peak < 0.0001f)
            return new(peak, false, "输入接近静音。请确认选对麦克风、麦杆已接好、硬件闭麦已解除。先换一个输入再试，不要继续提高扫频音量。");
        if (signalWindows < 5)
            return new(peak, false, "未检测到持续的声音变化。请靠近麦克风说话，检查输入音量、接口和降噪设置。");
        return new(peak, true, "检测到持续输入。确认电平会随说话变化，再把麦克风放回听音位，保持安静并点击「开始测量」。");
    }
}
