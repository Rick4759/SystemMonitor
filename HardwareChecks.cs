using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SystemMonitor
{
    enum CheckState { Passed, Failed, Attention, Unavailable, Cancelled }

    sealed class CheckResult
    {
        public readonly string Target, Detail;
        public readonly CheckState State;

        public CheckResult(string target, CheckState state, string detail)
        {
            Target = target;
            State = state;
            Detail = detail;
        }
    }

    sealed class HardwareCheck
    {
        public readonly string Name;
        public readonly Action<string, CancellationToken, Action<CheckResult>> Test;

        HardwareCheck(string name, Action<string, CancellationToken, Action<CheckResult>> test)
        {
            Name = name;
            Test = test;
        }

        public static readonly HardwareCheck[] Available = {
            new HardwareCheck("CPU", (path, token, report) => report(TestCpu(token))),
            new HardwareCheck("メモリ", (path, token, report) => report(TestRam(token))),
            new HardwareCheck("GPU", (path, token, report) => GraphicsCheck.Run(token, report)),
            new HardwareCheck("ストレージ読み書き", (path, token, report) => report(StorageCheck.Run(path, token))),
            new HardwareCheck("物理ディスクの健康状態", (path, token, report) => ReadDiskHealth(token, report)),
            new HardwareCheck("ネットワーク", (path, token, report) => TestNetwork(token, report)),
            new HardwareCheck("ハードウェアエラーログ", (path, token, report) => report(ReadHardwareLog(token)))
        };

        public void Run(string folder, CancellationToken token, Action<CheckResult> report)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                Test(folder, token, report);
            }
            catch (OperationCanceledException)
            {
                report(new CheckResult(Name, CheckState.Cancelled, "ユーザーが中止しました。"));
            }
            catch (Exception error)
            {
                report(new CheckResult(Name, CheckState.Unavailable, error.GetBaseException().Message));
            }
        }

        static CheckResult TestCpu(CancellationToken token)
        {
            const string expected = "CDC76E5C9914FB9281A1C7E284D73E67F1809A48A497200E046D39CCC7112CD0";
            var input = new byte[1000000];
            for (int i = 0; i < input.Length; i++) input[i] = (byte)'a';
            int workers = Math.Min(Environment.ProcessorCount, 32);
            var mismatches = new ConcurrentBag<int>();
            int rounds = 0;
            var elapsed = Stopwatch.StartNew();
            Parallel.For(0, workers, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers }, worker =>
            {
                using (var hash = new SHA256Managed())
                {
                    do
                    {
                        token.ThrowIfCancellationRequested();
                        string computed = BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "");
                        if (!StringComparer.Ordinal.Equals(computed, expected)) { mismatches.Add(worker); return; }
                        Interlocked.Increment(ref rounds);
                    }
                    while (elapsed.ElapsedMilliseconds < 1800);
                }
            });
            bool pass = mismatches.IsEmpty;
            return new CheckResult("CPU", pass ? CheckState.Passed : CheckState.Failed, pass
                ? string.Format("SHA-256の既知の正解と {0:N0} 回一致しました。並列タスク {1} 個、{2:0.0} 秒。", rounds, workers, elapsed.Elapsed.TotalSeconds)
                : string.Format("SHA-256の計算結果が {0} 個の並列タスクで既知の正解と一致しませんでした。", mismatches.Count));
        }

        static CheckResult TestRam(CancellationToken token)
        {
            const int bytes = 128 * 1024 * 1024;
            const int chunk = 128 * 1024;
            var memory = new uint[bytes / sizeof(uint)];
            for (int pass = 0; pass < 4; pass++)
            {
                for (int offset = 0; offset < memory.Length; offset += chunk)
                {
                    token.ThrowIfCancellationRequested();
                    for (int i = offset; i < offset + chunk; i++) memory[i] = MemoryPattern(i, pass);
                }
                for (int offset = 0; offset < memory.Length; offset += chunk)
                {
                    token.ThrowIfCancellationRequested();
                    for (int i = offset; i < offset + chunk; i++)
                        if (memory[i] != MemoryPattern(i, pass))
                            return new CheckResult("メモリ", CheckState.Failed,
                                string.Format("パターン {0} の読み戻しが一致しません。テスト領域内のオフセット 0x{1:X}。", pass + 1, i * sizeof(uint)));
                }
            }
            return new CheckResult("メモリ", CheckState.Passed, "確保した128 MiBを4種類のパターンで書き込み、全データの読み戻しが一致しました。");
        }

        static uint MemoryPattern(int index, int pass)
        {
            switch (pass)
            {
                case 0: return 0xAAAAAAAAu;
                case 1: return 0x55555555u;
                case 2: return unchecked((uint)index * 0x9E3779B9u);
                default: return ~unchecked((uint)index * 0x9E3779B9u);
            }
        }

        static void ReadDiskHealth(CancellationToken token, Action<CheckResult> report)
        {
            const string query = "SELECT FriendlyName, DeviceId, HealthStatus FROM MSFT_PhysicalDisk";
            using (var search = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", query))
            {
                search.Options.Timeout = TimeSpan.FromSeconds(5);
                using (var objects = search.Get())
                {
                    bool found = false;
                    foreach (ManagementObject disk in objects)
                    {
                        using (disk)
                        {
                            token.ThrowIfCancellationRequested();
                            found = true;
                            string model = Convert.ToString(disk["FriendlyName"]);
                            string name = "物理ディスク " + Convert.ToString(disk["DeviceId"]) + "  " + model;
                            object value = disk["HealthStatus"];
                            int state = value == null ? -1 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
                            if (state == 0) report(new CheckResult(name, CheckState.Passed, "Windowsのストレージプロバイダーの報告は Healthy です。"));
                            else if (state == 1 || state == 2) report(new CheckResult(name, CheckState.Attention,
                                "Windowsのストレージプロバイダーの報告は " + (state == 1 ? "Warning" : "Unhealthy") + " です。"));
                            else report(new CheckResult(name, CheckState.Unavailable, "Windowsが健康状態を取得できませんでした。"));
                        }
                    }
                    if (!found) report(new CheckResult("物理ディスクの健康状態", CheckState.Unavailable, "ストレージプロバイダーに物理ディスクが見つかりませんでした。"));
                }
            }
        }

        static void TestNetwork(CancellationToken token, Action<CheckResult> report)
        {
            bool found = false;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                token.ThrowIfCancellationRequested();
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.OperationalStatus != OperationalStatus.Up) continue;
                found = true;
                var gateway = nic.GetIPProperties().GatewayAddresses.Select(item => item.Address).FirstOrDefault(address =>
                    address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !address.Equals(IPAddress.Any));
                string target = "ネットワーク  " + nic.Name;
                if (gateway == null)
                {
                    report(new CheckResult(target, CheckState.Unavailable, "リンクは有効です。IPv4デフォルトゲートウェイが設定されていません。"));
                    continue;
                }
                try
                {
                    // Bind the request to this adapter's IPv4 address instead of allowing Windows to choose another route.
                    var source = nic.GetIPProperties().UnicastAddresses.Select(item => item.Address)
                        .FirstOrDefault(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                    if (source == null) { report(new CheckResult(target, CheckState.Unavailable, "IPv4アドレスが見つかりませんでした。")); continue; }
                    long? milliseconds = GatewayCheck.Ping(source, gateway);
                    report(new CheckResult(target, milliseconds.HasValue ? CheckState.Passed : CheckState.Unavailable,
                        "同じアダプターからゲートウェイ " + gateway + (milliseconds.HasValue
                            ? " に到達しました。応答 " + milliseconds.Value + " ms。"
                            : " の応答を確認できませんでした。ルーターの応答設定や経路にも依存します。")));
                }
                catch (System.ComponentModel.Win32Exception error) { report(new CheckResult(target, CheckState.Unavailable, error.Message)); }
            }
            if (!found) report(new CheckResult("ネットワーク", CheckState.Unavailable, "接続中のネットワークアダプターがありません。"));
        }

        static CheckResult ReadHardwareLog(CancellationToken token)
        {
            const string filter = "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and TimeCreated[timediff(@SystemTime) <= 604800000]]]";
            var records = new List<string>();
            using (var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, filter) { ReverseDirection = true }))
            {
                for (int i = 0; i < 20; i++)
                {
                    token.ThrowIfCancellationRequested();
                    using (var record = reader.ReadEvent())
                    {
                        if (record == null) break;
                        string description = null;
                        try { description = record.FormatDescription(); }
                        catch (EventLogException) { }
                        records.Add(string.Format("{0:yyyy/MM/dd HH:mm}  イベントID {1}{2}", record.TimeCreated, record.Id,
                            string.IsNullOrWhiteSpace(description) ? "" : "  " + description.Trim()));
                    }
                }
            }
            if (records.Count == 0) return new CheckResult("ハードウェアエラーログ", CheckState.Passed, "過去7日間にWindowsのWHEAハードウェアイベントは記録されていません。");
            return new CheckResult("ハードウェアエラーログ", CheckState.Attention,
                "過去7日間にWindowsが記録したWHEAハードウェアイベント（最大20件）\r\n\r\n" + string.Join("\r\n\r\n", records));
        }
    }
}
