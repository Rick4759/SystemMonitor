using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace SystemMonitor
{
    sealed class InternetTarget
    {
        public Uri Download, Upload;
        public string Label;
    }

    sealed class InternetMeasurement
    {
        public long Bytes;
        public double Seconds;
        public double? RttMs, MinRttMs;
        public long? Retransmitted;
        public int Requests, FailedRequests;
        public double? JitterMs;
        public bool Interrupted, ReceiverCount;
        public double Mbps { get { return Bytes * 8d / Seconds / 1000000; } }
    }

    sealed class InternetSample
    {
        public long PhaseStarted, Timestamp;
        public bool Upload;
        public double Mbps;
        public double? RttMs;
    }

    static class InternetSpeedTest
    {
        const string UserAgent = "SystemMonitor/1.1";
        const string Protocol = "net.measurementlab.ndt.v7";
        const string LocateEndpoint = "https://locate.measurementlab.net/v2/nearest/ndt/ndt7";
        const int MaxText = 64 * 1024;

        public static async Task<InternetTarget[]> Locate(CancellationToken token)
        {
            if (ServicePointManager.SecurityProtocol != 0)
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(LocateEndpoint);
            request.UserAgent = UserAgent;
            request.Accept = "application/json";
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                using (timeout.Token.Register(request.Abort))
                {
                    try
                    {
                        using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                        {
                            if (response.StatusCode == HttpStatusCode.NoContent)
                                throw new IOException("M-Labに空いている測定サーバーがありません。");
                            using (var stream = response.GetResponseStream())
                            using (var buffer = new MemoryStream())
                            {
                                var chunk = new byte[8192];
                                int count;
                                while ((count = await stream.ReadAsync(chunk, 0, chunk.Length, timeout.Token).ConfigureAwait(false)) > 0)
                                {
                                    if (buffer.Length + count > 256 * 1024) throw new IOException("サーバー一覧の応答が大きすぎます。");
                                    buffer.Write(chunk, 0, count);
                                }
                                return ParseTargets(Encoding.UTF8.GetString(buffer.ToArray()));
                            }
                        }
                    }
                    catch (WebException error)
                    {
                        token.ThrowIfCancellationRequested();
                        using (var response = error.Response as HttpWebResponse)
                            if (response != null && (int)response.StatusCode == 429)
                                throw new IOException("M-Labの測定回数の上限に達しました。時間をおいて再試行してください。", error);
                        throw new IOException(timeout.IsCancellationRequested ? "測定サーバーの検索が時間切れになりました。"
                            : "M-Labの測定サーバーを検索できませんでした。", error);
                    }
                    catch (OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new IOException("測定サーバーの検索が時間切れになりました。");
                    }
                }
            }
        }

        internal static InternetTarget[] ParseTargets(string json)
        {
            var root = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
            var rows = Get(root, "results") as object[];
            var targets = new List<InternetTarget>();
            if (rows != null)
            {
                foreach (var row in rows.OfType<Dictionary<string, object>>())
                {
                    var urls = Get(row, "urls") as Dictionary<string, object>;
                    Uri down = ServiceUrl(urls, "/ndt/v7/download");
                    Uri up = ServiceUrl(urls, "/ndt/v7/upload");
                    if (down == null || up == null) continue;
                    var location = Get(row, "location") as Dictionary<string, object>;
                    string city = Get(location, "city") as string;
                    string country = Get(location, "country") as string;
                    targets.Add(new InternetTarget { Download = down, Upload = up,
                        Label = string.IsNullOrWhiteSpace(city) ? down.Host : (city + " " + country).Trim() });
                }
            }
            if (targets.Count == 0) throw new IOException("M-Labから利用可能な測定サーバーを取得できませんでした。");
            return targets.ToArray();
        }

        static Uri ServiceUrl(Dictionary<string, object> urls, string path)
        {
            Uri result;
            return Uri.TryCreate(Get(urls, "wss://" + path) as string, UriKind.Absolute, out result) &&
                result.Scheme == "wss" && result.Port == 443 && result.UserInfo.Length == 0 &&
                (result.Host.EndsWith(".measurement-lab.org", StringComparison.OrdinalIgnoreCase) ||
                 result.Host.EndsWith(".measurementlab.net", StringComparison.OrdinalIgnoreCase)) &&
                result.AbsolutePath == path ? result : null;
        }

        public static async Task<InternetMeasurement> Run(Uri endpoint, bool upload, IProgress<InternetSample> progress, CancellationToken token)
        {
            using (var socket = new ClientWebSocket())
            {
                socket.Options.AddSubProtocol(Protocol);
                // .NET Framework reserves User-Agent on WebSocket requests. Identify the client in NDT7 metadata.
                var url = new UriBuilder(endpoint);
                url.Query = (endpoint.Query.Length == 0 ? "" : endpoint.Query.Substring(1) + "&") +
                    "client_name=SystemMonitor&client_version=1.1";
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(8));
                    try { await socket.ConnectAsync(url.Uri, connect.Token).ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        token.ThrowIfCancellationRequested();
                        if (error is WebSocketException || connect.IsCancellationRequested)
                            throw new IOException("M-Labの測定サーバーに接続できませんでした。", error);
                        throw;
                    }
                }
                if (!string.Equals(socket.SubProtocol, Protocol, StringComparison.Ordinal))
                    throw new IOException("サーバーはNDT7プロトコルを選択しませんでした。");
                return await Measure(socket, upload, progress, token).ConfigureAwait(false);
            }
        }

        internal static async Task<InternetMeasurement> Measure(WebSocket socket, bool upload,
            IProgress<InternetSample> progress, CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            var feed = new LiveFeed(upload, progress);
            var reading = new Receiver(feed);
            long sent = 0;
            double sendSeconds = 0;
            bool interrupted = false;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var sampleStop = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(13));
                var sampling = feed.KeepSampling(sampleStop.Token);
                var receive = Receive(socket, reading, clock, upload, deadline.Token);
                try
                {
                    if (upload)
                    {
                        var payload = new byte[128 * 1024];
                        using (var random = RandomNumberGenerator.Create()) random.GetBytes(payload);
                        int size = 8192;
                        while (clock.Elapsed.TotalSeconds < 10 && socket.State == WebSocketState.Open && !receive.IsCompleted)
                        {
                            await socket.SendAsync(new ArraySegment<byte>(payload, 0, size),
                                WebSocketMessageType.Binary, true, deadline.Token).ConfigureAwait(false);
                            sent += size;
                            feed.AddBytes(size);
                            sendSeconds = clock.Elapsed.TotalSeconds;
                            if (size < payload.Length && sent >= size * 16L) size *= 2;
                        }
                        await CloseOutput(socket, deadline.Token).ConfigureAwait(false);
                    }
                    await receive.ConfigureAwait(false);
                    if (!upload) await CloseOutput(socket, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    if (!(error is WebSocketException || error is IOException || error is OperationCanceledException ||
                          (error is InvalidOperationException && socket.State != WebSocketState.Open)))
                    {
                        deadline.Cancel();
                        sampleStop.Cancel();
                        throw;
                    }
                    interrupted = true;
                    deadline.Cancel();
                }
                if (interrupted)
                {
                    try { await receive.ConfigureAwait(false); }
                    catch (WebSocketException) { }
                    catch (IOException) { }
                    catch (OperationCanceledException) { }
                }
                sampleStop.Cancel();
                await sampling.ConfigureAwait(false);
                if (!token.IsCancellationRequested) feed.Flush();
            }
            token.ThrowIfCancellationRequested();
            bool receiverCount = !upload || (reading.AppBytes > 0 && reading.AppSeconds > 0);
            long bytes = !upload ? reading.BinaryBytes : receiverCount ? reading.AppBytes : sent;
            double seconds = !upload ? reading.BinarySeconds : receiverCount ? reading.AppSeconds : sendSeconds;
            if (bytes <= 0 || seconds <= 0) throw new IOException("有効な速度データを受信できませんでした。");
            return new InternetMeasurement { Bytes = bytes, Seconds = seconds, RttMs = reading.RttMs,
                MinRttMs = reading.MinRttMs, Retransmitted = upload ? null : reading.Retransmitted,
                ReceiverCount = receiverCount, Interrupted = interrupted || !reading.ClosedNormally };
        }

        static Task CloseOutput(WebSocket socket, CancellationToken token)
        {
            return socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived
                ? socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token) : Task.FromResult(0);
        }

        static async Task Receive(WebSocket socket, Receiver result, Stopwatch clock, bool upload, CancellationToken token)
        {
            var bytes = new byte[64 * 1024];
            using (var text = new MemoryStream())
            {
                while (true)
                {
                    var frame = await socket.ReceiveAsync(new ArraySegment<byte>(bytes), token).ConfigureAwait(false);
                    if (frame.MessageType == WebSocketMessageType.Close)
                    {
                        result.ClosedNormally = frame.CloseStatus == WebSocketCloseStatus.NormalClosure ||
                            frame.CloseStatus == WebSocketCloseStatus.Empty;
                        return;
                    }
                    if (frame.MessageType == WebSocketMessageType.Binary)
                    {
                        if (upload) throw new IOException("上り測定でサーバーから想定外のデータを受信しました。");
                        result.BinaryBytes += frame.Count;
                        result.Feed.AddBytes(frame.Count);
                        if (frame.Count > 0) result.BinarySeconds = clock.Elapsed.TotalSeconds;
                        continue;
                    }
                    if (text.Length + frame.Count > MaxText) throw new IOException("サーバーの測定データが大きすぎます。");
                    text.Write(bytes, 0, frame.Count);
                    if (!frame.EndOfMessage) continue;
                    result.Read(Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length));
                    text.SetLength(0);
                }
            }
        }

        sealed class Receiver
        {
            public readonly LiveFeed Feed;
            public long BinaryBytes, AppBytes;
            public double BinarySeconds, AppSeconds;
            public double? RttMs, MinRttMs;
            public long? Retransmitted;
            public bool ClosedNormally;

            public Receiver(LiveFeed feed) { Feed = feed; }

            public void Read(string json)
            {
                Dictionary<string, object> data;
                try { data = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>; }
                catch (ArgumentException) { return; }
                catch (InvalidOperationException) { return; }
                var app = Get(data, "AppInfo") as Dictionary<string, object>;
                var count = Number(app, "NumBytes");
                var elapsed = Number(app, "ElapsedTime");
                if (count > 0 && elapsed > 0 && elapsed / 1000000d >= AppSeconds)
                {
                    AppBytes = count.Value;
                    AppSeconds = elapsed.Value / 1000000d;
                }
                var tcp = Get(data, "TCPInfo") as Dictionary<string, object>;
                var rtt = Number(tcp, "RTT");
                if (rtt.HasValue && rtt.Value > 0)
                {
                    RttMs = rtt.Value / 1000d;
                    Feed.SetRtt(rtt.Value);
                }
                MinRttMs = Number(tcp, "MinRTT") / 1000d ?? MinRttMs;
                Retransmitted = Number(tcp, "BytesRetrans") ?? Retransmitted;
            }
        }

        internal sealed class LiveFeed
        {
            readonly IProgress<InternetSample> progress;
            readonly bool upload;
            readonly long started = Stopwatch.GetTimestamp();
            readonly object sync = new object();
            long bytes, rttMicros, rttAt, previousAt, previousBytes;

            public LiveFeed(bool upload, IProgress<InternetSample> progress)
            {
                this.upload = upload;
                this.progress = progress;
                previousAt = started;
            }

            public void AddBytes(int count) { Interlocked.Add(ref bytes, count); }

            public void SetRtt(long micros)
            {
                lock (sync) { rttMicros = micros; rttAt = Stopwatch.GetTimestamp(); }
            }

            public async Task KeepSampling(CancellationToken token)
            {
                if (progress == null) return;
                try
                {
                    while (true)
                    {
                        await Task.Delay(400, token).ConfigureAwait(false);
                        if (token.IsCancellationRequested) return;
                        Publish(0);
                    }
                }
                catch (OperationCanceledException) { }
            }

            public void Flush() { if (progress != null) Publish(.15); }

            void Publish(double minimumSeconds)
            {
                long total = Interlocked.Read(ref bytes);
                long current = Stopwatch.GetTimestamp();
                double interval = (current - previousAt) / (double)Stopwatch.Frequency;
                if (interval <= minimumSeconds || (previousAt == started && total == 0) ||
                    (minimumSeconds > 0 && total == previousBytes)) return;
                double? rtt;
                lock (sync) rtt = rttAt > 0 && (current - rttAt) / (double)Stopwatch.Frequency < 1.4
                    ? rttMicros / 1000d : (double?)null;
                progress.Report(new InternetSample { PhaseStarted = started, Timestamp = current, Upload = upload,
                    Mbps = (total - previousBytes) * 8d / interval / 1000000, RttMs = rtt });
                previousAt = current;
                previousBytes = total;
            }
        }

        static object Get(Dictionary<string, object> group, string key)
        {
            object result;
            return group != null && group.TryGetValue(key, out result) ? result : null;
        }

        static long? Number(Dictionary<string, object> group, string key)
        {
            long value;
            var raw = Get(group, key);
            return raw != null && long.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value) && value >= 0 ? value : (long?)null;
        }
    }
}
