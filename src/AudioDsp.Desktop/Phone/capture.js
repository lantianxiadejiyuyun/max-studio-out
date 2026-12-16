class MicrophoneCapture extends AudioWorkletProcessor {
  constructor() {
    super();
    this.capture = null;
    this.nextFrame = null;
    this.peak = 0;
    this.reportAt = 0;
    this.port.onmessage = ({ data }) => {
      this.capture = data;
      this.nextFrame = null;
      this.peak = 0;
    };
  }

  process(inputs) {
    const samples = inputs[0][0];
    if (this.capture) {
      if (!samples?.length && this.nextFrame === null) return true;
      if (!samples?.length || (this.nextFrame !== null && currentFrame !== this.nextFrame)) {
        this.port.postMessage({ gap: true });
        return false;
      }
      this.nextFrame = currentFrame + samples.length;
      const pcm = samples.slice();
      this.port.postMessage({ ...this.capture, frame: currentFrame, pcm }, [pcm.buffer]);
    } else if (samples?.length) {
      for (let index = 0; index < samples.length; index++) {
        this.peak = Math.max(this.peak, Math.abs(samples[index]));
      }
      if (currentFrame + samples.length >= this.reportAt) {
        this.port.postMessage({ peak: this.peak });
        this.peak = 0;
        this.reportAt = currentFrame + samples.length + sampleRate / 50;
      }
    }
    return true;
  }
}

registerProcessor("microphone-capture", MicrophoneCapture);
