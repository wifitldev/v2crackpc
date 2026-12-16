using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;

internal sealed class ProfileImporter
{
    private const int MaxSize = 2 * 1024 * 1024;
    internal const string CommunityUrl = "https://junify.fun/subs";
    private const string LocalGroup = "local";
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = MaxSize * 2 };
    private readonly string directory;
    private readonly List<Profile> profiles;
    private readonly List<ProfileGroup> groups;
    private readonly SemaphoreSlim pingSlots = new SemaphoreSlim(7);
    private readonly SemaphoreSlim proxyPingSlots = new SemaphoreSlim(7);
    private readonly SemaphoreSlim relayPingSlots = new SemaphoreSlim(2);

    public ProfileImporter(string directory)
    {
        this.directory = Path.Combine(directory, "ImportedProfiles");
        Directory.CreateDirectory(this.directory);
        string saved = File.Exists(IndexPath) ? File.ReadAllText(IndexPath).TrimStart() : "[]";
        Catalog catalog;
        try
        {
            catalog = saved.StartsWith("[")
                ? new Catalog { Profiles = json.Deserialize<List<Profile>>(saved) }
                : json.Deserialize<Catalog>(saved);
            if (catalog == null) throw new FormatException();
        }
        catch (Exception error)
        {
            if (!(error is ArgumentException || error is InvalidOperationException || error is FormatException)) throw;
            File.Move(IndexPath,IndexPath + ".invalid-" + Guid.NewGuid().ToString("N"));
            catalog = new Catalog();
        }
        profiles = catalog.Profiles ?? new List<Profile>();
        groups = catalog.Groups ?? new List<ProfileGroup>();
        GetSubscription(CommunityUrl,null);
        foreach (var address in profiles.Select(p => p.Subscription).Where(s => s != null).Distinct())
            GetSubscription(address,null);
    }

    private string IndexPath { get { return Path.Combine(directory, "profiles.json"); } }

    public object List()
    {
        return profiles.Select(p =>
        {
            Node node = Describe(p);
            return new
            {
                p.Id, p.Name, Protocol = node.Kind,
                p.Pinned,
                SubscriptionOrder = p.Subscription != null && GroupOf(p) == SubscriptionId(p.Subscription)
                    ? p.SubscriptionOrder : null,
                Security = node.Kind == "ss" ? Text(node.Options,"cipher",node.Security) : node.Security,
                Transport = node.Transport,
                CanPing = !IsPendingRelay(node.Kind) && !string.IsNullOrEmpty(node.Host) && node.Port > 0,
                CanProxyPing = node.Kind != "amneziawg" && !IsPendingRelay(node.Kind) && (p.Kind != "JSON" || !string.IsNullOrEmpty(node.Host)),
                CanDelete = p.Subscription == null,
                Group = GroupOf(p)
            };
        }).ToArray();
    }

    public object ListGroups()
    {
        return new[] {new { Id = LocalGroup, Name = "Одиночные конфиги", Kind = "local", Pinned = true, Locked = true, Domain = (string)null,
                Upload = (long?)null, Download = (long?)null, Total = (long?)null, Expire = (long?)null, UpdateIntervalHours = (int?)null, LastUpdatedUtc = (string)null }}
            .Concat(groups.Where(group => group.Id != LocalGroup).Select(group => new
            {
                group.Id, Name = group.Url == CommunityUrl ? "Community" : group.Name, Kind = group.Url == null ? "custom" : "subscription",
                Pinned = group.Pinned || group.Url == CommunityUrl, Locked = group.Url == CommunityUrl,
                Domain = group.Url == null ? null : new Uri(group.Url).Host,
                group.Upload, group.Download, group.Total, group.Expire, group.UpdateIntervalHours, group.LastUpdatedUtc
            })).ToArray();
    }

    private string GroupOf(Profile profile)
    {
        return profile.GroupId ?? (profile.Subscription == null ? LocalGroup : SubscriptionId(profile.Subscription));
    }

    private static string SubscriptionId(string address)
    {
        using (var hash = SHA256.Create())
            return "sub-" + BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(address)),0,16).Replace("-","").ToLowerInvariant();
    }

    private ProfileGroup GetSubscription(string address,string name)
    {
        var group = groups.FirstOrDefault(entry => entry.Url == address);
        if (group != null) return group;
        group = new ProfileGroup
        {
            Id = SubscriptionId(address), Url = address,
            Name = string.IsNullOrWhiteSpace(name) ? (address == CommunityUrl ? "Community" : new Uri(address).Host) : ValidateName(name)
        };
        groups.Add(group);
        return group;
    }

    public string ManageGroup(string action,string id,string name,string profileId,string input = null)
    {
        if (action == "createGroup")
        {
            var group = new ProfileGroup { Id = Guid.NewGuid().ToString("N"), Name = ValidateName(name) };
            groups.Add(group);
            SaveCatalog();
            return group.Id;
        }
        if (action == "pinProfile")
        {
            var profile = profiles.FirstOrDefault(p => p.Id == profileId && GroupOf(p) == id);
            if (profile == null) throw new InvalidOperationException("Конфиг не найден.");
            profile.Pinned = !profile.Pinned;
            SaveCatalog();
            return id;
        }
        if (action == "renameProfile")
        {
            var profile = profiles.FirstOrDefault(p => p.Id == profileId);
            if (profile == null) throw new InvalidOperationException("Конфиг не найден.");
            profile.Name = ValidateName(name);
            SaveCatalog();
            return GroupOf(profile);
        }
        if (action == "deleteRelay" || action == "deleteProfile")
        {
            var item = profiles.FirstOrDefault(p => p.Id == profileId && p.Subscription == null);
            if (item == null) throw new InvalidOperationException("Конфиг не найден или принадлежит подписке.");
            profiles.Remove(item);
            SaveCatalog();
            DeletePreparedConfig(item.Id);
            return GroupOf(item);
        }
        var selected = groups.FirstOrDefault(group => group.Id == id);
        if ((id == LocalGroup || selected != null && selected.Url == CommunityUrl)
            && (action == "pinGroup" || action == "deleteGroup" || action == "renameGroup"))
            throw new InvalidOperationException("Этот профиль закреплён постоянно.");
        if (id == LocalGroup && action != "moveProfile")
            throw new InvalidOperationException("Это папка для одиночных конфигов.");
        if (selected == null && (id != LocalGroup || action != "moveProfile"))
            throw new InvalidOperationException("Профиль не найден.");
        switch (action)
        {
            case "renameGroup":
                selected.Name = ValidateName(name);
                if (!string.IsNullOrWhiteSpace(input))
                {
                    if (selected.Url == null)
                        throw new InvalidOperationException("У этого профиля нет URL подписки.");
                    Uri parsedUrl;
                    string candidate = input.Trim();
                    if (!Uri.TryCreate(candidate, UriKind.Absolute, out parsedUrl) ||
                        parsedUrl.Scheme != "https" || parsedUrl.UserInfo.Length != 0)
                        throw new InvalidOperationException("Для подписки нужен действительный HTTPS-URL без логина в адресе.");
                    string nextUrl = parsedUrl.AbsoluteUri;
                    if (nextUrl == CommunityUrl)
                        throw new InvalidOperationException("Этот URL уже используется встроенным профилем Community.");
                    if (groups.Any(g => g.Id != selected.Id && string.Equals(g.Url, nextUrl, StringComparison.Ordinal)))
                        throw new InvalidOperationException("Подписка с таким URL уже существует.");
                    string oldUrl = selected.Url;
                    selected.Url = nextUrl;
                    foreach (var profile in profiles)
                    {
                        if (profile.Subscription == oldUrl || GroupOf(profile) == selected.Id)
                        {
                            profile.Subscription = nextUrl;
                            profile.GroupId = selected.Id;
                        }
                    }
                }
                break;
            case "pinGroup": selected.Pinned = !selected.Pinned; break;
            case "deleteGroup":
                foreach (var profile in profiles)
                {
                    if (GroupOf(profile) == id) profile.GroupId = LocalGroup;
                    if (selected.Url != null && profile.Subscription == selected.Url) profile.Subscription = null;
                }
                groups.Remove(selected);
                id = LocalGroup;
                break;
            case "moveProfile":
                var server = profiles.FirstOrDefault(profile => profile.Id == profileId);
                if (server == null) throw new InvalidOperationException("Конфиг не найден.");
                server.GroupId = id;
                break;
        }
        SaveCatalog();
        return id;
    }

    public ExportedProfile ExportSource(string profileId)
    {
        var profile = profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile == null) throw new InvalidOperationException("Конфиг не найден.");
        return new ExportedProfile { Id = profile.Id, Name = profile.Name, Kind = profile.Kind, Source = profile.Source };
    }

    public string InspectConfig(string id, string core, string mode, string fingerprint, int? proxyPort, ConnectionController.RoutingOptions routing, bool revealSecrets)
    {
        string path = Prepare(id, core, mode, fingerprint);
        var settings = json.DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object>;
        if (settings == null) throw new InvalidOperationException("Не удалось прочитать конфиг.");
        bool xray = core == "Xray";
        bool tun = mode == "tun";
        if (xray) ConnectionController.ApplyRouting(settings, routing);
        if (!tun && proxyPort.HasValue && proxyPort.Value >= 1 && proxyPort.Value <= 65535)
        {
            object inboundValue;
            if (settings.TryGetValue("inbounds", out inboundValue) && inboundValue is object[])
            {
                string portKey = xray ? "port" : "listen_port";
                var proxyInbound = ((object[])inboundValue).OfType<Dictionary<string, object>>().FirstOrDefault(inbound =>
                {
                    string type = Text(inbound, xray ? "protocol" : "type");
                    return (type == "http" || !xray && type == "mixed") && Text(inbound, "listen") == "127.0.0.1";
                });
                if (proxyInbound != null) proxyInbound[portKey] = proxyPort.Value;
            }
        }
        if (!revealSecrets) RedactSecretsInTree(settings);
        return PrettyJson(json.Serialize(settings));
    }

    private static void RedactSecretsInTree(object value)
    {
        var fields = value as Dictionary<string, object>;
        if (fields != null)
        {
            foreach (var key in fields.Keys.ToArray())
            {
                string lower = key.ToLowerInvariant();
                string text = fields[key] as string;
                if (text != null && text.Length != 0 &&
                    (lower == "id" || lower == "uuid" || lower.Contains("password") || lower.Contains("token") ||
                     lower == "privatekey" || lower == "secretkey" || lower == "presharedkey" ||
                     lower == "publickey" || lower == "shortid" || lower == "obfspassword" ||
                     lower == "auth" || lower == "authorization" || lower == "cookie" || lower == "username"))
                    fields[key] = "[redacted]";
                else
                    RedactSecretsInTree(fields[key]);
            }
            return;
        }
        var entries = value as System.Collections.IEnumerable;
        if (entries != null && !(value is string))
            foreach (object entry in entries) RedactSecretsInTree(entry);
    }

    private static string PrettyJson(string compact)
    {
        var sb = new StringBuilder(compact.Length * 2);
        int indent = 0;
        bool inString = false;
        bool escaped = false;
        foreach (char c in compact)
        {
            if (inString)
            {
                sb.Append(c);
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case '"': inString = true; sb.Append(c); break;
                case '{':
                case '[':
                    sb.Append(c).Append('\n').Append(' ', ++indent * 2);
                    break;
                case '}':
                case ']':
                    sb.Append('\n').Append(' ', Math.Max(0, --indent) * 2).Append(c);
                    break;
                case ',':
                    sb.Append(c).Append('\n').Append(' ', indent * 2);
                    break;
                case ':':
                    sb.Append(": ");
                    break;
                default:
                    if (!char.IsWhiteSpace(c)) sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    public string SubscriptionUrl(string groupId)
    {
        var group = groups.FirstOrDefault(entry => entry.Id == groupId);
        if (group == null || group.Url == null) throw new InvalidOperationException("Выбранный профиль не является подпиской.");
        return group.Url;
    }

    private static string ValidateName(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0 || name.Length > 90) throw new InvalidOperationException("Введи название от 1 до 90 символов.");
        return name;
    }

    private void SaveCatalog()
    {
        string temporary = IndexPath + ".tmp";
        File.WriteAllText(temporary,json.Serialize(new Catalog { Profiles = profiles, Groups = groups }));
        if (File.Exists(IndexPath)) File.Replace(temporary,IndexPath,null);
        else File.Move(temporary,IndexPath);
    }

    private void DeletePreparedConfig(string profileId)
    {
        if (string.IsNullOrEmpty(profileId)) return;
        string folder = Path.Combine(directory, profileId);
        if (!Directory.Exists(folder)) return;
        try { Directory.Delete(folder, true); }
        catch (IOException) {}
        catch (UnauthorizedAccessException) {}
    }

    public async Task<ImportResult> Import(string input,string name = null, Action<string> trace = null)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > MaxSize)
            throw new InvalidOperationException("Вставь ссылку или конфиг размером до 2 МБ.");
        string body = input.Trim().TrimStart('\uFEFF');
        string subscription = null;
        DownloadedSubscription fetched = null;
        Uri url;
        if (body.IndexOfAny(new[] {'\n','\r'}) < 0 && Uri.TryCreate(body, UriKind.Absolute, out url)
            && (url.Scheme == "https" || url.Scheme == "http"))
        {
            if (url.Scheme != "https" || url.UserInfo.Length != 0)
                throw new InvalidOperationException("Для загрузки подписки нужен URL HTTPS без логина в адресе.");
            subscription = url.AbsoluteUri;
            if (trace != null) trace("Subscription: download started · User-Agent Happ/4.13.0.");
            fetched = await Download(url,trace);
            body = fetched.Body;
            if (trace != null) trace("Subscription: response received · " + Encoding.UTF8.GetByteCount(body) + " bytes.");
        }
        bool encoded = !body.StartsWith("{") && !body.StartsWith("[") && !body.Contains("://");
        if (encoded) body = Decode(body);
        body = body.Trim().TrimStart('\uFEFF');
        if (trace != null) trace("Import format: " + (encoded ? "Base64" : body.StartsWith("{") || body.StartsWith("[") ? "JSON" : "link list") + ".");

        var candidates = new List<Profile>();
        int skipped = 0;
        bool reachedLimit = false;
        if (body.StartsWith("{") || body.StartsWith("["))
        {
            object parsed = json.DeserializeObject(body);
            var items = parsed as object[] ?? new[] { parsed };
            for (int index = 0; index < items.Length; index++)
            {
                var config = items[index] as Dictionary<string, object>;
                if (config != null && config.ContainsKey("inbounds") && config.ContainsKey("outbounds"))
                    candidates.Add(new Profile { Name = Text(config,"remarks","JSON-конфиг"), Kind = "JSON", Source = json.Serialize(config) });
                else
                {
                    skipped++;
                    if (trace != null) trace("Skipped JSON entry #" + (index + 1) + ": missing inbounds or outbounds.");
                }
            }
        }
        else
        {
            var lines = body.Replace("\r\n","\n").Replace('\r','\n').Split('\n');
            for (int index = 0; index < lines.Length; index++)
            {
                string item = lines[index].Trim();
                if (item.Length == 0 || item.StartsWith("#")) continue;
                string reason = null;
                int separator = item.IndexOf("://",StringComparison.Ordinal);
                string scheme = separator > 0 && separator <= 20 ? item.Substring(0,separator).ToLowerInvariant() : "";
                try
                {
                    Node node = Parse(item);
                    candidates.Add(new Profile { Name = node.Name, Kind = node.Kind, Source = item });
                }
                catch (FormatException)
                {
                    reason = scheme == "group" ? "invalid group:// selection rule"
                        : new[] {"vless","vmess","trojan","ss","hysteria2","hy2","wireguard"}.Contains(scheme)
                            ? scheme + " — invalid link or unsupported parameters"
                            : "unsupported or missing URI scheme";
                }
                catch (ArgumentException) { reason = "invalid link data"; }
                catch (InvalidOperationException) { reason = "could not parse link parameters"; }
                if (reason != null)
                {
                    skipped++;
                    if (trace != null) trace("Skipped line #" + (index + 1) + ": " + reason + ".");
                }
                if (candidates.Count + skipped >= 1500 && index < lines.Length - 1)
                {
                    reachedLimit = true;
                    break;
                }
            }
        }

        if (candidates.Count == 0)
            throw new InvalidOperationException("Поддерживаемых профилей не найдено. Проверь формат ссылки или JSON.");
        var known = new HashSet<string>(profiles.Where(p => p.Subscription == subscription).Select(p => p.Source), StringComparer.Ordinal);
        var added = candidates.Where(p => known.Add(p.Source)).ToArray();
        var members = new HashSet<string>(candidates.Select(p => p.Source), StringComparer.Ordinal);
        var obsolete = subscription == null || skipped != 0 || reachedLimit ? new Profile[0]
            : profiles.Where(p => p.Subscription == subscription && GroupOf(p) == SubscriptionId(subscription) &&
                !members.Contains(p.Source)).ToArray();
        if (profiles.Count - obsolete.Length + added.Length > 3000)
            throw new InvalidOperationException("В списке слишком много профилей. Импортируй меньшую подписку.");
        string groupId = LocalGroup;
        var previousProfiles = profiles.ToArray();
        var previousGroups = groups.ToArray();
        var previousOrders = previousProfiles.Select(p => p.SubscriptionOrder).ToArray();
        var previousMeta = previousGroups.Select(g => new { g.Name, g.Upload, g.Download, g.Total, g.Expire, g.UpdateIntervalHours, g.LastUpdatedUtc }).ToArray();
        try
        {
            if (subscription != null)
            {
                bool existed = groups.Any(g => g.Url == subscription);
                var subGroup = GetSubscription(subscription, string.IsNullOrWhiteSpace(name) && fetched != null ? fetched.Title : name);
                groupId = subGroup.Id;
                if (fetched != null)
                {
                    if (!existed && string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(fetched.Title) && subGroup.Url != CommunityUrl)
                        subGroup.Name = fetched.Title;
                    else if (existed && subGroup.Url != CommunityUrl && !string.IsNullOrWhiteSpace(fetched.Title) && subGroup.Name == new Uri(subscription).Host)
                        subGroup.Name = fetched.Title;
                    if (fetched.Upload.HasValue || fetched.Download.HasValue || fetched.Total.HasValue || fetched.Expire.HasValue)
                    {
                        subGroup.Upload = fetched.Upload;
                        subGroup.Download = fetched.Download;
                        subGroup.Total = fetched.Total;
                        subGroup.Expire = fetched.Expire;
                    }
                    if (fetched.UpdateIntervalHours.HasValue) subGroup.UpdateIntervalHours = fetched.UpdateIntervalHours;
                    subGroup.LastUpdatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                }
                var obsoleteSet = new HashSet<Profile>(obsolete);
                profiles.RemoveAll(obsoleteSet.Contains);
            }
            foreach (var profile in added)
            {
                profile.Id = Guid.NewGuid().ToString("N");
                profile.Subscription = subscription;
            }
            profiles.AddRange(added);
            if (subscription != null)
            {
                var positions = new Dictionary<string,int>(StringComparer.Ordinal);
                foreach (var candidate in candidates)
                    if (!positions.ContainsKey(candidate.Source)) positions.Add(candidate.Source,positions.Count);
                foreach (var profile in profiles.Where(p => p.Subscription == subscription && GroupOf(p) == groupId))
                {
                    int position;
                    if (positions.TryGetValue(profile.Source,out position)) profile.SubscriptionOrder = position;
                }
            }
            if (added.Length != 0 || subscription != null) SaveCatalog();
        }
        catch
        {
            profiles.Clear();
            profiles.AddRange(previousProfiles);
            for (int i = 0; i < previousProfiles.Length; i++) previousProfiles[i].SubscriptionOrder = previousOrders[i];
            groups.Clear();
            groups.AddRange(previousGroups);
            for (int i = 0; i < previousGroups.Length; i++)
            {
                previousGroups[i].Name = previousMeta[i].Name;
                previousGroups[i].Upload = previousMeta[i].Upload;
                previousGroups[i].Download = previousMeta[i].Download;
                previousGroups[i].Total = previousMeta[i].Total;
                previousGroups[i].Expire = previousMeta[i].Expire;
                previousGroups[i].UpdateIntervalHours = previousMeta[i].UpdateIntervalHours;
                previousGroups[i].LastUpdatedUtc = previousMeta[i].LastUpdatedUtc;
            }
            throw;
        }
        foreach (var removed in obsolete) DeletePreparedConfig(removed.Id);
        if (trace != null) trace("Import finished: parsed " + candidates.Count + ", added " + added.Length +
            ", existing or duplicate " + (candidates.Count - added.Length) + ", skipped " + skipped + ", obsolete profiles removed " + obsolete.Length + ".");
        return new ImportResult { Added = added.Length, Skipped = skipped, Duplicate = candidates.Count - added.Length,
            Group = groupId, RelayAdded = added.Count(p => IsPendingRelay(p.Kind)) };
    }

    public Task PingGroup(string group, string method, string core, string executable, Action<PingResult> receive, Action<string> trace = null, string fingerprint = "firefox", IEnumerable<string> onlyIds = null)
    {
        var filter = onlyIds == null ? null : new HashSet<string>(onlyIds, StringComparer.Ordinal);
        var ids = profiles.Where(profile => GroupOf(profile) == group && (filter == null || filter.Contains(profile.Id)))
            .Select(profile => profile.Id).ToArray();
        if (ids.Length == 0) throw new InvalidOperationException("В этом профиле нет серверов.");
        if (trace != null) trace("Group test: " + ids.Length + " profiles, method " + method + ".");
        return Task.WhenAll(ids.Select(async id => receive(await Ping(id,method,core,executable,trace,fingerprint))));
    }

    public async Task<PingResult> Ping(string id, string method, string core, string executable, Action<string> trace = null, string fingerprint = "firefox")
    {
        var profile = profiles.FirstOrDefault(entry => entry.Id == id);
        var result = new PingResult { Id = id, Status = "unavailable", Method = method, Core = core, Fingerprint = fingerprint };
        if (profile == null) return result;
        var clock = Stopwatch.StartNew();
        Action<string> detail = trace == null ? null : (Action<string>)(message =>
            trace("Ping [" + profile.Id.Substring(0,Math.Min(8,profile.Id.Length)) + "] +" + clock.ElapsedMilliseconds + " ms · " + message));
        Node node = Describe(profile);
        if (IsPendingRelay(node.Kind))
        {
            await relayPingSlots.WaitAsync();
            try { return await PingRelay(node,result,detail); }
            catch (Exception error)
            {
                if (!(error is IOException || error is InvalidOperationException ||
                    error is System.ComponentModel.Win32Exception || error is UnauthorizedAccessException)) throw;
                if (detail != null) detail("Relay test: " + error.GetType().Name + ".");
                result.Status = "failed";
                return result;
            }
            finally { relayPingSlots.Release(); }
        }
        bool viaProxy = method == "proxy-get" || method == "proxy-head";
        if (node.Kind == "amneziawg" && method != "icmp") return result;
        if ((node.Kind == "hysteria" || node.Kind == "hysteria2" || node.Kind == "tuic" || node.Kind == "wireguard" || node.Kind == "masque" || node.Transport == "kcp") && method == "tcp") return result;
        if (!viaProxy && (string.IsNullOrEmpty(node.Host) || (method == "tcp" && node.Port == 0))) return result;
        var slots = viaProxy ? proxyPingSlots : pingSlots;
        await slots.WaitAsync();
        try
        {
            if (detail != null) detail("Started: " + method + " · " + core + ".");
            if (viaProxy) return await PingViaProxy(profile,result,executable,detail);
            if (method == "icmp")
            {
                var lookup = Dns.GetHostAddressesAsync(node.Host);
                if (await Task.WhenAny(lookup,Task.Delay(3000)) != lookup)
                {
                    ObserveSocketFailure(lookup);
                    result.Status = "timeout";
                    return result;
                }
                var addresses = await lookup;
                var target = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork)
                    ?? addresses.FirstOrDefault();
                if (target == null) return result;
                using (var ping = new System.Net.NetworkInformation.Ping())
                {
                    var reply = await ping.SendPingAsync(target,3000);
                    result.Status = reply.Status == IPStatus.Success ? "ok" : reply.Status == IPStatus.TimedOut ? "timeout" : "failed";
                    result.Milliseconds = Math.Max(1,(int)reply.RoundtripTime);
                }
                return result;
            }
            IPAddress address;
            bool literal = IPAddress.TryParse(node.Host,out address);
            using (var client = literal ? new TcpClient(address.AddressFamily) : CreateDualModeTcpClient())
            {
                var elapsed = Stopwatch.StartNew();
                Task connect = literal ? client.ConnectAsync(address,node.Port) : client.ConnectAsync(node.Host,node.Port);
                if (await Task.WhenAny(connect,Task.Delay(3000)) == connect)
                {
                    await connect;
                    result.Milliseconds = Math.Max(1,(int)elapsed.ElapsedMilliseconds);
                    result.Status = "ok";
                }
                else
                {
                    client.Close();
                    ObserveSocketFailure(connect);
                    result.Status = "timeout";
                }
            }
        }
        catch (SocketException) { result.Status = "failed"; }
        catch (ArgumentException) { result.Status = "unavailable"; }
        catch (InvalidOperationException) { result.Status = "failed"; }
        catch (IOException) { result.Status = "failed"; }
        catch (UnauthorizedAccessException) { result.Status = "failed"; }
        catch (System.ComponentModel.Win32Exception) { result.Status = "failed"; }
        finally
        {
            slots.Release();
            if (detail != null) detail("Result: " + result.Status + (result.Status == "ok" ? " · " + result.Milliseconds + " ms." : "."));
        }
        return result;
    }

    private static TcpClient CreateDualModeTcpClient()
    {
        var client = new TcpClient(AddressFamily.InterNetworkV6);
        client.Client.DualMode = true;
        return client;
    }

    private static int ReserveLoopbackPort(int avoid = 0)
    {
        int port;
        do
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            try { port = ((IPEndPoint)reservation.LocalEndpoint).Port; }
            finally { reservation.Stop(); }
        }
        while (port == avoid);
        return port;
    }

    private async Task<PingResult> PingRelay(Node node, PingResult result, Action<string> trace)
    {
        string executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"cores","qwdtt","qwdtt.exe");
        if (!File.Exists(executable)) return result;
        string token = Guid.NewGuid().ToString("N");
        string path = Path.Combine(directory,"relay-probe-" + token + ".json");
        int listenPort = ReserveLoopbackPort();
        int socksPort = ReserveLoopbackPort(listenPort);
        var config = Map("peer",Text(node.Options,"peer"),"password",node.Secret,
            "hashes",Text(node.Options,"hashes").Split(new[]{','},StringSplitOptions.RemoveEmptyEntries),
            "hash_source","manual","mode","wg","workers",9,"device_id",token,
            "listen","127.0.0.1:" + listenPort,"socks","127.0.0.1:" + socksPort,"socks_user",token,"socks_pass",token,
            "latency_probe",true,"probe_only",true,"interactive_captcha",false,"ping_timeout_ms",10000);
        if (trace != null) trace("Native ping " + node.Kind + " · TURN/DTLS.");
        try
        {
            File.WriteAllText(path,json.Serialize(config));
            using (var process = new Process())
            {
                process.StartInfo = new ProcessStartInfo(executable,"-ping-only -config \"" + path + "\"")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                var outputGate = new object();
                int latency = 0;
                string failure = null;
                process.OutputDataReceived += (sender,args) =>
                {
                    string line = args.Data;
                    if (line == null) return;
                    int measured;
                    if (line.StartsWith("PING_RESULT|") && int.TryParse(line.Substring(12),out measured))
                        lock (outputGate) latency = Math.Max(1,measured);
                    if (line.StartsWith("PING_ERROR|"))
                    {
                        string reason = line.Contains("VK authorization") && Regex.IsMatch(line,@"\b9005\b") ? "relayLoginRequired" :
                            line.Contains("VK authorization") ? "relayAuthError" :
                            line.Contains("deadline exceeded") ? "timeout" : "relayHandshakeError";
                        lock (outputGate) failure = reason;
                    }
                };
                process.ErrorDataReceived += (sender,args) => {};
                if (!process.Start()) return result;
                IntPtr job = IntPtr.Zero;
                try
                {
                    job = ConnectionController.CreateCoreJob(process);
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    bool exited = await Task.Run(() => process.WaitForExit(105000));
                    if (exited) process.WaitForExit();
                    int measuredLatency;
                    string measuredFailure;
                    lock (outputGate)
                    {
                        measuredLatency = latency;
                        measuredFailure = failure;
                    }
                    result.Milliseconds = measuredLatency;
                    result.Status = !exited ? "timeout" : measuredLatency > 0 ? "ok" : measuredFailure ?? "coreExited";
                    if (trace != null) trace("Native ping: " + result.Status + (measuredLatency > 0 ? " · " + measuredLatency + " ms." : "."));
                    return result;
                }
                finally
                {
                    if (job != IntPtr.Zero) ConnectionController.CloseHandle(job);
                    else if (!process.HasExited)
                    {
                        try { process.Kill(); } catch (InvalidOperationException) {}
                    }
                    try { process.WaitForExit(3000); } catch (InvalidOperationException) {}
                }
            }
        }
        finally
        {
            try { File.Delete(path); }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
        }
    }

    private async Task<PingResult> PingViaProxy(Profile profile, PingResult result, string executable, Action<string> trace)
    {
        if (!File.Exists(executable)) return result;
        bool xray = result.Core == "Xray";
        Dictionary<string,object> config;
        string workDirectory = directory;
        if (profile.Kind == "JSON")
        {
            config = json.DeserializeObject(profile.Source) as Dictionary<string,object>;
            object value;
            if (config == null || !config.TryGetValue("inbounds",out value) || !(value is object[])) return result;
            var input = ((object[])value).OfType<Dictionary<string,object>>().FirstOrDefault(inbound =>
                Text(inbound,"listen") == "127.0.0.1" &&
                (Text(inbound,xray ? "protocol" : "type") == "http" || !xray && Text(inbound,"type") == "mixed"));
            if (input == null) return result;
            ApplyJsonFingerprint(config,xray,result.Fingerprint);
            // Routing balancers can depend on other top-level sections, such as burstObservatory.
            config["inbounds"] = new[]{input};
            if (xray) config.Remove("metrics");
            if (trace != null) trace("JSON profile: selected local inbound and preserved routing dependencies.");
        }
        else
        {
            Node node = ParseProfile(profile,result.Fingerprint);
            if (trace != null) trace("Configuration: " + node.Kind + " · " + node.Transport + " · " + node.Security
                + (node.Security == "reality" ? " · fingerprint " + Text(node.Options,"fp","chrome") + "." : "."));
            config = node.Kind == "group" ? PolicyConfig(profile,node,false,result.Fingerprint)
                : xray ? XrayConfig(node,false) : SingConfig(node,false);
        }
        var inbounds = (System.Collections.IList)config["inbounds"];
        var inboundSettings = (Dictionary<string,object>)inbounds[0];
        int port = ReserveLoopbackPort();
        inboundSettings[xray ? "port" : "listen_port"] = port;
        string configPath = Path.Combine(directory,"ping-" + Guid.NewGuid().ToString("N") + ".json");
        IntPtr job = IntPtr.Zero;
        try
        {
            var coreLog = ConnectionController.CreateCoreLog(config,xray,result.Core,trace);
            File.WriteAllText(configPath,json.Serialize(config));
            var start = new ProcessStartInfo
            {
                FileName = executable, Arguments = "run -c \"" + configPath + "\"",
                WorkingDirectory = workDirectory, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = coreLog != null, RedirectStandardError = coreLog != null
            };
            if (xray && !start.EnvironmentVariables.ContainsKey("XRAY_LOCATION_ASSET"))
                start.EnvironmentVariables["XRAY_LOCATION_ASSET"] = Path.GetDirectoryName(executable);
            using (var process = new Process { StartInfo = start })
            {
                ConnectionController.AttachCoreLog(process,coreLog);
                if (!process.Start()) return result;
                try
                {
                    job = ConnectionController.CreateCoreJob(process);
                    if (coreLog != null)
                    {
                        process.BeginOutputReadLine();
                        process.BeginErrorReadLine();
                    }
                    if (trace != null) trace("Test core started, PID " + process.Id + ", waiting for local port.");
                    for (int attempt = 0; attempt < 50; attempt++)
                    {
                        if (process.HasExited)
                        {
                            if (coreLog != null) process.WaitForExit();
                            if (trace != null) trace("Core exit code: " + process.ExitCode + ".");
                            result.Status = "coreExited";
                            return result;
                        }
                        if (ConnectionController.HasListener(port))
                        {
                            if (trace != null) trace("Local proxy ready: 127.0.0.1:" + port + ".");
                            return await RequestThroughProxy(port,result,null,trace);
                        }
                        await Task.Delay(100);
                    }
                    result.Status = "coreTimeout";
                }
                finally
                {
                    if (job != IntPtr.Zero) ConnectionController.CloseHandle(job);
                    else if (!process.HasExited)
                    {
                        try { process.Kill(); } catch (InvalidOperationException) {}
                    }
                    try { process.WaitForExit(3000); } catch (InvalidOperationException) {}
                }
            }
        }
        finally
        {
            try { File.Delete(configPath); }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
        }
        return result;
    }

    internal static async Task<PingResult> RequestThroughProxy(int port, PingResult result, Uri target = null, Action<string> trace = null)
    {
        var targets = target == null ? new[]
        {
            new Uri("https://cp.cloudflare.com/generate_204"),
            new Uri("https://www.gstatic.com/generate_204")
        } : new[] { target };
        foreach (var endpoint in targets)
        {
            if (trace != null) trace((result.Method == "proxy-head" ? "HEAD " : "GET ") + endpoint.Host + " via the test proxy.");
            await ProbeProxyEndpoint(port,result,endpoint,trace);
            if (trace != null) trace(endpoint.Host + ": " + result.Status + ".");
            if (result.Status == "ok" || result.Status == "localProxyError") break;
        }
        return result;
    }

    private static async Task ProbeProxyEndpoint(int port, PingResult result, Uri target, Action<string> trace)
    {
        var request = (HttpWebRequest)WebRequest.Create(target);
        request.Proxy = new WebProxy("http://127.0.0.1:" + port,false);
        request.Method = result.Method == "proxy-head" ? "HEAD" : "GET";
        request.AllowAutoRedirect = false;
        request.KeepAlive = false;
        var elapsed = Stopwatch.StartNew();
        Task<WebResponse> response = request.GetResponseAsync();
        if (await Task.WhenAny(response,Task.Delay(10000)) != response)
        {
            request.Abort();
            ObserveSocketFailure(response);
            result.Status = "httpsTimeout";
            return;
        }
        try
        {
            using (var http = (HttpWebResponse)await response)
            {
                if (trace != null) trace("HTTP response " + (int)http.StatusCode + ".");
                result.Status = http.StatusCode == HttpStatusCode.NoContent ? "ok" : "httpError";
                result.Milliseconds = Math.Max(1,(int)elapsed.ElapsedMilliseconds);
            }
        }
        catch (WebException error)
        {
            var http = error.Response;
            var httpResponse = http as HttpWebResponse;
            if (trace != null) trace("Network error: " + error.Status + (httpResponse == null ? "." : " · HTTP " + (int)httpResponse.StatusCode + "."));
            if (http != null) http.Dispose();
            switch (error.Status)
            {
                case WebExceptionStatus.Timeout: result.Status = "httpsTimeout"; break;
                case WebExceptionStatus.TrustFailure:
                case WebExceptionStatus.SecureChannelFailure: result.Status = "httpsTlsError"; break;
                case WebExceptionStatus.ConnectFailure:
                    result.Status = ConnectionController.HasListener(port) ? "httpsError" : "localProxyError";
                    break;
                default: result.Status = http != null ? "httpError" : "httpsError"; break;
            }
        }
    }

    private static void ObserveSocketFailure(Task connect)
    {
        connect.ContinueWith(task => GC.KeepAlive(task.Exception), TaskContinuationOptions.OnlyOnFaulted);
    }

    private Node Describe(Profile profile)
    {
        if (profile.Kind != "JSON")
        {
            try { return Parse(profile.Source); }
            catch (FormatException) { return new Node { Kind = profile.Kind }; }
            catch (ArgumentException) { return new Node { Kind = profile.Kind }; }
            catch (InvalidOperationException) { return new Node { Kind = profile.Kind }; }
        }
        var result = new Node { Kind = "JSON", Security = "", Transport = "" };
        try
        {
            var config = json.DeserializeObject(profile.Source) as Dictionary<string,object>;
            object value;
            if (config == null || !config.TryGetValue("outbounds",out value) || !(value is object[])) return result;
            foreach (var outbound in ((object[])value).OfType<Dictionary<string,object>>())
            {
                bool xray = outbound.ContainsKey("protocol");
                var server = xray ? Object(outbound,"settings") : outbound;
                if (server == null) continue;
                string host = "";
                int port = 0;
                if (xray && !server.ContainsKey("address"))
                {
                    string endpoint = Text(server, "endpoint");
                    if (endpoint.Length == 0 && server.TryGetValue("peers", out value) && value is object[])
                    {
                        var peer = ((object[])value).OfType<Dictionary<string, object>>().FirstOrDefault();
                        if (peer != null) endpoint = Text(peer, "endpoint");
                    }
                    if (endpoint.Length != 0)
                    {
                        if (!TryParseEndpoint(endpoint, out host, out port)) continue;
                    }
                    else
                    {
                        var entries = server.TryGetValue("vnext",out value) ? value as object[]
                            : server.TryGetValue("servers",out value) ? value as object[] : null;
                        if (entries == null) continue;
                        server = entries.OfType<Dictionary<string,object>>().FirstOrDefault();
                        if (server == null) continue;
                    }
                }
                if (host.Length == 0)
                {
                    host = Text(server,xray ? "address" : "server").Trim('[',']');
                    if (host.Length == 0 || !int.TryParse(Text(server,xray ? "port" : "server_port"),out port) || port < 1 || port > 65535)
                        continue;
                }
                result.Kind = Text(outbound,xray ? "protocol" : "type","JSON");
                var stream = Object(outbound,"streamSettings");
                var tls = Object(outbound,"tls");
                var transport = Object(outbound,"transport");
                result.Security = stream != null ? Text(stream,"security","none")
                    : tls == null || Text(tls,"enabled") == "False" ? "none" : Object(tls,"reality") != null ? "reality" : "tls";
                result.Transport = stream != null ? Text(stream,"network",Text(stream,"method","tcp"))
                    : transport == null ? "tcp" : Text(transport,"type","tcp");
                result.Host = host;
                result.Port = port;
                return result;
            }
        }
        catch (ArgumentException) {}
        catch (InvalidOperationException) {}
        return result;
    }

    private static bool TryParseEndpoint(string endpoint, out string host, out int port)
    {
        host = "";
        port = 0;
        Uri parsed;
        if (!Uri.TryCreate("http://" + endpoint.Trim(), UriKind.Absolute, out parsed) ||
            parsed.UserInfo.Length != 0 || parsed.Host.Length == 0 || parsed.Port < 1 || parsed.Port > 65535)
            return false;
        host = parsed.IdnHost.Trim('[', ']');
        port = parsed.Port;
        return host.Length != 0;
    }

    private static Dictionary<string,object> Object(Dictionary<string,object> source,string key)
    {
        object value;
        return source.TryGetValue(key,out value) ? value as Dictionary<string,object> : null;
    }

    private static async Task<DownloadedSubscription> Download(Uri url, Action<string> trace)
    {
        for (int attempt = 0; ; attempt++)
        {
            var elapsed = Stopwatch.StartNew();
            if (trace != null) trace("Subscription: attempt " + (attempt + 1) + " of 2.");
            try
            {
                var result = await DownloadSubscriptionAttempt(url);
                if (trace != null) trace("Subscription: HTTP 200 · " + elapsed.ElapsedMilliseconds + " ms.");
                return result;
            }
            catch (TimeoutException)
            {
                if (trace != null) trace("Subscription: 15 s timeout.");
                if (attempt != 0)
                    throw new InvalidOperationException("Сервер подписки не ответил после двух попыток.");
            }
            catch (WebException error)
            {
                using (var response = error.Response as HttpWebResponse)
                {
                    if (response != null)
                    {
                        int status = (int)response.StatusCode;
                        if (trace != null) trace("Subscription: HTTP " + status + ".");
                        if (attempt != 0 || (status != 408 && status != 502 && status != 503 && status != 504))
                            throw new InvalidOperationException("Сервер подписки вернул HTTP " + status + ".");
                    }
                    else if (attempt != 0 || (error.Status != WebExceptionStatus.Timeout &&
                        error.Status != WebExceptionStatus.ConnectFailure && error.Status != WebExceptionStatus.ReceiveFailure &&
                        error.Status != WebExceptionStatus.ConnectionClosed && error.Status != WebExceptionStatus.NameResolutionFailure))
                        throw new InvalidOperationException("Не удалось загрузить подписку по HTTPS: " + error.Status + ".");
                    else if (trace != null) trace("Subscription: temporary network error " + error.Status + ".");
                }
            }
            await Task.Delay(750);
        }
    }

    private static async Task<DownloadedSubscription> DownloadSubscriptionAttempt(Uri url)
    {
        Uri current = url;
        for (int redirect = 0; ; redirect++)
        {
            var request = (HttpWebRequest)WebRequest.Create(current);
            request.AllowAutoRedirect = false;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.UserAgent = "Happ/4.13.0";
            request.Headers["x-hwid"] = "8f42b9a1c3d7e056";
            request.Headers["x-device-os"] = "Android";
            request.Headers["x-ver-os"] = "13";
            request.Headers["x-device-model"] = "KG5n";
            Uri nextLocation = null;
            var download = Task.Run(async () =>
            {
                using (var response = (HttpWebResponse)await request.GetResponseAsync())
                {
                    int status = (int)response.StatusCode;
                    if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                    {
                        string location = response.Headers["Location"];
                        Uri target;
                        if (redirect >= 5 || string.IsNullOrWhiteSpace(location) ||
                            !Uri.TryCreate(current, location.Trim(), out target) ||
                            target.Scheme != "https" || target.UserInfo.Length != 0)
                            throw new InvalidOperationException("Сервер подписки перенаправил на неподдерживаемый адрес.");
                        nextLocation = target;
                        return (DownloadedSubscription)null;
                    }
                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new InvalidOperationException("Сервер подписки вернул HTTP " + status + ".");
                    var sub = ParseSubscriptionHeaders(response.Headers);
                    using (var stream = response.GetResponseStream())
                    using (var buffer = new MemoryStream())
                    {
                        var chunk = new byte[8192];
                        int count;
                        while ((count = await stream.ReadAsync(chunk, 0, chunk.Length)) > 0)
                        {
                            if (buffer.Length + count > MaxSize)
                                throw new InvalidOperationException("Подписка больше 2 МБ.");
                            buffer.Write(chunk, 0, count);
                        }
                        sub.Body = Encoding.UTF8.GetString(buffer.ToArray());
                        return sub;
                    }
                }
            });
            if (await Task.WhenAny(download, Task.Delay(15000)) != download)
            {
                request.Abort();
                try { await download; } catch {}
                throw new TimeoutException();
            }
            var result = await download;
            if (nextLocation != null)
            {
                current = nextLocation;
                continue;
            }
            return result;
        }
    }

    internal static DownloadedSubscription ParseSubscriptionHeaders(WebHeaderCollection headers)
    {
        var result = new DownloadedSubscription();
        if (headers == null) return result;
        string userInfo = headers["Subscription-Userinfo"];
        if (!string.IsNullOrWhiteSpace(userInfo))
        {
            foreach (string part in userInfo.Split(';'))
            {
                var kv = part.Split(new[]{'='}, 2);
                if (kv.Length != 2) continue;
                string key = kv[0].Trim().ToLowerInvariant();
                long val;
                if (!long.TryParse(kv[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out val) || val < 0) continue;
                if (key == "upload") result.Upload = val;
                else if (key == "download") result.Download = val;
                else if (key == "total") result.Total = val;
                else if (key == "expire") result.Expire = val;
            }
        }
        string title = headers["Profile-Title"];
        if (!string.IsNullOrWhiteSpace(title))
        {
            title = title.Trim();
            if (title.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
            {
                try { title = Decode(title.Substring(7)).Trim(); }
                catch (FormatException) { title = ""; }
            }
            if (title.Length > 90) title = title.Substring(0, 90).Trim();
            if (title.Length != 0) result.Title = title;
        }
        string interval = headers["Profile-Update-Interval"];
        int hours;
        if (!string.IsNullOrWhiteSpace(interval) && int.TryParse(interval.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out hours) && hours >= 1)
            result.UpdateIntervalHours = Math.Min(720, hours);
        return result;
    }

    public string Prepare(string id, string core, string mode, string fingerprint = "firefox")
    {
        var profile = profiles.SingleOrDefault(p => p.Id == id);
        if (profile == null) throw new InvalidOperationException("Выбранный профиль не найден.");
        bool xray = core == "Xray";
        bool tun = mode == "tun";
        string content = profile.Source;
        if (profile.Kind == "JSON")
        {
            var config = (Dictionary<string, object>)json.DeserializeObject(content);
            var inbounds = config["inbounds"] as object[];
            string kindKey = xray ? "protocol" : "type";
            string otherKindKey = xray ? "type" : "protocol";
            if (inbounds != null && inbounds.OfType<Dictionary<string,object>>().Any(inbound => Text(inbound,otherKindKey).Length != 0)
                && !inbounds.OfType<Dictionary<string,object>>().Any(inbound => Text(inbound,kindKey).Length != 0))
                throw new InvalidOperationException("Формат этого JSON несовместим с выбранным ядром.");
            bool matchingInbound = inbounds != null && inbounds.OfType<Dictionary<string, object>>().Any(inbound =>
            {
                string kind = Text(inbound, kindKey);
                return tun ? kind == "tun" : kind == "http" || !xray && kind == "mixed";
            });
            bool addedTunnel = false;
            if (!matchingInbound && tun && inbounds != null)
            {
                var proxy = inbounds.OfType<Dictionary<string,object>>().FirstOrDefault(inbound =>
                    (Text(inbound,kindKey) == "http" || !xray && Text(inbound,kindKey) == "mixed") &&
                    Text(inbound,"listen") == "127.0.0.1");
                if (proxy != null)
                {
                    var tunnel = xray ? XrayTunnelInbound() : SingTunnelInbound();
                    string tag = Text(proxy,"tag");
                    if (tag.Length != 0) tunnel["tag"] = tag;
                    config["inbounds"] = inbounds.Select(inbound => ReferenceEquals(inbound,proxy) ? tunnel : inbound).ToArray();
                    if (!xray)
                    {
                        var route = Object(config,"route") ?? Map();
                        if (!route.ContainsKey("default_interface")) route["auto_detect_interface"] = true;
                        config["route"] = route;
                    }
                    addedTunnel = true;
                }
            }
            if (!matchingInbound && !addedTunnel)
                throw new InvalidOperationException("В JSON нет входа для выбранного ядра и режима.");
            if (ApplyJsonFingerprint(config,xray,fingerprint) || addedTunnel) content = json.Serialize(config);
        }
        else
        {
            Node node = ParseProfile(profile,fingerprint);
            content = json.Serialize(node.Kind == "group" ? PolicyConfig(profile,node,tun,fingerprint)
                : xray ? XrayConfig(node,tun) : SingConfig(node,tun));
        }
        string folder = Path.Combine(directory, profile.Id);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, (xray ? "xray" : "sing-box") + "-" + mode + ".json");
        File.WriteAllText(path, content);
        return path;
    }

    private static bool ApplyJsonFingerprint(Dictionary<string,object> config, bool xray, string fingerprint)
    {
        object value;
        if (fingerprint == "profile" || !config.TryGetValue("outbounds",out value) || !(value is object[])) return false;
        bool changed = false;
        foreach (var outbound in ((object[])value).OfType<Dictionary<string,object>>())
        {
            var transport = Object(outbound,xray ? "streamSettings" : "tls");
            if (transport == null) continue;
            var reality = Object(transport,xray ? "realitySettings" : "reality");
            if (reality == null) continue;
            if (xray)
            {
                if (Text(transport,"security") != "reality") continue;
                reality["fingerprint"] = fingerprint;
            }
            else
            {
                object enabled;
                if (!reality.TryGetValue("enabled",out enabled) || !object.Equals(enabled,true)) continue;
                var utls = Object(transport,"utls") ?? new Dictionary<string,object>();
                utls["enabled"] = true;
                utls["fingerprint"] = fingerprint;
                transport["utls"] = utls;
            }
            changed = true;
        }
        return changed;
    }

    private Node ParseProfile(Profile profile, string fingerprint)
    {
        var node = Parse(profile.Source);
        if (node.Security == "reality" && fingerprint != "profile")
            node.Options["fp"] = fingerprint;
        return node;
    }

    private Node ParseAmnezia(string payload)
    {
        byte[] packed = Convert.FromBase64String(payload.Replace('-','+').Replace('_','/') +
            new string('=',(4 - payload.Length % 4) % 4));
        if (packed.Length < 10 || packed[0] != 0 || (packed[4] & 15) != 8 || (packed[5] & 32) != 0)
            throw new FormatException();
        int size = (packed[1] << 16) | (packed[2] << 8) | packed[3];
        if (size <= 0 || size > MaxSize) throw new FormatException();
        byte[] decoded = new byte[size];
        using (var input = new MemoryStream(packed,6,packed.Length - 10))
        using (var deflate = new DeflateStream(input,CompressionMode.Decompress))
        {
            int offset = 0;
            while (offset < size)
            {
                int count = deflate.Read(decoded,offset,size - offset);
                if (count == 0) throw new FormatException();
                offset += count;
            }
            if (deflate.ReadByte() != -1) throw new FormatException();
        }
        var export = json.DeserializeObject(Encoding.UTF8.GetString(decoded)) as Dictionary<string,object>;
        object values;
        if (export == null || !export.TryGetValue("containers",out values) || !(values is object[]))
            throw new FormatException();
        foreach (var container in ((object[])values).OfType<Dictionary<string,object>>())
        {
            var awg = Object(container,"awg") ?? Object(container,"awg2");
            if (awg == null) continue;
            string lastConfig = Text(awg,"last_config");
            if (lastConfig.Length == 0) continue;
            var config = json.DeserializeObject(lastConfig) as Dictionary<string,object>;
            if (config == null) continue;
            string ini = Text(config,"config");
            if (ini.IndexOf("[Interface]",StringComparison.OrdinalIgnoreCase) < 0 ||
                ini.IndexOf("[Peer]",StringComparison.OrdinalIgnoreCase) < 0) continue;
            var profile = new Node { Kind = "amneziawg", Name = Text(export,"description","AmneziaWG"), Transport = "udp", Security = "amneziawg" };
            var endpoint = Regex.Match(ini,@"^\s*Endpoint[ \t]*=[ \t]*([^\s#;]+)",RegexOptions.Multiline | RegexOptions.IgnoreCase);
            Uri address;
            if (endpoint.Success && Uri.TryCreate("http://" + endpoint.Groups[1].Value,UriKind.Absolute,out address) &&
                address.UserInfo.Length == 0 && address.Host.Length != 0 && address.Port > 0)
            {
                profile.Host = address.IdnHost.Trim('[',']');
                profile.Port = address.Port;
            }
            return profile;
        }
        throw new FormatException();
    }

    private Node Parse(string source)
    {
        int separator = source.IndexOf("://", StringComparison.Ordinal);
        if (separator <= 0) throw new FormatException();
        string kind = source.Substring(0, separator).ToLowerInvariant();
        if (kind == "vpn")
        {
            try { return ParseAmnezia(source.Substring(separator + 3)); }
            catch (InvalidDataException) { throw new FormatException(); }
        }
        var node = new Node { Kind = kind };
        if (IsPendingRelay(kind))
        {
            if (kind == "qwdtt")
            {
                Uri link;
                if (!Uri.TryCreate(source,UriKind.Absolute,out link) || link.Host != "config")
                    throw new FormatException();
                var options = ParseQuery(link.Query);
                string peer = QueryValue(options, "peer");
                string hashes = QueryValue(options, "hashes");
                if (string.IsNullOrWhiteSpace(peer) || string.IsNullOrWhiteSpace(hashes))
                    throw new FormatException();
                node.Name = QueryValue(options, "name") ?? "qWDTT";
                node.Options["peer"] = peer;
                node.Options["hashes"] = hashes;
                node.Secret = QueryValue(options, "pass") ?? "";
            }
            else
            {
                string payload = source.Substring(separator + 3);
                int fragment = payload.IndexOf('#');
                var fields = (fragment < 0 ? payload : payload.Substring(0,fragment)).Split(':');
                if (fields.Length != 6 || string.IsNullOrWhiteSpace(fields[0]) || string.IsNullOrWhiteSpace(fields[5]))
                    throw new FormatException();
                Port(fields[1]);
                Port(fields[2]);
                node.Name = fragment < 0 ? "WDTT" : Uri.UnescapeDataString(payload.Substring(fragment + 1));
                node.Options["peer"] = fields[0] + ":" + fields[1];
                node.Options["hashes"] = fields[5];
                node.Secret = fields[4];
            }
            node.Transport = "";
            node.Security = "";
            return node;
        }
        if (kind == "group")
        {
            Uri rule;
            if (!Uri.TryCreate(source,UriKind.Absolute,out rule) || !new[]{"0","1","2","3"}.Contains(rule.Host))
                throw new FormatException();
            var query = ParseQuery(rule.Query);
            node.Name = Uri.UnescapeDataString(rule.Fragment.TrimStart('#'));
            if (string.IsNullOrWhiteSpace(node.Name)) node.Name = "Автовыбор";
            node.Options["strategy"] = rule.Host;
            node.Options["sub"] = QueryValue(query, "sub") ?? "";
            node.Options["filter"] = QueryValue(query, "filter") ?? "";
            return node;
        }
        if (kind == "vmess")
        {
            var config = json.DeserializeObject(Decode(source.Substring(separator + 3))) as Dictionary<string, object>;
            if (config == null) throw new FormatException();
            node.Host = Text(config,"add");
            node.Port = Port(Text(config,"port"));
            node.Name = Text(config,"ps",node.Host);
            node.Secret = Text(config,"id");
            node.Transport = Text(config,"net","tcp");
            object rawTls;
            if (config.TryGetValue("tls", out rawTls) && rawTls is bool)
                node.Security = (bool)rawTls ? "tls" : "none";
            else
            {
                string tlsText = Text(config,"tls","none").Trim().ToLowerInvariant();
                node.Security = tlsText == "1" || tlsText == "true" ? "tls"
                    : tlsText == "0" || tlsText == "false" ? "none" : tlsText;
            }
            int alterId;
            if (!int.TryParse(Text(config,"aid","0"),out alterId) || alterId < 0 || alterId > 65535)
                throw new FormatException();
            node.Options["alterId"] = alterId;
            node.Options["cipher"] = Text(config,"scy","auto");
            node.Options["host"] = Text(config,"host");
            node.Options["path"] = Text(config,"path");
            node.Options["serviceName"] = Text(config,"path");
            node.Options["sni"] = Text(config,"sni");
            node.Options["fp"] = Text(config,"fp");
            node.Options["alpn"] = Text(config,"alpn");
            node.Options["headerType"] = Text(config,"type","none");
        }
        else if (kind == "ss")
        {
            string payload = source.Substring(separator + 3);
            int fragment = payload.IndexOf('#');
            if (fragment >= 0)
            {
                node.Name = Uri.UnescapeDataString(payload.Substring(fragment + 1));
                payload = payload.Substring(0,fragment);
            }
            int query = payload.IndexOf('?');
            if (query >= 0)
            {
                var options = ParseQuery(payload.Substring(query+1));
                if (!string.IsNullOrEmpty(QueryValue(options, "plugin"))) throw new FormatException("SS plugins require native JSON.");
                payload = payload.Substring(0,query);
            }
            payload = payload.TrimEnd('/');
            if (!payload.Contains("@")) payload = Decode(payload);
            int at = payload.LastIndexOf('@');
            if (at <= 0) throw new FormatException();
            string auth = Uri.UnescapeDataString(payload.Substring(0,at));
            if (!auth.Contains(":")) auth = Decode(auth);
            int colon = auth.IndexOf(':');
            Uri address;
            if (colon <= 0 || !Uri.TryCreate("vless://" + payload.Substring(at+1),UriKind.Absolute,out address)) throw new FormatException();
            node.Host = address.IdnHost;
            node.Port = Port(address.Port.ToString(CultureInfo.InvariantCulture));
            node.Secret = auth.Substring(colon+1);
            node.Options["cipher"] = auth.Substring(0,colon);
        }
        else if (kind == "vless" || kind == "trojan" || kind == "hysteria2" || kind == "hy2" || kind == "wireguard")
        {
            Uri url;
            if (!Uri.TryCreate(source,UriKind.Absolute,out url)) throw new FormatException();
            node.Host = url.IdnHost;
            bool hysteria = kind == "hysteria2" || kind == "hy2";
            node.Port = hysteria && url.Port == -1 ? 443 : Port(url.Port.ToString(CultureInfo.InvariantCulture));
            node.Name = Uri.UnescapeDataString(url.Fragment.TrimStart('#'));
            node.Secret = Uri.UnescapeDataString(url.UserInfo);
            var query = ParseQuery(url.Query);
            foreach (var pair in query)
                node.Options[pair.Key] = pair.Value;
            node.Transport = Text(node.Options,"type","tcp");
            node.Security = Text(node.Options,"security",kind == "trojan" ? "tls" : "none");
            if (hysteria)
            {
                node.Kind = "hysteria2";
                node.Transport = "quic";
                node.Security = "tls";
            }
            if (kind == "wireguard")
            {
                if (!IsWireGuardKey(node.Secret) || !IsWireGuardKey(Text(node.Options,"publickey")))
                    throw new FormatException();
                string preSharedKey = Text(node.Options,"presharedkey");
                if (preSharedKey.Length != 0 && !IsWireGuardKey(preSharedKey)) throw new FormatException();
                node.Transport = "udp";
                node.Security = "wireguard";
            }
        }
        else throw new FormatException();

        if (string.IsNullOrWhiteSpace(node.Secret) || string.IsNullOrWhiteSpace(node.Host))
            throw new FormatException();
        Guid uuid;
        if ((kind == "vless" || kind == "vmess") && !Guid.TryParse(node.Secret, out uuid) &&
            Encoding.UTF8.GetByteCount(node.Secret) > 30)
            throw new FormatException();
        node.Transport = node.Transport.Trim().ToLowerInvariant();
        node.Security = node.Security.Trim().ToLowerInvariant();
        if (node.Transport == "raw") node.Transport = "tcp";
        if (node.Transport == "mkcp") node.Transport = "kcp";
        string headerType = Text(node.Options,"headerType","none").Trim().ToLowerInvariant();
        if (kind != "wireguard" && ((node.Kind != "hysteria2" && !new[] {"tcp","ws","grpc","xhttp","httpupgrade","kcp"}.Contains(node.Transport)) ||
            !new[] {"none","tls","reality"}.Contains(node.Security) ||
            (headerType != "none" && !(node.Transport == "tcp" && headerType == "http")) ||
            node.Security == "reality" && Text(node.Options,"pbk").Length == 0))
            throw new FormatException();
        node.Host = node.Host.Trim('[',']');
        node.Name = string.IsNullOrWhiteSpace(node.Name) ? node.Host : node.Name.Trim();
        if (node.Name.Length > 150) node.Name = node.Name.Substring(0,150);
        return node;
    }

    private Dictionary<string,object> PolicyConfig(Profile policy, Node rule, bool tun, string fingerprint)
    {
        string target = Text(rule.Options,"sub");
        string groupId = GroupOf(policy);
        if (target.Length != 0)
        {
            if (target == LocalGroup || target == "Одиночные конфиги") groupId = LocalGroup;
            else
            {
                var group = groups.FirstOrDefault(g => g.Id == target || g.Name == target);
                if (group == null) throw new InvalidOperationException("Подписка для правила автовыбора не найдена.");
                groupId = group.Id;
            }
        }
        string filter = Text(rule.Options,"filter");
        Regex pattern = null;
        try { if (filter.Length != 0) pattern = new Regex(filter,RegexOptions.IgnoreCase,TimeSpan.FromMilliseconds(100)); }
        catch (ArgumentException) { throw new InvalidOperationException("Некорректный фильтр автовыбора."); }
        var outbounds = new List<Dictionary<string,object>>();
        foreach (var member in profiles.Where(p => p.Kind != "group" && p.Kind != "JSON" && GroupOf(p) == groupId))
        {
            try
            {
                if (pattern != null && !pattern.IsMatch(member.Name)) continue;
                var config = XrayConfig(ParseProfile(member,fingerprint),tun);
                var outbound = ((Dictionary<string,object>[])config["outbounds"])[0];
                outbound["tag"] = "policy-member-" + outbounds.Count;
                outbounds.Add(outbound);
            }
            catch (RegexMatchTimeoutException) { throw new InvalidOperationException("Фильтр автовыбора слишком сложный."); }
            catch (FormatException) {}
            catch (InvalidOperationException) {}
        }
        if (outbounds.Count == 0) throw new InvalidOperationException("Для автовыбора нет совместимых серверов.");
        var selector = new[]{"policy-member-"};
        string strategy = new[]{"leastPing","leastLoad","random","roundRobin"}[int.Parse(Text(rule.Options,"strategy"))];
        var inbound = tun ? XrayTunnelInbound() : Map("protocol","http","listen","127.0.0.1","port",10809);
        var balancer = Map("tag","policy","selector",selector,"strategy",Map("type",strategy),"fallbackTag","policy-member-0");
        var routing = Map("balancers",new[]{balancer},"rules",new[]{Map("type","field","network","tcp,udp","balancerTag","policy")});
        var result = Map("inbounds",new[]{inbound},"outbounds",outbounds.ToArray(),"routing",routing);
        const string probe = "https://cp.cloudflare.com/generate_204";
        if (strategy != "leastLoad") result["observatory"] = Map("subjectSelector",selector,"probeUrl",probe,
            "probeInterval","3m","enableConcurrency",true);
        if (strategy == "leastLoad") result["burstObservatory"] = Map("subjectSelector",selector,
            "pingConfig",Map("destination",probe,"interval","5m","sampling",2,"timeout","30s"));
        return result;
    }

    private static bool IsPendingRelay(string kind)
    {
        return kind == "wdtt" || kind == "qwdtt";
    }

    private Dictionary<string, object> XrayConfig(Node n, bool tun)
    {
        if (n.Kind == "amneziawg") throw new InvalidOperationException("Импорт AmneziaWG доступен. Подключение пока недоступно.");
        if (IsPendingRelay(n.Kind)) throw new InvalidOperationException("Движок для этого профиля пока не подключён.");
        var server = Map("address",n.Host,"port",n.Port);
        string protocol = n.Kind == "ss" ? "shadowsocks" : n.Kind;
        Dictionary<string,object> settings;
        if (n.Kind == "wireguard")
        {
            string host = n.Host.Contains(":") ? "[" + n.Host + "]" : n.Host;
            var peer = Map("endpoint",host + ":" + n.Port,"publicKey",Text(n.Options,"publickey"),
                "allowedIPs",SplitList(Text(n.Options,"allowedips","0.0.0.0/0,::/0")));
            Optional(peer,"preSharedKey",n,"presharedkey");
            settings = Map("secretKey",n.Secret,"address",SplitList(Text(n.Options,"address","10.0.0.2/32")),
                "peers",new[]{peer});
            int mtu;
            if (!int.TryParse(Text(n.Options,"mtu","1420"),out mtu) || mtu < 576 || mtu > 65535)
                throw new InvalidOperationException("Некорректный MTU WireGuard.");
            settings["mtu"] = mtu;
            string reserved = Text(n.Options,"reserved");
            if (reserved.Length != 0)
            {
                var values = reserved.Split(',');
                var bytes = new int[3];
                byte value;
                for (int i = 0; i < values.Length; i++)
                {
                    if (i >= bytes.Length || !byte.TryParse(values[i].Trim(),out value))
                        throw new InvalidOperationException("Некорректное поле reserved WireGuard.");
                    bytes[i] = value;
                }
                if (values.Length != bytes.Length) throw new InvalidOperationException("В reserved WireGuard нужны три байта.");
                settings["reserved"] = bytes;
            }
        }
        else if (n.Kind == "hysteria2")
        {
            protocol = "hysteria";
            server["version"] = 2;
            settings = server;
        }
        else if (n.Kind == "vless")
        {
            server["id"] = n.Secret;
            server["encryption"] = Text(n.Options,"encryption","none");
            Optional(server,"flow",n,"flow");
            settings = server;
        }
        else if (n.Kind == "vmess")
        {
            var user = Map("id",n.Secret,"security",Text(n.Options,"cipher","auto"),"alterId",int.Parse(Text(n.Options,"alterId","0"),CultureInfo.InvariantCulture));
            server["users"] = new[] {user};
            settings = Map("vnext",new[] {server});
        }
        else
        {
            server["password"] = n.Secret;
            if (n.Kind == "ss") server["method"] = Text(n.Options,"cipher");
            settings = Map("servers",new[] {server});
        }
        var outbound = Map("protocol",protocol,"settings",settings,"tag","proxy");
        var stream = n.Kind == "wireguard" ? Map() : Map("network",n.Transport,"security",n.Security);
        string finalMask = Text(n.Options,"fm");
        if (!string.IsNullOrWhiteSpace(finalMask))
        {
            Dictionary<string,object> parsedMask;
            try { parsedMask = json.DeserializeObject(finalMask) as Dictionary<string,object>; }
            catch (ArgumentException) { parsedMask = null; }
            catch (InvalidOperationException) { parsedMask = null; }
            if (parsedMask == null) throw new InvalidOperationException("Параметр fm должен содержать объект JSON.");
            stream["finalmask"] = parsedMask;
        }
        if (tun) stream["sockopt"] = Map("domainStrategy","UseIP");
        if (n.Kind != "wireguard" || stream.Count != 0) outbound["streamSettings"] = stream;
        if (n.Transport == "tcp" && Text(n.Options,"headerType").Trim().ToLowerInvariant() == "http")
        {
            var request = Map("path",SplitList(Text(n.Options,"path","/")));
            string host = Text(n.Options,"host");
            if (host.Length != 0) request["headers"] = Map("Host",SplitList(host));
            stream["tcpSettings"] = Map("header",Map("type","http","request",request));
        }
        if (n.Transport == "kcp" && Text(n.Options,"seed").Length != 0 && string.IsNullOrWhiteSpace(finalMask))
            throw new InvalidOperationException("Для KCP с seed нужен нативный конфиг, совместимый с этой версией Xray.");
        if (n.Security == "tls" || n.Security == "reality")
        {
            string sni = Text(n.Options,"sni");
            if (sni.Length == 0 && n.Kind == "vmess")
            {
                var hosts = SplitList(Text(n.Options,"host"));
                if (hosts.Length != 0) sni = hosts[0];
            }
            if (sni.Length == 0) sni = n.Host;
            var tls = Map("serverName",sni,"fingerprint",Text(n.Options,"fp","chrome"));
            if (n.Security == "reality")
            {
                tls["publicKey"] = Text(n.Options,"pbk");
                tls["shortId"] = Text(n.Options,"sid");
                Optional(tls,"spiderX",n,"spx");
            }
            else
            {
                AddAlpn(tls,n);
                ApplyTlsCertPinning(tls, n);
            }
            stream[n.Security + "Settings"] = tls;
        }
        if (n.Transport == "ws" || n.Transport == "httpupgrade" || n.Transport == "xhttp")
        {
            var transport = Map("path",Text(n.Options,"path","/"));
            Optional(transport,"host",n,"host");
            if (n.Transport == "xhttp")
            {
                Optional(transport,"mode",n,"mode");
                string extra = Text(n.Options,"extra");
                if (!string.IsNullOrWhiteSpace(extra))
                {
                    Dictionary<string,object> parsedExtra;
                    try { parsedExtra = json.DeserializeObject(extra) as Dictionary<string,object>; }
                    catch (ArgumentException) { parsedExtra = null; }
                    catch (InvalidOperationException) { parsedExtra = null; }
                    if (parsedExtra == null) throw new InvalidOperationException("Параметр extra XHTTP должен содержать объект JSON.");
                    transport["extra"] = parsedExtra;
                }
            }
            stream[n.Transport + "Settings"] = transport;
        }
        else if (n.Transport == "grpc")
        {
            var grpc = Map("serviceName",Text(n.Options,"serviceName"));
            if (string.Equals(Text(n.Options,"mode"), "multi", StringComparison.OrdinalIgnoreCase))
                grpc["multiMode"] = true;
            Optional(grpc,"authority",n,"authority");
            stream["grpcSettings"] = grpc;
        }
        if (n.Kind == "hysteria2")
        {
            string insecure = Text(n.Options,"insecure","0").Trim().ToLowerInvariant();
            if (insecure != "0" && insecure != "false")
                throw new InvalidOperationException("Xray 26 не поддерживает insecure=1. Используй pinSHA256 или нативный конфиг.");
            stream["network"] = "hysteria";
            var hy = Map("version",2,"auth",n.Secret);
            string mport = Text(n.Options,"mport").Trim();
            if (mport.Length != 0)
            {
                if (!Regex.IsMatch(mport, @"^\d+(?:-\d+)?(?:,\d+(?:-\d+)?)*$"))
                    throw new InvalidOperationException("Некорректный параметр mport для Hysteria2.");
                hy["udphop"] = Map("port",mport,"interval",30);
            }
            stream["hysteriaSettings"] = hy;
            var tls = Map("serverName",Text(n.Options,"sni",n.Host),"alpn",new[]{"h3"});
            AddAlpn(tls,n);
            ApplyTlsCertPinning(tls, n);
            stream["tlsSettings"] = tls;
            string obfs = Text(n.Options,"obfs");
            string password = Text(n.Options,"obfs-password");
            if (obfs.Length != 0 || password.Length != 0)
            {
                if (obfs != "salamander" || password.Length == 0)
                    throw new InvalidOperationException("Для Hysteria2 поддерживается obfs salamander с паролем.");
                stream["finalmask"] = Map("udp",new[]{Map("type","salamander","settings",Map("password",password))});
            }
        }
        var inbound = tun
            ? XrayTunnelInbound()
            : Map("protocol","http","listen","127.0.0.1","port",10809);
        return Map("inbounds",new[]{inbound},"outbounds",new[]{outbound});
    }

    private static bool IsWireGuardKey(string value)
    {
        try { return Convert.FromBase64String(value).Length == 32; }
        catch (FormatException) { return false; }
    }

    private static Dictionary<string,object> XrayTunnelInbound()
    {
        return Map("protocol","tun","settings",Map("name","V2CrackPC-Xray-" + Guid.NewGuid().ToString("N").Substring(0,12),"gateway",new[]{"172.22.78.1/30"},
            "autoSystemRoutingTable",new[]{"0.0.0.0/0","::/0"},"autoOutboundsInterface","auto"));
    }

    private static Dictionary<string, object> SingConfig(Node n, bool tun)
    {
        if (n.Transport == "xhttp" || !string.IsNullOrWhiteSpace(Text(n.Options,"fm")) ||
            n.Kind == "vless" && Text(n.Options,"encryption","none") != "none")
            throw new InvalidOperationException("Для этого профиля выбери Xray.");
        var outbound = Map("type",n.Kind == "ss" ? "shadowsocks" : n.Kind,"tag","proxy","server",n.Host,"server_port",n.Port);
        outbound[n.Kind == "vless" || n.Kind == "vmess" ? "uuid" : "password"] = n.Secret;
        if (n.Kind == "ss") outbound["method"] = Text(n.Options,"cipher");
        if (n.Kind == "hysteria2" && Text(n.Options,"obfs").Length != 0)
        {
            string obfs = Text(n.Options,"obfs");
            if (obfs != "salamander" || Text(n.Options,"obfs-password").Length == 0)
                throw new InvalidOperationException("Для Hysteria2 поддерживается obfs salamander с паролем.");
            outbound["obfs"] = Map("type",obfs,"password",Text(n.Options,"obfs-password"));
        }
        if (n.Kind == "vless") Optional(outbound,"flow",n,"flow");
        if (n.Kind == "vmess")
        {
            outbound["security"] = Text(n.Options,"cipher","auto");
            outbound["alter_id"] = int.Parse(Text(n.Options,"alterId","0"),CultureInfo.InvariantCulture);
        }
        if (n.Security != "none")
        {
            var tls = Map("enabled",true,"server_name",Text(n.Options,"sni",n.Host));
            AddAlpn(tls,n);
            if (n.Kind == "hysteria2" && Text(n.Options,"insecure") == "1") tls["insecure"] = true;
            if (n.Security == "reality" || Text(n.Options,"fp").Length != 0)
                tls["utls"] = Map("enabled",true,"fingerprint",Text(n.Options,"fp","chrome"));
            if (n.Security == "reality") tls["reality"] = Map("enabled",true,"public_key",Text(n.Options,"pbk"),"short_id",Text(n.Options,"sid"));
            outbound["tls"] = tls;
        }
        if (n.Transport != "tcp" && n.Kind != "hysteria2")
        {
            var transport = Map("type",n.Transport);
            if (n.Transport == "grpc") transport["service_name"] = Text(n.Options,"serviceName");
            else
            {
                transport["path"] = Text(n.Options,"path","/");
                string host = Text(n.Options,"host");
                if (host.Length != 0)
                {
                    if (n.Transport == "ws") transport["headers"] = Map("Host",host);
                    else transport["host"] = host;
                }
            }
            outbound["transport"] = transport;
        }
        var inbound = tun
            ? SingTunnelInbound()
            : Map("type","mixed","listen","127.0.0.1","listen_port",10809);
        var config = Map("inbounds",new[]{inbound},"outbounds",new[]{outbound});
        if (tun) config["route"] = Map("auto_detect_interface",true);
        return config;
    }

    private static Dictionary<string,object> SingTunnelInbound()
    {
        return Map("type","tun","interface_name","V2CrackPC-sing-box","address",new[]{"172.22.79.1/30","fd00:22:79::1/126"},
            "auto_route",true,"strict_route",true);
    }

    private static void Optional(Dictionary<string,object> target,string key,Node node,string option)
    {
        string value = Text(node.Options,option);
        if (value.Length != 0) target[key] = value;
    }

    private static void ApplyTlsCertPinning(Dictionary<string,object> tls, Node n)
    {
        string pin = Text(n.Options, "pcs");
        if (pin.Length == 0) pin = Text(n.Options, "pinSHA256");
        if (pin.Length != 0)
        {
            string normalized = pin.Trim();
            if (normalized.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) normalized = normalized.Substring(7);
            normalized = normalized.Replace(":", "").Trim().ToLowerInvariant();
            if (!Regex.IsMatch(normalized, @"^[0-9a-f]{64}$"))
                throw new InvalidOperationException("Некорректный отпечаток сертификата SHA-256.");
            tls["pinnedPeerCertSha256"] = normalized;
        }
        Optional(tls, "verifyPeerCertByName", n, "vcn");
    }

    private static void AddAlpn(Dictionary<string,object> target,Node node)
    {
        var values = SplitList(Text(node.Options,"alpn"));
        if (values.Length != 0) target["alpn"] = values;
    }

    private static string[] SplitList(string value)
    {
        return value.Split(',').Select(item => item.Trim()).Where(item => item.Length != 0).ToArray();
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return result;
        string text = query[0] == '?' ? query.Substring(1) : query;
        foreach (string part in text.Split('&'))
        {
            if (part.Length == 0) continue;
            int eq = part.IndexOf('=');
            string rawKey = eq < 0 ? part : part.Substring(0, eq);
            string rawValue = eq < 0 ? "" : part.Substring(eq + 1);
            string key = Uri.UnescapeDataString(rawKey);
            if (key.Length == 0) continue;
            string value = Uri.UnescapeDataString(rawValue);
            string existing;
            result[key] = result.TryGetValue(key, out existing) ? existing + "," + value : value;
        }
        return result;
    }

    private static string QueryValue(Dictionary<string, string> query, string key)
    {
        string value;
        return query.TryGetValue(key, out value) ? value : null;
    }

    private static int Port(string value)
    {
        int port;
        if (!int.TryParse(value,out port) || port < 1 || port > 65535) throw new FormatException();
        return port;
    }

    private static string Decode(string input)
    {
        string value = new string(input.Where(c => !char.IsWhiteSpace(c)).ToArray()).Replace('-','+').Replace('_','/');
        return Encoding.UTF8.GetString(Convert.FromBase64String(value.PadRight((value.Length+3)/4*4,'=')));
    }

    private static string Text(Dictionary<string,object> source,string key,string fallback = "")
    {
        object value;
        if (!source.TryGetValue(key,out value)) return fallback;
        return string.IsNullOrEmpty(Convert.ToString(value,CultureInfo.InvariantCulture)) ? fallback : Convert.ToString(value,CultureInfo.InvariantCulture);
    }

    private static Dictionary<string,object> Map(params object[] entries)
    {
        var result = new Dictionary<string,object>();
        for (int i = 0; i < entries.Length; i += 2) result.Add((string)entries[i],entries[i+1]);
        return result;
    }

    private sealed class Node
    {
        public string Kind, Name, Host, Secret;
        public string Transport = "tcp", Security = "none";
        public int Port;
        public readonly Dictionary<string,object> Options = new Dictionary<string,object>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class Profile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Kind { get; set; }
        public string Source { get; set; }
        public string Subscription { get; set; }
        public string GroupId { get; set; }
        public int? SubscriptionOrder { get; set; }
        public bool Pinned { get; set; }
        
    }

    public sealed class ProfileGroup
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Url { get; set; }
        public bool Pinned { get; set; }
        public long? Upload { get; set; }
        public long? Download { get; set; }
        public long? Total { get; set; }
        public long? Expire { get; set; }
        public int? UpdateIntervalHours { get; set; }
        public string LastUpdatedUtc { get; set; }
    }

    internal sealed class DownloadedSubscription
    {
        public string Body;
        public string Title;
        public long? Upload, Download, Total, Expire;
        public int? UpdateIntervalHours;
    }

    public sealed class ExportedProfile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Kind { get; set; }
        public string Source { get; set; }
    }

    public sealed class Catalog
    {
        public List<Profile> Profiles { get; set; }
        public List<ProfileGroup> Groups { get; set; }
    }

    public sealed class PingResult
    {
        public string Id { get; set; }
        public string Status { get; set; }
        public string Method { get; set; }
        public string Core { get; set; }
        public string Fingerprint { get; set; }
        public int Milliseconds { get; set; }
    }

    public sealed class ImportResult
    {
        public int RelayAdded { get; set; }
        public int Added { get; set; }
        public int Skipped { get; set; }
        public int Duplicate { get; set; }
        public string Group { get; set; }
    }
}
