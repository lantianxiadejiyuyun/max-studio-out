namespace AudioDsp.Core;

public sealed class DspProcessor
{
    private readonly int _sampleRate;
    private readonly bool _buffered;
    private readonly int _fadeFrames;
    private readonly int _gainFrames;
    private readonly Frame[] _history;
    private int _writeIndex;
    private volatile RenderPlan _requested;
    private RenderPlan _active;
    private RenderPlan? _incoming;
    private SectionState[] _states = new SectionState[DspDesign.MaxSections];
    private SectionState[] _incomingStates = new SectionState[DspDesign.MaxSections];
    private int _fadePosition;
    private bool _shareFilterState;
    private bool _started;
    private double _gain;
    private double _targetGain;
    private double _gainStep;
    private int _gainRemaining;

    public DspProcessor(int sampleRate, OutputSettings initial, bool buffered = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentNullException.ThrowIfNull(initial);
        _sampleRate = sampleRate;
        _buffered = buffered;
        _fadeFrames = Math.Max(1, sampleRate / 50);
        _gainFrames = Math.Max(1, sampleRate / 200);
        int lookahead = buffered ? (int)Math.Ceiling(DspDesign.PlaybackLookaheadMs * sampleRate / 1000) : 0;
        _history = new Frame[checked(sampleRate * DspDesign.MaxDelaySeconds + lookahead + DspDesign.MaxDelayTaps)];
        _active = _requested = RenderPlan.Create(initial, sampleRate, null, buffered);
    }

    public void Configure(OutputSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _requested = RenderPlan.Create(settings, _sampleRate, _requested, _buffered);
    }

    public void Process(Span<float> stereo, float gain)
    {
        if ((stereo.Length & 1) != 0)
            throw new ArgumentException("Expected interleaved stereo frames.", nameof(stereo));
        if (stereo.IsEmpty)
            return;

        var requested = _requested;
        if (!float.IsFinite(gain))
            gain = 0;
        if (!_started)
        {
            _active = requested;
            _gain = _targetGain = gain;
            _started = true;
        }
        else if (gain != _targetGain)
        {
            _targetGain = gain;
            _gainRemaining = _gainFrames;
            _gainStep = (_targetGain - _gain) / _gainFrames;
        }

        for (int offset = 0; offset < stereo.Length; offset += 2)
        {
            if (_incoming is null && _active != requested)
                BeginFade(requested);

            float left = stereo[offset];
            float right = stereo[offset + 1];
            _history[_writeIndex] = new Frame(float.IsFinite(left) ? left : 0, float.IsFinite(right) ? right : 0);
            var delayed = ReadDelay(_active);
            var output = _incoming is { } incoming
                ? Crossfade(delayed, incoming)
                : _active.Route(Filter(delayed, _active.Sections, _states));
            if (++_writeIndex == _history.Length)
                _writeIndex = 0;

            if (_gainRemaining > 0)
                _gain = --_gainRemaining == 0 ? _targetGain : _gain + _gainStep;
            stereo[offset] = ToSample(output.Left * _gain);
            stereo[offset + 1] = ToSample(output.Right * _gain);
        }
    }

    private static float ToSample(double value) => (float)Math.Clamp(value, float.MinValue, float.MaxValue);

    private Frame ReadDelay(RenderPlan plan)
    {
        int position = _writeIndex - plan.FirstLag;
        if (position < 0)
            position += _history.Length;
        if (plan.Taps.Length == 1)
            return _history[position];

        double left = 0;
        double right = 0;
        foreach (double tap in plan.Taps)
        {
            var frame = _history[position];
            left += tap * frame.Left;
            right += tap * frame.Right;
            if (--position < 0)
                position = _history.Length - 1;
        }
        return new Frame(left, right);
    }

    private void BeginFade(RenderPlan incoming)
    {
        _incoming = incoming;
        _fadePosition = 0;
        int common = 0;
        while (common < _active.Sections.Length && common < incoming.Sections.Length
            && _active.Sections[common] == incoming.Sections[common])
            common++;
        bool sameDelay = _active.DelayFrames == incoming.DelayFrames;
        _shareFilterState = common == _active.Sections.Length && common == incoming.Sections.Length
            && (sameDelay || _active.SameRouting(incoming));
        if (_shareFilterState)
            return;

        if (!sameDelay)
            common = 0;
        _states.AsSpan(0, common).CopyTo(_incomingStates);
        _incomingStates.AsSpan(common).Clear();
    }

    private Frame Crossfade(Frame delayed, RenderPlan incoming)
    {
        double progress = (double)++_fadePosition / _fadeFrames;
        double weight = progress * progress * (3 - 2 * progress);
        var nextDelay = incoming.DelayFrames == _active.DelayFrames ? delayed : ReadDelay(incoming);
        Frame previous;
        Frame next;
        if (_shareFilterState)
        {
            var filtered = Filter(Frame.Blend(delayed, nextDelay, weight), _active.Sections, _states);
            previous = _active.Route(filtered);
            next = incoming.Route(filtered);
        }
        else
        {
            previous = _active.Route(Filter(delayed, _active.Sections, _states));
            next = incoming.Route(Filter(nextDelay, incoming.Sections, _incomingStates));
        }

        if (_fadePosition == _fadeFrames)
        {
            if (!_shareFilterState)
                (_states, _incomingStates) = (_incomingStates, _states);
            _active = incoming;
            _incoming = null;
        }
        return Frame.Blend(previous, next, weight);
    }

    private static Frame Filter(Frame input, Biquad[] sections, SectionState[] states)
    {
        for (int index = 0; index < sections.Length; index++)
            input = states[index].Process(input, in sections[index]);
        return input;
    }

    private readonly record struct Frame(double Left, double Right)
    {
        public static Frame Blend(Frame previous, Frame next, double weight) =>
            new(previous.Left + (next.Left - previous.Left) * weight,
                previous.Right + (next.Right - previous.Right) * weight);
    }

    private struct SectionState
    {
        private Frame _first;
        private Frame _second;

        public Frame Process(Frame input, in Biquad section)
        {
            double left = section.B0 * input.Left + _first.Left;
            double right = section.B0 * input.Right + _first.Right;
            if (Math.Abs(left) < 1e-100)
                left = 0;
            if (Math.Abs(right) < 1e-100)
                right = 0;
            _first = new Frame(
                section.B1 * input.Left - section.A1 * left + _second.Left,
                section.B1 * input.Right - section.A1 * right + _second.Right);
            _second = new Frame(
                section.B2 * input.Left - section.A2 * left,
                section.B2 * input.Right - section.A2 * right);
            return new Frame(left, right);
        }
    }

    private sealed class RenderPlan
    {
        private readonly ChannelMode _channel;
        private readonly double _signedGain;
        public readonly Biquad[] Sections;
        public readonly double DelayFrames;
        public readonly int FirstLag;
        public readonly double[] Taps;

        private RenderPlan(ChannelMode channel, double signedGain, Biquad[] sections, double delayFrames)
        {
            _channel = channel;
            _signedGain = signedGain;
            Sections = sections;
            DelayFrames = delayFrames;
            Span<double> taps = stackalloc double[DspDesign.MaxDelayTaps];
            int count = DspDesign.DesignDelay(delayFrames, taps, out FirstLag);
            Taps = taps[..count].ToArray();
        }

        public static RenderPlan Create(OutputSettings settings, int sampleRate, RenderPlan? previous, bool buffered)
        {
            double signedGain = DspDesign.SignedGain(settings);
            double delayFrames = DspDesign.DelayFrames(settings, sampleRate, buffered);
            Span<Biquad> sections = stackalloc Biquad[DspDesign.MaxSections];
            int count = DspDesign.DesignFilters(settings, sampleRate, sections);
            sections = sections[..count];
            if (previous is not null && sections.SequenceEqual(previous.Sections))
            {
                if (previous._channel == settings.Channel && previous._signedGain == signedGain
                    && previous.DelayFrames == delayFrames)
                    return previous;
                return new RenderPlan(settings.Channel, signedGain, previous.Sections, delayFrames);
            }
            return new RenderPlan(settings.Channel, signedGain, sections.ToArray(), delayFrames);
        }

        public bool SameRouting(RenderPlan other) => _channel == other._channel && _signedGain == other._signedGain;

        public Frame Route(Frame input)
        {
            if (_channel == ChannelMode.Stereo)
                return new Frame(input.Left * _signedGain, input.Right * _signedGain);
            double mono = _channel switch
            {
                ChannelMode.Left => input.Left,
                ChannelMode.Right => input.Right,
                _ => (input.Left + input.Right) * 0.5
            };
            double output = mono * _signedGain;
            return new Frame(output, output);
        }
    }
}
