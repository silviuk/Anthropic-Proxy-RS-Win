using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Threading;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AnthropicProxyDesktop
{
    static class DesktopTests
    {
        delegate bool WindowCallback(IntPtr handle, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr window, IntPtr dc, int flags);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        struct WindowRect { public int Left, Top, Right, Bottom; }
        internal static void PreviewInstaller(string installer, string output)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) {
                object previous = key.GetValue("AppsUseLightTheme");
                try {
                    foreach (bool dark in new[] { false, true }) {
                        key.SetValue("AppsUseLightTheme", dark ? 0 : 1, RegistryValueKind.DWord);
                        IntPtr window = IntPtr.Zero;
                        using (var launcher = Process.Start(new ProcessStartInfo(installer, "/SP- /NORESTART") { UseShellExecute = false })) {
                            try {
                                for (int i = 0; i < 150 && window == IntPtr.Zero; i++) {
                                    EnumWindows(delegate(IntPtr candidate, IntPtr ignored) {
                                        var title = new StringBuilder(500); GetWindowText(candidate, title, title.Capacity);
                                        if (IsWindowVisible(candidate) && title.ToString().Contains("Anthropic-Proxy-RS-Win")) window = candidate;
                                        return true;
                                    }, IntPtr.Zero);
                                    Thread.Sleep(100);
                                }
                                Require(window != IntPtr.Zero, "Installer window did not open");
                                Thread.Sleep(500);
                                WindowRect rect; Require(GetWindowRect(window, out rect), "Cannot read installer bounds");
                                using (var image = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top)) {
                                    using (var graphics = Graphics.FromImage(image)) {
                                        IntPtr dc = graphics.GetHdc();
                                        try { Require(PrintWindow(window, dc, 0), "Cannot render installer window"); }
                                        finally { graphics.ReleaseHdc(dc); }
                                    }
                                    image.Save(Path.Combine(output, dark ? "installer-dark.png" : "installer-light.png"));
                                }
                            } finally {
                                if (window != IntPtr.Zero) {
                                    uint pid; GetWindowThreadProcessId(window, out pid);
                                    try { using (var process = Process.GetProcessById((int)pid)) { process.Kill(); process.WaitForExit(5000); } } catch (ArgumentException) {}
                                }
                                if (!launcher.HasExited) { launcher.Kill(); launcher.WaitForExit(5000); }
                            }
                        }
                    }
                } finally {
                    if (previous == null) key.DeleteValue("AppsUseLightTheme", false); else key.SetValue("AppsUseLightTheme", previous, RegistryValueKind.DWord);
                }
            }
        }
        static System.Collections.Generic.IEnumerable<Control> Descendants(Control parent)
        {
            foreach (Control child in parent.Controls) {
                yield return child;
                foreach (Control nested in Descendants(child)) yield return nested;
            }
        }

        static void RequireVisibleBounds(MainWindow window, Control control)
        {
            Rectangle bounds = control.RectangleToScreen(control.ClientRectangle);
            Require(control.Visible && bounds.Width > 0 && bounds.Height > 0
                && window.RectangleToScreen(window.ClientRectangle).Contains(bounds), control.Text + " is clipped");
            for (Control parent = control.Parent; parent != window; parent = parent.Parent)
                Require(parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds), control.Text + " is clipped by its layout container");
        }

        static async Task TestResize(MainWindow window, string output)
        {
            var controls = Descendants(window).ToArray();
            var export = controls.OfType<Button>().Single(button => button.Text == "Export...");
            var setupHelp = controls.OfType<Button>().Single(button => button.Text == "Help");
            var logView = controls.OfType<RichTextBox>().Single();
            var settingsPage = controls.OfType<Panel>().Single(panel => panel.AccessibleName == "Settings" && panel.AutoScroll);
            Control[] shared = new[] { setupHelp, export, window.StartStopButton, window.StatusButton }.Cast<Control>()
                .Concat(controls.OfType<LinkLabel>()).Concat(new Control[] { window.ProfileDropdown, window.StatusLabel }).ToArray();
            Size original = window.Size;
            try {
                window.Size = new Size(400, 350);
                Require(window.Size == window.MinimumSize, "The window accepted a size below its minimum");
                await window.CapturePreview(Path.Combine(output, "minimum-settings-light.png"), false, false);
                foreach (Control control in shared) RequireVisibleBounds(window, control);
                Require(!settingsPage.HorizontalScroll.Visible && settingsPage.VerticalScroll.Visible,
                    "Settings should scroll vertically at the minimum size without a horizontal scrollbar");
                int narrowFieldWidth = window.UpstreamField.Width;
                int narrowSettingsHeight = settingsPage.Height;
                await window.CapturePreview(Path.Combine(output, "minimum-logs-dark.png"), true, true);
                RequireVisibleBounds(window, logView);
                Size narrowLogs = logView.Size;

                window.WindowState = FormWindowState.Maximized;
                await window.CapturePreview(Path.Combine(output, "maximized-settings-light.png"), false, false);
                foreach (Control control in shared) RequireVisibleBounds(window, control);
                Require(window.UpstreamField.Width > narrowFieldWidth && settingsPage.Height > narrowSettingsHeight,
                    "The settings fields and viewport did not use the larger window");
                Require(!settingsPage.HorizontalScroll.Visible, "The maximized settings page scrolls horizontally");
                await window.CapturePreview(Path.Combine(output, "maximized-logs-dark.png"), true, true);
                RequireVisibleBounds(window, logView);
                Require(logView.Width > narrowLogs.Width && logView.Height > narrowLogs.Height,
                    "The log viewer did not use the larger window");
            } finally {
                window.WindowState = FormWindowState.Normal;
                window.Size = original;
            }
        }

        static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
        static void Reject(Action action, string message)
        {
            bool rejected = false; try { action(); } catch { rejected = true; }
            Require(rejected, message);
        }
        static void TestProfiles(Controller controller, string directory, Settings active)
        {
            var store = controller.Profiles;
            Require(store.Read().Profiles.Single().Name == "Default", "Existing settings did not migrate to Default");
            Require(store.Load("Default").GetKey() == "desktop-secret-key", "Migration lost the encrypted key");
            var alternate = new Settings { Upstream = "https://example.com/v1", Port = 3210, Completion = "alternate-model" };
            alternate.SetKey("alternate-secret"); store.Save("Local / Example", alternate);
            Require(store.Load("local / example").Port == 3210, "Profile lookup should ignore case");
            alternate.Port = 3211; store.Save("LOCAL / EXAMPLE", alternate);
            Require(store.Read().Profiles.Count == 2 && store.Load("Local / Example").Port == 3211, "Save did not replace existing profile");
            store.Rename("Local / Example", "Local example");
            Require(store.Read().Selected == "Local example", "Rename did not preserve selection");
            Require(store.Load("Local example").GetKey() == "alternate-secret", "Rename lost profile values");
            Reject(delegate { store.Rename("Local example", "Default"); }, "Duplicate rename should be rejected");
            Reject(delegate { store.Save("  ", alternate); }, "Blank profile name should be rejected");
            string import = Path.Combine(directory, "environment.env");
            File.WriteAllText(import, "# imported settings\r\nexport UPSTREAM_BASE_URL='https://example.com/v2'\r\nUPSTREAM_API_KEY='import-secret#$literal' # comment\r\nPORT=3111\r\nCOMPLETION_MODEL=import-model\r\nANTHROPIC_PROXY_SYSTEM_PROMPT_IGNORE_TERMS=\"one;two\\nthree\"\r\nVERBOSE=false\r\nUNRELATED_OPTION=ignored\r\n");
            string imported = store.Import(import);
            Require(store.Load(imported).GetKey() == "import-secret#$literal", "Import did not preserve quoted API key");
            Require(store.Load(imported).IgnoreTerms == "one;two\nthree", "Import did not decode double-quoted escapes");
            Require(store.Import(import) == "environment (2)", "Repeated import overwrote an existing profile");
            store.Rename(imported, "Imported configuration");
            Require(store.Import(controller.SettingsPath) == "settings", "Desktop JSON import failed");
            Require(store.Load("settings").GetKey() == active.GetKey(), "JSON import lost encrypted key");
            Require(controller.Load().Port == active.Port && !controller.Autostart, "Profiles changed applied settings or autostart");
            string path = Path.Combine(directory, "profiles.json"); string before = File.ReadAllText(path);
            Require(!before.Contains("desktop-secret-key") && !before.Contains("import-secret#$literal") && !before.Contains("alternate-secret"), "A profile API key was stored in plaintext");
            string bad = Path.Combine(directory, "bad.env");
            foreach (string contents in new[] { "PORT=9000", "UPSTREAM_BASE_URL=invalid", "UPSTREAM_BASE_URL=https://example.com\nVERBOSE=maybe", "UPSTREAM_BASE_URL=\"unclosed", "{\"Port\":1}", "null" })
            {
                File.WriteAllText(bad, contents); Reject(delegate { store.Import(bad); }, "Invalid import should fail");
                Require(File.ReadAllText(path) == before, "Failed import changed existing profiles");
            }
            store.Load("Default");
        }
        static void TestExport(Controller controller, string directory)
        {
            Settings settings = controller.Load(); string file = Path.Combine(directory, "export.json");
            ProfileStore.Export(file, settings, false);
            string json = File.ReadAllText(file);
            Require(!json.Contains("ApiKey") && !json.Contains("Secret") && !json.Contains(settings.GetKey()), "Default export included key material");
            string imported = controller.Profiles.Import(file);
            Require(controller.Profiles.Load(imported).GetKey() == "", "Key-free export restored a key");
            ProfileStore.Export(file, settings, true);
            imported = controller.Profiles.Import(file);
            Require(controller.Profiles.Load(imported).GetKey() == settings.GetKey(), "Explicit key export did not round-trip");
            controller.Profiles.Load("Default");
        }
        internal static void RunPackaged(string output, string binary)
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            var controller = new Controller(Path.Combine(output, "package-runtime"), binary);
            var settings = new Settings { Upstream = "http://127.0.0.1:8081", Port = port, Passthrough = true };
            controller.Save(settings);
            using (var window = new MainWindow(controller, true)) {
                Exception failure = null;
                window.Shown += async delegate {
                    try {
                        Require(window.TrayVisible, "Packaged tray icon did not initialize");
                        foreach (bool background in new[] { true, false }) {
                            settings.Background = background;
                            controller.Save(settings);
                            await window.StartSavedAsync();
                            Require(controller.HasForeground == !background, "Packaged proxy started in the wrong mode");
                            using (var client = new WebClient())
                                Require(await client.DownloadStringTaskAsync("http://127.0.0.1:" + port + "/health") == "OK", "Packaged proxy did not serve health requests");
                            await window.ToggleAsync();
                            Require(!controller.IsRunning(), "Packaged proxy did not stop");
                        }
                        window.StatusButton.PerformClick();
                        for (int attempt = 0; attempt < 100 && !window.StatusLabel.Text.Contains("Status checked at "); attempt++)
                            await Task.Delay(50);
                        Require(window.StatusLabel.Text.Contains("Status checked at ") && window.StatusLabel.Text.StartsWith("Stopped"), "Packaged Status button did not confirm the stopped state");
                    } catch (Exception error) { failure = error; }
                    finally { window.Close(); }
                };
                try { Application.Run(window); }
                finally { controller.Stop(); }
                if (failure != null) throw failure;
            }
            File.WriteAllText(Path.Combine(output, "msix-runtime-result.txt"),
                "PASS: package identity, autostart off by default, enable and disable, native window and tray, background and foreground start/health/stop, and Status button feedback.");
        }
        internal static void Run(string[] args)
        {
            string binary = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(output);
            object progressLock = new object();
            Action<string> progress = delegate(string text) { lock (progressLock) File.AppendAllText(Path.Combine(output, "desktop-test-progress.txt"), text + "\r\n"); };
            progress("Starting settings and encryption tests");
            string directory = Path.Combine(Path.GetTempPath(), "Anthropic Proxy UI test " + Guid.NewGuid().ToString("N"));
            string runKey = @"Software\AnthropicProxy\Tests\" + Guid.NewGuid().ToString("N");
            var controller = new Controller(directory, binary, runKey);
            controller.Trace = progress;
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            var upstream = new TcpListener(IPAddress.Loopback, 0);
            upstream.Start(); int upstreamPort = ((IPEndPoint)upstream.LocalEndpoint).Port;
            var settings = new Settings { Upstream = "http://127.0.0.1:" + upstreamPort, Port = port, CaptureBodies = true, Completion = "test-model" };
            settings.SetKey("desktop-secret-key");
            try
            {
                Require(controller.Help().Contains("--daemon"), "Upstream CLI help is not available");
                File.WriteAllText(controller.LogPath, "Historical upstream returned 403 Forbidden\r\n");
                try {
                    controller.Execute("status --pid-file " + Controller.Quote(Path.Combine(directory, "missing.pid")), null);
                    throw new Exception("Expected management command failure");
                } catch (ProxyCommandException error) {
                    Require(error.Details.Contains("Cannot read PID file"), "Management command stderr was lost");
                    Require(!error.Details.Contains("403 Forbidden"), "Historical request logs were used as command diagnostics");
                }
                controller.Save(settings);
                Require(!File.ReadAllText(controller.SettingsPath).Contains("desktop-secret-key"), "Key was saved in plaintext");
                Require(controller.Load().GetKey() == "desktop-secret-key", "Saved key did not decrypt");
                Require(controller.Load().CaptureBodies, "Logging setting did not persist");
                settings.Port = port; controller.Save(settings); // Exercise atomic replacement.
                Require(!controller.Autostart, "Autostart should default to disabled");
                controller.SetAutostart(true); Require(controller.Autostart, "Autostart did not enable");
                if (!PackagedStartup.IsPackaged) using (var key = Registry.CurrentUser.OpenSubKey(runKey))
                    Require((string)key.GetValue(Controller.RunValue) == Controller.Quote(Application.ExecutablePath) + " --autostart", "Startup command is not quoted correctly");
                controller.SetAutostart(false); Require(!controller.Autostart, "Autostart did not disable");
                Require(Controller.Quote(@"C:\folder with spaces\") == "\"C:\\folder with spaces\\\\\"", "Trailing backslash quoting failed");
                bool rejected = false;
                try { var invalid = new Settings { Upstream = "invalid" }; controller.Save(invalid); }
                catch { rejected = true; }
                Require(rejected, "Invalid URL was accepted");

                progress("Starting named settings profile and import tests");
                TestProfiles(controller, directory, settings);
                TestExport(controller, directory);

                progress("Starting autostart and process control tests");
                controller.AutoStart(); Require(!controller.IsRunning(), "Disabled autostart started proxy");
                long launchTime = DateTime.UtcNow.ToFileTimeUtc();
                controller.SetAutostart(true); controller.AutoStart(); controller.SetAutostart(false);
                Require(controller.IsRunning(), "Enabled autostart did not start proxy");
                progress("Checking failed launcher with a live worker");
                const int violation = unchecked((int)0xC0000005);
                var failure = new ProxyCommandException("Simulated launcher crash", "launcher stderr");
                controller.CheckLauncherFailure(settings, launchTime, 123, violation, failure);
                ProxyCommandException warning;
                Require(controller.StartupWarnings.TryDequeue(out warning) && warning.Message.Contains("0xC0000005") &&
                    warning.Details == failure.Details && controller.IsRunning(), "Launcher recovery lost diagnostics or worker");
                try {
                    controller.CheckLauncherFailure(settings, DateTime.UtcNow.AddSeconds(1).ToFileTimeUtc(), 123, violation, failure);
                    throw new Exception("Recovered using a pre-existing worker");
                } catch (ProxyCommandException error) { Require(error == failure, "Lost stale worker error"); }
                try {
                    controller.CheckLauncherFailure(new Settings { Port = 0 }, launchTime, 123, violation, failure);
                    throw new Exception("Recovered despite failed health check");
                } catch (ProxyCommandException error) { Require(error == failure, "Lost unhealthy worker error"); }
                controller.Start(settings); // Repeated start must leave the managed instance running.
                controller.Stop();
                try {
                    controller.CheckLauncherFailure(settings, launchTime, 123, violation, failure);
                    throw new Exception("Recovered without a worker");
                } catch (ProxyCommandException error) { Require(error == failure, "Lost missing worker error"); }
                File.AppendAllText(controller.LogPath, "Historical upstream returned 403 Forbidden\r\n");
                var occupied = new TcpListener(IPAddress.Loopback, port);
                occupied.Start();
                try {
                    foreach (bool background in new[] { true, false }) {
                        settings.Background = background;
                        try { controller.Start(settings); throw new Exception("Expected occupied-port startup failure"); }
                        catch (ProxyCommandException error) {
                            Require(!error.Details.Contains("Historical upstream"), "Startup error contains old request warnings");
                            Require(error.Details.Contains("Could not listen on"), "Startup failure diagnostic is missing");
                            Require(!error.Details.Contains("Starting proxy in foreground mode"), "Normal startup text appeared in the error report");
                        }
                    }
                } finally { occupied.Stop(); settings.Background = true; }
                controller.Start(settings);
                using (var cancellation = new System.Threading.CancellationTokenSource()) {
                    var polling = Task.Run(delegate { while (!cancellation.IsCancellationRequested) { controller.IsRunning(); Thread.Sleep(1); } });
                    try { for (int i = 0; i < 3; i++) { controller.Stop(); controller.Start(settings); } }
                    finally { cancellation.Cancel(); Require(polling.Wait(5000), "Concurrent status polling did not finish"); }
                }
                string health = new WebClient().DownloadString("http://127.0.0.1:" + port + "/health");
                Require(health == "OK", "Health failed");
                progress("Starting request and log capture tests");
                Task serve = Task.Run(delegate {
                    using (TcpClient connection = upstream.AcceptTcpClient())
                    using (NetworkStream stream = connection.GetStream())
                    {
                        var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true);
                        string line; int length = 0;
                        reader.ReadLine();
                        while (!String.IsNullOrEmpty(line = reader.ReadLine()))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = Int32.Parse(line.Substring(15).Trim());
                        char[] body = new char[length]; int read = 0;
                        while (read < length) { int count = reader.Read(body, read, length - read); if (count == 0) throw new Exception("Short upstream request"); read += count; }
                        Require(new string(body).Contains("test-model"), "UI model setting not used");
                        string json = "{\"id\":\"desktop-test\",\"model\":\"test-model\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"desktop-response-marker\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}";
                        byte[] bytes = Encoding.UTF8.GetBytes(json);
                        byte[] header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + bytes.Length + "\r\nConnection: close\r\n\r\n");
                        stream.Write(header, 0, header.Length); stream.Write(bytes, 0, bytes.Length);
                    }
                });
                using (var client = new WebClient())
                {
                    client.Headers[HttpRequestHeader.ContentType] = "application/json";
                    string response = client.UploadString("http://127.0.0.1:" + port + "/v1/messages", "{\"model\":\"client-model\",\"max_tokens\":16,\"messages\":[{\"role\":\"user\",\"content\":\"desktop-request-marker\"}]}");
                    Require(response.Contains("desktop-response-marker"), "Request from UI-managed proxy failed");
                }
                Require(serve.Wait(10000), "Upstream test timed out");
                string log = controller.ReadLog();
                Require(log.Contains("desktop-request-marker") && log.Contains("desktop-response-marker"), "Request/response logging missing");
                Require(!log.Contains("desktop-secret-key"), "API key leaked to logs");
                progress("Starting native window and theme rendering tests");
                using (var window = new MainWindow(controller, true))
                {
                    Exception windowError = null;
                    window.Shown += async delegate {
                        try {
                            Require(window.TrayVisible, "System tray icon is missing");
                            Require(window.ReadSettings().GetKey() == "desktop-secret-key", "API key did not load into settings UI");
                            Require(window.ReadSettings().Port == port, "Port did not load into settings UI");
                            Require(window.HttpWarningVisible, "HTTP upstream did not show an encryption warning");
                            window.DismissHttpWarning.Checked = true;
                            Require(!window.HttpWarningVisible && window.ReadSettings().AcknowledgedHttpUpstreams.Length > 0, "HTTP dismissal was not saved to the form");
                            string originalUpstream = window.UpstreamField.Text;
                            window.UpstreamField.Text = "http://127.0.0.1:8082";
                            Require(window.HttpWarningVisible && !window.DismissHttpWarning.Checked, "An endpoint change retained the HTTP dismissal");
                            window.UpstreamField.Text = originalUpstream;
                            window.DismissHttpWarning.Checked = true;
                            progress("Testing Apply while stopped");
                            controller.Stop(); await window.ApplyAsync();
                            Require(!controller.IsRunning(), "Apply unexpectedly started a stopped proxy");
                            window.LoadProfile(false);
                            Require(window.DismissHttpWarning.Checked && !window.HttpWarningVisible, "Reloading the same profile lost the saved HTTP dismissal");
                            var unavailablePort = new TcpListener(IPAddress.Loopback, port);
                            unavailablePort.Start();
                            try {
                                await window.StartSavedAsync();
                                Require(window.StatusLabel.Text.StartsWith("Error") &&
                                    !window.StatusLabel.Text.Contains("Could not listen on"),
                                    "The settings page did not keep the startup error brief");
                                Require(Application.OpenForms.Count == 1, "A startup error opened a separate window");
                                await window.CapturePreview(Path.Combine(output, "error-logs-dark.png"), true, true);
                                Require(window.LogText.Contains("Could not listen on"), "The Logs tab lost the startup error details");
                                Require(!window.StatusLabel.Text.Contains("Could not listen on"), "The startup details leaked into the status line");
                                await window.CapturePreview(Path.Combine(output, "error-settings-light.png"), false, false);
                            } finally { unavailablePort.Stop(); }

                            Require(window.StartStopButton.Parent.Controls.OfType<Button>().Select(button => button.Text).SequenceEqual(new[] { "Apply", "Start", "Status" }), "Bottom action buttons do not match the requested layout");
                            Require(window.StatusLabel.PointToScreen(Point.Empty).Y >= window.StartStopButton.PointToScreen(Point.Empty).Y + window.StartStopButton.Height, "Colored status is not below the buttons");
                            string appliedSettings = File.ReadAllText(controller.SettingsPath);
                            window.ProfileDropdown.Text = "Unsaved startup draft";
                            progress("Testing Start with a form draft");
                            await window.ToggleAsync();
                            Require(controller.IsRunning(), "Standalone Start proxy did not start saved settings");
                            Require(window.StartStopButton.Text == "Stop", "Start button did not change to Stop");
                            Require(File.ReadAllText(controller.SettingsPath) == appliedSettings, "Standalone Start proxy changed the saved settings");
                            Require(window.ProfileDropdown.Text == "Unsaved startup draft", "Standalone Start proxy replaced the form draft");
                            progress("Testing Stop toggle");
                            await window.ToggleAsync();
                            Require(!controller.IsRunning() && window.StartStopButton.Text == "Start", "Stop button did not stop the proxy and change to Start");
                            progress("Testing Start toggle after Stop");
                            await window.ToggleAsync();
                            var rollbackPort = new TcpListener(IPAddress.Loopback, 0);
                            rollbackPort.Start();
                            try {
                                Settings failedSettings = controller.Load();
                                failedSettings.Port = ((IPEndPoint)rollbackPort.LocalEndpoint).Port;
                                bool failed = false;
                                try { controller.Apply("Default", failedSettings, null); }
                                catch (ProxyCommandException) { failed = true; }
                                Require(failed && controller.IsRunning() && controller.Load().Port == port,
                                    "Apply did not restore the previous running configuration after a bind failure");
                            } finally { rollbackPort.Stop(); }
                            window.ProfileDropdown.Text = "Default";
                            Require(window.ProfileDropdown.Items.Contains("Default"), "Default profile is missing from dropdown");
                            window.ProfileDropdown.Text = "Work laptop"; window.SaveProfile();
                            Require(window.ProfileDropdown.Items.Contains("Work laptop"), "Saving a profile did not update dropdown");
                            window.RenameProfile("Work setup");
                            Require(window.ProfileDropdown.Items.Contains("Work setup") && !window.ProfileDropdown.Items.Contains("Work laptop"), "Renaming did not update dropdown");
                            window.ProfileDropdown.Text = "Imported configuration"; window.LoadProfile(false);
                            Require(window.ReadSettings().GetKey() == "import-secret#$literal", "Loading from dropdown did not restore imported key");
                            Require(window.ReadSettings().Port == 3111, "Loading from dropdown did not restore imported port");
                            Require(controller.Load().Port == port && controller.IsRunning(), "Loading a profile changed the active proxy settings");
                            window.ImportProfile(Path.Combine(directory, "environment.env"));
                            Require(window.ProfileDropdown.Text.StartsWith("environment"), "Import did not select new dropdown profile");
                            window.ProfileDropdown.Text = "Work setup"; window.LoadProfile(false);
                            Require(window.ReadSettings().GetKey() == "desktop-secret-key", "Switching profiles lost the encrypted key");
                            await window.RefreshStatusAsync();
                            await window.CapturePreview(Path.Combine(output, "settings-light.png"), false, false);
                            Require(window.StatusColor == Color.ForestGreen, "Running state is not green in light mode");
                            Require(window.BackColor.GetBrightness() > 0.5f, "Light theme did not apply");
                            await window.CapturePreview(Path.Combine(output, "settings-dark.png"), true, false);
                            Require(window.BackColor.GetBrightness() < 0.5f, "Dark theme did not apply");
                            await window.CapturePreview(Path.Combine(output, "logs-dark.png"), true, true);
                            using (var options = new ExportOptions()) {
                                window.ApplyDialogTheme(options); options.Show(window); Application.DoEvents();
                                Require(!options.IncludeKey.Checked && !options.Warning.Visible, "Export key checkbox must default to off");
                                options.IncludeKey.Checked = true; Application.DoEvents();
                                Require(options.Warning.Visible && options.Warning.Text == "don't share with others", "Missing key-sharing warning");
                                using (var image = new Bitmap(options.Width, options.Height)) { options.DrawToBitmap(image, new Rectangle(0, 0, options.Width, options.Height)); image.Save(Path.Combine(output, "export-warning.png")); }
                                options.Close();
                            }
                            using (var file = new FileStream(controller.LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                            using (var writer = new StreamWriter(file)) writer.Write("\r\n2026-11-16T00:00:00Z  WARN anthropic_proxy: Test warning generated by desktop tests\r\n");
                            await window.RefreshLogAsync();
                            Require(window.StatusColor == Color.Orange, "Warning state is not orange in dark mode");
                            await window.CapturePreview(Path.Combine(output, "warning-dark.png"), true, false);
                            await window.ToggleAsync();
                            Require(window.StatusColor == Color.Salmon, "Stopped state is not red in dark mode");
                            controller.Start(settings); controller.ClearLogs();
                            window.ThemeOverride = null; window.ApplyTheme();
                            Require((window.BackColor.GetBrightness() < 0.5f) == MainWindow.SystemDark(), "System theme selection failed");
                            progress("Testing minimum and maximized layouts");
                            await TestResize(window, output);
                            window.MaximumSize = new Size(1920, 1080);
                            window.MinimumSize = new Size(1366, 768);
                            window.Size = new Size(1366, 768);
                            Require(window.Width >= 1366 && window.Height >= 768, "Store screenshots are below the required dimensions");
                            await window.CapturePreview(Path.Combine(output, "store-settings-light.png"), false, false);
                            await window.CapturePreview(Path.Combine(output, "store-settings-dark.png"), true, false);
                            await window.CapturePreview(Path.Combine(output, "store-logs-dark.png"), true, true);
                        } catch (Exception error) { windowError = error; }
                        finally { window.Close(); }
                    };
                    Application.Run(window);
                    if (windowError != null) throw new Exception("Native window tests failed.", windowError);
                }
                progress("Starting stop and log clearing tests");
                Require(controller.IsRunning(), "Closing settings stopped the proxy");
                controller.Stop(); Require(!controller.IsRunning(), "UI controller could not stop proxy");
                settings.CaptureBodies = false; controller.Save(settings); controller.ClearLogs();
                controller.Start(settings); controller.Stop();
                Require(!controller.ReadLog().Contains("desktop-request-marker"), "Clearing logs did not remove bodies");
                Require(!controller.Load().CaptureBodies, "Logging disable did not persist");
                string customLogFolder = Path.Combine(directory, "custom log directory");
                Directory.CreateDirectory(customLogFolder);
                var optionsSettings = new Settings { Upstream = settings.Upstream, Port = port, Debug = true, Background = false,
                    NoEnvFile = false, ConfigFile = Path.Combine(directory, "runtime.env"),
                    PidFile = Path.Combine(directory, "custom process.pid"), LogFile = Path.Combine(customLogFolder, "requests.log") };
                File.WriteAllText(optionsSettings.ConfigFile, "COMPLETION_MODEL=config-model\n");
                string arguments = Controller.StartArguments(optionsSettings, optionsSettings.PidFile, optionsSettings.LogFile);
                Require(arguments.Contains("--debug") && arguments.Contains("--config") && !arguments.Contains("--verbose") && !arguments.Contains("--no-env-file"), "Logging/config flags do not match CLI settings");
                optionsSettings.CaptureBodies = true;
                Require(Controller.StartArguments(optionsSettings, optionsSettings.PidFile, optionsSettings.LogFile).Contains("--verbose"), "Verbose flag was not forwarded");
                optionsSettings.CaptureBodies = false;
                controller.Start(optionsSettings);
                Require(controller.HasForeground && controller.PidPath == optionsSettings.PidFile && controller.LogPath == optionsSettings.LogFile, "Foreground/custom path controls failed");
                Require(controller.LogDirectory == customLogFolder, "The log folder did not follow the custom log path");
                Require(new WebClient().DownloadString("http://127.0.0.1:" + port + "/health") == "OK", "Foreground proxy is not serving");
                controller.Stop(); Require(!controller.IsRunning(), "Foreground stop failed");
                File.WriteAllText(Path.Combine(output, "desktop-test-result.txt"), "PASS: saved settings, DPAPI key encryption, input validation, autostart enable/disable, quoted paths, native window rendering, light/dark/system themes, proxy start/stop, failed launcher recovery and negative checks, inline startup error with details in Logs, requests/responses in logs, closing UI keeps proxy running, log clearing and capture setting persistence, profile migration/save/load/rename, dropdown selection, .env and encrypted JSON import, duplicate import names and invalid-import preservation, export without key by default and explicit-key round-trip, export warning, green/red/orange status, debug/verbose CLI flags, config file, foreground mode and custom PID/log files.\r\n");
            }
            catch {
                try { File.WriteAllText(Path.Combine(output, "failure-proxy.log"), controller.ReadLog()); } catch {}
                throw;
            }
            finally
            {
                try { controller.Stop(); } catch {}
                upstream.Stop();
                Registry.CurrentUser.DeleteSubKeyTree(runKey, false);
                Directory.Delete(directory, true);
            }
        }
    }
}
