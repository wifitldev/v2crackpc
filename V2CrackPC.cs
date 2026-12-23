using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

[assembly: AssemblyTitle("v2crackPC")]
[assembly: AssemblyDescription("Windows Xray VPN Client")]
[assembly: AssemblyProduct("v2crackPC")]
[assembly: AssemblyCompany("wifitldev")]
[assembly: AssemblyVersion("1.0.0.3")]
[assembly: AssemblyFileVersion("1.0.0.3")]
[assembly: AssemblyInformationalVersion("1.0.0-beta.10.1")]

internal sealed class V2CrackPC : Form
{
    internal const string AppVersion = "1.0.0-beta.10.1";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "v2crackPC";
    private static readonly string[] AllowedExternalUrls =
    {
        "https://github.com/wifitldev/v2crackpc",
        "https://github.com/wifitldev/v2crackpc/releases",
        "https://t.me/v2crackNG"
    };
    private readonly WebView2 webView = new WebView2 { Dock = DockStyle.Fill };
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
    private const string AppUrl = "https://v2crack.local/index.html";
    private ConnectionController connection;
    private ProfileImporter profiles;
    private bool importing;
    private bool pingingGroup;
    private bool checkingIp;
    private bool checkingUpdate;
    private string latestReleaseUrl;
    private EventWaitHandle showEvent;
    private RegisteredWaitHandle showWaitHandle;
    private bool trayHintShown;
    private readonly bool startMinimized;
    private readonly bool waitForRelaunch;
    private readonly NotifyIcon tray;
    private readonly Icon trayOfflineIcon;
    private readonly Icon trayPendingIcon;
    private readonly Icon trayOnlineIcon;
    private readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
    private readonly ToolStripMenuItem trayConnection = new ToolStripMenuItem("Подключить") { Enabled = false };
    private bool exitRequested;
    private bool closingWait;
    private bool isOnlineUi;
    private bool wasOnlineBeforeSleep;

    private V2CrackPC(bool startMinimized, bool waitForRelaunch)
    {
        this.startMinimized = startMinimized;
        this.waitForRelaunch = waitForRelaunch;
        Text = "v2crackPC";
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(920, 600);
        MinimumSize = SizeFromClientSize(new Size(900, 575));
        StartPosition = FormStartPosition.CenterScreen;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        trayOfflineIcon = Icon;
        trayPendingIcon = CreateStatusIcon(Icon, Color.FromArgb(245, 176, 65));
        trayOnlineIcon = CreateStatusIcon(Icon, Color.FromArgb(46, 204, 113));
        trayMenu.Items.Add("Открыть v2crackPC",null,(sender,args) => RestoreWindow());
        trayConnection.Click += (sender,args) => Send(new { type = "trayToggle" });
        trayMenu.Items.Add(trayConnection);
        trayMenu.Items.Add("Выйти",null,(sender,args) => { exitRequested = true; Close(); });
        tray = new NotifyIcon { Icon = trayOfflineIcon, Text = Text, ContextMenuStrip = trayMenu, Visible = true };
        tray.MouseClick += (sender,args) => { if (args.Button == MouseButtons.Left) RestoreWindow(); };
        Resize += (sender,args) => { if (WindowState == FormWindowState.Minimized) HideInTray(true); };
        if (startMinimized)
        {
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
        }
        Controls.Add(webView);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Shown += Initialize;
    }

    private async void Initialize(object sender, EventArgs args)
    {
        if (startMinimized) HideInTray(false);
        try
        {
            string appDir = AppDomain.CurrentDomain.BaseDirectory;
            bool portable = File.Exists(Path.Combine(appDir, "portable.flag"));
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string storageRoot = portable
                ? Path.Combine(appDir, "data")
                : Path.Combine(localAppData, "v2crackPC");
            if (!portable && !Directory.Exists(storageRoot))
            {
                string legacyProfiles = Path.Combine(localAppData, "RelayVpnPreview", "ImportedProfiles");
                if (Directory.Exists(legacyProfiles))
                {
                    try { CopyDirectory(legacyProfiles, Path.Combine(storageRoot, "ImportedProfiles")); }
                    catch {}
                }
            }
            string dataDirectory = Path.Combine(storageRoot, "WebView2");
            string userSid = WindowsIdentity.GetCurrent().User.Value;
            string lockName = "Local\\V2CrackPC-" + userSid;
            string showEventName = "Local\\V2CrackPC-Show-" + userSid;
            var sessionLock = new Mutex(false, lockName);
            bool acquired;
            try { acquired = sessionLock.WaitOne(waitForRelaunch ? 8000 : 0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                sessionLock.Dispose();
                try
                {
                    using (var existing = EventWaitHandle.OpenExisting(showEventName))
                        existing.Set();
                    exitRequested = true;
                    Close();
                    return;
                }
                catch
                {
                    MessageBox.Show(this, "V2CrackPC уже запущен в системном трее.", "v2crackPC",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    exitRequested = true;
                    Close();
                    return;
                }
            }
            try
            {
                showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName);
                showWaitHandle = ThreadPool.RegisterWaitForSingleObject(showEvent, (state, timedOut) =>
                {
                    if (IsDisposed || Disposing) return;
                    try { BeginInvoke((Action)RestoreWindow); }
                    catch (InvalidOperationException) {}
                }, null, -1, false);
            }
            catch {}
            try { connection = new ConnectionController(Path.GetDirectoryName(dataDirectory), sessionLock); }
            catch { sessionLock.ReleaseMutex(); sessionLock.Dispose(); throw; }
            profiles = new ProfileImporter(Path.GetDirectoryName(dataDirectory));
            connection.Status += (state, error) => Send(new { type = "status", state, error });
            connection.Traffic += sample => Send(new { type = "traffic", sample });
            connection.Diagnostic += message => Send(new { type = "log", message });
            var environment = await CoreWebView2Environment.CreateAsync(null, dataDirectory);
            await webView.EnsureCoreWebView2Async(environment);
            var core = webView.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping(
                "v2crack.local", Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui"),
                CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += (source, navigation) => { navigation.Cancel = navigation.Uri != AppUrl; };
            core.NewWindowRequested += (source, window) => { window.Handled = true; };
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.WebMessageReceived += OnMessage;
            core.Navigate(AppUrl);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, "Не удалось открыть интерфейс V2CrackPC.\n\n" + error.Message,
                "v2crackPC", MessageBoxButtons.OK, MessageBoxIcon.Error);
            exitRequested = true;
            Close();
        }
    }

    private void Send(object message)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke((Action)(() => Send(message))); }
            catch (InvalidOperationException) {}
            return;
        }
        if (webView.CoreWebView2 != null)
            webView.CoreWebView2.PostWebMessageAsJson(json.Serialize(message));
    }

    private async void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != AppUrl) return;
        try
        {
            var request = json.Deserialize<Request>(args.WebMessageAsJson);
            if (request == null) return;
            if (request.core != "Xray" && request.core != "sing-box") return;
            if (request.mode != "proxy" && request.mode != "tun") return;
            string fingerprint = Array.IndexOf(new[] {"profile","firefox","chrome","edge","safari","ios","android"},request.fingerprint) >= 0 ? request.fingerprint : "firefox";
            string pingMethod = request.pingMethod == "icmp" || request.pingMethod == "proxy-get" || request.pingMethod == "proxy-head"
                ? request.pingMethod : "tcp";
            string configKey = request.core + "." + request.mode;
            Action<string> trace = request.debug ? (Action<string>)(message => Send(new { type = "log", message })) : null;
            switch (request.action)
            {
                case "trayState":
                    var labels = request.trayLabels;
                    if (labels != null && labels.Length == 5 && Array.TrueForAll(labels,label => !string.IsNullOrEmpty(label) && label.Length <= 80))
                    {
                        trayMenu.Items[0].Text = labels[0];
                        trayMenu.Items[2].Text = labels[1];
                        trayConnection.Text = labels[request.input == "offline" ? 2 : request.input == "stopping" ? 4 : 3];
                    }
                    trayConnection.Enabled = request.input == "offline" || request.input == "pending" || request.input == "online";
                    isOnlineUi = request.input == "online" || request.input == "pending";
                    tray.Icon = request.input == "online" ? trayOnlineIcon
                        : request.input == "pending" || request.input == "stopping" ? trayPendingIcon : trayOfflineIcon;
                    return;
                case "connect":
                    try
                    {
                        string imported = string.IsNullOrEmpty(request.profile) ? null
                            : profiles.Prepare(request.profile, request.core, request.mode,fingerprint);
                        await connection.Connect(request.core, request.mode, imported, request.proxyPort,trace,request.routing);
                    }
                    catch (Exception error) { Send(new { type = "status", state = "offline", error = error.Message }); }
                    return;
                case "import":
                case "refreshGroup":
                    if (importing)
                    {
                        Send(new { type = "importError", error = "Уже выполняется импорт или обновление подписки. Подожди завершения.", busy = true });
                        return;
                    }
                    importing = true;
                    try
                    {
                        string input = request.action == "refreshGroup" ? profiles.SubscriptionUrl(request.group) : request.input;
                        var result = await profiles.Import(input,request.name,trace);
                        Send(new { type = "imported", result.Added, result.Skipped, result.Duplicate, result.RelayAdded, group = result.Group,
                            select = request.action == "import", profiles = profiles.List(), groups = profiles.ListGroups() });
                    }
                    catch (Exception error)
                    {
                        string detail = error is InvalidOperationException ? error.Message
                            : "Не удалось прочитать данные. Проверь JSON или Base64.";
                        if (trace != null) trace("Import failed (" + error.GetType().Name + ").");
                        Send(new { type = "importError", error = detail });
                    }
                    finally { importing = false; }
                    return;
                case "listProfiles":
                    Send(new { type = "profiles", profiles = profiles.List(), groups = profiles.ListGroups() });
                    return;
                case "createGroup":
                case "renameGroup":
                case "renameProfile":
                case "pinGroup":
                case "deleteGroup":
                case "moveProfile":
                case "pinProfile":
                case "deleteRelay":
                case "deleteProfile":
                    try
                    {
                        string group = profiles.ManageGroup(request.action,request.group,request.name,request.profile,request.input);
                        bool urlChanged = request.action == "renameGroup" && !string.IsNullOrWhiteSpace(request.input);
                        Send(new { type = "groupChanged", action = request.action, group, urlChanged, profiles = profiles.List(), groups = profiles.ListGroups() });
                    }
                    catch (Exception error) { Send(new { type = "groupError", error = error.Message }); }
                    return;
                case "exportProfile":
                    try
                    {
                        var exported = profiles.ExportSource(request.profile);
                        if (request.input == "copy")
                            try { Clipboard.SetText(exported.Source); } catch {}
                        Send(new { type = "exportedProfile", exported.Id, exported.Name, exported.Kind, exported.Source, mode = request.input });
                    }
                    catch (Exception error) { Send(new { type = "groupError", error = error.Message }); }
                    return;
                case "readClipboard":
                    try
                    {
                        string clip = Clipboard.ContainsText() ? Clipboard.GetText() : "";
                        if (clip.Length > 2 * 1024 * 1024) clip = "";
                        Send(new { type = "clipboardText", text = clip, target = request.input });
                    }
                    catch { Send(new { type = "clipboardText", text = "", target = request.input }); }
                    return;
                case "setAutostart":
                    try
                    {
                        SetAutostart(request.input == "1");
                        Send(new { type = "hostInfo", isAdmin = IsAdministrator(), autostart = GetAutostart(), version = AppVersion, os = Environment.OSVersion.VersionString });
                    }
                    catch (Exception error) { Send(new { type = "error", error = error.Message }); }
                    return;
                case "relaunchAdmin":
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = Application.ExecutablePath,
                            Arguments = "--relaunch",
                            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                            UseShellExecute = true,
                            Verb = "runas"
                        });
                        exitRequested = true;
                        Close();
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        Send(new { type = "adminError", error = "Запуск от имени администратора отменён." });
                    }
                    return;
                case "checkIp":
                    if (checkingIp) return;
                    checkingIp = true;
                    try
                    {
                        var info = await connection.CheckExternalIp();
                        Send(new { type = "ipResult", ip = info.Ip, country = info.Country, via = info.Via });
                    }
                    catch (Exception error) { Send(new { type = "ipResult", error = error.Message }); }
                    finally { checkingIp = false; }
                    return;
                case "openUrl":
                    if (Array.IndexOf(AllowedExternalUrls, request.input) >= 0)
                    {
                        try { Process.Start(new ProcessStartInfo(request.input) { UseShellExecute = true }); }
                        catch (Exception error) { Send(new { type = "error", error = error.Message }); }
                    }
                    return;
                case "openRelease":
                    string releaseUrl = !string.IsNullOrEmpty(latestReleaseUrl)
                        ? latestReleaseUrl : "https://github.com/wifitldev/v2crackpc/releases";
                    try { Process.Start(new ProcessStartInfo(releaseUrl) { UseShellExecute = true }); }
                    catch (Exception error) { Send(new { type = "error", error = error.Message }); }
                    return;
                case "checkUpdate":
                    if (checkingUpdate) return;
                    checkingUpdate = true;
                    try
                    {
                        var update = await CheckLatestRelease();
                        if (!string.IsNullOrEmpty(update.Url)) latestReleaseUrl = update.Url;
                        Send(new { type = "updateResult", current = AppVersion, latest = update.Latest,
                            hasUpdate = update.HasUpdate, upToDate = update.UpToDate, noReleases = update.NoReleases });
                    }
                    catch (Exception error) { Send(new { type = "updateResult", current = AppVersion, error = error.Message }); }
                    finally { checkingUpdate = false; }
                    return;
                case "listProcesses":
                    try
                    {
                        var sorted = await Task.Run(() =>
                        {
                            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                            {
                                "Idle.exe","System.exe","Registry.exe","smss.exe","csrss.exe","wininit.exe",
                                "winlogon.exe","services.exe","lsass.exe","svchost.exe","fontdrvhost.exe",
                                "dwm.exe","conhost.exe","sihost.exe","taskhostw.exe","ctfmon.exe",
                                "RuntimeBroker.exe","dllhost.exe","WmiPrvSE.exe","SearchIndexer.exe",
                                "Memory Compression.exe","Secure System.exe","audiodg.exe","spoolsv.exe"
                            };
                            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var proc in Process.GetProcesses())
                            {
                                try
                                {
                                    string n = (proc.ProcessName ?? "").Trim();
                                    if (n.Length == 0) continue;
                                    if (!n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n += ".exe";
                                    if (!skip.Contains(n)) names.Add(n);
                                }
                                catch { }
                                finally { try { proc.Dispose(); } catch { } }
                            }
                            return names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                        });
                        Send(new { type = "processList", processes = sorted });
                    }
                    catch (Exception error) { Send(new { type = "processList", processes = new string[0], error = error.Message }); }
                    return;
                case "inspectConfig":
                    try
                    {
                        if (string.IsNullOrEmpty(request.profile))
                            throw new InvalidOperationException("Сначала выбери профиль.");
                        string preview = profiles.InspectConfig(request.profile, request.core, request.mode, fingerprint,
                            request.proxyPort, request.routing, request.input == "reveal");
                        Send(new { type = "configPreview", json = preview, revealed = request.input == "reveal" });
                    }
                    catch (Exception error) { Send(new { type = "configPreview", error = error.Message }); }
                    return;
                case "pingProfile":
                    Send(new { type = "ping", result = await profiles.Ping(request.profile,pingMethod,request.core,connection.GetFile(request.core),trace,fingerprint) });
                    return;
                case "pingGroup":
                    if (pingingGroup)
                    {
                        Send(new { type = "pingComplete", method = pingMethod, request.core, request.group, fingerprint, error = "Проверка уже выполняется." });
                        return;
                    }
                    pingingGroup = true;
                    try
                    {
                        string[] onlyIds = string.IsNullOrWhiteSpace(request.input) ? null
                            : request.input.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        await profiles.PingGroup(request.group,pingMethod,request.core,connection.GetFile(request.core),
                            result => Send(new { type = "ping", result }),trace,fingerprint,onlyIds);
                        Send(new { type = "pingComplete", method = pingMethod, request.core, request.group, fingerprint });
                    }
                    catch (Exception error) { Send(new { type = "pingComplete", method = pingMethod, request.core, request.group, fingerprint, error = error.Message }); }
                    finally { pingingGroup = false; }
                    return;
                case "disconnect":
                    connection.Disconnect();
                    return;
                case "chooseCore":
                case "chooseConfig":
                    bool executable = request.action == "chooseCore";
                    using (var picker = new OpenFileDialog
                    {
                        Filter = executable ? "Ядро (*.exe)|*.exe" : "Конфигурация (*.json)|*.json",
                        CheckFileExists = true
                    })
                    {
                        if (picker.ShowDialog(this) == DialogResult.OK)
                        {
                            connection.SetFile(executable ? request.core : configKey, picker.FileName);
                            if (!executable) Send(new { type = "manualConfig" });
                        }
                    }
                    break;
                case "inspect":
                    Send(new { type = "hostInfo", isAdmin = IsAdministrator(), autostart = GetAutostart(), version = AppVersion, os = Environment.OSVersion.VersionString });
                    break;
                default:
                    return;
            }
            Send(new
            {
                type = "files", request.core, request.mode,
                executable = Path.GetFileName(connection.GetFile(request.core)),
                config = Path.GetFileName(connection.GetFile(configKey))
            });
        }
        catch (Exception error) { Send(new { type = "error", error = error.Message }); }
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (args.CloseReason == CloseReason.UserClosing && !exitRequested)
        {
            args.Cancel = true;
            HideInTray(true);
        }
        else if (connection != null && connection.Busy && args.CloseReason == CloseReason.UserClosing)
        {
            args.Cancel = true;
            if (closingWait) return;
            closingWait = true;
            connection.Disconnect();
            var wait = new System.Windows.Forms.Timer { Interval = 100 };
            int waitTicks = 0;
            wait.Tick += (sender,eventArgs) =>
            {
                waitTicks++;
                if (connection.Busy && waitTicks < 60) return;
                wait.Dispose();
                closingWait = false;
                Close();
            };
            wait.Start();
        }
        base.OnFormClosing(args);
    }

    protected override void OnFormClosed(FormClosedEventArgs args)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (showWaitHandle != null) { showWaitHandle.Unregister(null); showWaitHandle = null; }
        if (showEvent != null) { showEvent.Dispose(); showEvent = null; }
        tray.Dispose();
        trayMenu.Dispose();
        if (trayPendingIcon != null && !ReferenceEquals(trayPendingIcon, trayOfflineIcon)) trayPendingIcon.Dispose();
        if (trayOnlineIcon != null && !ReferenceEquals(trayOnlineIcon, trayOfflineIcon)) trayOnlineIcon.Dispose();
        try { if (connection != null) connection.Dispose(); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "v2crackPC"); }
        base.OnFormClosed(args);
    }

    private void HideInTray(bool notify)
    {
        Hide();
        if (notify && !trayHintShown)
        {
            trayHintShown = true;
            try { tray.ShowBalloonTip(2500, "v2crackPC", "Приложение свёрнуто в трей. Нажми на значок, чтобы открыть окно.", ToolTipIcon.Info); }
            catch {}
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            wasOnlineBeforeSleep = isOnlineUi || (connection != null && connection.Busy);
        }
        else if (e.Mode == PowerModes.Resume && (wasOnlineBeforeSleep || isOnlineUi))
        {
            bool shouldReconnect = wasOnlineBeforeSleep || isOnlineUi;
            wasOnlineBeforeSleep = false;
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke((Action)(async () =>
                {
                    if (IsDisposed) return;
                    Send(new { type = "log", message = "Windows resumed from sleep: reconnecting active VPN session..." });
                    await Task.Delay(2500);
                    if (!IsDisposed && (shouldReconnect || isOnlineUi)) Send(new { type = "systemResume" });
                }));
            }
            catch {}
        }
    }

    private static int CompareSemVer(string a, string b)
    {
        var pa = (a ?? "").Trim().TrimStart('v', 'V').Split(new[] { '-' }, 2);
        var pb = (b ?? "").Trim().TrimStart('v', 'V').Split(new[] { '-' }, 2);
        var va = pa[0].Split('.');
        var vb = pb[0].Split('.');
        int max = Math.Max(va.Length, vb.Length);
        for (int i = 0; i < max; i++)
        {
            int na = 0, nb = 0;
            if (i < va.Length) int.TryParse(va[i], out na);
            if (i < vb.Length) int.TryParse(vb[i], out nb);
            if (na != nb) return na.CompareTo(nb);
        }
        bool hasPreA = pa.Length > 1 && pa[1].Length > 0;
        bool hasPreB = pb.Length > 1 && pb[1].Length > 0;
        if (!hasPreA && !hasPreB) return 0;
        if (!hasPreA) return 1;
        if (!hasPreB) return -1;
        var preA = pa[1].Split('.');
        var preB = pb[1].Split('.');
        int pmax = Math.Max(preA.Length, preB.Length);
        for (int i = 0; i < pmax; i++)
        {
            if (i >= preA.Length) return -1;
            if (i >= preB.Length) return 1;
            int na, nb;
            bool isNumA = int.TryParse(preA[i], out na);
            bool isNumB = int.TryParse(preB[i], out nb);
            if (isNumA && isNumB)
            {
                if (na != nb) return na.CompareTo(nb);
            }
            else
            {
                int cmp = string.Compare(preA[i], preB[i], StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
            }
        }
        return 0;
    }

    private void RestoreWindow()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        TopMost = true;
        TopMost = false;
        Activate();
    }

    private async Task<UpdateInfo> CheckLatestRelease()
    {
        var request = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/wifitldev/v2crackpc/releases?per_page=10");
        request.AllowAutoRedirect = false;
        request.KeepAlive = false;
        request.UserAgent = "V2CrackPC/" + AppVersion;
        request.Accept = "application/vnd.github+json";
        int port = connection != null ? connection.ActiveProxyPort : 0;
        if (port > 0) request.Proxy = new WebProxy("http://127.0.0.1:" + port, false);
        var task = Task.Run(async () =>
        {
            try
            {
                using (var response = (HttpWebResponse)await request.GetResponseAsync())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    return await reader.ReadToEndAsync();
            }
            catch (WebException error)
            {
                var http = error.Response as HttpWebResponse;
                if (http != null)
                {
                    var code = http.StatusCode;
                    http.Dispose();
                    if (code == HttpStatusCode.NotFound) return null;
                    throw new InvalidOperationException("GitHub вернул HTTP " + (int)code + ".");
                }
                throw new InvalidOperationException("Не удалось связаться с GitHub.");
            }
        });
        if (await Task.WhenAny(task, Task.Delay(8000)) != task)
        {
            request.Abort();
            try { await task; } catch {}
            throw new InvalidOperationException("Тайм-аут проверки обновлений.");
        }
        string body = await task;
        if (body == null) return new UpdateInfo { UpToDate = true, NoReleases = true };
        var list = json.DeserializeObject(body) as object[];
        if (list == null || list.Length == 0) return new UpdateInfo { UpToDate = true, NoReleases = true };
        string bestTag = "";
        string bestUrl = "";
        foreach (var item in list)
        {
            var rel = item as Dictionary<string, object>;
            if (rel == null) continue;
            object rawDraft, rawTag, rawUrl, rawAssets;
            if (rel.TryGetValue("draft", out rawDraft) && rawDraft is bool && (bool)rawDraft) continue;
            string tag = rel.TryGetValue("tag_name", out rawTag) ? Convert.ToString(rawTag).Trim() : "";
            if (tag.Length == 0) continue;
            bool hasWinAsset = false;
            if (rel.TryGetValue("assets", out rawAssets) && rawAssets is object[])
            {
                foreach (var a in (object[])rawAssets)
                {
                    var asset = a as Dictionary<string, object>;
                    object rawName;
                    string aname = asset != null && asset.TryGetValue("name", out rawName) ? Convert.ToString(rawName).ToLowerInvariant() : "";
                    if (aname.EndsWith(".exe") || (aname.EndsWith(".zip") && !aname.Contains("linux")))
                    {
                        hasWinAsset = true;
                        break;
                    }
                }
            }
            if (!hasWinAsset) continue;
            if (bestTag.Length == 0 || CompareSemVer(tag.TrimStart('v', 'V'), bestTag.TrimStart('v', 'V')) > 0)
            {
                bestTag = tag;
                bestUrl = rel.TryGetValue("html_url", out rawUrl) ? Convert.ToString(rawUrl).Trim() : "";
            }
        }
        if (bestTag.Length == 0) return new UpdateInfo { UpToDate = true, NoReleases = true };
        string normalizedTag = bestTag.TrimStart('v', 'V');
        bool hasUpdate = CompareSemVer(normalizedTag, AppVersion) > 0;
        bool validUrl = bestUrl.StartsWith("https://github.com/wifitldev/v2crackpc/", StringComparison.OrdinalIgnoreCase);
        return new UpdateInfo
        {
            Latest = bestTag,
            HasUpdate = hasUpdate,
            UpToDate = !hasUpdate,
            Url = validUrl ? bestUrl : "https://github.com/wifitldev/v2crackpc/releases"
        };
    }

    private sealed class UpdateInfo
    {
        public string Latest;
        public string Url;
        public bool HasUpdate;
        public bool UpToDate;
        public bool NoReleases;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), false);
        foreach (string dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    private static bool IsAdministrator()
    {
        return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool GetAutostart()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, false))
        {
            var value = key == null ? null : key.GetValue(RunValue) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
    }

    private static void SetAutostart(bool enabled)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
        {
            if (key == null) throw new InvalidOperationException("Не удалось изменить автозапуск Windows.");
            if (enabled) key.SetValue(RunValue, "\"" + Application.ExecutablePath + "\" --minimized", RegistryValueKind.String);
            else key.DeleteValue(RunValue, false);
        }
    }

    private static Icon CreateStatusIcon(Icon baseIcon, Color dotColor)
    {
        try
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.DrawIcon(baseIcon, new Rectangle(0, 0, 32, 32));
                using (var border = new SolidBrush(Color.FromArgb(230, 18, 22, 30)))
                    g.FillEllipse(border, 17, 17, 14, 14);
                using (var fill = new SolidBrush(dotColor))
                    g.FillEllipse(fill, 19, 19, 10, 10);
                IntPtr hIcon = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
                finally { DestroyIcon(hIcon); }
            }
        }
        catch { return baseIcon; }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public sealed class Request
    {
        public string action { get; set; }
        public string core { get; set; }
        public string mode { get; set; }
        public string profile { get; set; }
        public string input { get; set; }
        public string group { get; set; }
        public string name { get; set; }
        public bool debug { get; set; }
        public int? proxyPort { get; set; }
        public string pingMethod { get; set; }
        public string fingerprint { get; set; }
        public string[] trayLabels { get; set; }
        public ConnectionController.RoutingOptions routing { get; set; }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        bool minimized = args != null && args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        bool relaunch = args != null && args.Any(a => string.Equals(a, "--relaunch", StringComparison.OrdinalIgnoreCase));
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new V2CrackPC(minimized, relaunch));
    }
}
