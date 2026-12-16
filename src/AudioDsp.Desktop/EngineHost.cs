using AudioDsp.Audio;
using AudioDsp.Core;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace AudioDsp.Desktop;

internal sealed class EngineHost : IDisposable
{
    private readonly BlockingCollection<Action<AudioEngine>> commands = new();
    private readonly Thread thread;
    private EngineSettings? pending;
    private volatile EngineStatus snapshot = new(false, "就绪", 0, 0, []);
    private volatile DeviceInfo[]? devices;
    private volatile DeviceInfo? volumeSource;
    private volatile SourceVolume? sourceVolume;
    private volatile string? deviceError;
    private long refreshAfter;

    internal EngineHost()
    {
        thread = new Thread(Serve) { Name = "AudioDSP Control", IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    internal EngineStatus Status => snapshot;
    internal DeviceInfo[]? Devices => devices;
    internal SourceVolume? SourceVolume => sourceVolume;
    internal void TrackSource(DeviceInfo? source) => volumeSource = source;
    internal string? DeviceError => deviceError;
    internal void RequestRefresh() => Interlocked.Exchange(ref refreshAfter, 0);

    internal void Apply(EngineSettings settings) => Interlocked.Exchange(ref pending, settings);

    internal Task StartAsync(EngineSettings settings, ILiveMicrophone? microphone = null) => Enqueue(engine =>
    {
        Interlocked.Exchange(ref pending, null);
        engine.Start(settings, microphone);
        snapshot = engine.Snapshot();
        SettingsStore.Log($"已请求启动 · {settings.Outputs.Count(route => route.Enabled)} 路 · 缓冲 {settings.BufferMs} ms");
    });

    internal Task StopAsync() => Enqueue(engine =>
    {
        Interlocked.Exchange(ref pending, null);
        engine.Stop();
        snapshot = new(false, "已停止", 0, 0, []);
        SettingsStore.Log("已停止引擎");
    });

    private Task Enqueue(Action<AudioEngine> operation)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        commands.Add(engine =>
        {
            try
            {
                operation(engine);
                done.TrySetResult();
            }
            catch (Exception error)
            {
                SettingsStore.Log(error.ToString());
                done.TrySetException(error);
            }
        });
        return done.Task;
    }

    private void Serve()
    {
        using var engine = new AudioEngine();
        using var volume = new SourceVolumeReader();
        var timer = Stopwatch.StartNew();
        string lastMessage = "";
        while (!commands.IsCompleted)
        {
            try
            {
                if (commands.TryTake(out var command, 30))
                    command(engine);
                if (Interlocked.Exchange(ref pending, null) is { } settings)
                    engine.Update(settings);
                if (timer.ElapsedMilliseconds >= 75)
                {
                    timer.Restart();
                    sourceVolume = volume.Read(volumeSource);
                    engine.SetSourceVolume(sourceVolume);
                    snapshot = engine.Snapshot();
                    string current = snapshot.Message + string.Join("", snapshot.Routes.Select(route => $" · {route.Message}"));
                    if (snapshot.Running && lastMessage != current)
                        SettingsStore.Log(current);
                    lastMessage = current;
                }
                if (Environment.TickCount64 >= Interlocked.Read(ref refreshAfter))
                {
                    Interlocked.Exchange(ref refreshAfter, Environment.TickCount64 + 5000);
                    try
                    {
                        var active = AudioEngine.Enumerate();
                        if (devices == null || !active.SequenceEqual(devices))
                            devices = active;
                        deviceError = null;
                    }
                    catch (Exception error)
                    {
                        deviceError = error.Message;
                        devices ??= [];
                    }
                }
            }
            catch (Exception error)
            {
                try { engine.Stop(); } catch (Exception stopError) { SettingsStore.Log(stopError.Message); }
                SettingsStore.Log(error.ToString());
                snapshot = new(false, error.Message, 0, 0, []);
                Thread.Sleep(100);
            }
        }
    }

    public void Dispose()
    {
        commands.CompleteAdding();
        if (thread.Join(3500))
            commands.Dispose();
    }
}
