using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class Program
{
    private const string ActionId = "local.audio.latency.readout";
    private const int HardwareAndSoftware = 0;
    private static readonly string DesktopPath = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Programs", "Signal Loop", "SignalLoop.exe");
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly Dictionary<string, Key> keys = new Dictionary<string, Key>();
    private readonly string ownerPrefix = Guid.NewGuid().ToString("N") + "/";
    private ClientWebSocket socket;
    private DesktopControl.State desktop;

    private sealed class Key
    {
        internal string Output, Input, Notice, Art, Image, LastStatus;
        internal string Mode = "standard";
        internal bool Light, UseKeyRoute, Inspector;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--devices")
            {
                Console.WriteLine(new JavaScriptSerializer().Serialize(new {
                    outputs = AudioDevices.List(false), inputs = AudioDevices.List(true)
                }));
                return 0;
            }

            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i + 1 < args.Length; i += 2)
                options[args[i]] = args[i + 1];
            string portArgument, uuid, registerEvent;
            int port;
            if (!options.TryGetValue("-port", out portArgument) ||
                !int.TryParse(portArgument, out port) || port < 1 || port > 65535 ||
                !options.TryGetValue("-pluginUUID", out uuid) || string.IsNullOrEmpty(uuid) ||
                !options.TryGetValue("-registerEvent", out registerEvent) || string.IsNullOrEmpty(registerEvent))
                return 2;

            new Program().Run(port, uuid, registerEvent).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private async Task Run(int port, string uuid, string registerEvent)
    {
        using (socket = new ClientWebSocket())
        {
            socket.Options.Proxy = null;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                await socket.ConnectAsync(new Uri("ws://127.0.0.1:" + port), timeout.Token);
            await Send(new { @event = registerEvent, uuid });
            try
            {
                var incoming = Receive();
                var poll = Task.Delay(300);
                while (true)
                {
                    await Task.WhenAny(incoming, poll);
                    if (incoming.IsCompleted)
                    {
                        string message = await incoming;
                        if (message == null) return;
                        await Handle(json.Deserialize<Dictionary<string, object>>(message));
                        incoming = Receive();
                    }
                    if (poll.IsCompleted)
                    {
                        if (keys.Count != 0)
                        {
                            try { desktop = DesktopControl.Send(new DesktopControl.Request {
                                command = "status", owner = ownerPrefix, keyCount = keys.Count
                            }, 40); }
                            catch (IOException) { }
                            catch (TimeoutException) { }
                            await PublishAll();
                        }
                        poll = Task.Delay(300);
                    }
                }
            }
            finally
            {
                foreach (string context in keys.Keys) StopOwned(context);
            }
        }
    }

    private async Task Handle(Dictionary<string, object> message)
    {
        string context = StringAt(message, "context");
        if (context == null || StringAt(message, "action") != ActionId) return;
        string kind = StringAt(message, "event");
        var payload = ObjectAt(message, "payload");
        Key key;
        if (kind == "willAppear")
        {
            key = new Key();
            keys[context] = key;
            ApplySettings(key, ObjectAt(payload, "settings"));
            await Send(new { @event = "setTitle", context, payload = new { title = "", target = HardwareAndSoftware } });
            await Publish(context, key);
            return;
        }
        if (!keys.TryGetValue(context, out key)) return;

        switch (kind)
        {
            case "willDisappear":
                StopOwned(context);
                keys.Remove(context);
                break;
            case "keyDown":
                await Control(context, key, "toggle");
                break;
            case "didReceiveSettings":
                ApplySettings(key, ObjectAt(payload, "settings"));
                await Publish(context, key);
                break;
            case "propertyInspectorDidDisappear":
                key.Inspector = false;
                break;
            case "sendToPlugin":
                key.Inspector = true;
                switch (StringAt(payload, "command"))
                {
                    case "list":
                        key.LastStatus = null;
                        await SendSettings(context, key);
                        await Publish(context, key);
                        break;
                    case "configure":
                        ApplySettings(key, payload);
                        key.Notice = null;
                        var settings = new { output = key.Output, input = key.Input, mode = key.Mode,
                            theme = key.Light ? "light" : "dark", route = key.UseKeyRoute ? "key" : "app" };
                        await Send(new { @event = "setSettings", context, payload = settings });
                        await Publish(context, key);
                        break;
                    case "toggle":
                        await Control(context, key, "toggle");
                        break;
                    case "open":
                        await Control(context, key, "open");
                        break;
                    case "updates-check":
                    case "updates-access":
                    case "updates-browse":
                    case "updates-install":
                    case "updates-companion":
                        await Control(context, key, StringAt(payload, "command"));
                        break;
                }
                break;
        }
    }

    private static void ApplySettings(Key key, Dictionary<string, object> settings)
    {
        key.Output = StringAt(settings, "output");
        key.Input = StringAt(settings, "input");
        string mode = StringAt(settings, "mode");
        key.Mode = mode == "minimum-shared" || mode == "exclusive" ? mode : "standard";
        string route = StringAt(settings, "route");
        key.UseKeyRoute = route == "key" || route == null &&
            !string.IsNullOrEmpty(key.Output) && !string.IsNullOrEmpty(key.Input);
        key.Light = StringAt(settings, "theme") == "light";
    }

    private async Task SendSettings(string context, Key key)
    {
        object payload;
        try
        {
            var appRoute = DesktopControl.LoadSettings();
            if (appRoute.output == null) appRoute.output = AudioDevices.DefaultId(false);
            if (appRoute.input == null) appRoute.input = AudioDevices.DefaultId(true);
            payload = new { kind = "settings", outputs = AudioDevices.List(false), inputs = AudioDevices.List(true),
                output = key.Output, input = key.Input, mode = key.Mode, theme = key.Light ? "light" : "dark",
                appRoute = DescribeRoute(appRoute), hasDesktop = DesktopControl.HasDesktopApp,
                route = key.UseKeyRoute ? "key" : "app" };
        }
        catch (COMException error)
        {
            payload = new { kind = "settings", deviceError = AudioDevices.DescribeError(error),
                output = key.Output, input = key.Input, mode = key.Mode,
                theme = key.Light ? "light" : "dark", route = key.UseKeyRoute ? "key" : "app",
                hasDesktop = DesktopControl.HasDesktopApp };
        }
        await Send(new { @event = "sendToPropertyInspector", context, payload });
    }

    private static object DescribeRoute(DesktopControl.Settings route)
    {
        if (route == null) return null;
        string mode = route.mode == AudioDevices.PlaybackMode.Exclusive ? "exclusive" :
            route.mode == AudioDevices.PlaybackMode.MinimumShared ? "minimum-shared" : "standard";
        return new { route.output, route.input, mode };
    }

    private async Task Control(string context, Key key, string command)
    {
        if (command == "open" && !DesktopControl.HasDesktopApp) return;
        bool updating = command.StartsWith("updates-", StringComparison.Ordinal);
        if (!updating) key.Notice = null;
        string failure = null;
        var request = new DesktopControl.Request { command = command, owner = ownerPrefix + context };
        if (command == "toggle" && key.UseKeyRoute)
        {
            request.output = key.Output ?? "";
            request.input = key.Input ?? "";
            request.mode = key.Mode;
        }
        try
        {
            var latest = DesktopControl.Send(request, 110);
            if (latest == null && File.Exists(DesktopPath))
            {
                using (Process.Start(new ProcessStartInfo(DesktopPath) { Arguments = "--background", UseShellExecute = false })) { }
                latest = DesktopControl.Send(request, 4000);
            }
            if (latest == null)
                failure = File.Exists(DesktopPath) ? "Signal Loop didn’t start. Try again."
                    : "Run Signal Loop Setup and select the Stream Deck plug-in.";
            else if (updating && latest.updates == null)
                failure = "Install a newer Signal Loop Setup package to manage updates here.";
            else if (command == "toggle" && !latest.running && (latest.phase == "setup" || latest.phase == "error"))
                key.Notice = latest.status;
            else
                desktop = latest;
        }
        catch (Exception error)
        {
            if (!(error is IOException || error is TimeoutException || error is Win32Exception)) throw;
            failure = "Signal Loop didn’t respond. Try again.";
        }
        if (updating)
        {
            key.LastStatus = null;
            if (failure != null)
            {
                await Send(new { @event = "sendToPropertyInspector", context,
                    payload = new { kind = "updates-error", status = failure } });
                return;
            }
        }
        else if (failure != null) key.Notice = failure;
        await PublishAll();
    }

    private void StopOwned(string context)
    {
        try
        {
            DesktopControl.Send(new DesktopControl.Request { command = "stop-owned", owner = ownerPrefix + context }, 80);
        }
        catch (IOException) { }
        catch (TimeoutException) { }
    }

    private async Task PublishAll()
    {
        foreach (var entry in keys) await Publish(entry.Key, entry.Value);
    }

    private async Task Publish(string context, Key key)
    {
        string phase = key.Notice != null ? "error" : desktop == null ? "ready" : desktop.phase;
        string status = key.Notice ?? (desktop == null ? "Start the test here or press the Stream Deck key." : desktop.status);
        bool running = desktop != null && desktop.running;
        double? value = key.Notice == null && desktop != null ? desktop.milliseconds : null;
        string title = value.HasValue ? value.Value.ToString("0.0", CultureInfo.InvariantCulture) + " ms" :
            phase == "listening" ? "Listening" : phase == "stopping" ? "Stopping" :
            phase == "no-signal" ? "No signal" : phase == "error" || phase == "setup" ? "Check setup" : "";
        string art = (key.Light ? "light-" : "") +
            (phase == "ready" ? "key" : phase == "error" || phase == "setup" ? "key-check" : "key-live");
        string imageSignature = art + "/" + title;
        if (key.Art != imageSignature)
        {
            key.Image = KeyImage(art, title, key.Light);
            await Send(new { @event = "setImage", context, payload = new { image = key.Image, target = HardwareAndSoftware } });
            key.Art = imageSignature;
        }
        var appRoute = desktop == null ? null : DescribeRoute(desktop.preferred);
        var activeRoute = running ? DescribeRoute(desktop.route) : null;
        var updates = desktop == null ? null : desktop.updates;
        bool hasDesktop = DesktopControl.HasDesktopApp;
        string statusSignature = imageSignature + "/" + phase + "/" + running + "/" + value + "/" + status +
            "/" + json.Serialize(appRoute) + "/" + json.Serialize(activeRoute) + "/" + hasDesktop +
            "/" + json.Serialize(updates);
        if (key.Inspector && key.LastStatus != statusSignature)
        {
            await Send(new { @event = "sendToPropertyInspector", context,
                payload = new { kind = "state", milliseconds = value, phase, status, running, keyImage = key.Image,
                    appRoute, activeRoute, hasDesktop, updates } });
            key.LastStatus = statusSignature;
        }
    }

    private static string KeyImage(string art, string title, bool light)
    {
        string relative = "images/" + art + "@2x.png";
        if (title.Length == 0) return relative;
        using (var bitmap = new Bitmap(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, relative)))
        using (var graphics = Graphics.FromImage(bitmap))
        using (var brush = new SolidBrush(light ? Color.FromArgb(31, 55, 37) : Color.FromArgb(236, 255, 211)))
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
        using (var file = new MemoryStream())
        {
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            int size = title.EndsWith(" ms", StringComparison.Ordinal) ? 28 : 21;
            using (var font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel))
                graphics.DrawString(title, font, brush, new RectangleF(8, 49, 128, 55), format);
            bitmap.Save(file, ImageFormat.Png);
            return "data:image/png;base64," + Convert.ToBase64String(file.ToArray());
        }
    }

    private static Dictionary<string, object> ObjectAt(Dictionary<string, object> data, string key)
    {
        object value;
        return data != null && data.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
    }

    private static string StringAt(Dictionary<string, object> data, string key)
    {
        object value;
        return data != null && data.TryGetValue(key, out value) ? value as string : null;
    }

    private Task Send(object message)
    {
        var bytes = Encoding.UTF8.GetBytes(json.Serialize(message));
        return socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private async Task<string> Receive()
    {
        var buffer = new ArraySegment<byte>(new byte[4096]);
        using (var message = new MemoryStream())
        {
            WebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (frame.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer.Array, 0, frame.Count);
            } while (!frame.EndOfMessage);
            return Encoding.UTF8.GetString(message.ToArray());
        }
    }
}
