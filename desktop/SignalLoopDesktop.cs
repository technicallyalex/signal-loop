using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Settings = DesktopControl.Settings;

internal sealed partial class SignalLoopDesktop
{
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly string settingsPath = DesktopControl.SettingsPath;
    private readonly Version version = Assembly.GetExecutingAssembly().GetName().Version;
    private readonly PhosphorPlot plot = new PhosphorPlot();
    private readonly Window window;
    private readonly BitmapImage darkLogo, lightLogo;
    private readonly ComboBox output, mic, mode;
    private readonly Button toggle, rescan;
    private readonly TextBlock phase, reading, status, recent, metricsNote, modeNote;
    private readonly StackPanel metricTable;
    private readonly bool smoke;
    private Run active;
    private AudioDevices.PathMetrics metrics;
    private bool refreshing, closing, keyRouteSelected;
    private string testPhase = "ready";
    private int attemptCount;
    private Settings savedSettings;
    private Settings preferredBeforeOverride;

    private sealed class ModeChoice
    {
        public string Name { get; set; }
        public AudioDevices.PlaybackMode Value { get; set; }
        public string Help { get; set; }
    }

    private sealed class Run
    {
        internal readonly CancellationTokenSource Cancel = new CancellationTokenSource();
        internal string Owner;
        internal long LastOwnerContact;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        bool smoke = args.Length >= 2 && args[0] == "--smoke-test";
        bool background = args.Length == 1 && args[0] == "--background";
        try
        {
            if (smoke)
            {
                var preview = new SignalLoopDesktop(true);
                if (args.Length == 3)
                {
                    preview.Get<ComboBox>("AppTheme").SelectedItem = args[2].EndsWith("-system") ? "System" :
                        args[2].EndsWith("-light") ? "Light" : "Dark";
                    if (args[2].StartsWith("settings-")) preview.ShowSettings(true);
                }
                preview.CapturePreview(args[1]);
                return 0;
            }
            using (var instance = new Mutex(false, DesktopControl.InstanceName))
            {
                bool acquired;
                try { acquired = instance.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    if (!background)
                        DesktopControl.Send(new DesktopControl.Request { command = "open" }, 3500);
                    return 0;
                }
                try
                {
                    var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var desktop = new SignalLoopDesktop(false);
                    var ui = desktop.window.Dispatcher;
                    desktop.window.Closed += (s, e) => application.Shutdown();
                    var lease = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
                    lease.Tick += (s, e) =>
                    {
                        desktop.StopIfControllerDisconnected();
                        if (desktop.savedSettings.theme == "system") desktop.RefreshTheme();
                        if (desktop.SettingsVisible) desktop.RefreshStreamDeckStatus();
                    };
                    application.Exit += (s, e) => lease.Stop();
                    lease.Start();
                    var listener = new Thread(() => DesktopControl.Serve(
                        request => ui.Invoke(() => desktop.DispatchControl(request)),
                        () => ui.HasShutdownStarted)) { IsBackground = true };
                    listener.Start();
                    if (!background) desktop.ShowWindow();
                    return application.Run();
                }
                finally { instance.ReleaseMutex(); }
            }
        }
        catch (Exception ex)
        {
            if (smoke) File.WriteAllText(args[1] + ".error.txt", ex.ToString());
            else MessageBox.Show(ex.Message, "Signal Loop", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private SignalLoopDesktop(bool smokeTest)
    {
        smoke = smokeTest;
        var assembly = Assembly.GetExecutingAssembly();
        using (var xaml = assembly.GetManifestResourceStream("SignalLoop.Window.xaml"))
            window = (Window)XamlReader.Load(xaml);
        darkLogo = ReadLogo(assembly, "dark");
        lightLogo = ReadLogo(assembly, "light");
        Get<Button>("MinimizeWindow").Click += (s, e) => SystemCommands.MinimizeWindow(window);
        var maximize = Get<Button>("MaximizeWindow");
        maximize.Click += (s, e) =>
        {
            if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
            else SystemCommands.MaximizeWindow(window);
        };
        window.StateChanged += (s, e) =>
        {
            bool maximized = window.WindowState == WindowState.Maximized;
            maximize.Content = maximized ? "\u2750" : "\u25A1";
            maximize.ToolTip = maximized ? "Restore window" : "Maximize";
            System.Windows.Automation.AutomationProperties.SetName(maximize, (string)maximize.ToolTip);
        };
        Get<Button>("PowerOff").Click += (s, e) => window.Close();

        output = Get<ComboBox>("Playback");
        mic = Get<ComboBox>("Capture");
        mode = Get<ComboBox>("Mode");
        toggle = Get<Button>("Toggle");
        rescan = Get<Button>("Rescan");
        phase = Get<TextBlock>("Phase");
        reading = Get<TextBlock>("Reading");
        status = Get<TextBlock>("Status");
        recent = Get<TextBlock>("Recent");
        metricsNote = Get<TextBlock>("MetricsNote");
        modeNote = Get<TextBlock>("ModeNote");
        metricTable = Get<StackPanel>("MetricTable");
        Get<Border>("PlotHost").Child = plot;
        Get<TextBlock>("VersionText").Text = "v" + version.ToString(3);

        mode.ItemsSource = new[] {
            new ModeChoice { Name = "Standard (shared)", Value = AudioDevices.PlaybackMode.Standard,
                Help = "Start here for normal Windows playback. Other apps can keep playing through this output." },
            new ModeChoice { Name = "Low latency (shared)", Value = AudioDevices.PlaybackMode.MinimumShared,
                Help = "Tries a shorter audio buffer. Other apps can still play. If the test can’t start, pause their audio and try again." },
            new ModeChoice { Name = "Exclusive (low latency)", Value = AudioDevices.PlaybackMode.Exclusive,
                Help = "Uses the output just for this test and tries its shortest buffer. Other apps may go quiet. Start at low volume." }
        };
        savedSettings = smokeTest ? new Settings() : DesktopControl.LoadSettings();
        Get<TextBlock>("MeasurementGuide").Text = "Place the microphone near your speaker or headphones. Start at low volume. " +
            "A test sound plays about every " +
            Format(AcousticMeasurement.SampleIntervalMilliseconds / 1000.0, "0.#") + " seconds.";
        output.SelectionChanged += SettingsChanged;
        mic.SelectionChanged += SettingsChanged;
        mode.SelectionChanged += SettingsChanged;
        rescan.Click += (s, e) => RefreshDevices(ReadSelections());
        toggle.Click += (s, e) => Toggle();
        InitializeSettings();
        window.Closing += OnClose;

        if (smokeTest)
            LoadExample();
        else
            RefreshDevices(savedSettings);
    }

    private static BitmapImage ReadLogo(Assembly assembly, string theme)
    {
        using (var stream = assembly.GetManifestResourceStream("SignalLoop.Logo." + theme + ".png"))
        {
            var logo = new BitmapImage();
            logo.BeginInit();
            logo.CacheOption = BitmapCacheOption.OnLoad;
            logo.StreamSource = stream;
            logo.EndInit();
            logo.Freeze();
            return logo;
        }
    }

    private T Get<T>(string name) where T : DependencyObject { return (T)window.FindName(name); }

    private Settings ReadSelections()
    {
        return new Settings {
            output = output.SelectedValue as string,
            input = mic.SelectedValue as string,
            mode = mode.SelectedValue is AudioDevices.PlaybackMode
                ? (AudioDevices.PlaybackMode)mode.SelectedValue : AudioDevices.PlaybackMode.Standard
        };
    }

    private void RefreshDevices(Settings settings)
    {
        refreshing = true;
        try
        {
            output.ItemsSource = AudioDevices.List(false);
            mic.ItemsSource = AudioDevices.List(true);
            output.SelectedValue = settings.output ?? AudioDevices.DefaultId(false);
            mic.SelectedValue = settings.input ?? AudioDevices.DefaultId(true);
            mode.SelectedValue = settings.mode;
            if (mode.SelectedIndex < 0) mode.SelectedIndex = 0;
            ResetReadings();
            Ready();
        }
        catch (Exception error)
        {
            SetTestPhase("error", "Check setup");
            status.Text = AudioDevices.DescribeError(error);
            toggle.IsEnabled = false;
        }
        finally { refreshing = false; }
    }

    private void SettingsChanged(object sender, SelectionChangedEventArgs args)
    {
        if (refreshing || closing) return;
        ResetReadings();
        Ready();
        keyRouteSelected = false;
        var selection = ReadSelections();
        savedSettings.output = selection.output;
        savedSettings.input = selection.input;
        savedSettings.mode = selection.mode;
        SaveSettings();
    }

    private void SaveSettings()
    {
        if (smoke) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
            string temporary = settingsPath + ".new";
            File.WriteAllText(temporary, json.Serialize(savedSettings), Encoding.UTF8);
            if (File.Exists(settingsPath)) File.Replace(temporary, settingsPath, null);
            else File.Move(temporary, settingsPath);
        }
        catch (IOException) { ShowSettingsSaveError(); }
        catch (UnauthorizedAccessException) { ShowSettingsSaveError(); }
    }

    private void Ready()
    {
        var settings = ReadSelections();
        bool configured = settings.output != null && settings.input != null;
        output.ToolTip = (output.SelectedItem as AudioDevices.Endpoint) == null ? null :
            ((AudioDevices.Endpoint)output.SelectedItem).name;
        mic.ToolTip = (mic.SelectedItem as AudioDevices.Endpoint) == null ? null :
            ((AudioDevices.Endpoint)mic.SelectedItem).name;
        var choice = mode.SelectedItem as ModeChoice;
        modeNote.Text = choice == null ? "" : choice.Help;
        SetTestPhase(configured ? "ready" : "setup", configured ? "Ready" : "Setup needed");
        status.Text = configured ? "Start the test when the microphone is in place."
            : settings.output == null && settings.input == null ? "Choose a playback output and a microphone."
            : settings.output == null ? "Choose a playback output." : "Choose a microphone.";
        toggle.Content = "_Start test";
        toggle.IsEnabled = configured;
    }

    private void SetTestPhase(string state, string label)
    {
        testPhase = state;
        phase.Text = label;
    }

    private void ShowWindow()
    {
        bool firstOpen = !window.IsVisible;
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        if (firstOpen && savedSettings.checkUpdatesOnOpen != false)
            window.Dispatcher.BeginInvoke(new Action(() => CheckUpdates(true)));
    }

    private DesktopControl.State DispatchControl(DesktopControl.Request request)
    {
        try { return Control(request); }
        catch (Exception error)
        {
            if (!(error is COMException || error is UnauthorizedAccessException)) throw;
            return new DesktopControl.State { phase = "error", status = AudioDevices.DescribeError(error) };
        }
    }

    private void StopIfControllerDisconnected()
    {
        if (active != null && active.Owner != null && !active.Cancel.IsCancellationRequested &&
            Stopwatch.GetTimestamp() - active.LastOwnerContact > Stopwatch.Frequency * 5)
            RequestStop();
    }

    private DesktopControl.State Control(DesktopControl.Request request)
    {
        if (request != null && !closing)
        {
            switch (request.command)
            {
                case "status":
                    if (!string.IsNullOrEmpty(request.owner))
                    {
                        lastDeckContact = Stopwatch.GetTimestamp();
                        deckKeyCount = request.keyCount;
                    }
                    if (active != null && active.Owner != null && !string.IsNullOrEmpty(request.owner) &&
                        active.Owner.StartsWith(request.owner, StringComparison.Ordinal))
                        active.LastOwnerContact = Stopwatch.GetTimestamp();
                    break;
                case "open":
                    ShowWindow();
                    break;
                case "updates-check":
                    CheckUpdates();
                    break;
                case "updates-access":
                    window.Dispatcher.BeginInvoke(new Action(ConfigureGitHubAccess));
                    break;
                case "updates-browse":
                    window.Dispatcher.BeginInvoke(new Action(BrowseUpdate));
                    break;
                case "updates-install":
                    window.Dispatcher.BeginInvoke(new Action(InstallUpdate));
                    break;
                case "updates-companion":
                    window.Dispatcher.BeginInvoke(new Action(InstallCompanionUpdate));
                    break;
                case "toggle":
                    if (active != null)
                    {
                        if (!active.Cancel.IsCancellationRequested) RequestStop();
                        break;
                    }
                    if (request.output != null && request.input != null)
                    {
                        if (!AudioDevices.List(false).Any(device => device.id == request.output) ||
                            !AudioDevices.List(true).Any(device => device.id == request.input))
                            return new DesktopControl.State { phase = "setup",
                                status = "A device saved to this key is missing. Reconnect it and refresh devices, or choose another device." };
                        var selectedMode = request.mode == "exclusive" ? AudioDevices.PlaybackMode.Exclusive :
                            request.mode == "minimum-shared" ? AudioDevices.PlaybackMode.MinimumShared : AudioDevices.PlaybackMode.Standard;
                        if (!keyRouteSelected) preferredBeforeOverride = ReadSelections();
                        RefreshDevices(new Settings { output = request.output, input = request.input, mode = selectedMode });
                        keyRouteSelected = true;
                    }
                    else if (keyRouteSelected)
                    {
                        RefreshDevices(savedSettings);
                        keyRouteSelected = false;
                    }
                    Toggle(request.owner);
                    break;
                case "stop-owned":
                    if (active != null && request.owner != null && active.Owner == request.owner) RequestStop();
                    break;
            }
        }
        double value;
        var selection = ReadSelections();
        return new DesktopControl.State {
            phase = testPhase, status = status.Text, running = active != null,
            updates = ReadUpdateState(),
            route = selection, preferred = keyRouteSelected ? preferredBeforeOverride : selection,
            milliseconds = testPhase == "live" &&
                double.TryParse(reading.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                ? (double?)value : null
        };
    }

    private void Toggle(string owner = null)
    {
        if (active != null)
        {
            RequestStop();
            return;
        }

        Settings settings = ReadSelections();
        if (settings.output == null || settings.input == null) return;
        ResetReadings();
        var run = new Run { Owner = owner, LastOwnerContact = Stopwatch.GetTimestamp() };
        active = run;
        UpdateInstallerButtons(true);
        SetPathEnabled(false);
        SetTestPhase("listening", "Listening");
        status.Text = "Waiting for the microphone to hear the first test sound.";
        toggle.Content = "_Stop test";
        Task.Factory.StartNew(() =>
        {
            string failure = null;
            var readings = new Queue<double?>();
            try
            {
                new AcousticMeasurement().Run(settings.output, settings.input, settings.mode, run.Cancel.Token,
                    path => Post(run, () => { metrics = path; RenderMetrics(true); }),
                    delay =>
                    {
                        if (readings.Count == 12) readings.Dequeue();
                        readings.Enqueue(delay);
                        double?[] snapshot = readings.ToArray();
                        Post(run, () => RenderReading(delay, snapshot));
                    });
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { failure = AudioDevices.DescribeError(error); }
            finally { Post(run, () => StopFinished(run, failure), true); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void RequestStop()
    {
        active.Cancel.Cancel();
        SetTestPhase("stopping", "Stopping");
        status.Text = "Giving the output and microphone back to Windows\u2026";
        toggle.IsEnabled = false;
    }

    private void Post(Run run, Action update, bool completing = false)
    {
        window.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (active == run && (completing || !run.Cancel.IsCancellationRequested)) update();
        }));
    }

    private void StopFinished(Run run, string failure)
    {
        active = null;
        UpdateInstallerButtons(true);
        bool stopped = run.Cancel.IsCancellationRequested;
        run.Cancel.Dispose();
        if (closing)
        {
            window.Close();
            return;
        }
        SetPathEnabled(true);
        Ready();
        RenderMetrics(false);
        if (failure != null)
        {
            SetTestPhase("error", "Check setup");
            status.Text = failure;
        }
        else if (stopped)
        {
            SetTestPhase("ready", "Stopped");
            status.Text = "Test stopped. Windows can use the devices again.";
        }
    }

    private void SetPathEnabled(bool enabled)
    {
        output.IsEnabled = mic.IsEnabled = mode.IsEnabled = rescan.IsEnabled = enabled;
    }

    private void ResetReadings()
    {
        attemptCount = 0;
        metrics = null;
        reading.Text = "\u2014";
        recent.Text = "";
        plot.Show(new double?[0]);
        RenderMetrics(false);
    }

    private void RenderReading(double? delay, double?[] values)
    {
        reading.Text = delay.HasValue ? Format(delay.Value, "0.0") : "\u2014";
        SetTestPhase(delay.HasValue ? "live" : "no-signal", delay.HasValue ? "Live" : "No signal");
        status.Text = delay.HasValue ? "Keep the microphone in the same spot."
            : "Check that you can hear the test sound, then move the microphone closer.";
        double[] ordered = values.Where(x => x.HasValue).Select(x => x.Value).OrderBy(x => x).ToArray();
        if (ordered.Length > 0)
        {
            double median = (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2;
            recent.Text = "Typical delay " + Format(median, "0.0") + " ms  \u00b7  " + ordered.Length + " of " + values.Length + " sounds heard";
        }
        else recent.Text = "0 of " + values.Length + " test sounds heard";
        attemptCount = Math.Max(values.Length, attemptCount + 1);
        plot.IncludeStart = attemptCount <= 12;
        plot.Show(values);
    }

    private void RenderMetrics(bool running)
    {
        metricTable.Children.Clear();
        metricsNote.Text = metrics == null ? "Start a test to see the audio format and buffer size of each device."
            : running ? "Device settings Windows used for this test." : "Device settings Windows used for the last test.";
        if (metrics == null) return;
        AddMetric("Setting", "Playback output", "Microphone", true);
        AddMetric("Sample rate", Rate(metrics.playback.format), Rate(metrics.capture.format), false);
        AddMetric("Bit depth", Depth(metrics.playback.format), Depth(metrics.capture.format), false);
        AddMetric("Channels", metrics.playback.format.channels.ToString(), metrics.capture.format.channels.ToString(), false);
        AddMetric("Buffer size", Buffer(metrics.playback), Buffer(metrics.capture), false);
        AddMetric("Processing interval", Period(metrics.playback), Period(metrics.capture), false);
        AddMetric("Windows shared format", Engine(metrics.playback), Engine(metrics.capture), false);
    }

    private void AddMetric(string label, string playback, string capture, bool heading)
    {
        var row = new Grid();
        for (int i = 0; i < 3; i++) row.ColumnDefinitions.Add(new ColumnDefinition());
        string[] columns = { label, playback, capture };
        for (int i = 0; i < columns.Length; i++)
        {
            var text = new TextBlock { Text = columns[i], Margin = new Thickness(6, 3, 6, 3),
                FontSize = 12, TextWrapping = TextWrapping.Wrap };
            if (heading) text.FontWeight = FontWeights.Bold;
            Grid.SetColumn(text, i);
            row.Children.Add(text);
        }
        if (heading) row.SetResourceReference(Panel.BackgroundProperty, "MetricHead");
        var line = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
        line.SetResourceReference(Border.BorderBrushProperty, "Line");
        metricTable.Children.Add(line);
    }

    private static string Format(double number, string spec) { return number.ToString(spec, CultureInfo.InvariantCulture); }
    private static string Rate(AudioDevices.FormatMetrics format) { return Format(format.rateHz / 1000.0, "0.##") + " kHz"; }
    private static string Depth(AudioDevices.FormatMetrics format) {
        return format.bitDepth + "-bit " + format.encoding + (format.containerBits == format.bitDepth
            ? "" : " (" + format.containerBits + "-bit container)");
    }
    private static string Buffer(AudioDevices.StreamMetrics stream) {
        return stream.bufferFrames.ToString("N0") + " frames \u00b7 " + Format(stream.bufferMs, "0.00") + " ms";
    }
    private static string Period(AudioDevices.StreamMetrics stream) {
        return stream.periodMs.HasValue ? Format(stream.periodMs.Value, "0.00") + " ms" : "\u2014";
    }
    private static string Engine(AudioDevices.StreamMetrics stream) {
        var format = stream.engineFormat;
        return format == null ? "\u2014" : Rate(format) + " \u00b7 " + Depth(format) + " \u00b7 " + format.channels + " ch";
    }

    private void OnClose(object sender, CancelEventArgs args)
    {
        if (active == null) return;
        args.Cancel = true;
        closing = true;
        RequestStop();
    }

    private void LoadExample()
    {
        refreshing = true;
        output.ItemsSource = new[] { new AudioDevices.Endpoint { id = "sample-out", name = "Studio headphones" } };
        mic.ItemsSource = new[] { new AudioDevices.Endpoint { id = "sample-mic", name = "Measurement microphone" } };
        output.SelectedIndex = mic.SelectedIndex = 0;
        mode.SelectedIndex = 2;
        refreshing = false;
        Ready();
        var pcm = new AudioDevices.FormatMetrics { rateHz = 48000, bitDepth = 16, containerBits = 16, channels = 2, encoding = "PCM" };
        metrics = new AudioDevices.PathMetrics {
            playback = new AudioDevices.StreamMetrics { format = pcm, bufferFrames = 240, bufferMs = 5, periodMs = 5 },
            capture = new AudioDevices.StreamMetrics {
                format = new AudioDevices.FormatMetrics { rateHz = 48000, bitDepth = 16, containerBits = 16, channels = 1, encoding = "PCM" },
                bufferFrames = 1056, bufferMs = 22, periodMs = 10,
                engineFormat = new AudioDevices.FormatMetrics { rateHz = 48000, bitDepth = 32, containerBits = 32, channels = 2, encoding = "Float" }
            }
        };
        toggle.Content = "_Stop test";
        RenderReading(53.1, new double?[] { 50.6, 56.7, 54.9, 61.2, 58.4, 52.9, null, 52.5, 53.1 });
        RenderMetrics(true);
        status.Text = "Preview with sample readings.";
    }

    private void CapturePreview(string target)
    {
        int width = (int)window.Width, height = (int)window.Height;
        var visual = (FrameworkElement)window.Content;
        visual.Measure(new Size(width, height));
        visual.Arrange(new Rect(0, 0, width, height));
        visual.UpdateLayout();
        if ((string)output.SelectedValue != "sample-out" || metricTable.Children.Count != 7 || reading.Text != "53.1")
            throw new InvalidOperationException("Desktop controls or metrics failed the smoke test.");
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(target)) encoder.Save(file);
    }
}
