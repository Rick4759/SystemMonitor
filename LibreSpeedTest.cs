using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Cache;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace SystemMonitor
{
    sealed class LibreServer
    {
        public string Name;
        public Uri Download, Upload, Ping;
        public override string ToString() { return Name; }
    }

    static class LibreSpeedTest
    {
        const string DirectoryUrl = "https://librespeed.org/backend-servers/servers.php";
        const int WindowSeconds = 10, Streams = 2, Kib = 1024;
        static readonly byte[] Payload = CreatePayload();

        public static async Task<LibreServer[]> Discover(CancellationToken token)
        {
            return await LanSpeedTest.Worker(() => {
                try
                {
                    var request = Request(new Uri(DirectoryUrl), 8000);
                    request.Accept = "application/json";
                    using (token.Register(request.Abort))
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var stream = response.GetResponseStream())
                    using (var buffer = new MemoryStream())
                    {
                        var chunk = new byte[8192];
                        int count;
                        while ((count = stream.Read(chunk, 0, chunk.Length)) > 0)
                        {
                            if (buffer.Length + count > 256 * Kib) throw new IOException("サーバー一覧が大きすぎます。");
                            buffer.Write(chunk, 0, count);
                        }
                        return ParseDirectory(Encoding.UTF8.GetString(buffer.ToArray()));
                    }
                }
                catch (WebException error)
                {
                    token.ThrowIfCancellationRequested();
                    if (error.Response != null) error.Response.Dispose();
                    throw new IOException("LibreSpeedの公開サーバー一覧を取得できませんでした。", error);
                }
            }).ConfigureAwait(false);
        }

        internal static LibreServer[] ParseDirectory(string json)
        {
            var input = new JavaScriptSerializer { MaxJsonLength = 256 * Kib }.DeserializeObject(json) as object[];
            if (input == null) throw new IOException("LibreSpeedのサーバー一覧の形式を認識できませんでした。");
            var servers = new List<LibreServer>();
            foreach (var row in input.OfType<Dictionary<string, object>>())
            {
                string name = Text(row, "name"), origin = Text(row, "server");
                if (origin.StartsWith("//", StringComparison.Ordinal)) origin = "https:" + origin;
                Uri baseUrl;
                if (string.IsNullOrWhiteSpace(name) || !Uri.TryCreate(origin.TrimEnd('/') + "/", UriKind.Absolute, out baseUrl) ||
                    baseUrl.Scheme != Uri.UriSchemeHttps || baseUrl.UserInfo.Length != 0 ||
                    baseUrl.Query.Length != 0 || baseUrl.Fragment.Length != 0) continue;
                Uri down = Resolve(baseUrl, Text(row, "dlURL"));
                Uri up = Resolve(baseUrl, Text(row, "ulURL"));
                Uri ping = Resolve(baseUrl, Text(row, "pingURL"));
                if (down != null && up != null && ping != null)
                    servers.Add(new LibreServer { Name = name, Download = down, Upload = up, Ping = ping });
            }
            if (servers.Count == 0) throw new IOException("測定に使えるLibreSpeedのHTTPSサーバーがありません。");
            string region = RegionInfo.CurrentRegion.EnglishName;
            return servers.OrderByDescending(server => server.Name.IndexOf(region, StringComparison.OrdinalIgnoreCase) >= 0)
                .ThenBy(server => server.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        static string Text(Dictionary<string, object> data, string key)
        {
            object value;
            return data.TryGetValue(key, out value) ? value as string ?? "" : "";
        }

        static Uri Resolve(Uri owner, string path)
        {
            Uri url;
            return path.Length > 0 && Uri.TryCreate(owner, path, out url) && url.Scheme == owner.Scheme &&
                url.Host == owner.Host && url.Port == owner.Port && url.UserInfo.Length == 0 && url.Fragment.Length == 0 ? url : null;
        }

        static HttpWebRequest Request(Uri url, int timeout)
        {
            if (ServicePointManager.SecurityProtocol != 0)
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "SystemMonitor/1.1";
            request.AllowAutoRedirect = false;
            request.CachePolicy = new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
            request.Timeout = timeout;
            request.ReadWriteTimeout = timeout;
            request.ServicePoint.ConnectionLimit = Math.Max(request.ServicePoint.ConnectionLimit, Streams + 1);
            return request;
        }

        static Uri Uncached(Uri url, string extra = "")
        {
            var builder = new UriBuilder(url);
            string query = url.Query.TrimStart('?');
            builder.Query = (query.Length == 0 ? "" : query + "&") + "r=" + Guid.NewGuid().ToString("N") + extra;
            return builder.Uri;
        }

        public static async Task<InternetMeasurement> Run(LibreServer server, bool upload,
            IProgress<InternetSample> progress, CancellationToken token)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var rate = new InternetSpeedTest.LiveFeed(upload, progress);
                var result = new Transfer();
                var latency = new List<double>();
                int probes = 0;
                var clock = Stopwatch.StartNew();
                deadline.CancelAfter(TimeSpan.FromSeconds(WindowSeconds));
                var sampling = rate.KeepSampling(deadline.Token);
                var flows = Enumerable.Range(0, Streams).Select(index => LanSpeedTest.Worker(() => {
                    try
                    {
                        if (upload) Send(server.Upload, rate, result, deadline.Token);
                        else Receive(server.Download, rate, result, deadline.Token);
                    }
                    catch (Exception error)
                    {
                        if (!deadline.IsCancellationRequested) result.RecordError(error);
                        if (!deadline.IsCancellationRequested) deadline.Cancel();
                    }
                    return true;
                })).ToArray();
                var ping = LanSpeedTest.Worker(() => {
                    while (!deadline.IsCancellationRequested)
                    {
                        try
                        {
                            long elapsed = Ping(server.Ping, deadline.Token);
                            if (deadline.IsCancellationRequested) break;
                            probes++;
                            latency.Add(elapsed / 1000d);
                            rate.SetRtt(elapsed);
                        }
                        catch (WebException error)
                        {
                            if (error.Response != null) error.Response.Dispose();
                            if (!deadline.IsCancellationRequested) probes++;
                        }
                        catch (IOException) { if (!deadline.IsCancellationRequested) probes++; }
                        deadline.Token.WaitHandle.WaitOne(350);
                    }
                    return true;
                });
                await Task.WhenAll(flows.Cast<Task>().Concat(new[] { (Task)ping, sampling })).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                rate.Flush();
                long confirmed = Interlocked.Read(ref result.Bytes);
                if (confirmed == 0) throw new IOException("測定データを転送できませんでした。別のLibreSpeedサーバーを選択してください。");
                double duration = result.FailedAt.HasValue
                    ? Math.Min(WindowSeconds, (result.FailedAt.Value - result.Started) / (double)Stopwatch.Frequency)
                    : Math.Min(WindowSeconds, clock.Elapsed.TotalSeconds);
                return new InternetMeasurement { Bytes = confirmed, Seconds = Math.Max(.05, duration),
                    ReceiverCount = !upload, Interrupted = result.FailedAt.HasValue,
                    RttMs = latency.Count > 0 ? latency.Average() : (double?)null,
                    MinRttMs = latency.Count > 0 ? latency.Min() : (double?)null,
                    Requests = probes, FailedRequests = probes - latency.Count,
                    JitterMs = latency.Count < 2 ? (double?)null : latency.Skip(1).Select((value, index) => Math.Abs(value - latency[index])).Average() };
            }
        }

        sealed class Transfer
        {
            public readonly long Started = Stopwatch.GetTimestamp();
            public long Bytes;
            long failed;
            public long? FailedAt { get { long ticks = Interlocked.Read(ref failed); return ticks == 0 ? (long?)null : ticks; } }
            public void RecordError(Exception error)
            {
                var web = error as WebException;
                if (web != null && web.Response != null) web.Response.Dispose();
                Interlocked.CompareExchange(ref failed, Stopwatch.GetTimestamp(), 0);
            }
        }

        static void Receive(Uri endpoint, InternetSpeedTest.LiveFeed rate, Transfer result, CancellationToken token)
        {
            var buffer = new byte[64 * Kib];
            while (!token.IsCancellationRequested)
            {
                var request = Request(Uncached(endpoint, "&ckSize=16"), 4000);
                using (token.Register(request.Abort))
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var stream = response.GetResponseStream())
                {
                    if (response.StatusCode != HttpStatusCode.OK ||
                        response.ContentType.IndexOf("application/octet-stream", StringComparison.OrdinalIgnoreCase) < 0)
                        throw new IOException("LibreSpeedのダウンロード応答が想定外でした。");
                    int count;
                    bool received = false;
                    while (!token.IsCancellationRequested && (count = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (token.IsCancellationRequested) break;
                        received = true;
                        rate.AddBytes(count);
                        Interlocked.Add(ref result.Bytes, count);
                    }
                    if (!received && !token.IsCancellationRequested) throw new IOException("ダウンロード応答が空でした。");
                }
            }
        }

        static void Send(Uri endpoint, InternetSpeedTest.LiveFeed rate, Transfer result, CancellationToken token)
        {
            int block = 256 * Kib;
            while (!token.IsCancellationRequested)
            {
                var elapsed = Stopwatch.StartNew();
                var request = Request(Uncached(endpoint), 5000);
                request.Method = "POST";
                request.ContentType = "application/octet-stream";
                request.ContentLength = block;
                request.AllowWriteStreamBuffering = false;
                request.ServicePoint.Expect100Continue = false;
                using (token.Register(request.Abort))
                {
                    using (var stream = request.GetRequestStream())
                        for (int offset = 0; offset < block; offset += 32 * Kib)
                        {
                            token.ThrowIfCancellationRequested();
                            stream.Write(Payload, offset, 32 * Kib);
                            rate.AddBytes(32 * Kib);
                        }
                    using (var response = (HttpWebResponse)request.GetResponse()) ReadEmpty(response);
                    if (!token.IsCancellationRequested) Interlocked.Add(ref result.Bytes, block);
                }
                if (elapsed.ElapsedMilliseconds < 375 && block < Payload.Length) block *= 2;
            }
        }

        static long Ping(Uri endpoint, CancellationToken token)
        {
            var request = Request(Uncached(endpoint), 1200);
            var timer = Stopwatch.StartNew();
            using (token.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse()) ReadEmpty(response);
            return Math.Max(1, (long)(timer.Elapsed.TotalMilliseconds * 1000));
        }

        static void ReadEmpty(HttpWebResponse response)
        {
            if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.NoContent)
                throw new IOException("LibreSpeedの応答が想定外でした。");
            using (var stream = response.GetResponseStream())
                if (stream.ReadByte() != -1) throw new IOException("LibreSpeedの空応答にデータが含まれています。");
        }

        static byte[] CreatePayload()
        {
            var bytes = new byte[4 * 1024 * Kib];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return bytes;
        }
    }
}
