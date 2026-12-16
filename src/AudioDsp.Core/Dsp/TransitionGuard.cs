using System.Numerics;

namespace AudioDsp.Core;

public sealed class TransitionGuard
{
    private readonly Vector2[] pending;
    private readonly float[] fade;
    private readonly int quietFrames;
    private int position;
    private int quiet;
    private int attack;

    public TransitionGuard(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000);
        quietFrames = sampleRate / 1000;
        fade = new float[sampleRate * 4 / 1000];
        for (int frame = 0; frame < fade.Length; frame++)
            fade[frame] = Smooth((float)frame / (fade.Length - 1));
        pending = new Vector2[fade.Length + quietFrames];
        quiet = quietFrames;
    }

    public int LatencyFrames => pending.Length;
    public long Discontinuities { get; private set; }
    public long SmoothedCuts { get; private set; }

    public void Process(Span<float> stereo, bool discontinuity = false)
    {
        if ((stereo.Length & 1) != 0)
            throw new ArgumentException("Expected stereo frames.", nameof(stereo));
        if (discontinuity)
        {
            if (quiet < quietFrames) FadeTail(quiet);
            quiet = quietFrames;
            attack = 0;
            Discontinuities++;
        }
        for (int index = 0; index < stereo.Length; index += 2)
        {
            var sample = new Vector2(stereo[index], stereo[index + 1]);
            var output = pending[position];
            if (Peak(sample) <= 0.000064f)
            {
                if (quiet < quietFrames && ++quiet == quietFrames)
                {
                    FadeTail(quietFrames - 1);
                    attack = 0;
                }
            }
            else
                quiet = 0;

            if (quiet == quietFrames)
                sample = Vector2.Zero;
            else if (attack < fade.Length)
                sample *= fade[attack++];
            pending[position] = sample;
            if (++position == pending.Length) position = 0;
            if (quiet < quietFrames && attack == fade.Length)
                SmoothIsolatedStep();
            stereo[index] = output.X;
            stereo[index + 1] = output.Y;
        }
    }

    private void FadeTail(int silentFrames)
    {
        int cursor = Wrap(position - silentFrames);
        for (int offset = 0; offset < fade.Length; offset++)
        {
            cursor = Wrap(cursor - 1);
            pending[cursor] *= fade[offset];
        }
    }

    private void SmoothIsolatedStep()
    {
        int after = Wrap(position - quietFrames);
        int before = Wrap(after - 1);
        float jump = Peak(pending[after] - pending[before]);
        if (jump < 0.08f) return;

        int left = before, right = after;
        float limit = jump / 8;
        for (int offset = 1; offset < quietFrames; offset++)
        {
            int prior = Wrap(left - 1);
            int next = Wrap(right + 1);
            if (Peak(pending[left] - pending[prior]) >= limit || Peak(pending[next] - pending[right]) >= limit)
                return;
            left = prior;
            right = next;
        }

        int span = 2 * quietFrames - 1;
        for (int offset = 1; offset < span; offset++)
            pending[Wrap(left + offset)] = Vector2.Lerp(pending[left], pending[right], Smooth((float)offset / span));
        SmoothedCuts++;
    }

    private int Wrap(int index) => index < 0 ? index + pending.Length : index >= pending.Length ? index - pending.Length : index;
    private static float Peak(Vector2 sample) => Math.Max(Math.Abs(sample.X), Math.Abs(sample.Y));
    private static float Smooth(float value) => value * value * (3 - 2 * value);
}
