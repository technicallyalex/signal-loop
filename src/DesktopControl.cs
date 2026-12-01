using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

internal static class DesktopControl
{
    internal sealed class Settings
    {
        public string output { get; set; }
        public string input { get; set; }
        public AudioDevices.PlaybackMode mode { get; set; }
        public string theme { get; set; }
        public string updateFolder { get; set; }
        public bool? checkUpdatesOnOpen { get; set; }
    }

    internal static readonly string SettingsPath = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Signal Loop", "settings.json");

    internal static bool HasDesktopApp
    {
        get
        {
            return Equals(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Signal Loop", "DesktopInstalled", null), 1);
        }
    }

    internal static Settings LoadSettings()
    {
        try { return File.Exists(SettingsPath) ? new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings() : new Settings(); }
        catch (IOException) { return new Settings(); }
        catch (UnauthorizedAccessException) { return new Settings(); }
        catch (ArgumentException) { return new Settings(); }
        catch (InvalidOperationException) { return new Settings(); }
    }

    internal sealed class Request
    {
        public string command { get; set; }
        public string owner { get; set; }
        public string output { get; set; }
        public string input { get; set; }
        public string mode { get; set; }
        public int keyCount { get; set; }
    }

    internal sealed class State
    {
        public string phase { get; set; }
        public string status { get; set; }
        public double? milliseconds { get; set; }
        public bool running { get; set; }
        public Settings route { get; set; }
        public Settings preferred { get; set; }
        public UpdateState updates { get; set; }
    }

    internal sealed class UpdateState
    {
        public string status { get; set; }
        public bool busy { get; set; }
        public string availableVersion { get; set; }
        public bool companionAvailable { get; set; }
    }

    private static readonly string Channel = "SignalLoop.Desktop.v1." +
        WindowsIdentity.GetCurrent().User.Value + "." + Process.GetCurrentProcess().SessionId;
    internal static string InstanceName { get { return @"Local\" + Channel; } }

    internal static State Send(Request request, int connectMilliseconds)
    {
        using (var pipe = new NamedPipeClientStream(".", Channel, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
        {
            try { pipe.Connect(connectMilliseconds); }
            catch (TimeoutException) { return null; }
            Write(pipe, new JavaScriptSerializer().Serialize(request));
            return new JavaScriptSerializer().Deserialize<State>(Read(pipe, 4500));
        }
    }

    internal static void Serve(Func<Request, State> dispatch, Func<bool> shuttingDown)
    {
        var security = new PipeSecurity();
        using (var identity = WindowsIdentity.GetCurrent())
            security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        var json = new JavaScriptSerializer();
        while (!shuttingDown())
        {
            using (var pipe = new NamedPipeServerStream(Channel, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security))
            {
                pipe.WaitForConnection();
                try
                {
                    var request = json.Deserialize<Request>(Read(pipe, 1250));
                    State result = dispatch(request);
                    Write(pipe, json.Serialize(result));
                }
                catch (IOException) { }
                catch (TimeoutException) { }
                catch (OperationCanceledException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
        }
    }

    private static string Read(Stream pipe, int milliseconds)
    {
        var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
        Task<string> line = reader.ReadLineAsync();
        if (Task.WhenAny(line, Task.Delay(milliseconds)).GetAwaiter().GetResult() != line)
            throw new TimeoutException("Signal Loop did not respond in time.");
        string value = line.GetAwaiter().GetResult();
        if (string.IsNullOrEmpty(value) || value.Length > 4096) throw new IOException("Invalid Signal Loop message.");
        return value;
    }

    private static void Write(Stream pipe, string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message + "\n");
        pipe.Write(bytes, 0, bytes.Length);
        pipe.Flush();
    }
}
