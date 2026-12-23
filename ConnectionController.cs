using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

internal sealed class ConnectionController : IDisposable
{
    private const string InternetSettings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    internal const string LocalProxyOverride = "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>";
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
    private readonly string directory;
    private readonly Mutex sessionLock;
    private readonly SynchronizationContext ui;
    private readonly Dictionary<string, string> files;
    private Process child;
    private string temporaryConfig;
    private CoreTrafficMonitor traffic;
    private CancellationTokenSource startup;
    private IntPtr job;
    private bool proxyActive;
    private int activeProxyPort;
    private bool operating;
    private DateTime lastTimeoutNotice = DateTime.MinValue;

    public event Action<string, string> Status;
    public event Action<CoreTrafficMonitor.Sample> Traffic;
    public event Action<string> Diagnostic;
    public bool Busy { get { return operating; } }
    public int ActiveProxyPort { get { return proxyActive ? activeProxyPort : 0; } }


    public ConnectionController(string directory, Mutex sessionLock)
    {
        this.directory = directory;
        this.sessionLock = sessionLock;
        ui = SynchronizationContext.Current;
        Directory.CreateDirectory(directory);
        RestoreProxy();
        string path = Path.Combine(directory, "cores.json");
        Dictionary<string, string> loaded = null;
        if (File.Exists(path))
        {
            try { loaded = json.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)); }
            catch (ArgumentException) {}
            catch (InvalidOperationException) {}
            if (loaded == null)
            {
                try { File.Move(path, path + ".invalid-" + Guid.NewGuid().ToString("N")); }
                catch (IOException) {}
            }
        }
        files = loaded ?? new Dictionary<string, string>();
    }

    public string GetFile(string key)
    {
        string value;
        if (files.TryGetValue(key, out value) && File.Exists(value)) return value;
        if (key == "Xray" || key == "sing-box")
        {
            string name = key == "Xray" ? "xray" : "sing-box";
            string bundled = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cores", name, name + ".exe");
            if (File.Exists(bundled)) return bundled;
        }
        return value;
    }

    public void SetFile(string key, string path)
    {
        files[key] = path;
        File.WriteAllText(Path.Combine(directory, "cores.json"), json.Serialize(files));
    }

    private void Publish(string state, string error = null)
    {
        if (Status != null) Status(state, error);
    }

    public async Task Connect(string core, string mode, string importedConfig = null, int? proxyPort = null, Action<string> trace = null,
        RoutingOptions routing = null)
    {
        if (operating) return;
        operating = true;
        startup = new CancellationTokenSource();
        CancellationToken token = startup.Token;
        bool tun = mode == "tun";
        bool xray = core == "Xray";
        try
        {
            string executable = GetFile(core);
            string config = importedConfig ?? GetFile(core + "." + mode);
            if (!File.Exists(executable))
                throw new InvalidOperationException("Не найдено ядро " + core + ". Переустанови V2CrackPC.");
            if (string.IsNullOrEmpty(config) || !File.Exists(config))
                throw new InvalidOperationException("Сначала выбери сервер в разделе «Профили».");
            if (tun && !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Для TUN запусти V2CrackPC от имени администратора.");

            var settings = json.DeserializeObject(File.ReadAllText(config)) as Dictionary<string, object>;
            int port = 0;
            Dictionary<string, object> proxyInbound = null;
            Dictionary<string, object> tunnelInbound = null;
            string portKey = xray ? "port" : "listen_port";
            string tunName = null;
            object inboundValue;
            if (settings == null || !settings.TryGetValue("inbounds", out inboundValue) || !(inboundValue is object[]))
                throw new InvalidOperationException("В конфиге нет списка inbounds.");
            if (xray) ApplyRouting(settings,routing);
            foreach (var inbound in ((object[])inboundValue).OfType<Dictionary<string, object>>())
            {
                string type = GetText(inbound, xray ? "protocol" : "type");
                if (tun && type == "tun")
                {
                    object options;
                    var tunSettings = xray && inbound.TryGetValue("settings", out options)
                        ? options as Dictionary<string, object> : inbound;
                    if (tunSettings != null)
                    {
                        tunName = GetText(tunSettings, xray ? "name" : "interface_name");
                        tunnelInbound = inbound;
                        string routeKey = xray ? "autoSystemRoutingTable" : "auto_route";
                        object routes;
                        if (!tunSettings.TryGetValue(routeKey, out routes) ||
                            (xray ? !(routes is object[]) || ((object[])routes).Length == 0 : !Equals(routes, true)))
                            throw new InvalidOperationException("В TUN-конфиге должна быть включена автоматическая маршрутизация.");
                    }
                }
                if (!tun && (type == "http" || !xray && type == "mixed")
                    && GetText(inbound, "listen") == "127.0.0.1" && proxyInbound == null)
                {
                    proxyInbound = inbound;
                    int.TryParse(GetText(inbound, portKey), out port);
                }
            }
            if (tun && string.IsNullOrWhiteSpace(tunName))
                throw new InvalidOperationException("Укажи имя интерфейса TUN в конфиге ядра.");
            if (!tun && (proxyInbound == null || (proxyPort ?? port) < 1 || (proxyPort ?? port) > 65535))
                throw new InvalidOperationException("Нужен HTTP или mixed inbound на 127.0.0.1 с числовым портом.");

            StopCore();
            string workDirectory = Path.GetDirectoryName(config);
            var inputs = ((object[])inboundValue).OfType<Dictionary<string,object>>().ToArray();
            if (!tun)
            {
                int selectedPort = proxyPort ?? port;
                if (HasListener(selectedPort, true))
                    throw new InvalidOperationException("Порт " + selectedPort + " уже занят. Выбери другой в настройках.");
                foreach (var other in inputs.Where(inbound => !ReferenceEquals(inbound,proxyInbound) &&
                    GetText(inbound,"listen") == "127.0.0.1" && GetText(inbound,portKey) == selectedPort.ToString()))
                    MoveLoopbackInbound(other,inputs,portKey,selectedPort,trace);
                proxyInbound[portKey] = selectedPort;
                port = selectedPort;
            }
            else
            {
                foreach (var input in inputs)
                {
                    int localPort;
                    if (GetText(input,"listen") == "127.0.0.1" &&
                        int.TryParse(GetText(input,portKey),out localPort) && localPort >= 1 && localPort <= 65535 &&
                        HasListener(localPort,true))
                        MoveLoopbackInbound(input,inputs,portKey,localPort,trace);
                }
            }
            if (tun && HasTunnel(tunName))
                throw new InvalidOperationException("Интерфейс с таким именем уже активен.");
            traffic = new CoreTrafficMonitor(settings,tun ? tunnelInbound : proxyInbound,xray,port,
                sample => { if (Traffic != null) Traffic(sample); });
            temporaryConfig = Path.Combine(directory, "session-" + Guid.NewGuid().ToString("N") + ".json");
            var coreLog = CreateCoreLog(settings,xray,core,trace);
            File.WriteAllText(temporaryConfig, json.Serialize(settings));
            config = temporaryConfig;
            if (trace != null) trace("Configuration prepared: " + core + " · " + (tun ? "TUN" : "HTTP port " + port) + ".");
            Publish("pending");
            child = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = "run -c \"" + config + "\"",
                    WorkingDirectory = workDirectory,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    UseShellExecute = false
                },
                EnableRaisingEvents = true
            };
            if (xray && !child.StartInfo.EnvironmentVariables.ContainsKey("XRAY_LOCATION_ASSET"))
                child.StartInfo.EnvironmentVariables["XRAY_LOCATION_ASSET"] = Path.GetDirectoryName(executable);
            child.Exited += CoreExited;
            lastTimeoutNotice = DateTime.MinValue;
            child.OutputDataReceived += CoreDiagnostic;
            child.ErrorDataReceived += CoreDiagnostic;
            AttachCoreLog(child,coreLog);
            if (!child.Start()) throw new InvalidOperationException("Ядро не запустилось.");
            job = CreateCoreJob(child);
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
            if (trace != null) trace("Core started, PID " + child.Id + ".");
            bool ready = false;
            if (trace != null && tun) trace("Waiting for interface " + tunName + " to reach Up (up to 25 s).");
            var readyClock = Stopwatch.StartNew();
            while (!ready && readyClock.ElapsedMilliseconds < (tun ? 25000 : 7500))
            {
                await Task.Delay(150, token);
                if (child.HasExited) throw new InvalidOperationException("Ядро завершилось с кодом " + child.ExitCode + ". Проверь конфиг.");
                ready = tun ? HasTunnel(tunName) : HasListener(port);
            }
            if (!ready) throw new InvalidOperationException(tun ? "Интерфейс TUN «" + tunName + "» не перешёл в состояние Up за 25 секунд." : "Ядро не открыло порт прокси.");
            if (!tun) EnableProxy(port);
            if (trace != null) trace(tun ? "TUN interface is up." : "Windows is using the local HTTP proxy.");
            Publish("online");
            traffic.Start();
            if (trace != null) trace("Traffic counters started.");
        }
        catch (OperationCanceledException)
        {
            if (trace != null) trace("Core startup cancelled.");
            StopAndReport();
        }
        catch (Exception error)
        {
            if (trace != null) trace("Core startup failed (" + error.GetType().Name + ").");
            StopAndReport(error.Message);
        }
        finally
        {
            startup.Dispose();
            startup = null;
            operating = false;
        }
    }

    private static void MoveLoopbackInbound(Dictionary<string,object> input, Dictionary<string,object>[] inputs,
        string portKey, int originalPort, Action<string> trace)
    {
        int replacement = Math.Max(1023,originalPort);
        for (int attempt = 0; attempt < 65535 - 1024 + 1; attempt++)
        {
            replacement++;
            if (replacement > 65535) replacement = 1024;
            if (replacement == originalPort || HasListener(replacement,true) ||
                inputs.Any(inbound => GetText(inbound,portKey) == replacement.ToString())) continue;
            input[portKey] = replacement;
            if (trace != null) trace("Local inbound moved from port " + originalPort + " to " + replacement + ".");
            return;
        }
        throw new InvalidOperationException("Не найден свободный порт для локального входа.");
    }

    public sealed class RoutingOptions
    {
        public string mode { get; set; }
        public string strategy { get; set; }
        public bool local { get; set; }
        public string rules { get; set; }
    }

    internal static void ApplyRouting(Dictionary<string,object> config, RoutingOptions options)
    {
        if (options == null) return;
        string mode = options.mode ?? "profile";
        string strategy = options.strategy ?? "profile";
        string rawInput = options.rules ?? "";
        string input = rawInput.Trim();
        if (mode == "profile" && strategy == "profile" && !options.local && input.Length == 0) return;
        if (!new[]{"profile","vpn","direct","block"}.Contains(mode) ||
            !new[]{"profile","AsIs","IPIfNonMatch","IPOnDemand"}.Contains(strategy) || rawInput.Length > 16000)
            throw new InvalidOperationException("Некорректные настройки маршрутизации.");
        object stored;
        if (!config.TryGetValue("outbounds",out stored) || !(stored is object[]))
            throw new InvalidOperationException("Для маршрутизации нужен список outbounds.");
        var outbounds = ((object[])stored).OfType<Dictionary<string,object>>().ToList();
        if (outbounds.Count == 0) throw new InvalidOperationException("В профиле нет исходящих подключений.");
        var routing = config.TryGetValue("routing",out stored) ? stored as Dictionary<string,object> : null;
        if (routing == null) config["routing"] = routing = new Dictionary<string,object>();
        if (strategy != "profile") routing["domainStrategy"] = strategy;
        var routes = new List<object>();
        bool hasDomainRule = false;
        var tags = outbounds.Select(outbound => GetText(outbound,"tag")).ToList();
        var targets = new Dictionary<string,string>();
        var existingRules = routing.TryGetValue("rules",out stored) ? stored as object[] : null;
        var profileBalancer = (existingRules ?? new object[0]).OfType<Dictionary<string,object>>()
            .FirstOrDefault(rule => GetText(rule,"type") == "field" &&
                GetText(rule,"network") == "tcp,udp" && GetText(rule,"balancerTag").Length != 0);
        string balancer = profileBalancer == null ? "" : GetText(profileBalancer,"balancerTag");
        if (balancer.Length == 0 && routing.TryGetValue("balancers", out stored) && stored is object[])
        {
            var firstBal = ((object[])stored).OfType<Dictionary<string,object>>().FirstOrDefault();
            if (firstBal != null) balancer = GetText(firstBal, "tag");
        }
        var proxy = outbounds.FirstOrDefault(outbound => new[]{"vless","vmess","trojan","shadowsocks","wireguard",
            "hysteria","hysteria2","masque","socks","http","ssh"}.Contains(GetText(outbound,"protocol")));
        if (proxy != null)
        {
            string tag = GetText(proxy,"tag");
            if (tag.Length == 0) proxy["tag"] = tag = UniqueRoutingTag(tags,"v2crack-vpn");
            targets["vpn"] = tag;
        }
        if (balancer.Length != 0) targets["vpn"] = balancer;
        foreach (var action in new[]{"direct","block"})
        {
            string tag = UniqueRoutingTag(tags,"v2crack-" + action);
            targets[action] = tag;
            outbounds.Add(new Dictionary<string,object>{{"tag",tag},{"protocol",action == "direct" ? "freedom" : "blackhole"}});
        }
        config["outbounds"] = outbounds.ToArray();
        int lineNumber = 0;
        foreach (string line in rawInput.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            lineNumber++;
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#")) continue;
            var fields = trimmed.Split(new[]{' ','\t'},3,StringSplitOptions.RemoveEmptyEntries);
            string value = fields.Length == 3 ? fields[2].Trim() : "";
            if (fields.Length != 3 || !targets.ContainsKey(fields[0]) ||
                (fields[1] != "domain" && fields[1] != "ip" && fields[1] != "process") ||
                (fields[1] == "ip" && !IsRoutingAddress(value)) ||
                (fields[1] == "domain" && !IsRoutingDomain(value)) ||
                (fields[1] == "process" && !IsRoutingProcess(value)))
                throw new InvalidOperationException("Некорректное правило маршрутизации в строке " + lineNumber + ".");
            if (fields[1] == "domain" && !value.Contains(":")) value = "domain:" + value;
            hasDomainRule |= fields[1] == "domain";
            routes.Add(new Dictionary<string,object>{{"type","field"},{fields[1],new[]{value}},
                {fields[0] == "vpn" && balancer.Length != 0 ? "balancerTag" : "outboundTag",targets[fields[0]]}});
        }
        if (hasDomainRule && config.TryGetValue("inbounds",out stored) && stored is object[])
        {
            foreach (var inbound in ((object[])stored).OfType<Dictionary<string,object>>())
            {
                if (GetText(inbound,"protocol") != "tun") continue;
                var sniffing = inbound.TryGetValue("sniffing",out stored) ? stored as Dictionary<string,object> : null;
                if (sniffing == null) inbound["sniffing"] = sniffing = new Dictionary<string,object>();
                if (!sniffing.TryGetValue("enabled",out stored) || !Equals(stored,true))
                {
                    sniffing["enabled"] = true;
                    sniffing["routeOnly"] = true;
                }
                var overrides = sniffing.TryGetValue("destOverride",out stored) ? stored as object[] : null;
                sniffing["destOverride"] = (overrides ?? new object[0]).OfType<string>()
                    .Concat(new[]{"http","tls","quic"}).Distinct().ToArray();
            }
        }
        if (options.local)
            routes.Add(new Dictionary<string,object>{{"type","field"},{"ip",new[]{"10.0.0.0/8","172.16.0.0/12","192.168.0.0/16","127.0.0.0/8","169.254.0.0/16","::1/128","fc00::/7","fe80::/10"}},{"outboundTag",targets["direct"]}});
        if (mode == "profile" && existingRules != null)
            routes.AddRange(existingRules);
        if (mode != "profile")
        {
            string target;
            if (!targets.TryGetValue(mode,out target))
                throw new InvalidOperationException("В профиле нет исходящего подключения для режима «Через VPN».");
            routes.Add(new Dictionary<string,object>{{"type","field"},{"network","tcp,udp"},
                {mode == "vpn" && balancer.Length != 0 ? "balancerTag" : "outboundTag",target}});
        }
        routing["rules"] = routes.ToArray();
    }

    private static string UniqueRoutingTag(List<string> tags, string prefix)
    {
        string tag = prefix;
        for (int suffix = 2; tags.Contains(tag); suffix++) tag = prefix + "-" + suffix;
        tags.Add(tag);
        return tag;
    }

    private static bool IsRoutingProcess(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 260) return false;
        foreach (char c in value) if (char.IsControl(c)) return false;
        return true;
    }

    private static bool IsRoutingDomain(string value)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOfAny(new[]{' ','\t'}) >= 0 || value.Contains("://"))
            return false;
        int colon = value.IndexOf(':');
        if (colon < 0) return true;
        string prefix = value.Substring(0, colon);
        string target = value.Substring(colon + 1);
        return target.Length != 0 && new[]{"domain","full","keyword","regexp","geosite","ext"}.Contains(prefix);
    }

    private static bool IsRoutingAddress(string value)
    {
        value = value.Trim();
        if (Regex.IsMatch(value,@"^(?:geoip:!?[a-z0-9][a-z0-9_-]*|ext:geoip-countries\.dat:[a-z]{2})$",RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return true;
        var parts = value.Split('/');
        IPAddress address;
        if (parts.Length > 2 || parts[0].Length == 0 || !IPAddress.TryParse(parts[0],out address)) return false;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            !Regex.IsMatch(parts[0], @"^(?:\d{1,3}\.){3}\d{1,3}$"))
            return false;
        int prefix;
        return parts.Length == 1 || (int.TryParse(parts[1],out prefix) && prefix >= 0 &&
            prefix <= (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
    }

    private static string GetText(Dictionary<string, object> options, string key)
    {
        object value;
        return options.TryGetValue(key, out value) ? Convert.ToString(value) : "";
    }

    internal static Action<string> CreateCoreLog(Dictionary<string,object> settings, bool xray, string label, Action<string> trace)
    {
        if (trace == null) return null;
        var secrets = new HashSet<string>();
        CollectLogSecrets(settings,secrets);
        var orderedSecrets = secrets.OrderByDescending(secret => secret.Length).ToArray();
        settings["log"] = xray
            ? new Dictionary<string,object> { {"loglevel","debug"}, {"dnsLog",true} }
            : new Dictionary<string,object> { {"level","trace"}, {"timestamp",true} };

        var window = Stopwatch.StartNew();
        int lines = 0;
        var gate = new object();
        return line =>
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (gate)
            {
                if (window.ElapsedMilliseconds >= 1000)
                {
                    window.Restart();
                    lines = 0;
                }
                lines++;
                if (lines == 101) trace(label + " · some lines omitted due to output rate.");
                if (lines > 100) return;
            }
            foreach (string secret in orderedSecrets)
                line = line.Replace(secret,"[redacted]");
            line = Regex.Replace(line,@"\b[a-z][a-z0-9+.-]*://[^\s""<>]+","[URL redacted]",RegexOptions.IgnoreCase);
            line = Regex.Replace(line,@"\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b","[UUID redacted]",RegexOptions.IgnoreCase);
            if (line.Length > 2400) line = line.Substring(0,2400) + "…";
            trace(label + " · " + line);
        };
    }

    private static void CollectLogSecrets(object value, HashSet<string> secrets)
    {
        var fields = value as Dictionary<string,object>;
        if (fields != null)
        {
            foreach (var field in fields)
            {
                string key = field.Key.ToLowerInvariant();
                string secret = field.Value as string;
                if (secret != null && secret.Length >= 4 &&
                    (key == "id" || key == "uuid" || key.Contains("password") || key.Contains("token") ||
                     key == "privatekey" || key == "secretkey" || key == "presharedkey" ||
                     key == "publickey" || key == "shortid" || key == "obfspassword" ||
                     key == "auth" || key == "authorization" || key == "cookie" || key == "username"))
                    secrets.Add(secret);
                CollectLogSecrets(field.Value,secrets);
            }
            return;
        }
        var entries = value as System.Collections.IEnumerable;
        if (entries != null && !(value is string))
            foreach (object entry in entries) CollectLogSecrets(entry,secrets);
    }

    internal static void AttachCoreLog(Process process, Action<string> log)
    {
        if (log == null) return;
        process.OutputDataReceived += (sender,args) => { if (args.Data != null) log("stdout · " + args.Data); };
        process.ErrorDataReceived += (sender,args) => { if (args.Data != null) log("stderr · " + args.Data); };
    }

    private void CoreDiagnostic(object sender, DataReceivedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.Data)) return;
        string line = args.Data.ToLowerInvariant();
        string message = null;
        if (line.Contains("address already in use")) message = "Core: address or port in use.";
        else if (line.Contains("permission denied") || line.Contains("access is denied")) message = "Core: access denied.";
        else if (line.Contains("handshake failure") || line.Contains("certificate verification failed")) message = "Core: TLS handshake failed.";
        else if (line.Contains("connection refused")) message = "Core: remote connection refused.";
        else if (line.Contains("i/o timeout") || line.Contains("deadline exceeded"))
        {
            if (line.Contains("app/observatory")) return;
            ui.Post(_ =>
            {
                if (!ReferenceEquals(sender,child) || Diagnostic == null) return;
                var now = DateTime.UtcNow;
                if (now - lastTimeoutNotice < TimeSpan.FromMinutes(1)) return;
                lastTimeoutNotice = now;
                Diagnostic("Core: timeout.");
            },null);
            return;
        }
        else if (line.Contains("no such host") || line.Contains("failed to lookup")) message = "Core: DNS resolution failed.";
        if (message != null)
            ui.Post(_ => { if (ReferenceEquals(sender,child) && Diagnostic != null) Diagnostic(message); },null);
    }

    internal static bool HasListener(int port, bool includeWildcard = false)
    {
        return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Any(endpoint => endpoint.Port == port && (endpoint.Address.Equals(IPAddress.Loopback)
                || includeWildcard && (endpoint.Address.Equals(IPAddress.Any) || endpoint.Address.Equals(IPAddress.IPv6Any))));
    }

    internal static IntPtr CreateCoreJob(Process process)
    {
        IntPtr handle = CreateJobObject(IntPtr.Zero, null);
        var limits = new byte[144];
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on the x64 host.
        BitConverter.GetBytes(0x00002000u).CopyTo(limits, 16); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (handle != IntPtr.Zero && SetInformationJobObject(handle, 9, limits, (uint)limits.Length)
            && AssignProcessToJobObject(handle, process.Handle))
            return handle;
        if (handle != IntPtr.Zero) CloseHandle(handle);
        throw new InvalidOperationException("Windows не смогла закрепить процесс ядра за приложением.");
    }

    private static bool HasTunnel(string name)
    {
        return NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
            string.Equals(adapter.Name, name, StringComparison.OrdinalIgnoreCase)
            && adapter.OperationalStatus == OperationalStatus.Up);
    }

    private void CoreExited(object sender, EventArgs args)
    {
        ui.Post(_ =>
        {
            if (!operating && ReferenceEquals(sender, child))
                StopAndReport("Ядро завершило работу. Код выхода: " + child.ExitCode + ".");
        }, null);
    }

    public void Disconnect()
    {
        if (operating) startup.Cancel();
        else StopAndReport();
    }

    private void StopAndReport(string error = null)
    {
        try { StopCore(); }
        catch (Exception cleanup) { error = (error + " " + cleanup.Message).Trim(); }
        Publish("offline", error);
    }

    private void StopCore()
    {
        try
        {
            try
            {
                if (traffic != null)
                {
                    var monitor = traffic;
                    traffic = null;
                    bool alive = false;
                    if (child != null)
                    {
                        try { alive = !child.HasExited; }
                        catch (InvalidOperationException) {}
                    }
                    monitor.Stop(alive);
                }
            }
            finally { if (proxyActive) RestoreProxy(); }
        }
        finally
        {
            if (child != null)
            {
                child.Exited -= CoreExited;
                try
                {
                    if (!child.HasExited) { child.Kill(); child.WaitForExit(2000); }
                }
                catch (InvalidOperationException) {}
                finally { child.Dispose(); child = null; }
            }
            if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; }
            if (temporaryConfig != null)
            {
                string stale = temporaryConfig;
                temporaryConfig = null;
                try { File.Delete(stale); }
                catch (IOException) {}
                catch (UnauthorizedAccessException) {}
            }
        }
    }

    private string Journal { get { return Path.Combine(directory, "proxy-restore.json"); } }

    private void EnableProxy(int port)
    {
        string endpoint = "127.0.0.1:" + port;
        using (var key = Registry.CurrentUser.OpenSubKey(InternetSettings, true))
        {
            if (key == null) throw new InvalidOperationException("Настройки прокси Windows недоступны.");
            if (!string.IsNullOrEmpty(key.GetValue("AutoConfigURL") as string))
                throw new InvalidOperationException("Windows использует сценарий PAC. Отключи его перед ручным прокси.");
            var backup = new ProxyBackup
            {
                Endpoint = endpoint,
                Server = key.GetValue("ProxyServer") as string,
                Enabled = key.GetValue("ProxyEnable") as int?,
                Override = key.GetValue("ProxyOverride") as string
            };
            string tempJournal = Journal + ".tmp";
            File.WriteAllText(tempJournal, json.Serialize(backup));
            if (File.Exists(Journal)) File.Replace(tempJournal, Journal, null);
            else File.Move(tempJournal, Journal);
            proxyActive = true;
            activeProxyPort = port;
            key.SetValue("ProxyServer", endpoint, RegistryValueKind.String);
            key.SetValue("ProxyOverride", LocalProxyOverride, RegistryValueKind.String);
            key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        }
        RefreshProxy();
    }

    private void RestoreProxy()
    {
        if (!File.Exists(Journal)) return;
        ProxyBackup backup = null;
        try { backup = json.Deserialize<ProxyBackup>(File.ReadAllText(Journal)); }
        catch (ArgumentException) {}
        catch (InvalidOperationException) {}
        if (backup == null || string.IsNullOrEmpty(backup.Endpoint))
        {
            try { File.Move(Journal, Journal + ".invalid-" + Guid.NewGuid().ToString("N")); }
            catch (IOException)
            {
                try { File.Delete(Journal); } catch (IOException) {}
            }
            proxyActive = false;
            activeProxyPort = 0;
            return;
        }
        using (var key = Registry.CurrentUser.OpenSubKey(InternetSettings, true))
        {
            if (key == null) throw new InvalidOperationException("Не удалось восстановить настройки прокси Windows.");
            if (string.Equals(key.GetValue("ProxyServer") as string, backup.Endpoint, StringComparison.Ordinal) &&
                Equals(key.GetValue("ProxyEnable"),1))
            {
                if (backup.Enabled.HasValue) key.SetValue("ProxyEnable", backup.Enabled.Value, RegistryValueKind.DWord);
                else key.DeleteValue("ProxyEnable", false);
                if (backup.Server != null) key.SetValue("ProxyServer", backup.Server, RegistryValueKind.String);
                else key.DeleteValue("ProxyServer", false);
                if (backup.Override != null) key.SetValue("ProxyOverride", backup.Override, RegistryValueKind.String);
                else key.DeleteValue("ProxyOverride", false);
            }
        }
        RefreshProxy();
        File.Delete(Journal);
        proxyActive = false;
        activeProxyPort = 0;
    }

    public async Task<IpCheckResult> CheckExternalIp()
    {
        int port = ActiveProxyPort;
        string ip = "";
        string country = "";
        string[] urls = { "https://cloudflare.com/cdn-cgi/trace", "https://api.ipify.org" };
        Exception lastError = null;
        foreach (string url in urls)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            if (port > 0) request.Proxy = new WebProxy("http://127.0.0.1:" + port, false);
            request.AllowAutoRedirect = false;
            request.KeepAlive = false;
            request.UserAgent = "V2CrackPC";
            var task = Task.Run(async () =>
            {
                using (var response = (HttpWebResponse)await request.GetResponseAsync())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    return await reader.ReadToEndAsync();
            });
            if (await Task.WhenAny(task, Task.Delay(7000)) != task)
            {
                request.Abort();
                try { await task; } catch {}
                lastError = new InvalidOperationException("Тайм-аут проверки IP (7 с).");
                continue;
            }
            try
            {
                string body = (await task ?? "").Trim();
                if (url.Contains("cdn-cgi/trace"))
                {
                    foreach (string line in body.Split('\n'))
                    {
                        if (line.StartsWith("ip=", StringComparison.Ordinal)) ip = line.Substring(3).Trim();
                        else if (line.StartsWith("loc=", StringComparison.Ordinal)) country = line.Substring(4).Trim();
                    }
                }
                else if (body.Length > 0 && body.Length <= 64 && !body.Contains(" "))
                {
                    ip = body;
                }
                if (ip.Length > 0) break;
            }
            catch (Exception ex) { lastError = ex; }
        }
        if (ip.Length == 0) throw lastError ?? new InvalidOperationException("Не удалось определить внешний IP.");
        return new IpCheckResult { Ip = ip, Country = country, Via = port > 0 ? "proxy" : "system" };
    }

    public sealed class IpCheckResult
    {
        public string Ip { get; set; }
        public string Country { get; set; }
        public string Via { get; set; }
    }

    private static void RefreshProxy()
    {
        InternetSetOption(IntPtr.Zero, 95, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
    }

    public void Dispose()
    {
        try { StopCore(); }
        finally { sessionLock.ReleaseMutex(); sessionLock.Dispose(); }
    }

    public sealed class ProxyBackup
    {
        public string Endpoint { get; set; }
        public string Server { get; set; }
        public int? Enabled { get; set; }
        public string Override { get; set; }
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr handle, int option, IntPtr buffer, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr handle, int type, byte[] information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")]
    internal static extern bool CloseHandle(IntPtr handle);
}
