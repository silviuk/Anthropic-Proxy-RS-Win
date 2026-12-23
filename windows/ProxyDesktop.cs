// Native Windows Forms controller. Built with the Windows .NET Framework compiler.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: System.Reflection.AssemblyTitle("Anthropic-Proxy-RS-Win")]
[assembly: System.Reflection.AssemblyVersion("1.6.2.0")]

namespace AnthropicProxyDesktop
{
    sealed class Settings
    {
        public Settings() {}
        public string Upstream = "https://api.openai.com";
        public string Secret = "";
        public string ClientTokenSecret = "";
        public bool AllowLan;
        public string AcknowledgedHttpUpstreams = "";
        public string SharedKeyUpstreams = "";
        public bool RetryPosts;
        public string Bind = "127.0.0.1";
        public int Port = 3000;
        public string Completion = "";
        public string Reasoning = "";
        public string ModelMap = "";
        public string IgnoreTerms = "";
        public bool Passthrough;
        public bool CaptureBodies;
        public bool Debug;
        public bool Background = true;
        public bool NoEnvFile = true;
        public string ConfigFile = "";
        public string PidFile = "";
        public string LogFile = "";

        static string ReadSecret(string encrypted)
        {
            if (String.IsNullOrEmpty(encrypted)) return "";
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser));
        }
        static string ProtectSecret(string value)
        {
            return String.IsNullOrEmpty(value) ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
        }
        public string GetKey() { return ReadSecret(Secret); }
        public void SetKey(string key) { Secret = ProtectSecret(key); }
        internal string GetClientToken() { return ReadSecret(ClientTokenSecret); }
        internal void SetClientToken(string token) { ClientTokenSecret = ProtectSecret(token); }

        internal static string HttpUpstreams(string upstream)
        {
            return UpstreamUrls(upstream, "http");
        }
        internal static string UpstreamUrls(string upstream, string scheme = null)
        {
            var urls = new List<string>();
            foreach (string value in (upstream ?? "").Split(';')) {
                Uri url;
                if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out url) &&
                    (url.Scheme == "http" || url.Scheme == "https") &&
                    (scheme == null || scheme == url.Scheme))
                    urls.Add(url.AbsoluteUri);
            }
            return String.Join(";", urls);
        }
        public void Validate()
        {
            ConfigFile = ConfigFile ?? ""; PidFile = PidFile ?? ""; LogFile = LogFile ?? "";
            if (ConfigFile.Length > 0 && !File.Exists(ConfigFile)) throw new Exception("The selected configuration file does not exist.");
            foreach (string path in new[] { PidFile, LogFile })
                if (path.Length > 0 && !Path.IsPathRooted(path)) throw new Exception("Use a full path for custom PID and log files.");
            ModelMap = ModelMap ?? ""; IgnoreTerms = IgnoreTerms ?? "";
            Completion = Completion ?? ""; Reasoning = Reasoning ?? "";
            if (String.IsNullOrWhiteSpace(Upstream)) throw new Exception("Enter an upstream URL.");
            foreach (string item in Upstream.Split(';'))
            {
                Uri uri;
                if (!Uri.TryCreate(item.Trim(), UriKind.Absolute, out uri) ||
                    (uri.Scheme != "http" && uri.Scheme != "https") || !String.IsNullOrEmpty(uri.Query) ||
                    !String.IsNullOrEmpty(uri.Fragment) || !String.IsNullOrEmpty(uri.UserInfo))
                    throw new Exception("Enter an HTTP or HTTPS upstream URL without credentials, query parameters or fragments.");
                string last = uri.AbsolutePath.TrimEnd('/').Split('/').Last();
                if (last == "chat" || (last == "completions" && !uri.AbsolutePath.TrimEnd('/').EndsWith("/chat/completions")))
                    throw new Exception("Use a service URL, versioned base URL or full /chat/completions endpoint.");
            }
            System.Net.IPAddress address;
            string host = (Bind ?? "").Trim().Trim('[', ']');
            if (System.Net.IPAddress.TryParse(host, out address))
                Bind = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString();
            else if (Uri.CheckHostName(host) == UriHostNameType.Dns) Bind = host;
            else throw new Exception("Enter a listening address, such as localhost, 127.0.0.1 or [::1].");
            if (Port < 1 || Port > 65535) throw new Exception("The listening port must be between 1 and 65535.");
            string clientToken = GetClientToken();
            if (clientToken.Length > 0 && (clientToken.Length < 24 || clientToken.Length > 256 || clientToken.Any(c => c < 33 || c > 126)))
                throw new Exception("The proxy client token must contain 24 to 256 visible ASCII characters.");
            if (Passthrough && GetKey().Length != 0) throw new Exception("Clear the saved API key before enabling client API key passthrough.");
            foreach (string entry in ModelMap.Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = entry.IndexOf('=');
                if (separator < 1 || String.IsNullOrWhiteSpace(entry.Substring(0, separator)) || String.IsNullOrWhiteSpace(entry.Substring(separator + 1)))
                    throw new Exception("Model mapping must use source=target entries separated by semicolons.");
            }
        }
        internal void ValidateForLaunch()
        {
            Validate();
            System.Net.IPAddress address;
            bool loopback = System.Net.IPAddress.TryParse(Bind.Trim('[', ']'), out address)
                ? System.Net.IPAddress.IsLoopback(address)
                : String.Equals(Bind, "localhost", StringComparison.OrdinalIgnoreCase);
            if (!loopback && (!AllowLan || GetClientToken().Length == 0))
                throw new Exception("A non-local listen address requires Allow LAN access and a proxy client token.");
        }
    }

    sealed class Controller
    {
        internal Action<string> Trace = delegate(string message) {};
        internal readonly string DirectoryPath, SettingsPath, Binary;
        readonly object runtimeLock = new object();
        string RuntimePath { get { return Path.Combine(DirectoryPath, "runtime-paths.json"); } }
        internal string PidPath { get { return RuntimePaths()[0]; } }
        internal string LogPath { get { return RuntimePaths()[1]; } }
        internal string LogDirectory { get { return Path.GetDirectoryName(LogPath); } }
        Process foreground;
        internal bool HasForeground { get { return foreground != null && !foreground.HasExited; } }
        string[] RuntimePaths()
        {
            lock (runtimeLock) {
                try {
                    using (var file = new FileStream(RuntimePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(file)) {
                        var paths = new JavaScriptSerializer().Deserialize<string[]>(reader.ReadToEnd());
                        if (paths == null || paths.Length != 2) throw new Exception("The saved runtime paths are invalid.");
                        return paths;
                    }
                } catch (FileNotFoundException) {
                    return new[] { Path.Combine(DirectoryPath, "proxy.pid"), Path.Combine(DirectoryPath, "requests.log") };
                }
            }
        }
        void SaveRuntimePaths(string pid, string log)
        {
            lock (runtimeLock) {
                string temporary = RuntimePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try {
                    File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(new[] { pid, log }));
                    if (File.Exists(RuntimePath)) File.Replace(temporary, RuntimePath, null);
                    else File.Move(temporary, RuntimePath);
                } finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
        internal readonly string RunKey;
        internal readonly ProfileStore Profiles;
        internal const string RunValue = "AnthropicProxy";
        internal Controller(string directory, string binary, string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run")
        {
            DirectoryPath = directory;
            Directory.CreateDirectory(directory);
            SettingsPath = Path.Combine(directory, "settings.json");
            Binary = Path.GetFullPath(binary);
            RunKey = runKey;
            Profiles = new ProfileStore(directory, Load);
        }
        internal Settings Load()
        {
            return File.Exists(SettingsPath) ? new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(SettingsPath)) : new Settings();
        }
        internal void Save(Settings settings)
        {
            settings.Validate();
            string temporary = SettingsPath + ".tmp";
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(settings), new UTF8Encoding(false));
            if (File.Exists(SettingsPath)) File.Replace(temporary, SettingsPath, null);
            else File.Move(temporary, SettingsPath);
        }
        internal bool Autostart
        {
            get
            {
                if (PackagedStartup.IsPackaged) return PackagedStartup.Enabled;
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                    return key != null && String.Equals(key.GetValue(RunValue) as string, StartupCommand, StringComparison.OrdinalIgnoreCase);
            }
        }
        internal string StartupCommand { get { return Quote(Application.ExecutablePath) + " --autostart"; } }
        internal void SetAutostart(bool enabled)
        {
            if (PackagedStartup.IsPackaged) { PackagedStartup.SetEnabled(enabled); return; }
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enabled) key.SetValue(RunValue, StartupCommand, RegistryValueKind.String);
                else key.DeleteValue(RunValue, false);
            }
        }
        internal static string Quote(string value)
        {
            // Windows command line quoting, including trailing backslashes.
            StringBuilder result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') { result.Append('\\', slashes * 2 + 1); result.Append(c); }
                else { result.Append('\\', slashes); result.Append(c); }
                slashes = 0;
            }
            result.Append('\\', slashes * 2).Append('"');
            return result.ToString();
        }
        internal bool IsRunning() { int pid; long created; return TryGetWorker(0, out pid, out created); }
        bool TryGetWorker(long earliestCreation, out int pid, out long created)
        {
            pid = 0;
            created = 0;
            try {
                using (var file = new FileStream(PidPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file))
                {
                    if (file.Length > 128) return false;
                    string[] record = reader.ReadToEnd().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (record.Length == 0 || record.Length > 2 || !Int32.TryParse(record[0], out pid) || pid <= 0)
                        return false;
                    if (record.Length == 2 && (!Int64.TryParse(record[1], out created) || created <= 0))
                        return false;
                }
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            if (created < earliestCreation) return false;
            try
            {
                using (Process process = Process.GetProcessById(pid))
                    return !process.HasExited && String.Equals(process.MainModule.FileName, Binary, StringComparison.OrdinalIgnoreCase) &&
                        (created == 0 || process.StartTime.ToUniversalTime().ToFileTimeUtc() == created);
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            // Permission failures are shown to the user rather than treated as a stopped process.
        }
        internal bool AutoStart()
        {
            if (!Autostart) return false;
            Settings settings = Load(); settings.Background = true; Start(settings);
            return true;
        }
        internal void Start(Settings settings)
        {
            Trace("Start: validating saved settings");
            settings.ValidateForLaunch();
            if (IsRunning()) return;
            string pid = String.IsNullOrWhiteSpace(settings.PidFile) ? Path.Combine(DirectoryPath, "proxy.pid") : settings.PidFile;
            string log = String.IsNullOrWhiteSpace(settings.LogFile) ? Path.Combine(DirectoryPath, "requests.log") : settings.LogFile;
            SaveRuntimePaths(pid, log);
            Execute(StartArguments(settings, pid, log), settings);
            Trace("Start: launcher returned; checking PID");
            if (!IsRunning()) throw new Exception("The proxy did not start. Open Logs for details.");
            Trace("Start: process is running");
        }
        internal ProfileLibrary Apply(string profile, Settings candidate, bool? startup)
        {
            candidate.ValidateForLaunch();
            var previous = Load();
            bool hadSettings = File.Exists(SettingsPath);
            bool wasRunning = IsRunning();
            bool stoppedPrevious = false, savedCandidate = false, changedStartup = false;
            bool previousStartup = startup.HasValue && Autostart;
            try {
                if (wasRunning) {
                    Stop();
                    stoppedPrevious = true;
                    Start(candidate);
                    VerifyHealth(candidate);
                }
                if (startup.HasValue) {
                    SetAutostart(startup.Value);
                    changedStartup = true;
                }
                Save(candidate);
                savedCandidate = true;
                Profiles.Save(profile, candidate);
            } catch (Exception failure) {
                var rollbackErrors = new List<string>();
                if (changedStartup) Rollback(delegate { SetAutostart(previousStartup); }, rollbackErrors);
                if (savedCandidate) Rollback(delegate {
                    if (hadSettings) Save(previous);
                    else File.Delete(SettingsPath);
                }, rollbackErrors);
                if (stoppedPrevious) {
                    Rollback(delegate { if (IsRunning()) Stop(); }, rollbackErrors);
                    Rollback(delegate { Start(previous); VerifyHealth(previous); }, rollbackErrors);
                }
                var command = failure as ProxyCommandException;
                string details = command == null ? failure.Message : command.Message + Environment.NewLine + command.Details;
                if (rollbackErrors.Count > 0) details += Environment.NewLine + "Could not fully restore the previous settings or proxy: " + String.Join("; ", rollbackErrors);
                else if (stoppedPrevious) details += Environment.NewLine + "The previous proxy settings were restored.";
                throw new ProxyCommandException("The update could not be applied.", details);
            }
            return Profiles.Read();
        }
        static void Rollback(Action action, List<string> errors)
        {
            try { action(); } catch (Exception error) { errors.Add(error.Message); }
        }
        static void VerifyHealth(Settings settings)
        {
            string host = settings.Bind == "0.0.0.0" ? "127.0.0.1" : settings.Bind == "[::]" ? "[::1]" : settings.Bind;
            var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("http://" + host + ":" + settings.Port + "/health");
            request.Proxy = null;
            request.Timeout = 2000;
            request.ReadWriteTimeout = 2000;
            request.AllowAutoRedirect = false;
            using (var response = (System.Net.HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
                if (response.StatusCode != System.Net.HttpStatusCode.OK || reader.Read() != 'O' || reader.Read() != 'K' || reader.Read() != -1)
                    throw new Exception("The proxy did not pass its local health check.");
        }
        internal void Stop()
        {
            if (!IsRunning()) return;
            try { Execute("stop --pid-file " + Quote(PidPath), null); }
            catch (ProxyCommandException) {
                // Another stop or process exit may finish between the initial
                // status check and the command. The desired state is reached.
                if (IsRunning()) throw;
            }
        }
        internal static string StartArguments(Settings settings, string pid, string log)
        {
            string args = (settings.Background ? "--daemon" : "--daemon-child") + " --log-file " + Quote(log) + " --pid-file " + Quote(pid);
            if (settings.NoEnvFile) args += " --no-env-file";
            if (!String.IsNullOrWhiteSpace(settings.ConfigFile) && !settings.NoEnvFile) args += " --config " + Quote(settings.ConfigFile);
            if (settings.Debug) args += " --debug";
            if (settings.CaptureBodies) args += " --verbose";
            return args;
        }
        internal string Execute(string arguments, Settings settings)
        {
            if (!File.Exists(Binary)) throw new Exception("Keep anthropic-proxy.exe in the same folder as this app.");
            ProcessStartInfo info = new ProcessStartInfo(Binary, arguments);
            info.WorkingDirectory = DirectoryPath;
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            // The Windows daemon redirects all of its worker's streams to
            // files or NUL. The worker does not keep this stderr pipe open.
            info.RedirectStandardError = true;
            string previousLog = settings == null ? "" : ReadLog();
            if (settings != null)
            {
                string[] variables = { "UPSTREAM_BASE_URL", "ANTHROPIC_PROXY_BASE_URL", "UPSTREAM_API_KEY", "OPENROUTER_API_KEY",
                    "UPSTREAM_API_KEY_PASSTHROUGH", "ANTHROPIC_PROXY_BIND", "PORT", "COMPLETION_MODEL", "REASONING_MODEL",
                    "ANTHROPIC_PROXY_MODEL_MAP", "ANTHROPIC_PROXY_SYSTEM_PROMPT_IGNORE_TERMS", "DEBUG", "VERBOSE", "RUST_LOG",
                    "ANTHROPIC_PROXY_ALLOW_LAN", "ANTHROPIC_PROXY_CLIENT_TOKEN", "UPSTREAM_SHARE_KEY_WITH_FALLBACKS",
                    "UPSTREAM_RETRY_POSTS", "UPSTREAM_HTTP_WARNING_ACKNOWLEDGED" };
                foreach (string name in variables) info.EnvironmentVariables.Remove(name);
                info.EnvironmentVariables["UPSTREAM_BASE_URL"] = settings.Upstream.Trim();
                info.EnvironmentVariables["UPSTREAM_API_KEY"] = settings.GetKey();
                info.EnvironmentVariables["UPSTREAM_API_KEY_PASSTHROUGH"] = settings.Passthrough ? "true" : "false";
                info.EnvironmentVariables["ANTHROPIC_PROXY_ALLOW_LAN"] = settings.AllowLan ? "true" : "false";
                info.EnvironmentVariables["ANTHROPIC_PROXY_CLIENT_TOKEN"] = settings.GetClientToken();
                info.EnvironmentVariables["UPSTREAM_SHARE_KEY_WITH_FALLBACKS"] = settings.SharedKeyUpstreams == Settings.UpstreamUrls(settings.Upstream) ? "true" : "false";
                info.EnvironmentVariables["UPSTREAM_RETRY_POSTS"] = settings.RetryPosts ? "true" : "false";
                info.EnvironmentVariables["UPSTREAM_HTTP_WARNING_ACKNOWLEDGED"] = settings.AcknowledgedHttpUpstreams == Settings.HttpUpstreams(settings.Upstream) ? "true" : "false";
                info.EnvironmentVariables["ANTHROPIC_PROXY_BIND"] = settings.Bind.Trim();
                info.EnvironmentVariables["PORT"] = settings.Port.ToString();
                if (settings.Completion.Trim().Length > 0) info.EnvironmentVariables["COMPLETION_MODEL"] = settings.Completion.Trim();
                if (settings.Reasoning.Trim().Length > 0) info.EnvironmentVariables["REASONING_MODEL"] = settings.Reasoning.Trim();
                info.EnvironmentVariables["ANTHROPIC_PROXY_MODEL_MAP"] = settings.ModelMap.Trim();
                info.EnvironmentVariables["ANTHROPIC_PROXY_SYSTEM_PROMPT_IGNORE_TERMS"] = settings.IgnoreTerms.Trim();
                info.EnvironmentVariables["DEBUG"] = "false";
                info.EnvironmentVariables["VERBOSE"] = "false";
            }
            if (settings != null && !settings.Background)
            {
                var process = Process.Start(info);
                try {
                    var diagnostic = process.StandardError.ReadToEndAsync();
                    for (int i = 0; i < 200; i++) {
                        if (process.WaitForExit(50)) throw CommandFailure("start", process.ExitCode, diagnostic, previousLog);
                        if (IsRunning()) {
                            if (foreground != null) foreground.Dispose();
                            foreground = process;
                            return "";
                        }
                    }
                    process.Kill();
                    process.WaitForExit();
                    throw new Exception("The foreground proxy did not become ready. Open Logs for details.");
                } finally {
                    if (foreground != process) process.Dispose();
                }
            }
            long started = DateTime.UtcNow.ToFileTimeUtc();
            using (Process process = Process.Start(info))
            {
                Trace("Command: process started; waiting for exit");
                Task<string> diagnostic = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(20000)) { process.Kill(); throw new Exception("The proxy command timed out. Check Logs and the current status."); }
                Trace("Command: exited with " + process.ExitCode);
                if (process.ExitCode != 0)
                {
                    string action = settings != null ? "start" : arguments.StartsWith("stop ", StringComparison.Ordinal) ? "stop" : "run the command for";
                    var failure = CommandFailure(action, process.ExitCode, diagnostic, settings != null ? previousLog : null);
                    if (settings == null) throw failure;
                    CheckLauncherFailure(settings, started, process.Id, process.ExitCode, failure);
                }
                return "";
            }
        }
        internal readonly System.Collections.Concurrent.ConcurrentQueue<ProxyCommandException> StartupWarnings =
            new System.Collections.Concurrent.ConcurrentQueue<ProxyCommandException>();

        // A failed launcher can leave a fully initialized worker behind. Preserve the
        // original failure unless the same new worker survives the local health check.
        internal void CheckLauncherFailure(Settings settings, long started, int launcherPid, int exitCode, ProxyCommandException failure)
        {
            if (!settings.Background || started <= 0) throw failure;
            int workerPid;
            try {
                int after;
                long created, verified;
                if (!TryGetWorker(started, out workerPid, out created)) throw failure;
                VerifyHealth(settings);
                if (!TryGetWorker(started, out after, out verified) || after != workerPid || created != verified) throw failure;
            } catch (ProxyCommandException) { throw; }
              catch (Exception) { throw failure; }
            StartupWarnings.Enqueue(new ProxyCommandException(
                String.Format("Background launcher PID {0} exited with 0x{1:X8}. Worker PID {2} passed /health.", launcherPid, exitCode, workerPid),
                failure.Details));
        }

        ProxyCommandException CommandFailure(string action, int exitCode, Task<string> diagnostic, string previousLog)
        {
            string details = diagnostic.Wait(1000) ? diagnostic.Result.Trim() : "";
            bool accessViolation = exitCode == unchecked((int)0xC0000005) ||
                details.IndexOf("0xc0000005", StringComparison.OrdinalIgnoreCase) >= 0;
            if (previousLog != null) {
                try {
                    string log = ReadLog();
                    if (log.StartsWith(previousLog, StringComparison.Ordinal)) log = log.Substring(previousLog.Length);
                    if (!String.IsNullOrWhiteSpace(log)) details = (details + Environment.NewLine + log).Trim();
                } catch (IOException error) {
                    details = (details + Environment.NewLine + "Could not read the startup log: " + error.Message).Trim();
                } catch (UnauthorizedAccessException error) {
                    details = (details + Environment.NewLine + "Could not read the startup log: " + error.Message).Trim();
                }
            }
            if (details.Length == 0) details = "No new diagnostic output was recorded. Open Logs to inspect proxy activity.";
            string reason = accessViolation ? "Windows access violation 0xC0000005" : "exit code " + exitCode;
            return new ProxyCommandException("Could not " + action + " the proxy (" + reason + ").", details);
        }
        internal string Help()
        {
            var info = new ProcessStartInfo(Binary, "--help") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var process = Process.Start(info)) {
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(10000)) { process.Kill(); throw new Exception("Help command timed out."); }
                return output.GetAwaiter().GetResult();
            }
        }
        internal string ReadLog() { return ReadLog(LogPath); }
        internal static string ReadLog(string path)
        {
            if (!File.Exists(path)) return "No logs yet. Start the proxy to see its activity here.";
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bool tail = stream.Length > 262144;
                if (tail) stream.Seek(-262144, SeekOrigin.End);
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    if (tail) reader.ReadLine();
                    return (tail ? "Showing the most recent 256 KB.\r\n" : "") + reader.ReadToEnd();
                }
            }
        }
        internal void ClearLogs()
        {
            if (File.Exists(LogPath))
                using (FileStream file = new FileStream(LogPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) file.SetLength(0);
            string backup = Path.ChangeExtension(LogPath, ".log.1");
            if (File.Exists(backup)) File.Delete(backup);
        }
    }

    // Native buttons and panels avoid the legacy TabControl's fixed light strip.
    sealed class PageSwitcher : TableLayoutPanel
    {
        readonly FlowLayoutPanel navigation = new FlowLayoutPanel();
        readonly Panel container = new Panel();
        readonly List<Control> pages = new List<Control>();
        readonly List<Button> buttons = new List<Button>();
        int selected = -1;
        internal event EventHandler SelectedIndexChanged;
        internal PageSwitcher()
        {
            ColumnCount = 1; RowCount = 2; Dock = DockStyle.Fill;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            RowStyles.Add(new RowStyle(SizeType.AutoSize)); RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            navigation.Dock = DockStyle.Fill; navigation.AutoSize = true; navigation.WrapContents = false;
            navigation.Margin = new Padding(0, 0, 0, 8);
            container.Dock = DockStyle.Fill; container.Margin = new Padding(0);
            Controls.Add(navigation, 0, 0); Controls.Add(container, 0, 1);
        }
        internal void AddPage(string title, Control page)
        {
            int index = pages.Count;
            var button = new Button { Text = title, Width = 110, Height = 34, Margin = new Padding(0, 0, 6, 0), AccessibleName = title + " page" };
            button.Click += delegate { SelectedIndex = index; };
            page.Dock = DockStyle.Fill; page.Visible = false;
            pages.Add(page); buttons.Add(button); navigation.Controls.Add(button); container.Controls.Add(page);
            if (selected < 0) SelectedIndex = 0;
        }
        internal int SelectedIndex
        {
            get { return selected; }
            set
            {
                if (value == selected) return;
                selected = value;
                for (int i = 0; i < pages.Count; i++)
                {
                    pages[i].Visible = i == selected;
                    buttons[i].FlatAppearance.BorderSize = i == selected ? 2 : 1;
                }
                if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
            }
        }
    }

    sealed class MainWindow : Form
    {
        readonly Controller controller;
        readonly TextBox upstream = new TextBox(), apiKey = new TextBox(), bind = new TextBox(),
            completion = new TextBox(), reasoning = new TextBox(), mapping = new TextBox(), ignore = new TextBox();
        readonly TextBox clientToken = new TextBox { UseSystemPasswordChar = true };
        readonly CheckBox allowLan = new CheckBox(), dismissHttp = new CheckBox(), shareKey = new CheckBox(), retryPosts = new CheckBox();
        readonly Label httpNotice = new Label { AutoSize = true, MaximumSize = new Size(500, 0) };
        string currentHttpUpstreams = "", currentUpstreamUrls = "";
        readonly NumericUpDown port = new NumericUpDown();
        readonly CheckBox passthrough = new CheckBox(), capture = new CheckBox(), autostart = new CheckBox(), showKey = new CheckBox();
        readonly Button apply = new Button(), toggle = new Button(), statusButton = new Button();
        readonly ComboBox profileNames = new ComboBox();
        readonly Button saveProfile = new Button(), loadProfile = new Button(), renameProfile = new Button(), importProfile = new Button(), exportProfile = new Button();
        readonly CheckBox debug = new CheckBox(), background = new CheckBox(), noEnvFile = new CheckBox();
        readonly TextBox configFile = new TextBox(), pidFile = new TextBox(), logFile = new TextBox();
        string warningMessage = "";
        string operationError = "", statusError = "", logError = "", notice = "";
        string autostartWarning = "";
        bool running, logWarning;
        string diagnostics = "", checkNote = "";
        bool? appliedAutostart;
        bool loadingAutostart;
        internal enum State { Running, Stopped, Warning, Error }
        State indicator = State.Stopped;
        string loadedFingerprint = "";
        readonly Label status = new Label();
        readonly RichTextBox logs = new RichTextBox();
        readonly PageSwitcher tabs = new PageSwitcher();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        bool busy, checkingStatus, exitRequested;
        Task statusRefresh = Task.FromResult(0), logRefresh = Task.FromResult(0);
        int processRevision;
        readonly bool automation;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
        readonly ToolStripMenuItem trayState = new ToolStripMenuItem("Stopped");
        readonly ToolStripMenuItem trayStart = new ToolStripMenuItem("Start proxy with saved settings");
        readonly ToolStripMenuItem trayStop = new ToolStripMenuItem("Stop proxy");
        internal static readonly int ShowMessage = RegisterWindowMessage("Anthropic-Proxy-RS-Win.ShowSettings");
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string message);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindow(string className, string title);
        [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr window, int message, IntPtr wparam, IntPtr lparam);
        internal bool TrayVisible { get { return tray.Visible && tray.Icon != null; } }
        bool? lastDark;
        bool lastHighContrast;
        string cachedLogPath, cachedLog = "", renderedLog, renderedDiagnostics;
        long cachedLogLength;
        DateTime cachedLogWrite;
        bool cachedLogWarning;
        internal bool? ThemeOverride;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr window, string app, string id);

        internal MainWindow(Controller control, bool automation = false, bool startHidden = false)
        {
            controller = control;
            this.automation = automation;
            Text = "Anthropic-Proxy-RS-Win";
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            tray.Icon = Icon; tray.Text = "Anthropic-Proxy-RS-Win — Stopped"; tray.ContextMenuStrip = trayMenu;
            var openSettings = new ToolStripMenuItem("Show settings"); openSettings.Click += delegate { ShowSettingsWindow(); };
            var viewLogs = new ToolStripMenuItem("View logs"); viewLogs.Click += delegate { ShowSettingsWindow(); tabs.SelectedIndex = 1; };
            var exit = new ToolStripMenuItem("Exit and stop proxy");
            trayStart.Click += async delegate { await StartSavedAsync(); };
            trayStop.Click += async delegate { await StopAsync(); };
            exit.Click += async delegate { if (await StopAsync()) { exitRequested = true; Close(); } };
            trayMenu.Items.AddRange(new ToolStripItem[] { trayState, new ToolStripSeparator(), openSettings, viewLogs, trayStart, trayStop, new ToolStripSeparator(), exit });
            tray.DoubleClick += delegate { ShowSettingsWindow(); }; tray.Visible = true;
            Font = new Font("Segoe UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            ClientSize = new Size(800, Math.Min(810, Math.Max(620, area.Height - 80)));
            MinimumSize = new Size(700, 640);
            StartPosition = FormStartPosition.CenterScreen;
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 4 };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 8) };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var title = new Label { Text = "Anthropic-Proxy-RS-Win", AutoSize = true, Font = new Font("Segoe UI", 20, FontStyle.Bold), Anchor = AnchorStyles.Left, Margin = new Padding(0) };
            var setupHelp = new Button { Text = "Help", AccessibleDescription = "Open GitHub setup instructions for Claude Code and Claude Desktop", AutoSize = true, Anchor = AnchorStyles.Right };
            setupHelp.Click += delegate { TryAction(delegate { OpenLink("https://github.com/silviuk/Anthropic-Proxy-RS-Win#configure-claude-code-and-claude-desktop"); }); };
            header.Controls.Add(title, 0, 0);
            header.Controls.Add(setupHelp, 1, 0);
            root.Controls.Add(header, 0, 0);
            status.AutoSize = true; status.Margin = new Padding(0, 6, 0, 4); status.Text = "Checking proxy status...";
            var profileBar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 3, Margin = new Padding(0, 0, 0, 10) };
            profileBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            profileBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            profileBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            for (int i = 0; i < 3; i++) profileBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var profileLabel = new Label { Text = "Saved setting profiles", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 10, 0) };
            profileBar.Controls.Add(profileLabel, 0, 0);
            profileNames.Dock = DockStyle.Fill; profileNames.DropDownStyle = ComboBoxStyle.DropDown;
            profileNames.MinimumSize = new Size(145, 0);
            profileNames.Margin = new Padding(0, 3, 8, 3);
            profileNames.AccessibleName = "Saved setting profiles"; profileNames.MaxLength = 80;
            profileNames.AutoCompleteMode = AutoCompleteMode.SuggestAppend; profileNames.AutoCompleteSource = AutoCompleteSource.ListItems;
            profileBar.Controls.Add(profileNames, 1, 0);
            var profileActions = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Anchor = AnchorStyles.Left, Margin = new Padding(0) };
            saveProfile.Text = "Save"; loadProfile.Text = "Load"; renameProfile.Text = "Rename"; importProfile.Text = "Import..."; exportProfile.Text = "Export...";
            foreach (Button button in new[] { saveProfile, loadProfile, renameProfile, importProfile, exportProfile }) {
                button.AutoSize = true;
                button.MinimumSize = new Size(65, 28);
                button.Margin = new Padding(0, 3, 6, 3);
                profileActions.Controls.Add(button);
            }
            profileBar.Controls.Add(profileActions, 2, 0);
            saveProfile.Click += delegate { TryAction(SaveProfile); };
            loadProfile.Click += delegate { TryAction(delegate { LoadProfile(true); }); };
            renameProfile.Click += delegate { TryAction(delegate {
                string name = PromptProfileName(profileNames.Text);
                if (name != null) RenameProfile(name);
            }); };
            importProfile.Click += delegate { TryAction(delegate {
                using (var dialog = new OpenFileDialog { Title = "Import proxy settings", Filter = "Proxy settings (*.env;*.json)|*.env;*.json|All files (*.*)|*.*", CheckFileExists = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK && ConfirmLoad()) ImportProfile(dialog.FileName);
            }); };
            exportProfile.Click += delegate { TryAction(delegate {
                using (var options = new ExportOptions()) {
                    ApplyDialogTheme(options);
                    if (options.ShowDialog(this) != DialogResult.OK) return;
                    using (var file = new SaveFileDialog { Title = "Export settings", Filter = "JSON settings (*.json)|*.json", DefaultExt = "json", FileName = "proxy-settings.json", OverwritePrompt = true })
                        if (file.ShowDialog(this) == DialogResult.OK) {
                            ProfileStore.Export(file.FileName, ReadSettings(), options.IncludeKey.Checked);
                            ReportSuccess("Settings exported.");
                            if (options.IncludeKey.Checked) {
                                warningMessage = "Export contains an API key. Don't share with others.";
                                RenderStatus();
                            }
                        }
                }
            }); };
            var profileHint = new Label { Text = "Type a name to save a new profile. Load fills the form; apply it when ready.", AutoSize = true, Margin = new Padding(0, 5, 0, 0) };
            profileBar.Controls.Add(profileHint, 0, 2); profileBar.SetColumnSpan(profileHint, 3);
            root.Controls.Add(profileBar, 0, 1);
            EventHandler reflowProfiles = delegate {
                int width = root.ClientSize.Width - root.Padding.Horizontal - profileBar.Margin.Horizontal;
                int inlineWidth = profileLabel.PreferredWidth + profileLabel.Margin.Horizontal
                    + profileNames.MinimumSize.Width + profileNames.Margin.Horizontal
                    + profileActions.PreferredSize.Width;
                bool stacked = width < inlineWidth;
                if (stacked == (profileBar.GetRow(profileActions) == 1)) return;
                profileBar.SuspendLayout();
                profileBar.SetColumnSpan(profileActions, 1);
                profileBar.SetCellPosition(profileActions, new TableLayoutPanelCellPosition(stacked ? 0 : 2, stacked ? 1 : 0));
                profileBar.SetColumnSpan(profileActions, stacked ? 3 : 1);
                profileBar.ResumeLayout();
            };
            root.ClientSizeChanged += reflowProfiles;
            tabs.Dock = DockStyle.Fill;
            var settingsTab = new Panel { Padding = new Padding(10), AutoScroll = true, AccessibleName = "Settings" };
            var logTab = new Panel { Padding = new Padding(10), AccessibleName = "Logs" };
            tabs.AddPage("Settings", settingsTab); tabs.AddPage("Logs", logTab);
            var fields = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            AddField(fields, "Upstream URLs", MultipleEntries(upstream, "Upstream URLs in failover order"));
            var httpWarning = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            httpNotice.Text = "Warning • HTTP sends requests and API keys without encryption.";
            dismissHttp.Text = "Don't warn again for these HTTP URLs"; dismissHttp.AutoSize = true;
            httpWarning.Controls.Add(httpNotice); httpWarning.Controls.Add(dismissHttp);
            AddField(fields, "", httpWarning);
            upstream.TextChanged += delegate {
                string httpUrls = Settings.HttpUpstreams(upstream.Text);
                string urls = Settings.UpstreamUrls(upstream.Text);
                if (currentHttpUpstreams != httpUrls) dismissHttp.Checked = false;
                if (currentUpstreamUrls != urls) shareKey.Checked = false;
                currentHttpUpstreams = httpUrls;
                currentUpstreamUrls = urls;
                httpWarning.Visible = httpUrls.Length > 0;
            };
            dismissHttp.CheckedChanged += delegate { httpNotice.Visible = !dismissHttp.Checked; };
            shareKey.Text = "Use this API key for all upstream URLs"; shareKey.AutoSize = true;
            retryPosts.Text = "Retry chat requests after an uncertain failure"; retryPosts.AutoSize = true;
            AddField(fields, "Failover", shareKey);
            AddField(fields, "", retryPosts);
            AddField(fields, "API key", apiKey); apiKey.UseSystemPasswordChar = true;
            showKey.Text = "Show API key"; showKey.AutoSize = true;
            showKey.CheckedChanged += delegate { apiKey.UseSystemPasswordChar = !showKey.Checked; };
            AddField(fields, "", showKey);
            passthrough.Text = "Use each client's API key"; passthrough.AutoSize = true;
            AddField(fields, "Authentication", passthrough);
            var listener = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = new Padding(0) };
            listener.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); listener.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); listener.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 95));
            bind.Dock = DockStyle.Fill; bind.AccessibleName = "Listen address";
            port.Minimum = 1; port.Maximum = 65535; port.Dock = DockStyle.Fill; port.AccessibleName = "Port";
            listener.Controls.Add(bind, 0, 0); listener.Controls.Add(new Label { Text = "Port", AutoSize = true, Margin = new Padding(10, 6, 6, 0) }, 1, 0); listener.Controls.Add(port, 2, 0);
            AddField(fields, "Listen address", listener);
            allowLan.Text = "Allow connections from other devices"; allowLan.AutoSize = true;
            AddField(fields, "LAN access", allowLan);
            AddField(fields, "Proxy client token", clientToken);
            AddField(fields, "", new Label { Text = "Clients send this token in the X-Proxy-Token header.", AutoSize = true });
            AddField(fields, "Completion model", completion);
            AddField(fields, "Reasoning model", reasoning);
            AddField(fields, "Model mapping", MultipleEntries(mapping, "Model mappings: source=target"));
            mapping.AccessibleDescription = "Optional source=target entries separated by semicolons.";
            AddField(fields, "Ignore prompt terms", MultipleEntries(ignore, "System prompt terms to remove"));
            var hint = new Label { Text = "Models are optional. Mapping: source=target;other=target.\nUse semicolons for multiple upstream URLs or ignored terms.", AutoSize = true, MaximumSize = new Size(450, 0), Margin = new Padding(3, 2, 3, 10) };
            AddField(fields, "", hint);
            autostart.Text = "Start proxy when I sign in to Windows"; autostart.AutoSize = true;
            AddField(fields, "Autostart", autostart);
            debug.Text = "Debug (-d, --debug)"; debug.AutoSize = true;
            AddField(fields, "Logging", debug);
            capture.Text = "Verbose (-v, --verbose): request/response bodies"; capture.AutoSize = true;
            AddField(fields, "", capture);
            background.Text = "Keep running after closing this window (--daemon)"; background.AutoSize = true;
            AddField(fields, "Background mode", background);
            noEnvFile.Text = "Skip .env discovery (--no-env-file)"; noEnvFile.AutoSize = true;
            AddField(fields, "Configuration", noEnvFile);
            AddField(fields, "Config file (--config)", FileSetting(configFile, true));
            AddField(fields, "PID file (--pid-file)", FileSetting(pidFile, false));
            AddField(fields, "Log file (--log-file)", FileSetting(logFile, false));
            var help = new Button { Text = "Show command-line help (--help)", AutoSize = true };
            help.Click += async delegate {
                help.Enabled = false;
                try {
                    string text = await Task.Run(() => controller.Help());
                    if (IsDisposed) return;
                    using (var dialog = new Form { Text = "Command-line help", Size = new Size(730, 550), StartPosition = FormStartPosition.CenterParent }) {
                        dialog.Controls.Add(new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 10), Text = text });
                        ApplyDialogTheme(dialog); dialog.ShowDialog(this);
                    }
                } catch (Exception error) { ReportError("Could not load command-line help.", error); }
                finally { if (!IsDisposed) help.Enabled = true; }
            };
            AddField(fields, "Help and version", help);
            AddField(fields, "", new Label { Text = "Includes prompts, responses and streamed content. Saved locally.\nOff by default. Apply restarts a running proxy.", AutoSize = true, MaximumSize = new Size(450, 0) });
            settingsTab.Controls.Add(fields);

            var logLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
            logLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            logLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); logLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); logLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            logLayout.Controls.Add(new Label { Text = "Proxy activity and app diagnostics. Body logging is controlled in Settings.", AutoSize = true, Margin = new Padding(0, 0, 0, 8) }, 0, 0);
            logs.Dock = DockStyle.Fill; logs.ReadOnly = true; logs.Font = new Font("Consolas", 9); logs.WordWrap = false; logs.DetectUrls = false; logs.AccessibleName = "Request and response logs";
            logLayout.Controls.Add(logs, 0, 1);
            var logButtons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
            var clear = new Button { Text = "Clear logs", AutoSize = true };
            clear.Click += async delegate { await ClearLogsAsync(); };
            var open = new Button { Text = "Open log folder", AutoSize = true };
            open.Click += delegate { TryAction(delegate { Process.Start(new ProcessStartInfo("explorer.exe", Controller.Quote(controller.LogDirectory)) { UseShellExecute = true }); }); };
            logButtons.Controls.Add(clear); logButtons.Controls.Add(open);
            logLayout.Controls.Add(logButtons, 0, 2); logTab.Controls.Add(logLayout);
            root.Controls.Add(tabs, 0, 2);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
            apply.Text = "Apply"; toggle.Text = "Start"; statusButton.Text = "Status";
            foreach (Button button in new[] { apply, toggle, statusButton }) { button.AutoSize = true; button.Padding = new Padding(8, 5, 8, 5); actions.Controls.Add(button); }
            apply.Click += async delegate { await ApplyAsync(); };
            toggle.Click += async delegate { await ToggleAsync(); };
            statusButton.Click += async delegate { await CheckStatusAsync(); };
            var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var controls = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
            controls.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            controls.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            controls.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            controls.Controls.Add(actions, 0, 0);
            controls.Controls.Add(status, 0, 1);
            controls.SizeChanged += delegate {
                int width = controls.ClientSize.Width - status.Margin.Horizontal;
                if (width > 0 && width != status.MaximumSize.Width) status.MaximumSize = new Size(width, 0);
            };
            footer.Controls.Add(controls, 0, 0);
            var about = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Right | AnchorStyles.Bottom, ColumnCount = 1, RowCount = 3, Margin = new Padding(12, 0, 0, 0) };
            about.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            for (int i = 0; i < 3; i++) about.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            about.Controls.Add(new Label { Text = "v" + typeof(Program).Assembly.GetName().Version.ToString(3) + " • Silviu Vlasceanu", AutoSize = true, Font = new Font("Segoe UI", 8.5f) });
            var github = new LinkLabel { Text = "GitHub: Anthropic-Proxy-RS-Win", AutoSize = true, Font = new Font("Segoe UI", 8.5f) };
            github.LinkClicked += delegate { OpenLink("https://github.com/silviuk/Anthropic-Proxy-RS-Win"); };
            var fork = new LinkLabel { Text = "Original proxy: Ivan Zakutnii (m0n0x41d)", AutoSize = true, Font = new Font("Segoe UI", 8.5f) };
            fork.LinkClicked += delegate { OpenLink("https://github.com/m0n0x41d/anthropic-proxy-rs"); };
            about.Controls.Add(github); about.Controls.Add(fork);
            foreach (Label label in about.Controls) label.Anchor = AnchorStyles.Right;
            footer.Controls.Add(about, 1, 0);
            root.Controls.Add(footer, 0, 3); Controls.Add(root);
            reflowProfiles(this, EventArgs.Empty);
            AcceptButton = apply;
            LoadSettings();
            timer.Interval = 1000;
            timer.Tick += async delegate {
                if (statusRefresh.IsCompleted) await RefreshStatusAsync();
                if (logRefresh.IsCompleted) await RefreshLogAsync();
            };
            tabs.SelectedIndexChanged += async delegate {
                if (tabs.SelectedIndex == 1) await RefreshLogAsync();
            };
            Shown += async delegate {
                ApplyTheme(); timer.Start();
                if (startHidden) { Hide(); ShowInTaskbar = false; }
                if (PackagedStartup.IsPackaged) await LoadAutostartAsync();
                await RefreshStatusAsync();
            };
            Resize += delegate { if (WindowState == FormWindowState.Minimized) { Hide(); ShowInTaskbar = false; } };
            FormClosing += async delegate(object sender, FormClosingEventArgs args) {
                if (automation || exitRequested || args.CloseReason != CloseReason.UserClosing) return;
                args.Cancel = true;
                if (busy) return;
                if (!controller.HasForeground) {
                    Hide(); ShowInTaskbar = false;
                } else if (await StopAsync()) {
                    exitRequested = true;
                    BeginInvoke(new Action(Close));
                }
            };
            FormClosed += delegate { timer.Stop(); timer.Dispose(); tray.Visible = false; tray.Dispose(); trayMenu.Dispose(); if (controller.HasForeground) controller.Stop(); };
        }
        void ShowSettingsWindow() { ShowInTaskbar = true; Show(); WindowState = FormWindowState.Normal; Activate(); }
        static void OpenLink(string url) { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        internal void SetIndicator(State state, string text)
        {
            if (indicator != state) {
                indicator = state;
                tray.Text = "Anthropic-Proxy-RS-Win — " + state.ToString();
                trayState.Text = state.ToString();
            }
            if (status.Text != text) status.Text = text;
            status.ForeColor = state == State.Warning ? (lastDark == true ? Color.Orange : Color.DarkOrange) :
                state == State.Running ? (lastDark == true ? Color.LimeGreen : Color.ForestGreen) : (lastDark == true ? Color.Salmon : Color.Firebrick);
            trayState.ForeColor = status.ForeColor;
        }
        internal Color StatusColor { get { return status.ForeColor; } }
        internal Button StartStopButton { get { return toggle; } }
        internal Button StatusButton { get { return statusButton; } }
        internal Label StatusLabel { get { return status; } }
        internal string LogText { get { return logs.Text; } }
        internal void ApplyDialogTheme(Form dialog)
        {
            ThemeControl(dialog, BackColor, ForeColor, apiKey.BackColor, lastDark == true, SystemInformation.HighContrast);
            dialog.Shown += delegate { int dark = lastDark == true ? 1 : 0; DwmSetWindowAttribute(dialog.Handle, 20, ref dark, sizeof(int)); };
        }
        Control MultipleEntries(TextBox text, string title)
        {
            var row = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2 };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            text.Dock = DockStyle.Fill;
            var edit = new Button { Text = "Entries...", AutoSize = true };
            edit.Click += delegate { using (var dialog = new EntryEditor(title, text.Text)) { ApplyDialogTheme(dialog); if (dialog.ShowDialog(this) == DialogResult.OK) text.Text = dialog.Value; } };
            row.Controls.Add(text, 0, 0); row.Controls.Add(edit, 1, 0); return row;
        }
        Control FileSetting(TextBox text, bool config)
        {
            var row = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2 };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); text.Dock = DockStyle.Fill;
            var browse = new Button { Text = config ? "Load file..." : "Browse...", AutoSize = true };
            browse.Click += delegate { TryAction(delegate {
                if (config) {
                    using (var file = new OpenFileDialog { Filter = "Environment files (*.env)|*.env|All files (*.*)|*.*", CheckFileExists = true })
                        if (file.ShowDialog(this) == DialogResult.OK && ConfirmLoad()) {
                            ImportProfile(file.FileName); configFile.Text = file.FileName; noEnvFile.Checked = false;
                        }
                } else {
                    using (var file = new SaveFileDialog { InitialDirectory = text == logFile ? controller.LogDirectory : controller.DirectoryPath,
                        FileName = text == pidFile ? "proxy.pid" : "requests.log", OverwritePrompt = false })
                        if (file.ShowDialog(this) == DialogResult.OK) text.Text = file.FileName;
                }
            }); };
            row.Controls.Add(text, 0, 0); row.Controls.Add(browse, 1, 0); return row;
        }
        static void AddField(TableLayoutPanel table, string label, Control field)
        {
            int row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            if (label.Length > 0) {
                var caption = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 4, 8, 4) };
                table.Controls.Add(caption, 0, row);
            }
            if (field is Label || field is CheckBox || field is Button) field.Anchor = AnchorStyles.Left;
            else field.Dock = DockStyle.Fill;
            field.Margin = new Padding(3, 4, 3, 4);
            if (String.IsNullOrEmpty(field.AccessibleName)) field.AccessibleName = label;
            table.Controls.Add(field, 1, row);
        }
        void LoadSettings()
        {
            var library = controller.Profiles.Read();
            FillSettings(library.Profiles.First(p => String.Equals(p.Name, library.Selected, StringComparison.OrdinalIgnoreCase)).Settings);
            RefreshProfiles(library.Selected);
            if (PackagedStartup.IsPackaged) {
                autostart.CheckState = CheckState.Indeterminate;
                autostart.Enabled = false;
            } else {
                autostart.Checked = controller.Autostart;
                appliedAutostart = autostart.Checked;
            }
        }
        async Task LoadAutostartAsync()
        {
            if (loadingAutostart) return;
            loadingAutostart = true;
            try {
                bool enabled = await Task.Run(() => controller.Autostart);
                if (IsDisposed) return;
                appliedAutostart = enabled;
                autostart.Checked = enabled;
                autostart.Enabled = true;
                autostartWarning = "";
            } catch (InvalidOperationException error) {
                if (!IsDisposed && autostartWarning.Length == 0) {
                    autostartWarning = "Windows sign-in startup is unavailable.";
                    RecordDiagnostic(autostartWarning, error);
                }
            } finally { loadingAutostart = false; }
        }
        void FillSettings(Settings settings)
        {
            settings.Validate();
            string key = settings.GetKey();
            upstream.Text = settings.Upstream; apiKey.Text = key; bind.Text = settings.Bind;
            clientToken.Text = settings.GetClientToken(); allowLan.Checked = settings.AllowLan;
            dismissHttp.Checked = currentHttpUpstreams.Length > 0 && settings.AcknowledgedHttpUpstreams == currentHttpUpstreams;
            shareKey.Checked = currentUpstreamUrls.Length > 0 && settings.SharedKeyUpstreams == currentUpstreamUrls;
            retryPosts.Checked = settings.RetryPosts;
            port.Value = settings.Port; completion.Text = settings.Completion;
            reasoning.Text = settings.Reasoning; mapping.Text = settings.ModelMap; ignore.Text = settings.IgnoreTerms;
            passthrough.Checked = settings.Passthrough; capture.Checked = settings.CaptureBodies; debug.Checked = settings.Debug;
            background.Checked = settings.Background; noEnvFile.Checked = settings.NoEnvFile;
            configFile.Text = settings.ConfigFile; pidFile.Text = settings.PidFile; logFile.Text = settings.LogFile;
            loadedFingerprint = Fingerprint();
        }
        void RefreshProfiles(string selected)
        {
            DisplayProfiles(controller.Profiles.Read(), selected);
        }
        void DisplayProfiles(ProfileLibrary library, string selected)
        {
            profileNames.BeginUpdate();
            try {
                profileNames.Items.Clear();
                foreach (string name in library.Profiles.Select(p => p.Name).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase))
                    profileNames.Items.Add(name);
                profileNames.Text = selected;
            } finally { profileNames.EndUpdate(); }
        }
        string Fingerprint()
        {
            string data = new JavaScriptSerializer().Serialize(new[] { upstream.Text, apiKey.Text, bind.Text, port.Value.ToString(),
                clientToken.Text, allowLan.Checked.ToString(), dismissHttp.Checked.ToString(), shareKey.Checked.ToString(), retryPosts.Checked.ToString(),
                completion.Text, reasoning.Text, mapping.Text, ignore.Text, passthrough.Checked.ToString(), capture.Checked.ToString(), debug.Checked.ToString(), background.Checked.ToString(), noEnvFile.Checked.ToString(), configFile.Text, pidFile.Text, logFile.Text });
            using (var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(data)));
        }
        bool ConfirmLoad()
        {
            return Fingerprint() == loadedFingerprint || MessageBox.Show(this, "Replace the form's unsaved changes? Save them as a profile first if you want to keep them.",
                "Load settings", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
        }
        internal void SaveProfile()
        {
            string name = controller.Profiles.Save(profileNames.Text, ReadSettings());
            RefreshProfiles(name); loadedFingerprint = Fingerprint();
            ReportSuccess("Profile saved.");
        }
        internal bool LoadProfile(bool confirm)
        {
            if (confirm && !ConfirmLoad()) return false;
            string name = profileNames.Text;
            FillSettings(controller.Profiles.Load(name)); RefreshProfiles(controller.Profiles.Read().Selected);
            ReportSuccess("Profile loaded. Choose Apply to use it.");
            return true;
        }
        internal void RenameProfile(string newName)
        {
            string name = controller.Profiles.Rename(profileNames.Text, newName);
            RefreshProfiles(name); ReportSuccess("Profile renamed.");
        }
        internal void ImportProfile(string file)
        {
            string name = controller.Profiles.Import(file);
            FillSettings(controller.Profiles.Load(name)); RefreshProfiles(name);
            ReportSuccess("Profile imported. Review it, then choose Apply.");
        }
        internal ComboBox ProfileDropdown { get { return profileNames; } }
        string PromptProfileName(string current)
        {
            using (var dialog = new Form { Text = "Rename saved settings", ClientSize = new Size(420, 135), Font = Font,
                FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent })
            {
                var label = new Label { Text = "New profile name", AutoSize = true, Left = 16, Top = 14 };
                var input = new TextBox { Text = current, MaxLength = 80, Left = 16, Top = 40, Width = 388, AccessibleName = "New profile name" };
                var ok = new Button { Text = "Rename", DialogResult = DialogResult.OK, Left = 226, Top = 88, Width = 85, Height = 30 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 319, Top = 88, Width = 85, Height = 30 };
                dialog.Controls.AddRange(new Control[] { label, input, ok, cancel }); dialog.AcceptButton = ok; dialog.CancelButton = cancel;
                ThemeControl(dialog, BackColor, ForeColor, apiKey.BackColor, lastDark == true, SystemInformation.HighContrast);
                dialog.Shown += delegate { input.Focus(); input.SelectAll(); int dark = lastDark == true ? 1 : 0; DwmSetWindowAttribute(dialog.Handle, 20, ref dark, sizeof(int)); };
                return dialog.ShowDialog(this) == DialogResult.OK ? input.Text : null;
            }
        }
        internal bool HttpWarningVisible { get { return httpNotice.Visible; } }
        internal CheckBox DismissHttpWarning { get { return dismissHttp; } }
        internal TextBox UpstreamField { get { return upstream; } }
        internal Settings ReadSettings()
        {
            var settings = new Settings { Upstream = upstream.Text.Trim(), Bind = bind.Text.Trim(), Port = (int)port.Value,
                Completion = completion.Text, Reasoning = reasoning.Text, ModelMap = mapping.Text, IgnoreTerms = ignore.Text,
                Passthrough = passthrough.Checked, CaptureBodies = capture.Checked, Debug = debug.Checked,
                Background = background.Checked, NoEnvFile = noEnvFile.Checked, ConfigFile = configFile.Text.Trim(), PidFile = pidFile.Text.Trim(), LogFile = logFile.Text.Trim() };
            settings.AllowLan = allowLan.Checked;
            settings.AcknowledgedHttpUpstreams = dismissHttp.Checked ? currentHttpUpstreams : "";
            settings.SharedKeyUpstreams = shareKey.Checked ? currentUpstreamUrls : "";
            settings.RetryPosts = retryPosts.Checked;
            settings.SetKey(apiKey.Text); settings.SetClientToken(clientToken.Text);
            settings.Validate(); return settings;
        }
        internal async Task ApplyAsync()
        {
            if (busy) return;
            SetBusy(true);
            SetIndicator(indicator, "Applying settings…");
            try
            {
                Settings settings = ReadSettings();
                bool? requestedAutostart = appliedAutostart.HasValue ? (bool?)autostart.Checked : null;
                bool changeAutostart = requestedAutostart != appliedAutostart;
                if (requestedAutostart == true && !settings.Background) throw new Exception("Autostart requires background mode. Enable Keep running after closing this window.");
                warningMessage = "";
                string profileName = ProfileStore.Name(profileNames.Text);
                var library = await Task.Run(() => controller.Apply(profileName, settings, changeAutostart ? requestedAutostart : null));
                if (IsDisposed) return;
                if (changeAutostart) appliedAutostart = requestedAutostart;
                DisplayProfiles(library, library.Selected); loadedFingerprint = Fingerprint();
                ReportSuccess("Settings applied.");
            }
            catch (Exception error) { ReportError("Could not apply settings.", error); }
            finally { SetBusy(false); }
            await statusRefresh;
            await RefreshStatusAsync();
        }
        internal Task StartSavedAsync() { return RunProxyActionAsync(true); }
        internal Task ToggleAsync() { return RunProxyActionAsync(!running); }
        Task<bool> StopAsync() { return RunProxyActionAsync(false); }

        async Task<bool> RunProxyActionAsync(bool start)
        {
            if (busy || IsDisposed) return false;
            SetBusy(true);
            SetIndicator(indicator, start ? "Starting proxy…" : "Stopping proxy…");
            bool succeeded = false;
            try {
                await Task.Run(delegate {
                    if (start) {
                        if (!File.Exists(controller.SettingsPath)) throw new InvalidOperationException("Choose Apply to save your settings before starting.");
                        controller.Start(controller.Load());
                    } else {
                        controller.Stop();
                    }
                });
                if (IsDisposed) return false;
                running = start;
                ReportSuccess("");
                succeeded = true;
            } catch (Exception error) {
                ReportError(start ? "Could not start the proxy." : "Could not stop the proxy.", error);
            } finally {
                SetBusy(false);
            }
            await statusRefresh;
            await RefreshStatusAsync();
            return succeeded;
        }
        async Task ClearLogsAsync()
        {
            if (busy || IsDisposed) return;
            SetBusy(true);
            try {
                await logRefresh;
                await Task.Run(() => controller.ClearLogs());
                cachedLogPath = null;
                diagnostics = "";
                logError = "";
                ReportSuccess("Logs cleared.");
            } catch (Exception error) { ReportError("Could not clear logs.", error); }
            finally { SetBusy(false); }
            await RefreshStatusAsync();
            await RefreshLogAsync();
        }
        void SetBusy(bool value)
        {
            busy = value;
            if (value) processRevision++;
            if (IsDisposed) return;
            // The editable profile name stays available like the other form fields.
            // Disabling a WinForms autocomplete ComboBox can reset its typed text.
            foreach (Control control in new Control[] { apply, toggle, statusButton, saveProfile, loadProfile, renameProfile, importProfile, exportProfile }) control.Enabled = !value;
        }
        internal async Task CheckStatusAsync()
        {
            if (checkingStatus || busy || IsDisposed) return;
            checkingStatus = true;
            checkNote = "Checking proxy status…";
            RenderStatus();
            try {
                await statusRefresh;
                if (!appliedAutostart.HasValue) await LoadAutostartAsync();
                await RefreshStatusAsync();
                if (IsDisposed || busy) return;
                checkNote = "Status checked at " + DateTime.Now.ToString("T") + ".";
                RenderStatus();
            } finally { checkingStatus = false; }
        }
        internal Task RefreshStatusAsync()
        {
            if (busy || IsDisposed) return Task.FromResult(0);
            ProxyCommandException warning;
            while (controller.StartupWarnings.TryDequeue(out warning))
                RecordDiagnostic("Warning: proxy running after a launcher error.", warning);
            if (statusRefresh.IsCompleted) statusRefresh = UpdateStatusAsync(processRevision);
            return statusRefresh;
        }
        void ReadChangedLog()
        {
            string path = controller.LogPath;
            var file = new FileInfo(path);
            long length = file.Exists ? file.Length : -1;
            DateTime written = file.LastWriteTimeUtc;
            if (path == cachedLogPath && length == cachedLogLength && written == cachedLogWrite) return;
            string log = Controller.ReadLog(path);
            int session = log.LastIndexOf("Starting Anthropic Proxy", StringComparison.Ordinal);
            cachedLogWarning = System.Text.RegularExpressions.Regex.IsMatch(session >= 0 ? log.Substring(session) : log,
                @"(?m)^\d{4}-\d{2}-\d{2}T\S+ +(WARN|ERROR) ");
            cachedLog = log;
            cachedLogPath = path;
            cachedLogLength = length;
            cachedLogWrite = written;
        }
        async Task UpdateStatusAsync(int revision)
        {
            try {
                bool active = await Task.Run(() => controller.IsRunning());
                if (IsDisposed || busy || revision != processRevision) return;
                running = active;
                if (!running) logWarning = false;
                statusError = "";
                RenderStatus();
            } catch (Exception error) {
                if (IsDisposed || busy || revision != processRevision) return;
                if (statusError != error.Message) RecordDiagnostic("Could not check the proxy status.", error);
                statusError = error.Message;
                RenderStatus();
            }
        }
        internal Task RefreshLogAsync()
        {
            bool showLogs = !IsDisposed && Visible && tabs.SelectedIndex == 1;
            if (IsDisposed || busy || (!running && !showLogs)) return Task.FromResult(0);
            if (logRefresh.IsCompleted) logRefresh = UpdateLogAsync(showLogs, processRevision);
            return logRefresh;
        }
        async Task UpdateLogAsync(bool showLogs, int revision)
        {
            try {
                await Task.Run(() => ReadChangedLog());
                if (IsDisposed || busy || revision != processRevision) return;
                logWarning = running && cachedLogWarning;
                logError = "";
            } catch (Exception error) {
                if (IsDisposed || busy || revision != processRevision) return;
                if (logError != error.Message) RecordDiagnostic("Could not read the proxy log.", error);
                logError = error.Message;
            }
            if (showLogs && tabs.SelectedIndex == 1) RenderLogs(cachedLog);
            RenderStatus();
        }
        void RenderStatus()
        {
            string state = running ? "Running" : "Stopped";
            string check = checkNote.Length > 0 ? " " + checkNote : "";
            string warning = warningMessage.Length > 0 ? warningMessage : autostartWarning;
            if (operationError.Length > 0)
                SetIndicator(State.Error, "Error • " + state + ". " + operationError + " See Logs." + check);
            else if (statusError.Length > 0)
                SetIndicator(State.Error, "Error • Status unavailable. See Logs." + check);
            else if (warning.Length > 0 || logWarning || logError.Length > 0)
                SetIndicator(State.Warning, "Warning • " + state + ". " + (warning.Length > 0 ? warning + " " : "") + "See Logs." + check);
            else
                SetIndicator(running ? State.Running : State.Stopped, state + "." + (notice.Length > 0 ? " " + notice : "") + check);
            string action = running ? "Stop" : "Start";
            if (toggle.Text != action) toggle.Text = action;
            if (trayStop.Enabled != running) trayStop.Enabled = running;
            if (trayStart.Enabled == running) trayStart.Enabled = !running;
        }
        void ReportSuccess(string message)
        {
            if (IsDisposed) return;
            operationError = ""; warningMessage = ""; checkNote = ""; notice = message;
            RenderStatus();
        }
        void ReportError(string summary, Exception error)
        {
            if (IsDisposed) return;
            operationError = summary; checkNote = "";
            RecordDiagnostic(summary, error);
            RenderStatus();
        }
        void TryAction(Action action)
        {
            try { action(); }
            catch (Exception error) { ReportError("Could not complete the action.", error); }
        }
        void RecordDiagnostic(string summary, Exception error)
        {
            var command = error as ProxyCommandException;
            diagnostics += DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + summary + Environment.NewLine +
                error.Message + Environment.NewLine + (command == null ? "" : command.Details + Environment.NewLine) + Environment.NewLine;
            const int limit = 65536;
            if (diagnostics.Length > limit) diagnostics = diagnostics.Substring(diagnostics.Length - limit);
        }
        void RenderLogs(string text)
        {
            if (renderedLog == text && renderedDiagnostics == diagnostics) return;
            int start = logs.SelectionStart, count = logs.SelectionLength;
            bool following = count == 0 && start == logs.TextLength;
            if (renderedDiagnostics == diagnostics && renderedLog != null && text.StartsWith(renderedLog, StringComparison.Ordinal)) {
                logs.AppendText(text.Substring(renderedLog.Length));
            } else {
                string header = diagnostics.Length == 0 ? "" : "App diagnostics" + Environment.NewLine + diagnostics + Environment.NewLine + "Proxy activity" + Environment.NewLine;
                logs.Text = header + text;
            }
            renderedLog = text;
            renderedDiagnostics = diagnostics;
            if (following) {
                logs.SelectionStart = logs.TextLength;
                logs.ScrollToCaret();
            } else {
                logs.Select(Math.Min(start, logs.TextLength), count);
            }
        }
        internal static bool SystemDark()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                return key != null && Convert.ToInt32(key.GetValue("AppsUseLightTheme", 1)) == 0;
        }
        internal void ApplyTheme()
        {
            bool contrast = SystemInformation.HighContrast;
            bool dark = !contrast && (ThemeOverride ?? SystemDark());
            if (lastDark == dark && lastHighContrast == contrast) return;
            lastDark = dark; lastHighContrast = contrast;
            Color back = contrast ? SystemColors.Window : dark ? Color.FromArgb(30, 30, 30) : Color.FromArgb(246, 246, 246);
            Color fore = contrast ? SystemColors.WindowText : dark ? Color.FromArgb(238, 238, 238) : Color.FromArgb(30, 30, 30);
            Color input = contrast ? SystemColors.Window : dark ? Color.FromArgb(43, 43, 43) : Color.White;
            ThemeControl(this, back, fore, input, dark, contrast);
            httpNotice.ForeColor = contrast ? SystemColors.WindowText : dark ? Color.Orange : Color.DarkOrange;
            SetIndicator(indicator, status.Text);
            trayMenu.BackColor = input; trayMenu.ForeColor = fore;
            foreach (ToolStripItem item in trayMenu.Items) { item.BackColor = input; item.ForeColor = fore; }
            trayState.ForeColor = status.ForeColor;
            if (IsHandleCreated)
            {
                int value = dark ? 1 : 0;
                DwmSetWindowAttribute(Handle, 20, ref value, sizeof(int));
            }
            tabs.Invalidate();
        }
        static void ThemeControl(Control control, Color back, Color fore, Color input, bool dark, bool contrast)
        {
            control.BackColor = (control is TextBoxBase || control is NumericUpDown || control is ComboBox) ? input : back;
            control.ForeColor = fore;
            var button = control as Button;
            if (button != null)
            {
                button.UseVisualStyleBackColor = contrast;
                button.FlatStyle = contrast ? FlatStyle.System : FlatStyle.Flat;
                button.BackColor = input;
                button.FlatAppearance.BorderColor = dark ? Color.FromArgb(100, 100, 100) : Color.FromArgb(160, 160, 160);
            }
            var link = control as LinkLabel;
            if (link != null) { link.LinkColor = dark ? Color.LightSkyBlue : Color.RoyalBlue; link.VisitedLinkColor = link.LinkColor; }
            var combo = control as ComboBox;
            if (combo != null) combo.FlatStyle = contrast ? FlatStyle.Standard : FlatStyle.Flat;
            var checkbox = control as CheckBox;
            if (checkbox != null) checkbox.FlatStyle = contrast ? FlatStyle.System : FlatStyle.Flat;
            if (control.IsHandleCreated && (control is TextBoxBase || control is NumericUpDown))
                SetWindowTheme(control.Handle, dark ? "DarkMode_Explorer" : "Explorer", null);
            foreach (Control child in control.Controls) ThemeControl(child, back, fore, input, dark, contrast);
        }
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == ShowMessage) { ShowSettingsWindow(); return; }
            base.WndProc(ref message);
            if ((message.Msg == 0x001A || message.Msg == 0x031A || message.Msg == 0x0015) && IsHandleCreated)
                ApplyTheme();
        }
        internal async Task CapturePreview(string file, bool dark, bool logTab)
        {
            ThemeOverride = dark; tabs.SelectedIndex = logTab ? 1 : 0; ApplyTheme();
            Show();
            await statusRefresh;
            await RefreshStatusAsync();
            await logRefresh;
            await RefreshLogAsync();
            Application.DoEvents();
            using (var image = new Bitmap(Width, Height)) { DrawToBitmap(image, new Rectangle(0, 0, Width, Height)); image.Save(file); }
        }
    }

    static class Program
    {
        internal static readonly string DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnthropicProxy");
        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                if (args.Length > 0 && args[0] == "--package-self-test") {
                    if (!PackagedStartup.IsPackaged) throw new Exception("The Store runtime test has no package identity.");
                    bool enabled = Task.Run(() => PackagedStartup.Enabled).GetAwaiter().GetResult();
                    if (enabled) throw new Exception("Packaged autostart should be disabled on a clean install.");
                    Task.Run(delegate {
                        try {
                            PackagedStartup.SetEnabled(true);
                            if (!PackagedStartup.Enabled) throw new Exception("Packaged autostart did not enable.");
                        } finally { PackagedStartup.SetEnabled(false); }
                        if (PackagedStartup.Enabled) throw new Exception("Packaged autostart did not disable.");
                    }).GetAwaiter().GetResult();
                    DesktopTests.RunPackaged(args[1], Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "anthropic-proxy.exe"));
                    return 0;
                }
                if (args.Length > 0 && args[0] == "--installer-preview") { DesktopTests.PreviewInstaller(args[1], args[2]); return 0; }
                if (args.Length > 0 && args[0] == "--self-test") { DesktopTests.Run(args.Skip(1).ToArray()); return 0; }
                var controller = new Controller(DataDirectory, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "anthropic-proxy.exe"));
                if (args.Contains("--uninstall")) {
                    try { controller.Stop(); }
                    finally { controller.SetAutostart(false); }
                    return 0;
                }
                bool created;
                using (var mutex = new Mutex(true, @"Local\AnthropicProxySettings", out created))
                {
                    if (!created) {
                        if (!args.Contains("--autostart")) { var window = MainWindow.FindWindow(null, "Anthropic-Proxy-RS-Win"); if (window != IntPtr.Zero) MainWindow.PostMessage(window, MainWindow.ShowMessage, IntPtr.Zero, IntPtr.Zero); }
                        return 0;
                    }
                    if (args.Contains("--autostart") && !Task.Run(() => controller.AutoStart()).GetAwaiter().GetResult()) return 0;
                    Application.Run(new MainWindow(controller, false, args.Contains("--autostart")));
                }
                return 0;
            }
            catch (Exception error)
            {
                if (!args.Contains("--self-test") && !args.Contains("--installer-preview") && !args.Contains("--package-self-test"))
                {
                    Directory.CreateDirectory(DataDirectory);
                    File.WriteAllText(Path.Combine(DataDirectory, "startup-error.txt"), error.ToString());
                }
                if (!args.Contains("--autostart") && !args.Contains("--self-test") && !args.Contains("--installer-preview") && !args.Contains("--package-self-test")) MessageBox.Show(error.Message, "Anthropic-Proxy-RS-Win", MessageBoxButtons.OK, MessageBoxIcon.Error);
                if (args.Contains("--self-test") || args.Contains("--installer-preview") || args.Contains("--package-self-test")) File.WriteAllText(Path.Combine(args.Last(), "desktop-test-error.txt"), error.ToString());
                return 1;
            }
        }
    }
}
