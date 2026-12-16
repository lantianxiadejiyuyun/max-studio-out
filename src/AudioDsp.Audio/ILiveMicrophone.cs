namespace AudioDsp.Audio;

public interface ILiveMicrophone
{
    int SampleRate { get; }
    IDisposable BeginLive(Action<ReadOnlyMemory<float>, bool> receive);
}
