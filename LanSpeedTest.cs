using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SystemMonitor
{
    sealed class SpeedMeasurement
    {
        public string Name;
        public long[] Buckets;
        public long? Retransmitted;
        public int Sent;
        public double[] Replies;
        public long Bytes { get { return Buckets == null ? 0 : Buckets.Sum(); } }
        public double AverageMbps { get { return Bytes * 8d / Buckets.Length / 1000000; } }
        public double PeakMbps { get { return Buckets.Max() * 8d / 1000000; } }
        public double? Jitter
        {
            get { return Replies.Length < 2 ? (double?)null :
                Replies.Skip(1).Select((value, i) => Math.Abs(value - Replies[i])).Average(); }
        }
    }

    static class LanSpeedTest
    {
        public const int Port = 52819, WarmupSeconds = 2, MinimumSeconds = 5, MaximumSeconds = 120, MaximumStreams = 8;
        const int Signature = 0x31534D53, Block = 128 * 1024, TcpInfo = unchecked((int)0xD8000027);
        const byte Download = 1, Upload = 2;
        const byte Ready = 0x41, Start = 0x42;
        static readonly byte[] Payload = CreatePayload();

        public static bool IsLanAddress(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] bytes = address.GetAddressBytes();
            return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168) || (bytes[0] == 169 && bytes[1] == 254);
        }

        public static async Task RunAsync(IPAddress source, IPAddress peer, uint code, int seconds, int count,
            IProgress<string> progress, IProgress<SpeedMeasurement> results, CancellationToken token)
        {
            if (!IsLanAddress(source) || !IsLanAddress(peer)) throw new ArgumentException("接続元と測定相手にはLAN内のIPv4アドレスを指定してください。");
            if (seconds < MinimumSeconds || seconds > MaximumSeconds || count < 1 || count > MaximumStreams)
                throw new ArgumentOutOfRangeException("seconds");
            if (code == 0) throw new ArgumentException("測定相手のペアリングコードを入力してください。");

            progress.Report("測定相手に接続しています…");
            // Connect and authenticate before collecting the unloaded UDP baseline.
            using (var check = Connect(source, peer, token))
            {
                using (var registration = token.Register(check.Close))
                {
                    var stream = check.GetStream();
                    var writer = new BinaryWriter(stream);
                    writer.Write(Signature);
                    writer.Write(code);
                    writer.Write((byte)0);
                    ReadReady(stream);
                }
            }
            progress.Report("無負荷時の遅延とロスを測定中…");
            var baseline = await Worker(() => Probe(source, peer, code, Stopwatch.GetTimestamp(), 0, 3, token)).ConfigureAwait(false);
            baseline.Name = "無負荷";
            results.Report(baseline);
            var down = await RunPhase(source, peer, code, seconds, count, Download, progress, token).ConfigureAwait(false);
            results.Report(down);
            var up = await RunPhase(source, peer, code, seconds, count, Upload, progress, token).ConfigureAwait(false);
            results.Report(up);
        }

        static async Task<SpeedMeasurement> RunPhase(IPAddress source, IPAddress peer, uint code, int seconds, int count,
            byte direction, IProgress<string> progress, CancellationToken outer)
        {
            string name = direction == Download ? "下り" : "上り";
            progress.Report(name + "のTCP接続を準備中…");
            var clients = new List<TcpClient>();
            using (var phase = CancellationTokenSource.CreateLinkedTokenSource(outer))
            using (var gate = new ManualResetEventSlim(false))
            {
                var token = phase.Token;
                var registrations = new List<CancellationTokenRegistration>();
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        var client = Connect(source, peer, token);
                        clients.Add(client);
                        registrations.Add(token.Register(client.Close));
                        var stream = client.GetStream();
                        var writer = new BinaryWriter(stream);
                        writer.Write(Signature);
                        writer.Write(code);
                        writer.Write(direction);
                        writer.Write(seconds);
                        ReadReady(stream);
                    }
                    long began = 0;
                    var flows = clients.Select(client => Worker(() => {
                        try
                        {
                            gate.Wait(token);
                            var stream = client.GetStream();
                            stream.WriteByte(Start);
                            if (direction == Download) return Receive(stream, seconds, began, token);
                            Send(stream, client.Client, seconds, token);
                            return ReadUploadResult(stream, seconds);
                        }
                        catch { phase.Cancel(); throw; }
                    })).ToArray();
                    var latency = Worker(() => { gate.Wait(token); return Probe(source, peer, code, began, WarmupSeconds, seconds, token); });
                    began = Stopwatch.GetTimestamp();
                    gate.Set();
                    using (var ticker = new Timer(state => {
                        double elapsed = (Stopwatch.GetTimestamp() - began) / (double)Stopwatch.Frequency - WarmupSeconds;
                        string step = elapsed < 0 ? "ウォームアップ中" : Math.Min(seconds, (int)elapsed) + " / " + seconds + " 秒";
                        if (!token.IsCancellationRequested) progress.Report(name + "を測定中  ·  " + step);
                    }, null, 0, 500))
                    {
                        await Task.WhenAll(flows.Cast<Task>().Concat(new Task[] { latency })).ConfigureAwait(false);
                    }
                    var result = latency.Result;
                    result.Name = name;
                    result.Buckets = new long[seconds];
                    long retrans = 0;
                    bool hasAllRetrans = true;
                    foreach (var flow in flows)
                    {
                        for (int second = 0; second < seconds; second++) result.Buckets[second] += flow.Result.Buckets[second];
                        if (flow.Result.Retransmitted.HasValue) retrans += flow.Result.Retransmitted.Value;
                        else hasAllRetrans = false;
                    }
                    if (hasAllRetrans) result.Retransmitted = retrans;
                    return result;
                }
                catch
                {
                    outer.ThrowIfCancellationRequested();
                    throw;
                }
                finally
                {
                    foreach (var registration in registrations) registration.Dispose();
                    foreach (var client in clients) client.Close();
                }
            }
        }

        public static Task<T> Worker<T>(Func<T> work)
        {
            return Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        static TcpClient Connect(IPAddress source, IPAddress peer, CancellationToken token)
        {
            var client = new TcpClient(new IPEndPoint(source, 0));
            try
            {
                var connect = client.ConnectAsync(peer, Port);
                var wait = ((IAsyncResult)connect).AsyncWaitHandle;
                int outcome = WaitHandle.WaitAny(new[] { wait, token.WaitHandle }, 3000);
                token.ThrowIfCancellationRequested();
                if (outcome == WaitHandle.WaitTimeout) throw new IOException("測定相手に接続できません。相手PCの待受とLANの接続を確認してください。");
                connect.GetAwaiter().GetResult();
                Configure(client);
                return client;
            }
            catch { client.Close(); throw; }
        }

        static void Configure(TcpClient client)
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 3500;
            client.SendTimeout = 3500;
        }

        static void ReadReady(Stream stream)
        {
            if (stream.ReadByte() != Ready) throw new IOException("測定相手が接続を受け付けませんでした。ペアリングコードと待受状態を確認してください。");
        }

        static byte[] CreatePayload()
        {
            var buffer = new byte[Block + sizeof(int)];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(buffer);
            Buffer.BlockCopy(BitConverter.GetBytes(Block), 0, buffer, 0, sizeof(int));
            return buffer;
        }

        static long ReadRetransmissions(Socket socket)
        {
            try
            {
                var data = new byte[88];
                if (socket.IOControl(TcpInfo, new byte[4], data) >= 72) return BitConverter.ToUInt32(data, 68);
            }
            catch (SocketException) { }
            catch (NotSupportedException) { }
            return -1;
        }

        static void Send(NetworkStream stream, Socket socket, int seconds, CancellationToken token)
        {
            long start = Stopwatch.GetTimestamp();
            long stop = start + (WarmupSeconds + seconds + 1L) * Stopwatch.Frequency;
            do
            {
                token.ThrowIfCancellationRequested();
                stream.Write(Payload, 0, Payload.Length);
            }
            while (Stopwatch.GetTimestamp() < stop);
            var writer = new BinaryWriter(stream);
            writer.Write(0);
            writer.Write(ReadRetransmissions(socket));
        }

        static SpeedMeasurement Receive(NetworkStream stream, int seconds, long start, CancellationToken token)
        {
            long first = start + WarmupSeconds * Stopwatch.Frequency;
            long last = first + seconds * Stopwatch.Frequency;
            long drainDeadline = last + 5 * Stopwatch.Frequency;
            var result = new SpeedMeasurement { Buckets = new long[seconds] };
            var buffer = new byte[Block];
            var reader = new BinaryReader(stream);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int size = reader.ReadInt32();
                if (size == 0)
                {
                    long value = reader.ReadInt64();
                    if (value >= 0 && value <= uint.MaxValue) result.Retransmitted = value;
                    if (Stopwatch.GetTimestamp() < last) throw new IOException("転送が設定時間より先に終了しました。");
                    return result;
                }
                if (size != Block) throw new IOException("測定相手から有効なテストデータを受信できませんでした。");
                int offset = 0;
                while (offset < size)
                {
                    int bytes = stream.Read(buffer, offset, size - offset);
                    if (bytes == 0) throw new IOException("転送中に接続が切れました。");
                    offset += bytes;
                    long now = Stopwatch.GetTimestamp();
                    if (now >= first && now < last) result.Buckets[(now - first) / Stopwatch.Frequency] += bytes;
                    if (now > drainDeadline) throw new IOException("測定終了後も受信が続いたため、テストを終了しました。");
                }
            }
        }

        static SpeedMeasurement ReadUploadResult(Stream stream, int seconds)
        {
            var reader = new BinaryReader(stream);
            if (reader.ReadInt32() != Signature) throw new IOException("測定相手から受信側の集計を受け取れませんでした。");
            var result = new SpeedMeasurement { Buckets = new long[seconds] };
            for (int i = 0; i < seconds; i++)
            {
                long bytes = reader.ReadInt64();
                if (bytes < 0 || bytes > 100L * 1024 * 1024 * 1024) throw new IOException("受信側の集計値が不正です。");
                result.Buckets[i] = bytes;
            }
            long retrans = reader.ReadInt64();
            if (retrans >= 0 && retrans <= uint.MaxValue) result.Retransmitted = retrans;
            return result;
        }

        static SpeedMeasurement Probe(IPAddress source, IPAddress peer, uint code, long start, int skip, int seconds, CancellationToken token)
        {
            long frequency = Stopwatch.Frequency;
            long interval = frequency / 10, timeout = frequency * 3 / 4;
            long next = start + skip * frequency, end = next + seconds * frequency;
            uint run = RandomCode();
            var sent = new List<long>();
            var received = new SortedDictionary<int, double>();
            var bytes = new byte[16];
            var response = new byte[64];
            Buffer.BlockCopy(BitConverter.GetBytes(Signature), 0, bytes, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(code), 0, bytes, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(run), 0, bytes, 8, 4);
            using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                socket.Bind(new IPEndPoint(source, 0));
                socket.Connect(new IPEndPoint(peer, Port));
                while (Stopwatch.GetTimestamp() < end + timeout)
                {
                    token.ThrowIfCancellationRequested();
                    long now = Stopwatch.GetTimestamp();
                    if (now >= next && now < end)
                    {
                        Buffer.BlockCopy(BitConverter.GetBytes(sent.Count), 0, bytes, 12, 4);
                        sent.Add(now);
                        try { socket.Send(bytes); }
                        catch (SocketException error) { if (error.SocketErrorCode != SocketError.ConnectionReset) throw; }
                        next = Math.Max(next + interval, now + interval / 2);
                    }
                    if (!socket.Poll(4000, SelectMode.SelectRead)) continue;
                    int size;
                    try { size = socket.Receive(response); }
                    catch (SocketException error)
                    {
                        if (error.SocketErrorCode == SocketError.ConnectionReset) continue;
                        throw;
                    }
                    if (size != bytes.Length || BitConverter.ToInt32(response, 0) != Signature ||
                        BitConverter.ToUInt32(response, 4) != code || BitConverter.ToUInt32(response, 8) != run) continue;
                    int sequence = BitConverter.ToInt32(response, 12);
                    if (sequence < 0 || sequence >= sent.Count || received.ContainsKey(sequence)) continue;
                    long delay = Stopwatch.GetTimestamp() - sent[sequence];
                    if (delay <= timeout) received[sequence] = delay * 1000d / frequency;
                }
            }
            return new SpeedMeasurement { Sent = sent.Count, Replies = received.Values.ToArray() };
        }

        static uint RandomCode()
        {
            var bytes = new byte[4];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            uint value = BitConverter.ToUInt32(bytes, 0);
            return value == 0 ? 1 : value;
        }

        public sealed class Host : IDisposable
        {
            readonly TcpListener listener;
            readonly UdpClient udp;
            readonly CancellationTokenSource stopping = new CancellationTokenSource();
            readonly CancellationToken stopToken;
            readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
            readonly object sync = new object();
            IPAddress paired;
            bool disposed;
            public readonly uint Code = RandomCode();
            public string Info { get; private set; }

            public Host(IPAddress address)
            {
                if (!IsLanAddress(address)) throw new ArgumentException("待受にはLAN内のIPv4アドレスを選択してください。");
                stopToken = stopping.Token;
                listener = new TcpListener(address, Port);
                udp = new UdpClient(AddressFamily.InterNetwork);
                try
                {
                    listener.ExclusiveAddressUse = true;
                    udp.ExclusiveAddressUse = true;
                    udp.Client.Bind(new IPEndPoint(address, Port));
                    listener.Start(MaximumStreams + 2);
                    Info = address + "  ·  TCP/UDP " + Port;
                    Task.Run((Func<Task>)Accept);
                    Task.Run((Func<Task>)Echo);
                }
                catch { Dispose(); throw; }
            }

            async Task Accept()
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException) { return; }
                    lock (sync)
                    {
                        if (disposed || clients.Count >= MaximumStreams + 1 ||
                            !IsLanAddress(((IPEndPoint)client.Client.RemoteEndPoint).Address)) { client.Close(); continue; }
                        clients.Add(client);
                    }
                    StartClient(client);
                }
            }

            void StartClient(TcpClient client)
            {
                Worker(() => { Serve(client); return true; });
            }

            void Serve(TcpClient client)
            {
                try
                {
                    var remote = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                    Configure(client);
                    var stream = client.GetStream();
                    var reader = new BinaryReader(stream);
                    if (reader.ReadInt32() != Signature || reader.ReadUInt32() != Code) return;
                    byte op = reader.ReadByte();
                    lock (sync)
                    {
                        if (paired != null && !remote.Equals(paired)) return;
                        if (op == 0) paired = remote;
                        else if (paired == null) return;
                    }
                    if (op == 0) { stream.WriteByte(Ready); return; }
                    if (op != Download && op != Upload) return;
                    int seconds = reader.ReadInt32();
                    if (seconds < MinimumSeconds || seconds > MaximumSeconds) return;
                    stream.WriteByte(Ready);
                    client.ReceiveTimeout = 8000;
                    if (reader.ReadByte() != Start) return;
                    client.ReceiveTimeout = 3500;
                    if (op == Download) Send(stream, client.Client, seconds, stopToken);
                    else
                    {
                        var result = Receive(stream, seconds, Stopwatch.GetTimestamp(), stopToken);
                        var writer = new BinaryWriter(stream);
                        writer.Write(Signature);
                        foreach (long bytes in result.Buckets) writer.Write(bytes);
                        writer.Write(result.Retransmitted.GetValueOrDefault(-1));
                    }
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                finally
                {
                    client.Close();
                    lock (sync)
                    {
                        clients.Remove(client);
                        if (disposed && clients.Count == 0) stopping.Dispose();
                    }
                }
            }

            async Task Echo()
            {
                while (true)
                {
                    try
                    {
                        var packet = await udp.ReceiveAsync().ConfigureAwait(false);
                        if (packet.Buffer.Length != 16 || BitConverter.ToInt32(packet.Buffer, 0) != Signature ||
                            BitConverter.ToUInt32(packet.Buffer, 4) != Code) continue;
                        lock (sync) { if (paired == null || !packet.RemoteEndPoint.Address.Equals(paired)) continue; }
                        await udp.SendAsync(packet.Buffer, packet.Buffer.Length, packet.RemoteEndPoint).ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException) { lock (sync) { if (disposed) return; } }
                }
            }

            public void Dispose()
            {
                lock (sync)
                {
                    if (disposed) return;
                    disposed = true;
                    stopping.Cancel();
                    listener.Stop();
                    udp.Close();
                    foreach (var client in clients) client.Close();
                    if (clients.Count == 0) stopping.Dispose();
                }
            }
        }
    }
}
