using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using AudioDsp.Desktop;
using AudioDsp.Core;
using AudioDsp.Audio;
#if MOCK_CALIBRATION
using DelayCalibration = AudioDsp.Desktop.DelayCalibration;
#endif

internal static class Program
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed class FakeOutput(int percent, bool muted) : IPlaybackVolume
    {
        public DeviceVolume Value = new(percent, muted);
        public int Writes;
        public int Mutes;
        public bool Closed;
        public DeviceVolume Read() => !Closed ? Value : throw new ObjectDisposedException("output");
        public void SetPercent(int level)
        {
            Value = Read() with { Percent = level };
            Writes++;
        }
        public void SetMuted(bool next)
        {
            Value = Read() with { Muted = next };
            Mutes++;
        }
        public void Dispose() => Closed = true;
    }

    [STAThread]
    static int Main()
    {
        var storeType = typeof(App).Assembly.GetType("AudioDsp.Desktop.SettingsStore")!;
        var current = storeType.GetMethod("Load", BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,null);
        if (current != null && (bool)current.GetType().GetProperty("StartEngine")!.GetValue(current)!) return 5;
        var resources = System.Xml.Linq.XElement.Load("src/AudioDsp.Desktop/App.xaml").Elements().Single().Elements().ToArray();
        var resourceXml = new System.Xml.Linq.XElement(System.Xml.Linq.XName.Get("ResourceDictionary","http://schemas.microsoft.com/winfx/2006/xaml/presentation"),
            new System.Xml.Linq.XAttribute(System.Xml.Linq.XNamespace.Xmlns + "x","http://schemas.microsoft.com/winfx/2006/xaml"),resources);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resourceXml.ToString());
        int status = 1;
        var window = new MainWindow
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -24000, Top = -24000, ShowInTaskbar = false,
            WindowState = WindowState.Normal, Width = 1240, Height = 872
        };
        var type = window.GetType();
        FieldInfo Field(string name) => type.GetField(name,Private)!;
        EngineSettings Read() => (EngineSettings)Field("settings").GetValue(window)!;
        object? Call(string name, params object[] values) => type.GetMethod(name,Private)!.Invoke(window,values);
#if !MOCK_CALIBRATION
        void Click(string id)
        {
            var button = (ButtonBase)window.FindName(id);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
#endif
        void Capture(string file, Window? targetWindow = null)
        {
            var sourceWindow = targetWindow ?? window;
            sourceWindow.UpdateLayout();
            var root = targetWindow == null ? (FrameworkElement)sourceWindow.Content :
                (FrameworkElement)VisualTreeHelper.GetChild(sourceWindow,0);
            var target = new RenderTargetBitmap((int)root.ActualWidth,(int)root.ActualHeight,96,96,PixelFormats.Pbgra32);
            target.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var stream=File.Create(Path.GetFullPath(".tools/ui-check/" + file + ".png"));
            encoder.Save(stream);
            Console.WriteLine($"{file} {root.ActualWidth}x{root.ActualHeight}");
        }
        static void Check(bool value, string reason)
        {
            if(!value) throw new InvalidOperationException(reason);
        }
        static void PressKey(FrameworkElement target, Key key)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), Environment.TickCount, key)
            {
                RoutedEvent = Keyboard.KeyDownEvent
            };
            target.RaiseEvent(args);
            target.UpdateLayout();
            Check(args.Handled, $"unhandled key {key} in {target.GetType().Name}");
        }
        void CheckWorkspace()
        {
            window.UpdateLayout();
            var editor = (Grid)window.FindName("Editor");
            var workspace = (ScrollViewer)window.FindName("Workspace");
            Check(editor.ActualWidth >= 540 && editor.ActualHeight >= 208,
                $"DSP editor space {editor.ActualWidth} x {editor.ActualHeight}");
            Check(workspace.ScrollableWidth == 0, "workspace scrolls horizontally");
            foreach (var id in new[] { "Run", "Panic", "Loudness", "MasterValue", "InputFormat", "PhoneButton", "GraphicEqButton",
                "ShowSum", "Mirror", "Custom", "Crossover", "FilterPage", "EqPage", "SyncPage", "RouteMute", "RouteSolo", "RouteInvert", "Remove" })
            {
                var item = (FrameworkElement)window.FindName(id);
                double left = item.TranslatePoint(new Point(), window).X;
                Check(item.IsVisible && item.ActualWidth > 0 && left >= 0 && left + item.ActualWidth <= window.ActualWidth, $"clipped {id}");
            }
        }
        static IEnumerable<DependencyObject> Children(DependencyObject parent)
        {
            foreach (var item in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                yield return item;
                foreach (var child in Children(item)) yield return child;
            }
        }
        void TestDialog(string method, string file, Action<Window> test)
        {
            Exception? failure = null;
            bool visited = false;
            _ = window.Dispatcher.InvokeAsync(() =>
            {
                if (window.OwnedWindows.Count == 0) return;
                var child = window.OwnedWindows[0];
                try
                {
                    Capture(file,child);
                    visited = true;
                    test(child);
                }
                catch (Exception error) { failure = error; }
                finally { if (child.IsVisible) child.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            Call(method,window,new RoutedEventArgs());
            if (failure != null) throw failure;
            Check(visited, method);
        }
        async Task TestVolumeControls()
        {
            var first = new FakeOutput(63,true);
            var second = new FakeOutput(18,false);
            Func<string,IPlaybackVolume> open = id => id == "first" ? first : id == "second" ? second : throw new IOException("unavailable");
            var control = (DeviceVolumeControl)Activator.CreateInstance(typeof(DeviceVolumeControl),Private,null,[open],null)!;
            var dialog = new Window
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -24000, Top = -24000,
                ShowInTaskbar = false, ShowActivated = false, Content = control
            };
            var slider = (Slider)control.FindName("Level");
            var mute = (ToggleButton)control.FindName("MuteDevice");
            var label = (TextBlock)control.FindName("Percent");
            void Bind(string? id) => typeof(DeviceVolumeControl).GetMethod("BindDevice",Private)!.Invoke(control,[id]);
            Bind("first");
            dialog.Show();
            try
            {
                Check(control.IsEnabled && slider.Value == 63 && mute.IsChecked == true && first.Writes==0,"read without writing");
                for(int level=1;level<=99;level++) slider.Value=level;
                await Task.Delay(150);
                Check(first.Value==new DeviceVolume(99,true) && first.Writes==1 && first.Mutes==0,"coalesced drag preserves mute");
                mute.IsChecked=false;
                mute.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(first.Value==new DeviceVolume(99,false) && first.Mutes==1 && first.Writes==1,"independent unmute");
                slider.Value=0;
                Bind("second");
                Check(first.Closed && first.Value.Percent==0 && first.Writes==2,"flush only old target");
                Check(slider.Value==18 && mute.IsChecked==false && second.Writes==0,"route isolation");
                second.Value=new DeviceVolume(57,true);
                await Task.Delay(770);
                Check(slider.Value==57 && label.Text=="57%" && mute.IsChecked==true && second.Writes==0 && second.Mutes==0,"external changes are read only");
                slider.Value=100;
                await Task.Delay(100);
                Check(second.Value==new DeviceVolume(100,true) && second.Writes==1,"100% with mute");
                Bind(null);
                Check(!control.IsEnabled && second.Closed && slider.Value==0 && mute.IsChecked==false,"unbound");
                Bind("missing");
                Check(!control.IsEnabled && label.Text=="不可用","offline");
            }
            finally { dialog.Close(); }
            Console.WriteLine("Fake endpoints passed: write coalescing, 0/100, mute, isolation, external sync, disconnect");
        }
        window.Show();
        window.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                for (int wait=0;wait<150 && !(bool)Field("ready").GetValue(window)!;wait++)
                    await Task.Delay(80);
                Check((bool)Field("ready").GetValue(window)!,"not ready");
                ((DispatcherTimer)Field("writer").GetValue(window)!).Interval = TimeSpan.FromHours(1);
                Check(!(bool)Field("running").GetValue(window)!,"unexpected start");
                await TestVolumeControls();
                var initial = Routing.Initial(AudioEngine.Enumerate());
                Call("Commit",initial,true);
                Check(Read().Outputs.Length == 2,"initial output count");
                var onboard = (DeviceVolumeControl)window.FindName("OutputVolume");
                foreach (var index in new[] { 0, 1, 0 })
                {
                    Call("SelectRoute",index);
                    var route = Read().Outputs[index];
                    using var playback = DeviceVolume.OpenPlayback(route.DeviceId);
                    var state = playback.Read();
                    var endpoint = AudioDsp.Audio.CalibrationPlan.ReadEndpoint(route.DeviceId);
                    Check(endpoint.Percent == state.Percent && endpoint.Muted == state.Muted &&
                        double.IsFinite(endpoint.Db) && endpoint.StepDb > 0, "real endpoint dB read");
                    Check(onboard.IsEnabled && ((Slider)onboard.FindName("Level")).Value==state.Percent &&
                        ((ToggleButton)onboard.FindName("MuteDevice")).IsChecked==state.Muted, "physical volume " + route.DeviceName);
                    Console.WriteLine($"{route.DeviceName} Windows {state.Percent}% muted={state.Muted}");
                    Console.WriteLine($"dB current={endpoint.Db:F3} minimum={endpoint.MinimumDb:F3} step={endpoint.StepDb:F3}");
                }
                foreach (var input in AudioEngine.Enumerate().Where(item => item.IsInput || item.Name.Contains("VB-Audio")))
                {
                    bool rejected = false;
                    try { using var invalid = DeviceVolume.OpenPlayback(input.Id); }
                    catch (InvalidOperationException) { rejected = true; }
                    Check(rejected, "non-output not rejected");
                }
                Check(initial == Read(),"volume refresh preserved software settings");
                var windowsVolume = (Button)window.FindName("WindowsVolume");
                var followVolume = (CheckBox)window.FindName("FollowWindows");
                for (int retry = 0; retry < 40 && !followVolume.IsEnabled; retry++) await Task.Delay(80);
                Check(followVolume.IsEnabled && followVolume.IsChecked == false &&
                    windowsVolume.Content.ToString()!.Contains('%'), "read Windows volume");
                Console.WriteLine($"Monitoring {windowsVolume.ToolTip} {windowsVolume.Content}");
                Capture("home");
                CheckWorkspace();
                Check(((TextBlock)window.FindName("InputPeak")).Text == "— dBFS", "idle input meter");
                Check(((TextBlock)window.FindName("RouteCount")).Text == "2/2", "enabled channel count");
                var legend = (Panel)window.FindName("Legend");
                ((Button)legend.Children[1]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(((TextBlock)window.FindName("RouteIndex")).Text == "OUT 02", "switch channel by legend");
                Call("SelectRoute",0);
                var splitters = Children(window).OfType<GridSplitter>().ToArray();
                foreach (var splitter in splitters)
                {
                    bool rows = splitter.ResizeDirection == GridResizeDirection.Rows;
                    double Extent() => rows ? ((RowDefinition)window.FindName("PlotRow")).ActualHeight :
                        ((ColumnDefinition)window.FindName("RoutesColumn")).ActualWidth;
                    double originalExtent = Extent();
                    PressKey(splitter, rows ? Key.Up : Key.Right);
                    Check(Math.Abs(Extent() - originalExtent) > 1, "splitter keyboard resize");
                    splitter.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    {
                        RoutedEvent = Control.MouseDoubleClickEvent
                    });
                    window.UpdateLayout();
                    Check(Math.Abs(Extent() - originalExtent) < 1, "splitter reset");
                }
                Check(splitters.Length == 2, "both splitters tested");
                Check(!Read().Loopback && Read().InputName.Contains("CABLE Output"), "virtual default");
                var volumeDevices = Routing.VolumeSources(initial, AudioEngine.Enumerate());
                Check(volumeDevices.Length == 3 && volumeDevices[0].Name.Contains("CABLE Input") &&
                    volumeDevices.Any(item => item.Name.Contains("16ch")) && volumeDevices[^1].Id == initial.InputId,
                    "VB-CABLE playback and recording devices");
                using (var reader = new SourceVolumeReader())
                {
                    foreach (var device in volumeDevices)
                    {
                        var before = reader.Read(device);
                        Check(before is { Percent: >= 0 and <= 100, RelativeDb: <= 0 } &&
                            before.DeviceId == device.Id && reader.Read(device) == before, "source read " + device.Name);
                        Console.WriteLine($"Read-only source {device.Name} {before!.Percent}% mute={before.Muted} {before.RelativeDb:F1} dB");
                    }
                    var physical = AudioEngine.Enumerate().Single(item => !item.IsInput && item.Name.Contains("MOONDROP"));
                    var loopback = reader.Read(physical) ?? throw new InvalidOperationException("loopback volume unavailable");
                    var endpoint = AudioDsp.Audio.CalibrationPlan.ReadEndpoint(physical.Id);
                    Check(loopback.Percent == endpoint.Percent && loopback.Muted == endpoint.Muted &&
                        (loopback.Percent is 0 or 100 || loopback.RelativeDb < 0), "real loopback volume");
                    Console.WriteLine($"Read-only loopback {physical.Name} {loopback.Percent}% {loopback.RelativeDb:F2} dB");
                    Check(reader.Read(null) == null, "unbound source");
                }
                followVolume.IsChecked = true;
                followVolume.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(Read().VolumeMode == VolumeMode.Follow && Read().VolumeSourceId == volumeDevices[0].Id &&
                    Read().MasterDb == initial.MasterDb && ((ProgressBar)window.FindName("EffectiveMaster")).IsVisible, "follow Windows ceiling");
                Capture("windows-follow");
                TestDialog("OpenSourceVolume","windows-source",child =>
                {
                    var choices = Children(child).OfType<ComboBox>().ToArray();
                    Check(choices.Length == 2 && choices[0].Items.Count == 3 && choices[0].SelectedIndex == 0 &&
                        choices[1].SelectedIndex == 1, "follow source options");
                    choices[0].SelectedIndex = 2;
                    choices[1].SelectedIndex = 2;
                    var apply = Children(child).OfType<Button>().Single(item => Equals(item.Content,"应用"));
                    Check(apply.IsEnabled, "capture volume readable");
                    apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                });
                Check(Read().VolumeMode == VolumeMode.MuteOnly && Read().VolumeSourceId == initial.InputId &&
                    Read().MasterDb == initial.MasterDb, "mute-only recording end");
                followVolume.IsChecked = false;
                followVolume.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(Read().VolumeMode == VolumeMode.Manual && Read().MasterDb == initial.MasterDb, "restore manual");
                Call("Commit",initial,true);
                Console.WriteLine("Windows volume, playback and recording selection, follow, mute-only and manual checks passed");
                TestDialog("OpenNoiseFilter","noise",child =>
                {
                    Button Find(string text) => Children(child).OfType<Button>().Single(button => Equals(button.Content,text));
                    var learn = Find("采集底噪");
                    var clear = Find("清除样本");
                    var restore = Find("还原设置");
                    var close = Find("关闭");
                    var toggle = Children(child).OfType<CheckBox>().Single();
                    var strength = Children(child).OfType<Slider>().Single();
                    Check(learn.IsEnabled && !toggle.IsEnabled && !clear.IsEnabled && !restore.IsEnabled &&
                        strength.Value == 12 && strength.Minimum == 3 && strength.Maximum == 24 && Read().Noise == null, "noise defaults");
#if MOCK_CALIBRATION
                    void Press(ButtonBase control) => control.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Press(learn);
                    Check(Read().Noise is { Enabled: true, ReductionDb: 12 } && clear.IsEnabled && restore.IsEnabled &&
                        toggle.IsChecked == true && toggle.IsEnabled && Read().Noise!.Profile.InputId == Read().InputId, "noise applied");
                    Capture("noise-learned",child);
                    strength.Value = 20;
                    Check(Read().Noise!.ReductionDb == 20, "live noise strength");
                    toggle.IsChecked = false;
                    Press(toggle);
                    Check(!Read().Noise!.Enabled && Read().Noise!.ReductionDb == 20, "dry playback preserves sample");
                    var baseline = Read();
                    AudioDsp.Desktop.InputNoiseCapture.Fail = true;
                    Press(learn);
                    Check(Read() == baseline && Children(child).OfType<TextBlock>().Any(text => text.Text.Contains("模拟数字静音")), "failed capture preserves settings");
                    AudioDsp.Desktop.InputNoiseCapture.Fail = false;
                    AudioDsp.Desktop.InputNoiseCapture.WaitForStop = true;
                    Press(learn);
                    Check(!learn.IsEnabled && Equals(close.Content, "停止采集"), "stop available during capture");
                    Press(close);
                    AudioDsp.Desktop.InputNoiseCapture.WaitForStop = false;
                    Check(Read() == baseline && learn.IsEnabled && Equals(close.Content,"关闭"), "cancel capture");
                    Press(learn);
                    Press(clear);
                    Check(Read().Noise == null && !toggle.IsEnabled, "clear noise");
                    Press(learn);
                    Press(restore);
                    Check(Read().Noise == null && !restore.IsEnabled, "restore previous settings");
#endif
                });
                Console.WriteLine("Noise window passed without physical input");
                TestDialog("OpenSweepCalibration","sweep",child =>
                {
                    var picks = Children(child).OfType<ComboBox>().ToArray();
                    Button Find(string title) => Children(child).OfType<Button>().Single(button=>Equals(button.Content,title));
                    var fields = Children(child).OfType<TextBox>().ToArray();
                    var volume = Children(child).OfType<Slider>().Single();
                    var preview = Find("试听扫频");
                    var measure = Find("测量频响");
                    var apply = Find("应用建议");
                    var undo = Find("还原 EQ");
                    var ambient = Children(child).OfType<CheckBox>().Single();
                    Check(ambient.IsChecked == true, "sweep ambient enabled");
                    Check(picks.Length == 4 && picks[0].Items.Count == 2 && picks[1].SelectedIndex == -1 &&
                        picks[2].Items.Count == 5 && picks[3].Items.Count == 3,"sweep source");
                    Check(picks[1].Items.Cast<DeviceInfo>().All(device=>device.IsInput && !Routing.IsCable(device)), "mic type");
                    Check(preview.IsEnabled && !measure.IsEnabled && !apply.IsEnabled && !undo.IsEnabled && !Find("测试麦克风").IsEnabled,"sweep defaults");
                    Check(volume.Value == -36 && volume.Maximum == -18 && volume.Minimum == -54, "sweep levels");
                    picks[1].SelectedIndex = 0;
                    Check(measure.IsEnabled && Find("测试麦克风").IsEnabled,"sweep ready");
                    picks[2].SelectedIndex = 2;
                    Check(fields[0].Text=="25" && fields[1].Text=="200", "bass range");
                    picks[2].SelectedIndex = 3;
                    Check(fields[0].Text=="20" && fields[1].Text=="20000", "full range");
                    fields[0].Text = "a";
                    Check(picks[2].SelectedIndex == 4 && !measure.IsEnabled && !preview.IsEnabled, "invalid entry");
                    fields[0].Text = "100";
                    fields[1].Text = "150";
                    Check(!measure.IsEnabled, "narrow range");
                    fields[1].Text = "3000";
                    Check(preview.IsEnabled && measure.IsEnabled, "manual range");
                    volume.Value = -21;
                    picks[0].SelectedIndex = 1;
                    int micRate = ((DeviceInfo)picks[1].SelectedItem).SampleRate;
                    Check(volume.Value == -36 && picks[2].SelectedIndex == 0 && fields[0].Text == "80" &&
                        int.Parse(fields[1].Text) == Math.Min(16000,Math.Floor(micRate*0.46)), "reset on route switch");
                    Capture("sweep-selected",child);
#if MOCK_CALIBRATION
                    void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    var baseline = Read();
                    Press(preview);
                    Check(DelayCalibration.LastSweepId==baseline.Outputs[1].DeviceId && !apply.IsEnabled,"preview target");
                    Press(measure);
                    Check(apply.IsEnabled && !undo.IsEnabled,"mock suggestions");
                    Check(Children(child).OfType<TextBlock>().Any(text => text.Text.Contains("-64.7")), "sweep noise displayed");
                    Capture("sweep-simulated",child);
                    var chart = Children(child).OfType<GraphicEqPlot>().Single();
                    var details = Find("频响详情");
                    Check(chart.IsVisible && details.IsVisible && chart.ActualWidth >= 970, "graphic EQ is visible after sweep");
                    Press(details);
                    Capture("sweep-detail", child);
                    Check(!chart.IsVisible && Children(child).OfType<CalibrationPlot>().Single().IsVisible, "full sweep detail");
                    Press(details);
                    chart.SetBand(10, -4.5);
                    chart.SetBand(16, 1.25);
                    chart.SetBand(24, 99);
                    chart.SetBand(0, double.NaN);
                    Check(Read().Outputs[1].GraphicEqDb[10] == -4.5 && Read().Outputs[1].GraphicEqDb[16] == 1.2 &&
                        Read().Outputs[1].GraphicEqDb[24] == 12 && Read().Outputs[1].GraphicEqDb[0] == 0,
                        "manual gain, decimal step, range limit and invalid input");
                    Check(!apply.IsEnabled && undo.IsEnabled && Read().Outputs[0] == baseline.Outputs[0] &&
                        Read().Outputs[1].Eq == baseline.Outputs[1].Eq && baseline.Outputs[1].GraphicEqDb.All(db => db == 0),
                        "graphic EQ invalidates stale recommendations and isolates the selected output");
                    chart.SetBand(24, -1);
                    chart.SetBand(20, -3);
                    chart.SetBand(19, -1.5);
                    chart.SetBand(11, -2.1);
                    chart.SetBand(9, -2.3);
                    Check(Children(child).OfType<TextBlock>().Any(text => text.Text.Contains("实测") && text.Text.Contains("预测")),
                        "readout survives EQ edits");
                    Capture("sweep-tuning", child);
                    Press(Find("60 段归零"));
                    Check(Read().Outputs[1].GraphicEqDb.All(db => db == 0), "flat graphic EQ");
                    Press(undo);
                    Check(!undo.IsEnabled && Read().Outputs.SequenceEqual(baseline.Outputs), "undo restores untouched EQ arrays");
                    Press(measure);
                    ambient.IsChecked = false;
                    ambient.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Check(!apply.IsEnabled, "reset sweep on noise toggle");
                    Press(measure);
                    Check(!Children(child).OfType<TextBlock>().Any(text => text.Text.Contains("-64.7")), "sweep bypass");
                    picks[0].SelectedIndex = 0;
                    Check(!apply.IsEnabled && !undo.IsEnabled,"route switch clears results");
                    picks[0].SelectedIndex = 1;
                    Press(measure);
                    Press(apply);
                    Check(!apply.IsEnabled && undo.IsEnabled,"apply once");
                    var updated = Read();
                    Check(updated.Outputs[0] == baseline.Outputs[0] && updated.Outputs[1].Eq[0].Enabled &&
                        (updated.Outputs[1] with { Eq = baseline.Outputs[1].Eq }) == baseline.Outputs[1], "isolated apply");
                    chart.SetBand(16, -3.4);
                    Check(Read().Outputs[1].GraphicEqDb[16] == -3.4 && Read().Outputs[1].Eq[0].Enabled, "manual tuning retains automatic PEQ");
                    picks[0].SelectedIndex = 0;
                    Check(!undo.IsEnabled,"other route cannot undo");
                    picks[0].SelectedIndex = 1;
                    Press(undo);
                    Check(!undo.IsEnabled && Read().Outputs.SequenceEqual(baseline.Outputs),"restore EQ");
#endif
                });
                Console.WriteLine("Sweep range, levels, no automatic input, route switch, disabled apply passed");
#if MOCK_CALIBRATION
                TestDialog("OpenGraphicEq", "graphic-eq", child =>
                {
                    var before = Read();
                    var chart = Children(child).OfType<GraphicEqPlot>().Single();
                    Button Find(string title) => Children(child).OfType<Button>().Single(button => Equals(button.Content, title));
                    Check(Find("频响详情").IsVisible && !Find("还原调音").IsEnabled, "last sweep available outside calibration");
                    chart.SetBand(0, -2);
                    chart.SetBand(29, 1.1);
                    Check(Read().Outputs[1].GraphicEqDb[0] == -2 && Read().Outputs[1].GraphicEqDb[29] == 1.1, "first and last band");
                    var path = Path.GetFullPath(".tools/ui-check/eq-test.json");
                    SettingsStore.Export(path, Read());
                    var saved = SettingsStore.Import(path).Settings;
                    Check(saved.Outputs[1].GraphicEqDb.SequenceEqual(Read().Outputs[1].GraphicEqDb), "60 band preset roundtrip");
                    Find("还原调音").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Check(Read().Outputs.SequenceEqual(before.Outputs), "live tuning restore");
                    child.Width = 860;
                    Capture("graphic-eq-small", child);
                    var scroller = Children(child).OfType<ScrollViewer>().Single(viewer => viewer.Content == chart);
                    Check(scroller.ScrollableWidth > 0, "narrow screen scrolls instead of clipping bands");
                    for (int step = 0; step < GraphicEq.Count; step++) PressKey(chart, Key.Right);
                    PressKey(chart, Key.Down);
                    Check(scroller.HorizontalOffset > 0 && Read().Outputs[1].GraphicEqDb[^1] == -0.1, "last band visible and adjustable");
                    Capture("graphic-eq-last", child);
                    PressKey(chart, Key.Home);
                    Check(Read().Outputs[1].GraphicEqDb[^1] == 0, "keyboard single band reset");
                    for (int step = 0; step < GraphicEq.Count; step++) PressKey(chart, Key.Left);
                    Check(scroller.HorizontalOffset == 0, "first band visible");
                    Find("还原调音").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                });
                Console.WriteLine("60-band tuning, history, preset and independent restore passed");
#endif
                TestDialog("OpenAutomaticCalibration","automatic",child =>
                {
                    var picks = Children(child).OfType<ComboBox>().ToArray();
                    var inputs = Children(child).OfType<CheckBox>().ToArray();
                    var ambient = inputs[0];
                    inputs = inputs[1..];
                    Check(ambient.IsChecked == true && ambient.Content!.ToString()!.Contains("底噪"), "auto ambient enabled");
                    Button Find(string text) => Children(child).OfType<Button>().Single(button => Equals(button.Content,text));
                    var start = Find("一键校准并应用");
                    var undo = Find("还原上次校准");
                    var apply = Find("应用结果");
                    var baseline = Read();
                    Check(inputs.Length == 4 && inputs.All(item => item.IsChecked == true), "all active outputs selected");
                    Check(picks.Length == 2 && picks[0].SelectedIndex == 0 && !start.IsEnabled && !apply.IsEnabled && !undo.IsEnabled, "phone not started on open");
                    Check(Children(child).OfType<Slider>().Single().Value == -36, "safe automatic level");
#if MOCK_CALIBRATION
                    void Press(ButtonBase control) => control.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    void Tick()
                    {
                        var frame = new DispatcherFrame();
                        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                        timer.Tick += (_,_)=>{timer.Stop(); frame.Continue=false;};
                        timer.Start();
                        Dispatcher.PushFrame(frame);
                    }
                    picks[1].ItemsSource = new [] { new AudioDsp.Phone.NetworkAddress(System.Net.IPAddress.Loopback, "127.0.0.1   ·   本机模拟") };
                    picks[1].SelectedIndex = 0;
                    var pair = Children(child).OfType<Button>().Single(button => button.Content as string is "生成二维码" or "刷新网卡");
                    Press(pair);
                    for (int attempt = 0; attempt < 150 && !pair.IsEnabled; attempt++) Tick();
                    Check(pair.Content as string == "关闭连接" && !start.IsEnabled,"phone pairing ready");
                    Capture("automatic-qr", child);
                    Press(pair);
                    for (int attempt = 0; attempt < 50 && !pair.IsEnabled; attempt++) Tick();
                    Check(picks[0].IsEnabled, "stopped pairing");
#endif
                    picks[0].SelectedIndex = 1;
                    Check(start.IsEnabled, "computer microphone ready");
                    inputs[0].IsChecked = false;
                    inputs[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Check(!start.IsEnabled && inputs[1].IsChecked == false && inputs[2].IsChecked == false, "deselect all");
                    inputs[0].IsChecked = true;
                    inputs[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Check(start.IsEnabled && Read()==baseline, "select all without device changes");
#if MOCK_CALIBRATION
                    inputs[^1].IsChecked = false;
                    Press(inputs[^1]);
                    Press(start);
                    Check(apply.IsEnabled && !undo.IsEnabled && Read()==baseline, "preview unchanged");
                    Check(Children(child).OfType<TextBlock>().Any(text => text.Text.Contains("-62.8")), "auto noise displayed");
                    Capture("automatic-preview", child);
                    ambient.IsChecked = false;
                    Press(ambient);
                    Check(!apply.IsEnabled, "reset auto on noise toggle");
                    Press(start);
                    Check(!Children(child).OfType<TextBlock>().Any(text => text.Text.Contains("-62.8")), "auto bypass");
                    ambient.IsChecked = true;
                    Press(ambient);
                    Press(start);
                    Press(apply);
                    Check(!apply.IsEnabled && undo.IsEnabled && Read().Outputs[0].DelayMs == 7.25 && Read().Outputs[1].Eq[0].Enabled,
                        "manual commit");
                    Press(undo);
                    Check(!undo.IsEnabled && Read().Outputs.Zip(baseline.Outputs).All(pair => pair.First.Eq.SequenceEqual(pair.Second.Eq) &&
                        pair.First.GraphicEqDb.SequenceEqual(pair.Second.GraphicEqDb) &&
                        pair.First.DelayMs == pair.Second.DelayMs), "undo all");
                    inputs[^1].IsChecked = true;
                    Press(inputs[^1]);
                    var previous = Read();
                    DelayCalibration.SimulateFailure = true;
                    Press(start);
                    Check(Read()==previous && !undo.IsEnabled && !apply.IsEnabled, "failure unchanged");
                    DelayCalibration.SimulateFailure = false;
                    Press(start);
                    Check(undo.IsEnabled && !apply.IsEnabled && Read().Outputs[0].DelayMs == 7.25, "automatic commit");
                    foreach (var output in Read().Outputs)
                    {
                        var lastSweep = Call("LastSweep", output) as SweepTrace;
                        Check(lastSweep?.Project(output, false, true)[16].MeasuredDb == 1, "automatic calibration stores per-output measurements");
                    }
                    Capture("automatic-applied", child);
                    Press(undo);
                    Call("Commit",baseline,true);
#endif
                });
                Console.WriteLine("Automatic calibration window and selection passed");
#if MOCK_CALIBRATION
                var panel = (AudioDsp.Desktop.PhonePanel)Field("phone").GetValue(window)!;
                var sessionField = panel.GetType().GetField("session", Private)!;
                void WaitUntil(Func<bool> predicate, string title)
                {
                    for (int attempt = 0; attempt < 120 && !predicate(); attempt++)
                    {
                        var frame = new DispatcherFrame();
                        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                        timer.Start();
                        Dispatcher.PushFrame(frame);
                    }
                    Check(predicate(), title);
                }
                Button Identify(Window child, string name) =>
                    Children(child).OfType<Button>().Single(button => Equals(button.Content, name));
                void ClickAction(Window child, string name) =>
                    Identify(child, name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                TestDialog("OpenPhone", "phone-manager", child =>
                {
                    var network = Children(child).OfType<ComboBox>().Single();
                    network.ItemsSource = new[] { new AudioDsp.Phone.NetworkAddress(System.Net.IPAddress.Loopback, "127.0.0.1   ·   本机模拟") };
                    network.SelectedIndex = 0;
                    var start = Children(child).OfType<Button>().Single(button => button.Content as string is "生成二维码" or "刷新网卡");
                    start.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    WaitUntil(() => !panel.Switching && panel.Waiting, "manager pairing ready");
                    Check(!Identify(child, "设为输入音源").IsEnabled, "no audio before permission");
                    Capture("phone-qr", child);
                });
                var session = (AudioDsp.Phone.PhoneSession)sessionField.GetValue(panel)!;
                Check(panel.Waiting && !session.Status.Ended, "closing manager preserves QR");
                using var handler = new System.Net.Http.HttpClientHandler
                {
                    UseProxy = false,
                    ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                        certificate?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256) == session.Fingerprint
                };
                using var http = new System.Net.Http.HttpClient(handler) { BaseAddress = new Uri(session.Address), Timeout = TimeSpan.FromSeconds(5) };
                string SendPhone(string path, string key)
                {
                    using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, path);
                    request.Headers.Add("X-Pair", key);
                    request.Headers.Add("Origin", session.Address.TrimEnd('/'));
                    using var response = http.Send(request);
                    response.EnsureSuccessStatusCode();
                    return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                }
                using var joined = System.Text.Json.JsonDocument.Parse(SendPhone("join?rate=48000&processing=0", session.PairingCode));
                var sessionKey = joined.RootElement.GetProperty("key").GetString()!;
                SendPhone("poll?peak=0.12", sessionKey);
                bool PhoneListed() => ((ComboBox)window.FindName("Source")).Items.Cast<object>().Any(choice =>
                    choice.ToString()!.StartsWith("局域网") && choice.ToString()!.Contains("手机麦克风"));
                WaitUntil(PhoneListed, "phone in source options");
                Check(Read().InputId == initial.InputId && !session.LiveActive, "pairing leaves music input alone");
                TestDialog("OpenPhone", "phone-connected", child => ClickAction(child, "设为输入音源"));
                Check(Read().InputId == Routing.PhoneId && !Read().Loopback && !windowsVolume.IsVisible &&
                    !followVolume.IsVisible && !session.LiveActive, "phone uses manual volume and explicit monitoring");
                Capture("phone-input");
                TestDialog("OpenNoiseFilter", "phone-noise", child =>
                    Check(Identify(child, "采集底噪").IsEnabled, "phone noise button"));
                TestDialog("OpenCalibration", "phone-delay", child =>
                {
                    Check(Children(child).OfType<ComboBox>().First().SelectedValue as string == Routing.PhoneId, "delay shared input");
                    ClickAction(child, "测试麦克风");
                    Check(Children(child).OfType<TextBlock>().Any(label => label.Text.Contains("手机测试通过")), "phone test branch");
                    ClickAction(child, "开始测量");
                    Check(Identify(child, "应用补偿").IsEnabled, "phone delay branch");
                });
                SendPhone("poll?peak=0.23", sessionKey);
                TestDialog("OpenSweepCalibration", "phone-sweep", child =>
                {
                    Check(Children(child).OfType<ComboBox>().ElementAt(1).SelectedValue as string == Routing.PhoneId, "sweep shared input");
                    ClickAction(child, "测量频响");
                    Check(Identify(child, "应用建议").IsEnabled, "phone sweep branch");
                });
                TestDialog("OpenAutomaticCalibration", "phone-auto", child =>
                {
                    var mic = Children(child).OfType<ComboBox>().First();
                    Check(mic.SelectedValue as string == Routing.PhoneId && Identify(child, "一键校准并应用").IsEnabled,
                        "auto calibration reuses phone");
                    mic.SelectedIndex = 1;
                    Check(panel.Connected == session && !session.LiveActive, "changing mic keeps paired session");
                });
                Check(panel.Connected == session, "closing dialogs preserves connection");
                SendPhone("pause", sessionKey);
                WaitUntil(() => !PhoneListed() && panel.Reconnecting, "phone unavailable while paused");
                TestDialog("OpenPhone", "phone-paused", child => Check(!Identify(child, "设为输入音源").IsEnabled, "paused"));
                SendPhone("resume?rate=44100&processing=0", sessionKey);
                WaitUntil(PhoneListed, "resume rejoins source list");
                Check(((TextBlock)window.FindName("InputFormat")).Text.Contains("44.1") && Read().InputId == Routing.PhoneId &&
                    !session.LiveActive, "resume updates sample rate without auto-monitor");
                TestDialog("OpenPhone", "phone-reconnected", child => ClickAction(child, "断开手机"));
                WaitUntil(() => !PhoneListed() && !panel.Switching && session.Status.Ended, "disconnect releases phone");
                Call("Commit", initial, true);
                Console.WriteLine("Shared phone, calibration, input, pause, resume and disconnect checks passed");
                TestDialog("OpenCalibration","mock-pair",child =>
                {
                    var picks = Children(child).OfType<ComboBox>().ToArray();
                    var buttons = Children(child).OfType<Button>().ToArray();
                    void ClickText(string text) => buttons.Single(button=>Equals(button.Content,text)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    void PumpEvents()
                    {
                        var frame = new DispatcherFrame();
                        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
                        timer.Tick += (_,_)=>{timer.Stop(); frame.Continue=false;};
                        timer.Start();
                        Dispatcher.PushFrame(frame);
                    }
                    picks[3].SelectedValue = TestSound.Sine;
                    picks[4].SelectedValue = 1000;
                    ClickText("依次试听");
                    Check(!picks[3].IsEnabled && DelayCalibration.Plays.Count==1, "preview started");
                    ClickText("停止试听");
                    PumpEvents();
                    Check(picks[3].IsEnabled && DelayCalibration.Plays.Count==1,"cancel between outputs");
                    foreach (var kind in Enum.GetValues<TestSound>())
                    {
                        DelayCalibration.Plays.Clear();
                        picks[3].SelectedValue = kind;
                        ClickText("依次试听");
                        PumpEvents();
                        Check(DelayCalibration.Plays.Count == 2 && DelayCalibration.Plays[0].Id == initial.Outputs[0].DeviceId &&
                            DelayCalibration.Plays[1].Id == initial.Outputs[1].DeviceId && DelayCalibration.Plays.All(item=>item.Sound == kind &&
                            item.Hz == (kind==TestSound.Sine?(int?)1000:null)),"mocked sequence "+kind);
                    }
                });
                Console.WriteLine("Simulated preview sequence, cancellation, sweep, EQ apply and undo passed");
                status=0;
#else
                var source = (ComboBox)window.FindName("Source");
                var profile = new NoiseProfile(initial.InputId, false, 48000, -61, Enumerable.Repeat(1e-9,513).ToArray());
                Call("Commit",initial with { Noise = new NoiseSettings(profile), VolumeSourceId = initial.InputId,
                    VolumeMode = VolumeMode.Follow },true);
                Check(Read().Noise?.Enabled == true, "test profile applied");
                source.SelectedItem = source.Items.Cast<object>().First(entry => entry.ToString()!.Contains("Digital Output"));
                Check(Read().InputName.Contains("Digital Output") && Read().Noise == null &&
                    Read().VolumeMode == VolumeMode.Manual && Read().VolumeSourceId == "", "select loopback clears profile and tracking");
                Check(((Button)window.FindName("UseCable")).IsVisible,"cable shortcut");
                Click("UseCable");
                Check(!Read().Loopback && Read().InputId == initial.InputId, "switch to cable");
                var physicalOutputs = AudioEngine.Enumerate().Where(device => Routing.CanOutput(initial, device)).ToArray();
                var usbTarget = physicalOutputs.Single(device => device.IsUsb && device.Name.Contains("MOONDROP"));
                var testPair = physicalOutputs.Where(device => device.Id != usbTarget.Id)
                    .OrderByDescending(device => device.Name.Contains("EDIFIER"))
                    .ThenByDescending(device => device.Name.Contains("Realtek High") && !device.Name.Contains("Digital"))
                    .Take(2).Select(Routing.NewOutput).ToArray();
                Check(testPair.Length == 2, "two outputs available before adding USB");
                Call("Commit",initial with { Outputs = testPair },true);
                TestDialog("OpenUsbOutputs","usb",child =>
                {
                    var options = Children(child).OfType<CheckBox>().ToArray();
                    var usb = AudioEngine.Enumerate().Where(device => device.IsUsb && !device.IsInput).ToArray();
                    Check(options.Length == usb.Length, "usb choices");
                    foreach (var device in usb)
                    {
                        var choice = options.Single(item => Equals(item.Tag, device.Id));
                        var enabled = Read().Outputs.Any(route => route.DeviceId == device.Id && route.Enabled);
                        Check(choice.IsEnabled == (!enabled && Routing.CanOutput(Read(),device)) && choice.IsChecked == enabled, "usb state");
                    }
                    var option = options.Single(item => Equals(item.Tag, usbTarget.Id) && item.IsEnabled);
                    option.IsChecked = true;
                    option.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    var add = Children(child).OfType<Button>().Single(button=>button.Content?.ToString()=="添加并启用");
                    Check(add.IsEnabled, "enable USB confirm");
                    add.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                });
                Check(Read().Outputs.Length==3 && Read().Outputs[^1].DeviceName.Contains("MOONDROP"),"add USB");
                var boost = (CheckBox)window.FindName("Loudness");
                boost.IsChecked = true;
                Click("Loudness");
                Check(Read().Loudness,"loudness toggle");
                TestDialog("OpenDeviceVolumes","volume",child =>
                {
                    var controls = Children(child).OfType<DeviceVolumeControl>().ToArray();
                    Check(controls.Length==3 && controls.All(control=>control.IsEnabled),"device controls");
                    for (int index = 0; index < controls.Length; index++)
                    {
                        using var endpoint = DeviceVolume.OpenPlayback(Read().Outputs[index].DeviceId);
                        var actual = endpoint.Read();
                        Check(((Slider)controls[index].FindName("Level")).Value==actual.Percent &&
                            ((ToggleButton)controls[index].FindName("MuteDevice")).IsChecked==actual.Muted, "dialog volume mismatch");
                        Console.WriteLine($"Dialog {Read().Outputs[index].DeviceName} Windows {actual.Percent}% muted={actual.Muted}");
                    }
                });
                TestDialog("OpenCalibration","calibration",child =>
                {
                    var buttons = Children(child).OfType<Button>().ToArray();
                    Check(buttons.Count(button=>button.Content?.ToString()=="试听")==2, "two previews");
                    var picks = Children(child).OfType<ComboBox>().ToArray();
                    var mic = picks[0];
                    var sound = picks[3];
                    var frequency = picks[4];
                    var sequential = buttons.Single(button => button.Content?.ToString() == "依次试听");
                    var checkMic = buttons.Single(button=>button.Content?.ToString()=="测试麦克风");
                    var measure = buttons.Single(button=>button.Content?.ToString()=="开始测量");
                    Check(mic.SelectedIndex==-1 && !checkMic.IsEnabled && !measure.IsEnabled, "capture requires a selection");
                    Check(sequential.IsEnabled && sequential.IsVisible && buttons.Where(button => button.Content?.ToString()=="试听").All(button=>button.IsEnabled), "preview without mic");
                    Check(sound.Items.Count == 7 && Equals(sound.SelectedValue, TestSound.Sweep) && !frequency.IsVisible,"sound defaults");
                    foreach (var kind in Enum.GetValues<TestSound>())
                    {
                        sound.SelectedValue = kind;
                        Check(Equals(sound.SelectedValue,kind) && frequency.IsVisible == (kind == TestSound.Sine), "select " + kind);
                        Check(!measure.IsEnabled && sequential.IsEnabled && mic.SelectedIndex == -1, "selecting sound shouldn't start playback");
                    }
                    sound.SelectedValue = TestSound.Sine;
                    Check(frequency.Items.Count == 14 && Equals(frequency.SelectedValue,440),"normal frequencies");
                    frequency.SelectedValue = 1000;
                    Check(Equals(frequency.SelectedValue,1000), "select 1 kHz");
                    Capture("test-sounds",child);
                    Check(mic.Items.Cast<DeviceInfo>().All(item => item.IsInput && !Routing.IsCable(item)),"no virtual cable microphone");
                    mic.SelectedItem = mic.Items.Cast<DeviceInfo>().First(item=>item.Name.Contains("MOONDROP"));
                    Check(checkMic.IsEnabled && measure.IsEnabled, "manual test enabled");
                    Check(Children(child).OfType<TextBlock>().Any(label=>label.Text.Contains("Windows 输入")), "input level available");
                    Capture("calibration-selected",child);
                    mic.SelectedItem = mic.Items.Cast<DeviceInfo>().First(item=>item.Name.Contains("EDIFIER R20"));
                    Check(Children(child).OfType<TextBlock>().Any(label=>label.Text.Contains("领夹麦")), "R20 wiring");
                    picks[2].SelectedIndex = picks[1].SelectedIndex;
                    Check(!measure.IsEnabled && !sequential.IsEnabled && checkMic.IsEnabled, "test microphone independently of route selection");
                    picks[2].SelectedIndex = 1;
                    Check(measure.IsEnabled && sequential.IsEnabled, "different routes");
                    mic.SelectedIndex = -1;
                    Check(!checkMic.IsEnabled && !measure.IsEnabled, "unselected microphone");
                    var level = Children(child).OfType<Slider>().Single();
                    Check(level.Value == -24 && level.Maximum == -9,"normal level");
                    buttons.First(button=>button.Content?.ToString()=="+3").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Check(level.Value == -21,"raise level");
                    var bass = Children(child).OfType<CheckBox>().Single();
                    bass.IsChecked = true;
                    bass.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Check(level.Value == -36 && level.Maximum == -18,"bass level");
                    Check(frequency.Items.Count == 15 && Equals(frequency.SelectedValue,80), "bass frequency");
                    Capture("test-bass",child);
                    bass.IsChecked = false;
                    bass.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Check(Equals(frequency.SelectedValue,440) && level.Value == -24, "reset normal frequency");
                    Check(!buttons.Single(button=>button.Content?.ToString()=="应用补偿").IsEnabled,"unverified compensation disabled");
                });
                Call("Commit",initial with { Outputs = [initial.Outputs[0]] },true);
                TestDialog("OpenCalibration","single-output",child =>
                {
                    var buttons = Children(child).OfType<Button>().ToArray();
                    Check(buttons.Single(button => button.Content?.ToString()=="试听").IsEnabled, "single route preview");
                    Check(!buttons.Single(button => button.Content?.ToString()=="依次试听").IsVisible, "no pair");
                    var picks = Children(child).OfType<ComboBox>().ToArray();
                    Check(picks.Length==4 && picks[2].Items.Count == 7, "single route sound choices");
                    picks[0].SelectedIndex = 0;
                    Check(!buttons.Single(button => button.Content?.ToString()=="开始测量").IsEnabled, "single route measurement blocked");
                });
                Console.WriteLine("Seven sound choices, tone frequencies, levels and single / paired output constraints passed");
                Call("Commit",initial,true);
                Call("SelectRoute",0);
                var destination = (ComboBox)window.FindName("Destination");
                destination.SelectedItem = destination.Items.Cast<object>().First(entry=>entry.ToString()!.Contains("EDIFIER"));
                Call("SelectRoute",1);
                destination.SelectedItem = destination.Items.Cast<object>().First(entry=>entry.ToString()!.Contains(testPair[1].DeviceName));
                Check(Read().Outputs[0].DeviceName.Contains("EDIFIER") && Read().Outputs[1].DeviceId == testPair[1].DeviceId,"desktop routing");
                Click("MoveUp");
                Check(Read().Outputs[0].DeviceId == testPair[1].DeviceId,"move");
                Click("MoveDown");
                Click("Crossover");
                Call("SetCrossover", 80d);
                Call("SelectRoute",1);
                TestDialog("OpenSweepCalibration","sweep-subwoofer",child =>
                {
                    var fields = Children(child).OfType<TextBox>().ToArray();
                    Check(fields[0].Text == "25" && fields[1].Text == "80", "auto LP range");
                    Children(child).OfType<ComboBox>().First().SelectedIndex = 0;
                    Check(fields[0].Text == "80" && fields[1].Text == "16000", "auto HP range");
                });
                var store = typeof(App).Assembly.GetType("AudioDsp.Desktop.SettingsStore")!;
                var example = Read();
                var local = example with
                {
                    Outputs = [example.Outputs[0] with { Name="主音箱" }, example.Outputs[1] with { Name="低音炮", GainDb=-6 }]
                };
                store.GetMethod("Export",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[Path.GetFullPath(".tools/ui-check/local-example.json"),local]);
                Capture("linked");
                var plot = (ResponsePlot)window.FindName("Plot");
                PressKey(plot, Key.Right);
                Check(Read().CrossoverHz == 81 && Read().Outputs[0].HighPass.Frequency == 81 &&
                    Read().Outputs[1].LowPass.Frequency == 81, "keyboard crossover updates both filters");
                PressKey(plot, Key.Left);
                Check(Read().CrossoverHz == 80, "keyboard crossover decrement");
                var readings = Read().Outputs.Select((route,index) => new RouteStatus(route.Id, true, "模拟电平",
                    index == 0 ? 0.125 : 0.75, 50, 0, 0, 0, false)).ToArray();
                Call("DisplayMeters", 0.5, readings);
                Check(((TextBlock)window.FindName("InputPeak")).Text == "-6.0 dBFS" &&
                    Children((Panel)window.FindName("Routes")).OfType<TextBlock>().Any(label => label.Text == "-18.1 dBFS"), "input and output dBFS");
                var cursorField = typeof(ResponsePlot).GetField("cursor", Private)!;
                cursorField.SetValue(plot, new Point(plot.ActualWidth * 0.25, plot.ActualHeight / 2));
                plot.InvalidateVisual();
                Capture("meters-simulated");
                cursorField.SetValue(plot, null);
                Call("DisplayMeters", 1.1, readings.Select(route => route with { Clipped = true }).ToArray());
                Check(Children((Panel)window.FindName("Routes")).OfType<TextBlock>().Count(text => text.Text == "削波保护") == 2,
                    "limiter indication");
                Call("DisplayMeters", 0d, readings.Select(route => route with { Peak = 0.000001 }).ToArray());
                Check(((TextBlock)window.FindName("InputPeak")).Text == "−∞ dBFS" &&
                    Children((Panel)window.FindName("Routes")).OfType<TextBlock>().Count(label => label.Text == "-120.0 dBFS") == 2,
                    "silent input and low output readings remain distinct");
                Call("DisplayMeters", null!, Array.Empty<RouteStatus>());
                Click("Panic");
                var solo = (ToggleButton)window.FindName("RouteSolo");
                solo.IsChecked = true;
                Click("RouteSolo");
                Capture("solo-muted");
                Check(Read().Muted && Read().Outputs[1].Solo, "independent solo and global mute");
                Call("Commit",example,true);
                Call("SetCrossover", 105d);
                var settings=Read();
                Check(settings.Outputs[0].HighPass.Frequency==105 && settings.Outputs[1].LowPass.Frequency==105,"link");
                Click("Custom");
                Call("SelectRoute",1);
                Click("EqPage");
                Capture("eq");
                Click("SyncPage");
                Capture("sync");
                Click("FilterPage");
                ((Button)window.FindName("Remove")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(Read().Outputs.Length==1,"remove");
                var output = Path.GetFullPath(".tools/ui-check/export-test.json");
                store.GetMethod("Export",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[output,settings]);
                var reloaded = store.GetMethod("Import",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[output])!;
                var roundTrip = (EngineSettings)reloaded.GetType().GetProperty("Settings")!.GetValue(reloaded)!;
                Check(roundTrip.Outputs[1].LowPass.Frequency==105 && roundTrip.InputId==settings.InputId && roundTrip.Outputs[0].Eq.Length==6,"preset");
                Call("Commit",settings,true);
                window.Width=1100;
                window.Height=760;
                await Task.Delay(150);
                Capture("compact");
                CheckWorkspace();
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                await Task.Delay(150);
                var tracking = settings with { VolumeMode = VolumeMode.Follow, VolumeSourceId = volumeDevices[0].Id, MasterDb = -25.5 };
                Call("Commit",tracking,true);
                Capture("minimum");
                CheckWorkspace();
                var workspace = (ScrollViewer)window.FindName("Workspace");
                workspace.ScrollToBottom();
                Click("EqPage");
                Capture("minimum-eq");
                CheckWorkspace();
                Check(Children((Grid)window.FindName("Editor")).OfType<TextBox>().Count() == 18, "six bands at minimum size");
                var additional = Enumerable.Range(2, 4).Select(index => Routing.NewOutput(null, index) with
                {
                    Enabled = false, Name = "备用通道 " + (index + 1) + "  ·  离线设备与长名称显示测试"
                });
                Call("Commit",tracking with { Outputs = [.. settings.Outputs, .. additional] },true);
                Call("SelectRoute",5);
                Check(((TextBlock)window.FindName("RouteCount")).Text == "2/6" &&
                    ((TextBlock)window.FindName("RouteIndex")).Text == "OUT 06" && legend.Children.Count == 5, "multi-channel legend");
                Click("SyncPage");
                ((ScrollViewer)window.FindName("RouteList")).ScrollToBottom();
                Capture("minimum-sync");
                CheckWorkspace();
                Check(((ScrollViewer)window.FindName("RouteList")).VerticalOffset > 0, "route list scrolls independently");
                window.Width = 1480;
                window.Height = 945;
                await Task.Delay(150);
                Call("Commit",local,true);
                Call("SelectRoute",0);
                Click("FilterPage");
                Capture("wide");
                CheckWorkspace();
                Call("Commit",settings,true);
                Call("SelectRoute",1);
                TestDialog("OpenSettings","settings",_=>{});
                TestDialog("OpenGuide","guide",_=>{});
                if (Environment.GetEnvironmentVariable("AUDIODSP_CHECK_NO_PLAYBACK") == "1")
                {
                    Console.WriteLine("Offline UI checks passed without starting audio engine");
                    status = 0;
                    return;
                }
                Call("SwitchMute");
                Check(Read().Muted, "safety mute");
                await (Task)Call("SwitchEngine")!;
                await Task.Delay(1600);
                Check((bool)Field("running").GetValue(window)!, "start");
                var control = Field("host").GetValue(window)!;
                var latest = (EngineStatus)control.GetType().GetProperty("Status",Private)!.GetValue(control)!;
                Check(latest.Routes.Count(route=>route.Active)==2, "live outputs");
                Click("SyncPage");
                await Task.Delay(180);
                Capture("running");
                Check(!source.IsEnabled,"input locked");
                await (Task)Call("SwitchEngine")!;
                Check(!(bool)Field("running").GetValue(window)!,"stop");
                Console.WriteLine("muted engine, linked edit, source, presets, device ordering passed");
                foreach (var dialog in new[]{"OpenGuide","OpenSettings"})
                {
                    _ = window.Dispatcher.InvokeAsync(() =>
                    {
                        if (window.OwnedWindows.Count != 1) return;
                        var child=window.OwnedWindows[0];
                        Console.WriteLine($"{dialog} {child.ActualWidth} x {child.ActualHeight}");
                        child.Close();
                    },DispatcherPriority.ApplicationIdle);
                    Call(dialog,window,new RoutedEventArgs());
                    Check(window.OwnedWindows.Count==0,dialog);
                }
                status=0;
#endif
            }
            catch(Exception error){Console.Error.WriteLine(error);}
            finally
            {
                Field("ready").SetValue(window,false);
                Field("closing").SetValue(window,true);
                window.Close();
                Dispatcher.ExitAllFrames();
            }
        });
        Dispatcher.Run();
        return status;
    }
}
