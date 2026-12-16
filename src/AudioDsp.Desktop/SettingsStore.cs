using AudioDsp.Core;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace AudioDsp.Desktop;

internal sealed record Session(EngineSettings Settings, bool CloseToTray = false, bool StartEngine = false, string Preset = "当前工作区");
internal sealed record Preset(string Name, EngineSettings Settings, int Version = 1);

internal static class SettingsStore
{
    internal static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioDSP");
    internal static readonly string Presets = Path.Combine(Root, "Presets");
    private static readonly string SessionPath = Path.Combine(Root, "session.json");
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static Session? Load()
    {
        if (!File.Exists(SessionPath))
            return null;
        var session = Read<Session>(SessionPath);
        Routing.Validate(session.Settings);
        return session;
    }

    internal static void Save(Session session)
    {
        Routing.Validate(session.Settings);
        Write(SessionPath, session);
    }

    internal static Preset Import(string path)
    {
        var preset = Read<Preset>(path);
        if (preset.Version != 1 || string.IsNullOrWhiteSpace(preset.Name))
            throw new InvalidDataException("无法读取此版本的预设。");
        Routing.Validate(preset.Settings);
        return preset;
    }

    internal static void Export(string path, EngineSettings settings)
    {
        Routing.Validate(settings);
        Write(path, new Preset(Path.GetFileNameWithoutExtension(path), settings));
    }

    private static TData Read<TData>(string file)
    {
        if (new FileInfo(file).Length > 2_000_000)
            throw new InvalidDataException("设置文件过大。");
        return JsonSerializer.Deserialize<TData>(File.ReadAllText(file), Options) ?? throw new InvalidDataException("设置文件为空。");
    }

    private static void Write<TData>(string path, TData data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(data, Options));
            File.Move(temporary, path, true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static bool AutoStart
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupKey);
            return key?.GetValue("AudioDSP") is string command &&
                   command.Equals($"\"{Environment.ProcessPath}\" --tray", StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(StartupKey);
            if (value)
                key.SetValue("AudioDSP", $"\"{Environment.ProcessPath}\" --tray");
            else
                key.DeleteValue("AudioDSP", false);
        }
    }

    internal static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Root);
            var file = Path.Combine(Root, "events.log");
            if (File.Exists(file) && new FileInfo(file).Length > 1_000_000)
                File.Move(file, file + ".previous", true);
            File.AppendAllText(file, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
