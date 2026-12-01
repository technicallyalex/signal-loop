using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

internal sealed partial class SignalLoopDesktop
{
    private const string CompanionId = "local.audio.latency";
    private readonly Dictionary<string, Brush> lightPalette = new Dictionary<string, Brush>
    {
        { "Room", Brush("#E4E8D8") }, { "Ink", Brush("#233726") },
        { "Muted", Brush("#4C5E4A") }, { "Phosphor", Brush("#245B34") },
        { "Line", Brush("#A2AF97") }, { "Control", Brush("#EAEEDE") }, { "ControlEdge", Brush("#75846B") },
        { "Entry", Brush("#FBFAEC") }, { "PopupGlass", Brush("#FBFAEC") },
        { "HoverEdge", Brush("#396D49") }, { "Focus", Brush("#092C18") }, { "Selection", Brush("#D9E5CF") },
        { "MetricHead", Brush("#DDE7D3") },
        { "OnAccent", Brush("#FCFCEB") }, { "CabinetInk", Brush("#33372B") },
        { "CabinetMuted", Brush("#4A4B38") }, { "CabinetControl", BezelGradient("#FFF1D2", "#DED0AF", "#B1A184") },
        { "CabinetEdge", Brush("#948C74") }, { "CabinetButtonEdge", Brush("#3F3528") },
        { "CabinetButtonWell", Brush("#7E7057") }, { "CabinetButtonLip", Brush("#F5DFB2") },
        { "GlassRim", Brush("#343124") },
        { "CabinetFinish", BezelGradient("#E8E3D2", "#D5CEB7", "#B9AE91") },
        { "CabinetBevel", BezelGradient("#FAF5E3", "#AFA68E", "#766D52") }
    };
    private Dictionary<string, Brush> darkPalette;
    private bool? displayedLight;
    private ReleaseUpdates.Candidate update;
    private bool updateBusy;
    private bool companionUpdateAvailable;
    private Window githubAccessWindow;
    private long lastDeckContact;
    private int deckKeyCount;

    private bool SettingsVisible { get { return Get<StackPanel>("SettingsView").Visibility == Visibility.Visible; } }

    private void InitializeSettings()
    {
        var lightGlass = ((RadialGradientBrush)window.Resources["ScreenFill"]).Clone();
        lightGlass.GradientStops[0].Color = ParseColor("#FCFBEF");
        lightGlass.GradientStops[1].Color = ParseColor("#F0F2E2");
        lightGlass.GradientStops[2].Color = ParseColor("#E6EBD8");
        lightGlass.Freeze();
        lightPalette.Add("ScreenFill", lightGlass);
        darkPalette = lightPalette.Keys.ToDictionary(key => key, key => (Brush)window.Resources[key]);

        var theme = Get<ComboBox>("AppTheme");
        theme.ItemsSource = new[] { "Dark", "Light", "System" };
        theme.SelectedItem = savedSettings.theme == "system" ? "System" :
            savedSettings.theme == "light" ? "Light" : "Dark";
        RefreshTheme();
        theme.SelectionChanged += (s, e) =>
        {
            if (!(theme.SelectedItem is string)) return;
            savedSettings.theme = ((string)theme.SelectedItem).ToLowerInvariant();
            RefreshTheme();
            SaveSettings();
        };

        SetFolderLabel();
        Get<Button>("SettingsButton").Click += (s, e) => ShowSettings(!SettingsVisible);
        Get<Button>("ChooseUpdateFolder").Click += (s, e) => ChooseUpdateFolder();
        Get<Button>("CheckUpdates").Click += (s, e) => CheckUpdates();
        Get<Button>("GitHubAccess").Click += (s, e) => ConfigureGitHubAccess();
        Get<Button>("UpdateAvailable").Click += (s, e) =>
        {
            ShowSettings(true);
            Get<Border>("UpdatesSection").BringIntoView();
        };
        var checkOnOpen = Get<CheckBox>("CheckOnOpen");
        checkOnOpen.IsChecked = savedSettings.checkUpdatesOnOpen != false;
        checkOnOpen.Checked += (s, e) => SaveAutoCheckPreference(true);
        checkOnOpen.Unchecked += (s, e) => SaveAutoCheckPreference(false);
        RefreshGitHubAccessLabel();
        Get<Button>("BrowseUpdate").Click += (s, e) => BrowseUpdate();
        Get<Button>("InstallUpdate").Click += (s, e) => InstallUpdate();
        Get<Button>("InstallPlugin").Click += (s, e) => OpenPluginPackage();
        Get<Button>("OpenStreamDeck").Click += (s, e) => OpenStreamDeck();
    }

    private void ShowSettings(bool show)
    {
        Get<StackPanel>("SettingsView").Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Get<StackPanel>("MeasurementView").Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        Get<Button>("SettingsButton").Content = show ? "_Back to test" : "_Settings";
        Get<ScrollViewer>("ScreenScroll").ScrollToTop();
        if (show) RefreshStreamDeckStatus();
    }

    private void RefreshTheme()
    {
        ApplyPreferredTheme(savedSettings.theme == "system" && WindowsAppThemeIsLight());
    }

    private void ApplyPreferredTheme(bool windowsLight)
    {
        bool light = savedSettings.theme == "light" || (savedSettings.theme == "system" && windowsLight);
        if (displayedLight == light) return;
        foreach (var entry in light ? lightPalette : darkPalette) window.Resources[entry.Key] = entry.Value;
        Get<Image>("Logo").Source = window.Icon = light ? lightLogo : darkLogo;
        plot.UseLightTheme(light);
        displayedLight = light;
    }

    private static bool WindowsAppThemeIsLight()
    {
        try
        {
            var preference = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1);
            return !Equals(preference, 0);
        }
        catch (System.Security.SecurityException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static Color ParseColor(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }

    private static Brush BezelGradient(string top, string middle, string bottom)
    {
        var brush = new LinearGradientBrush(ParseColor(top), ParseColor(bottom), 90);
        brush.GradientStops.Add(new GradientStop(ParseColor(middle), .45));
        brush.Freeze();
        return brush;
    }

    private static Brush Brush(string hex)
    {
        var brush = new SolidColorBrush(ParseColor(hex));
        brush.Freeze();
        return brush;
    }

    private void ShowSettingsSaveError()
    {
        const string message = "Your changes apply now. Signal Loop could not save them.";
        if (SettingsVisible) MessageBox.Show(window, message, "Signal Loop");
        else status.Text = message;
    }

    private string UpdateFolder
    {
        get
        {
            return string.IsNullOrWhiteSpace(savedSettings.updateFolder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
                : savedSettings.updateFolder;
        }
    }

    private void SetFolderLabel()
    {
        var box = Get<TextBox>("UpdateFolderPath");
        box.Text = smoke ? @"C:\Updates\Signal Loop" : UpdateFolder;
        box.ToolTip = box.Text;
    }

    private void ChooseUpdateFolder()
    {
        using (var dialog = new Forms.FolderBrowserDialog
        {
            Description = "Choose the folder where you saved the installer and its verification file.",
            SelectedPath = Directory.Exists(UpdateFolder) ? UpdateFolder : "",
            ShowNewFolderButton = false
        })
        {
            if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
            savedSettings.updateFolder = dialog.SelectedPath;
        }
        SetFolderLabel();
        update = null;
        Get<TextBlock>("UpdateStatus").Text = "";
        UpdateInstallerButtons();
        SaveSettings();
    }

    private Version InstalledRelease { get { return new Version(version.Major, version.Minor, version.Build); } }

    private void SaveAutoCheckPreference(bool enabled)
    {
        savedSettings.checkUpdatesOnOpen = enabled;
        SaveSettings();
    }

    private void RefreshGitHubAccessLabel()
    {
        Get<TextBlock>("GitHubAccessStatus").Text = GitHubUpdates.HasAccess
            ? "GitHub access saved. Update checks use the private release feed."
            : "Add GitHub access to check the private release feed.";
    }

    private void ConfigureGitHubAccess()
    {
        if (closing || updateBusy) return;
        if (githubAccessWindow != null) { githubAccessWindow.Activate(); return; }
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock {
            Text = "Use a fine-grained token for " + GitHubUpdates.Repository + " with Contents set to Read-only.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        var token = new PasswordBox { Margin = new Thickness(0, 0, 0, 9) };
        System.Windows.Automation.AutomationProperties.SetName(token, "GitHub access token");
        panel.Children.Add(token);
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(note);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var forget = new Button { Content = "Remove access", IsEnabled = GitHubUpdates.HasAccess,
            Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 7, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true,
            Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 7, 0) };
        var save = new Button { Content = "Save and check", IsDefault = true, Padding = new Thickness(9, 4, 9, 4) };
        buttons.Children.Add(forget);
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        panel.Children.Add(buttons);
        var dialog = new Window { Title = "Signal Loop GitHub access", Width = 455, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, Content = panel,
            WindowStartupLocation = window.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen };
        if (window.IsVisible) dialog.Owner = window;
        cancel.Click += (s, e) => dialog.Close();
        forget.Click += (s, e) =>
        {
            try
            {
                GitHubUpdates.ForgetToken();
                update = null;
                Get<TextBlock>("UpdateStatus").Text = "GitHub access removed.";
                RefreshGitHubAccessLabel();
                UpdateInstallerButtons();
                dialog.Close();
            }
            catch (Exception error) { note.Text = UpdateError(error); }
        };
        save.Click += (s, e) =>
        {
            try
            {
                GitHubUpdates.SaveToken(token.Password.Trim());
                RefreshGitHubAccessLabel();
                dialog.Close();
                CheckUpdates();
            }
            catch (Exception error) { note.Text = UpdateError(error); }
        };
        dialog.Loaded += (s, e) => token.Focus();
        dialog.Closed += (s, e) => { token.Clear(); githubAccessWindow = null; };
        githubAccessWindow = dialog;
        dialog.ShowDialog();
    }

    private async void CheckUpdates(bool automatic = false)
    {
        if (updateBusy || closing || (automatic && !GitHubUpdates.HasAccess)) return;
        string folder = UpdateFolder;
        var current = InstalledRelease;
        var note = Get<TextBlock>("UpdateStatus");
        updateBusy = true;
        update = null;
        UpdateInstallerButtons();
        note.Text = "Checking for updates…";
        try
        {
            var companion = InstalledCompanion();
            companionUpdateAvailable = companion != null && companion < version && File.Exists(CompanionPackagePath);
            int skipped = 0;
            bool online = GitHubUpdates.HasAccess;
            update = await Task.Run(() => online
                ? GitHubUpdates.Find(GitHubUpdates.ReadToken(), current)
                : ReleaseUpdates.Find(folder, current, out skipped));
            note.Text = update != null ? UpdateReadyMessage(update.Version)
                : companionUpdateAvailable ? "A Stream Deck plug-in update is ready. Approve the update in Stream Deck when prompted."
                : skipped > 0 ? "No update could be verified. Make sure the installer and its matching .sha256 file are together."
                : online ? "You’re using the latest Signal Loop release."
                : "No newer installer in this folder. Add GitHub access to check online.";
        }
        catch (DirectoryNotFoundException) { note.Text = "Choose a folder that contains the installer and its verification file."; }
        catch (UnauthorizedAccessException) { note.Text = "Signal Loop can’t read this folder. Choose a different update folder."; }
        catch (Exception error) { note.Text = error.Message; }
        finally { updateBusy = false; UpdateInstallerButtons(); }
    }

    private async void BrowseUpdate()
    {
        if (updateBusy || closing) return;
        var dialog = new OpenFileDialog { Title = "Select a Signal Loop installer",
            Filter = "Signal Loop installer (*.msi)|*.msi", CheckFileExists = true };
        if (Directory.Exists(UpdateFolder)) dialog.InitialDirectory = UpdateFolder;
        var note = Get<TextBlock>("UpdateStatus");
        updateBusy = true;
        UpdateInstallerButtons();
        try
        {
            if ((window.IsVisible ? dialog.ShowDialog(window) : dialog.ShowDialog()) != true) return;
            update = null;
            note.Text = "Checking the installer…";
            var candidate = await Task.Run(() => ReleaseUpdates.Validate(dialog.FileName));
            if (candidate.Version <= InstalledRelease)
                throw new InvalidOperationException("Select a newer Signal Loop version.");
            update = candidate;
            note.Text = UpdateReadyMessage(update.Version);
        }
        catch (Exception error) { note.Text = UpdateError(error); }
        finally { updateBusy = false; UpdateInstallerButtons(); }
    }

    private DesktopControl.UpdateState ReadUpdateState()
    {
        return new DesktopControl.UpdateState {
            status = Get<TextBlock>("UpdateStatus").Text,
            busy = updateBusy || closing,
            availableVersion = update == null ? null : update.Version.ToString(),
            companionAvailable = companionUpdateAvailable
        };
    }

    private void UpdateInstallerButtons(bool testStateChanged = false)
    {
        Get<Button>("CheckUpdates").IsEnabled = !updateBusy;
        Get<Button>("BrowseUpdate").IsEnabled = !updateBusy;
        Get<Button>("ChooseUpdateFolder").IsEnabled = !updateBusy;
        Get<Button>("GitHubAccess").IsEnabled = !updateBusy;
        Get<Button>("InstallUpdate").IsEnabled = !updateBusy && update != null && active == null;
        Get<Button>("UpdateAvailable").Visibility = update == null ? Visibility.Collapsed : Visibility.Visible;
        if (testStateChanged && !updateBusy && update != null)
            Get<TextBlock>("UpdateStatus").Text = UpdateReadyMessage(update.Version);
    }

    private string UpdateReadyMessage(Version candidate)
    {
        return "Signal Loop v" + candidate + " is ready to install." +
            (active == null ? "" : " Stop the test to install it.");
    }

    private async void InstallUpdate()
    {
        if (update == null || active != null || updateBusy || closing) return;
        var note = Get<TextBlock>("UpdateStatus");
        var selected = update;
        updateBusy = true;
        UpdateInstallerButtons();
        note.Text = selected.FilePath == null ? "Downloading the installer from GitHub…" : "Checking the installer…";
        try
        {
            var candidate = await Task.Run(() => selected.FilePath == null
                ? GitHubUpdates.Download(selected, GitHubUpdates.ReadToken())
                : ReleaseUpdates.Validate(selected.FilePath));
            if (candidate.Version != selected.Version || candidate.Version <= InstalledRelease)
                throw new InvalidDataException("The update changed. Check for updates again.");
            update = candidate;
            note.Text = "Signal Loop v" + candidate.Version + " is ready to install.";
            if (active != null)
            {
                note.Text = "Stop the test before installing the update.";
                return;
            }
            string prompt = "Close Signal Loop and install v" + candidate.Version + "? Your settings will be kept.";
            var decision = window.IsVisible
                ? MessageBox.Show(window, prompt, "Install Signal Loop update", MessageBoxButton.YesNo, MessageBoxImage.Question)
                : MessageBox.Show(prompt, "Install Signal Loop update", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (decision != MessageBoxResult.Yes || closing) return;
            if (active != null)
            {
                note.Text = "Stop the test before installing the update.";
                return;
            }
            closing = true;
            using (Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            {
                Arguments = "/i \"" + candidate.FilePath + "\"",
                UseShellExecute = true
            })) { }
            window.Close();
        }
        catch (Exception error) { closing = false; note.Text = UpdateError(error); }
        finally { updateBusy = false; UpdateInstallerButtons(); }
    }

    private void InstallCompanionUpdate()
    {
        if (updateBusy || closing) return;
        var note = Get<TextBlock>("UpdateStatus");
        if (active != null)
        {
            note.Text = "Stop the test before installing the plug-in update.";
            return;
        }
        var installed = InstalledCompanion();
        companionUpdateAvailable = installed != null && installed < version && File.Exists(CompanionPackagePath);
        if (!companionUpdateAvailable)
        {
            note.Text = "Check for updates again.";
            return;
        }
        try
        {
            LaunchCompanionPackage();
            note.Text = "Approve the plug-in update in Stream Deck.";
        }
        catch (Exception error) { note.Text = UpdateError(error); }
    }

    private static string UpdateError(Exception error)
    {
        if (error is COMException || error is TargetInvocationException)
            return "Windows couldn’t read this installer. Get a fresh copy and try again.";
        if (error is UnauthorizedAccessException)
            return "Signal Loop can’t read this installer. Save it in your update folder and try again.";
        return error.Message;
    }

    private void RefreshStreamDeckStatus()
    {
        var installed = smoke ? null : InstalledCompanion();
        bool bundled = smoke || File.Exists(CompanionPackagePath);
        Get<TextBlock>("DeckVersion").Text = (installed == null ? "Plug-in is not installed" : "Installed plug-in v" + installed.ToString(3))
            + (bundled ? "  ·  Setup package v" + version.ToString(3) : "");
        bool linked = deckKeyCount > 0 && Stopwatch.GetTimestamp() - lastDeckContact < Stopwatch.Frequency * 3;
        Get<TextBlock>("DeckConnection").Text = linked ? (deckKeyCount == 1 ? "1 key connected" :
            deckKeyCount + " keys connected") : "No Signal Loop key connected.";
        var install = Get<Button>("InstallPlugin");
        install.IsEnabled = active == null && (!bundled || installed == null || installed <= version);
        install.Content = !bundled ? "_Add plug-in from Setup…" : installed > version ? "Plug-in is newer" : installed == null ? "_Install plug-in…" :
            installed < version ? "_Update plug-in…" : "_Reinstall plug-in…";
    }

    private Version InstalledCompanion()
    {
        string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Elgato", "StreamDeck", "Plugins", CompanionId + ".sdPlugin", "manifest.json");
        try
        {
            if (!File.Exists(file)) return null;
            var manifest = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
            object raw;
            Version installed;
            return manifest != null && manifest.TryGetValue("Version", out raw) && Version.TryParse(raw as string, out installed) &&
                installed.Build >= 0 ? new Version(installed.Major, installed.Minor, installed.Build, Math.Max(0, installed.Revision)) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static string CompanionPackagePath
    {
        get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, CompanionId + ".streamDeckPlugin"); }
    }

    private void OpenPluginPackage()
    {
        if (active != null || closing) return;
        string file = CompanionPackagePath;
        try
        {
            if (!File.Exists(file))
            {
                MessageBox.Show(window, "Run Signal Loop Setup again, choose Change components, and select the Stream Deck plug-in.",
                    "Stream Deck plug-in", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            LaunchCompanionPackage();
        }
        catch (Win32Exception)
        {
            MessageBox.Show(window, "Install Elgato Stream Deck, then open the bundled plug-in:\n\n" + file,
                "Stream Deck plug-in", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (IOException error)
        {
            MessageBox.Show(window, error.Message, "Stream Deck plug-in", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void LaunchCompanionPackage()
    {
        using (Process.Start(new ProcessStartInfo(CompanionPackagePath) { UseShellExecute = true })) { }
    }

    private void OpenStreamDeck()
    {
        try
        {
            var paths = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 };
            var app = paths.Select(folder => Path.Combine(Environment.GetFolderPath(folder), "Elgato", "StreamDeck", "StreamDeck.exe"))
                .FirstOrDefault(File.Exists);
            if (app == null) throw new FileNotFoundException("Open Elgato Stream Deck from the Start menu or install it first.");
            using (Process.Start(new ProcessStartInfo(app) { UseShellExecute = true })) { }
        }
        catch (Exception error)
        {
            MessageBox.Show(window, error.Message, "Stream Deck", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
