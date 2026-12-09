using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class CoreTrafficMonitor
{
    private readonly bool xray;
    private readonly string inboundTag;
    private readonly string token;
    private readonly Uri endpoint;
    private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
    private readonly Stopwatch elapsed = new Stopwatch();
    private readonly Action<Sample> publish;
    private Task polling;
    private long received, sent;
    private double lastRead;

    public CoreTrafficMonitor(Dictionary<string,object> config, Dictionary<string,object> inbound, bool xray, int proxyPort, Action<Sample> publish)
    {
        this.xray = xray;
        this.publish = publish;
        int port;
        do
        {
            var reservation = new TcpListener(IPAddress.Loopback,0);
            reservation.Start();
            try { port = ((IPEndPoint)reservation.LocalEndpoint).Port; }
            finally { reservation.Stop(); }
        }
        while (port == proxyPort);
        var address = "127.0.0.1:" + port;
        if (xray)
        {
            object tag;
            inboundTag = inbound.TryGetValue("tag",out tag) ? tag as string : null;
            if (string.IsNullOrEmpty(inboundTag))
            {
                inboundTag = "v2crack-traffic-" + Guid.NewGuid().ToString("N");
                inbound["tag"] = inboundTag;
            }
            Section(config,"stats");
            var policy = Section(Section(config,"policy"),"system");
            policy["statsInboundUplink"] = true;
            policy["statsInboundDownlink"] = true;
            Section(config,"metrics")["listen"] = address;
        }
        else
        {
            token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            var clash = Section(Section(config,"experimental"),"clash_api");
            clash["external_controller"] = address;
            clash["secret"] = token;
        }
        endpoint = new Uri("http://" + address + (xray ? "/debug/vars" : "/connections"));
    }

    private static Dictionary<string,object> Section(Dictionary<string,object> parent,string key)
    {
        object entry;
        var child = parent.TryGetValue(key,out entry) ? entry as Dictionary<string,object> : null;
        if (child != null) return child;
        child = new Dictionary<string,object>();
        parent[key] = child;
        return child;
    }

    private static Dictionary<string,object> ReadSection(Dictionary<string,object> parent,string key)
    {
        object entry;
        return parent != null && parent.TryGetValue(key,out entry) ? entry as Dictionary<string,object> : null;
    }

    private static long ReadCount(Dictionary<string,object> source,string key)
    {
        long count;
        object value;
        return source.TryGetValue(key,out value) && long.TryParse(Convert.ToString(value),out count) ? count : 0;
    }

    internal Sample Parse(string text)
    {
        var root = json.DeserializeObject(text) as Dictionary<string,object>;
        if (root == null) return null;
        if (!xray)
        {
            if (!root.ContainsKey("downloadTotal") || !root.ContainsKey("uploadTotal")) return null;
            return new Sample { Received = ReadCount(root,"downloadTotal"), Sent = ReadCount(root,"uploadTotal") };
        }
        var inbounds = ReadSection(ReadSection(root,"stats"),"inbound");
        if (inbounds == null) return null;
        var inbound = ReadSection(inbounds,inboundTag);
        return inbound == null ? new Sample() : new Sample { Received = ReadCount(inbound,"downlink"), Sent = ReadCount(inbound,"uplink") };
    }

    private HttpWebRequest Request()
    {
        var request = (HttpWebRequest)WebRequest.Create(endpoint);
        request.Proxy = null;
        request.AllowAutoRedirect = false;
        // The loopback collector must never send credentials beyond the local core.
        if (token != null) request.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
        return request;
    }

    public void Start()
    {
        elapsed.Start();
        polling = Poll();
    }

    private async Task Poll()
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var request = Request();
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token))
                using (deadline.Token.Register(request.Abort))
                {
                    deadline.CancelAfter(900);
                    try
                    {
                        using (var response = await request.GetResponseAsync())
                        using (var reader = new StreamReader(response.GetResponseStream()))
                        {
                            var sample = Parse(await reader.ReadToEndAsync());
                            if (!cancellation.IsCancellationRequested && sample != null) Update(sample,false);
                        }
                    }
                    catch (WebException) {}
                    catch (IOException) {}
                    catch (ArgumentException) {}
                    catch (InvalidOperationException) {}
                }
                await Task.Delay(1000,cancellation.Token);
            }
        }
        catch (OperationCanceledException) {}
    }

    private void Update(Sample sample, bool final)
    {
        double now = elapsed.Elapsed.TotalSeconds;
        double seconds = now-lastRead;
        sample.Received = Math.Max(received,sample.Received);
        sample.Sent = Math.Max(sent,sample.Sent);
        if (!final && seconds >= .1)
        {
            sample.DownloadRate = (sample.Received-received)/seconds;
            sample.UploadRate = (sample.Sent-sent)/seconds;
        }
        received = sample.Received;
        sent = sample.Sent;
        lastRead = now;
        if (publish != null) publish(sample);
    }

    public void Stop(bool readFinal)
    {
        cancellation.Cancel();
        if (polling == null)
        {
            cancellation.Dispose();
            return;
        }
        var final = new Sample { Received = received, Sent = sent };
        if (readFinal)
        {
            var request = Request();
            request.Timeout = 400;
            request.ReadWriteTimeout = 400;
            try
            {
                using (var response = request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream()))
                    final = Parse(reader.ReadToEnd()) ?? final;
            }
            catch (WebException) {}
            catch (IOException) {}
            catch (ArgumentException) {}
            catch (InvalidOperationException) {}
        }
        Update(final,true);
        polling.ContinueWith(_ => cancellation.Dispose(),TaskScheduler.Default);
    }

    public sealed class Sample
    {
        public long Received { get; set; }
        public long Sent { get; set; }
        public double DownloadRate { get; set; }
        public double UploadRate { get; set; }
    }
}
