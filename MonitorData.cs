using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SystemMonitor
{
    sealed class Snapshot
    {
        public DateTime Time;
        public Dictionary<string, double> Cpu, Clock, Dpc, Interrupt, CpuUser, CpuKernel;
        public Dictionary<string, double> DiskRead, DiskWrite, DiskReadLatency, DiskWriteLatency, DiskQueue;
        public List<Adapter> Gpus;
        public List<ProcessSample> Processes;
        public NetworkSnapshot Network;
        public string[][] Sensors;
        public DateTime? SensorTime;
        public MemoryInfo? Memory;
        public double? PagesIn, PagesOut;
        public bool GpuEngineAvailable, GpuMemoryAvailable;
        public double? CpuTotal { get { return MonitorData.Find(Cpu, "_Total"); } }
        public double? RamPercent
        {
            get { return Memory.HasValue && Memory.Value.Physical.ToUInt64() > 0
                ? 100.0 * (1.0 - (double)Memory.Value.Available.ToUInt64() / Memory.Value.Physical.ToUInt64())
                : (double?)null; }
        }
        public double? GpuEngineTotal
        {
            get { return Gpus.Where(gpu => gpu.Kind == GraphicsKind.Hardware).SelectMany(gpu => gpu.Engines.Values)
                .Select(value => (double?)value).DefaultIfEmpty(null).Max(); }
        }
        public double? GpuTotal
        {
            get { return GpuEngineTotal ?? Sensors.Select(row => MonitorData.Number(row[4])).DefaultIfEmpty(null).Max(); }
        }
    }

    sealed class Adapter
    {
        public string Id, Name, Bus;
        public GraphicsKind Kind;
        public int? Number;
        public string Label { get { return Number.HasValue ? "GPU " + Number.Value + "  ·  " + Name : Name; } }
        public ulong DedicatedCapacity, SharedCapacity;
        public double? Dedicated, Shared;
        public readonly Dictionary<string, double> Engines = new Dictionary<string, double>();
    }

    sealed class ProcessSample
    {
        public int Id;
        public string Name, Engine;
        public double? Cpu, Working, Private, Gpu, Dedicated, Shared, Threads, Handles;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryInfo
    {
        public uint Size;
        public UIntPtr Commit, CommitLimit, CommitPeak, Physical, Available, Cache, Kernel, Paged, NonPaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
        public double Bytes(UIntPtr pages) { return (double)pages.ToUInt64() * PageSize.ToUInt64(); }
    }

    sealed class MonitorData : IDisposable
    {
        [DllImport("psapi.dll")]
        static extern bool GetPerformanceInfo(out MemoryInfo info, uint size);

        static readonly Regex GpuInstance = new Regex(
            @"^(?:pid_(?<pid>\d+)_)?(?<adapter>luid_0x[\da-f]+_0x[\da-f]+)_phys_(?<phys>\d+)(?:_eng_(?<engine>\d+)_engtype_(?<type>[^#]+))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        readonly PdhQuery counters = new PdhQuery();
        readonly List<Adapter> devices = Dxgi.ReadAdapters();
        readonly Stopwatch timer = Stopwatch.StartNew();
        readonly string nvidia = FindNvidia();
        readonly Dictionary<int, Tuple<long, long, double>> previousCpu = new Dictionary<int, Tuple<long, long, double>>();
        readonly NetworkMonitor network = new NetworkMonitor();
        string[][] sensors = new string[0][];
        DateTime? sensorTime;
        double nextSensorPoll;

        public static readonly int LogicalProcessors = Environment.ProcessorCount;
        public static readonly string CpuName = ReadCpuName();

        public MonitorData()
        {
            counters.Add("cpu", @"\Processor Information(*)\% Processor Time");
            counters.Add("clock", @"\Processor Information(*)\Processor Frequency");
            counters.Add("dpc", @"\Processor Information(*)\% DPC Time");
            counters.Add("interrupt", @"\Processor Information(*)\% Interrupt Time");
            counters.Add("cpuUser", @"\Processor Information(*)\% User Time");
            counters.Add("cpuKernel", @"\Processor Information(*)\% Privileged Time");
            counters.Add("gpu", @"\GPU Engine(*)\Utilization Percentage");
            counters.Add("gpuDedicated", @"\GPU Adapter Memory(*)\Dedicated Usage");
            counters.Add("gpuShared", @"\GPU Adapter Memory(*)\Shared Usage");
            counters.Add("procDedicated", @"\GPU Process Memory(*)\Dedicated Usage");
            counters.Add("procShared", @"\GPU Process Memory(*)\Shared Usage");
            counters.Add("diskRead", @"\PhysicalDisk(*)\Disk Read Bytes/sec");
            counters.Add("diskWrite", @"\PhysicalDisk(*)\Disk Write Bytes/sec");
            counters.Add("diskReadLatency", @"\PhysicalDisk(*)\Avg. Disk sec/Read");
            counters.Add("diskWriteLatency", @"\PhysicalDisk(*)\Avg. Disk sec/Write");
            counters.Add("diskQueue", @"\PhysicalDisk(*)\Current Disk Queue Length");
            counters.Add("pagesIn", @"\Memory\Pages Input/sec");
            counters.Add("pagesOut", @"\Memory\Pages Output/sec");
        }

        static string ReadCpuName()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                return key == null ? "CPU" : Convert.ToString(key.GetValue("ProcessorNameString", "CPU")).Trim();
        }

        public Snapshot Read()
        {
            double now = timer.Elapsed.TotalSeconds;
            counters.Collect();
            var s = new Snapshot {
                Time = DateTime.Now, Cpu = counters.Array("cpu"), Clock = counters.Array("clock"),
                Dpc = counters.Array("dpc"), Interrupt = counters.Array("interrupt"),
                CpuUser = counters.Array("cpuUser"), CpuKernel = counters.Array("cpuKernel"),
                Processes = ReadProcesses(now), Network = network.Read(now),
                DiskRead = counters.Array("diskRead"), DiskWrite = counters.Array("diskWrite"),
                DiskReadLatency = counters.Array("diskReadLatency"), DiskWriteLatency = counters.Array("diskWriteLatency"),
                DiskQueue = counters.Array("diskQueue"), PagesIn = counters.Value("pagesIn"), PagesOut = counters.Value("pagesOut")
            };
            MemoryInfo memory;
            if (GetPerformanceInfo(out memory, (uint)Marshal.SizeOf(typeof(MemoryInfo)))) s.Memory = memory;
            ReadGpu(s);
            if (nvidia != null && now >= nextSensorPoll)
            {
                sensors = ReadNvidia();
                sensorTime = sensors.Length > 0 ? DateTime.Now : (DateTime?)null;
                nextSensorPoll = timer.Elapsed.TotalSeconds + 3;
            }
            s.Sensors = sensors;
            s.SensorTime = sensorTime;
            return s;
        }

        List<ProcessSample> ReadProcesses(double now)
        {
            var rows = new List<ProcessSample>();
            var seen = new HashSet<int>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    var row = new ProcessSample { Id = process.Id, Name = "—" };
                    seen.Add(row.Id);
                    TryProcess(() => row.Name = process.ProcessName);
                    TryProcess(() => row.Working = process.WorkingSet64);
                    TryProcess(() => row.Private = process.PrivateMemorySize64);
                    TryProcess(() => row.Threads = process.Threads.Count);
                    TryProcess(() => row.Handles = process.HandleCount);
                    if (row.Id != 0) TryProcess(() => {
                        long start = process.StartTime.ToUniversalTime().Ticks;
                        long ticks = process.TotalProcessorTime.Ticks;
                        Tuple<long, long, double> last;
                        if (previousCpu.TryGetValue(row.Id, out last) && last.Item1 == start && now > last.Item3 && ticks >= last.Item2)
                            row.Cpu = Clamp(100.0 * (ticks - last.Item2) / TimeSpan.TicksPerSecond / (now - last.Item3) / LogicalProcessors);
                        previousCpu[row.Id] = Tuple.Create(start, ticks, now);
                    });
                    rows.Add(row);
                }
            }
            foreach (int pid in previousCpu.Keys.Where(pid => !seen.Contains(pid)).ToArray()) previousCpu.Remove(pid);
            return rows;
        }

        static void TryProcess(Action read)
        {
            try { read(); }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
            catch (NotSupportedException) { }
        }

        void ReadGpu(Snapshot sample)
        {
            var adapters = new Dictionary<string, Adapter>(StringComparer.OrdinalIgnoreCase);
            var processes = sample.Processes.ToDictionary(row => row.Id);
            var byEngine = counters.Array("gpu");
            var dedicated = counters.Array("gpuDedicated");
            var shared = counters.Array("gpuShared");
            var procDedicated = counters.Array("procDedicated");
            var procShared = counters.Array("procShared");
            sample.GpuEngineAvailable = byEngine.Count > 0;
            sample.GpuMemoryAvailable = procDedicated.Count > 0 || procShared.Count > 0;

            foreach (Adapter device in devices)
                adapters[device.Id + "_phys_0"] = CopyAdapter(device.Id + "_phys_0", device);

            foreach (var reading in byEngine)
            {
                Match match = GpuInstance.Match(reading.Key);
                if (!match.Success || !match.Groups["engine"].Success) continue;
                Adapter gpu = GetAdapter(adapters, match);
                string type = match.Groups["type"].Value;
                string engine = type + " · " + match.Groups["engine"].Value;
                double total;
                gpu.Engines.TryGetValue(engine, out total);
                gpu.Engines[engine] = Clamp(total + reading.Value);
                int id;
                ProcessSample row;
                if (int.TryParse(match.Groups["pid"].Value, out id) && processes.TryGetValue(id, out row)
                    && (!row.Gpu.HasValue || reading.Value > row.Gpu.Value))
                {
                    row.Gpu = Clamp(reading.Value);
                    row.Engine = reading.Value > 0 ? gpu.Label + " / " + engine : null;
                }
            }
            foreach (var reading in dedicated.Concat(shared))
            {
                Match match = GpuInstance.Match(reading.Key);
                if (match.Success) GetAdapter(adapters, match);
            }
            foreach (var gpu in adapters.Values)
            {
                gpu.Dedicated = Find(dedicated, gpu.Id);
                gpu.Shared = Find(shared, gpu.Id);
            }
            AttachProcessMemory(procDedicated, processes, true);
            AttachProcessMemory(procShared, processes, false);
            sample.Gpus = adapters.Values.OrderBy(gpu => gpu.Number ?? int.MaxValue).ThenBy(gpu => gpu.Name).ThenBy(gpu => gpu.Id).ToList();
        }

        static void AttachProcessMemory(Dictionary<string, double> values, Dictionary<int, ProcessSample> processes, bool dedicated)
        {
            foreach (var reading in values)
            {
                var match = GpuInstance.Match(reading.Key);
                int id;
                ProcessSample row;
                if (!match.Success || !int.TryParse(match.Groups["pid"].Value, out id) || !processes.TryGetValue(id, out row)) continue;
                if (dedicated) row.Dedicated = row.Dedicated.GetValueOrDefault() + reading.Value;
                else row.Shared = row.Shared.GetValueOrDefault() + reading.Value;
            }
        }

        Adapter GetAdapter(Dictionary<string, Adapter> adapters, Match match)
        {
            string luid = match.Groups["adapter"].Value;
            string id = luid + "_phys_" + match.Groups["phys"].Value;
            Adapter gpu;
            if (!adapters.TryGetValue(id, out gpu))
            {
                var device = devices.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, luid));
                if (device == null)
                {
                    string[] parts = luid.Split('_');
                    device = new Adapter { Id = luid, Name = "識別できないアダプター (" + parts[2] + ")" };
                    try
                    {
                        var identity = GraphicsIdentity.Read(Convert.ToUInt32(parts[2].Substring(2), 16),
                            Convert.ToUInt32(parts[1].Substring(2), 16), GraphicsKind.Unknown, uint.Parse(match.Groups["phys"].Value));
                        device.Kind = identity.Kind;
                        device.Name = identity.Name ?? device.Name;
                        device.Bus = identity.Bus;
                        if (device.Kind == GraphicsKind.Hardware)
                            device.Number = devices.Where(item => item.Number.HasValue).Select(item => item.Number.Value).DefaultIfEmpty(-1).Max() + 1;
                    }
                    catch (OverflowException) { }
                    devices.Add(device);
                }
                gpu = CopyAdapter(id, device);
                adapters[id] = gpu;
            }
            return gpu;
        }

        static Adapter CopyAdapter(string id, Adapter device)
        {
            string node = id.EndsWith("_phys_0", StringComparison.Ordinal) ? "" : " · ノード " + id.Substring(id.LastIndexOf('_') + 1);
            return new Adapter { Id = id, Name = device.Name + node, Kind = device.Kind, Number = device.Number, Bus = device.Bus,
                DedicatedCapacity = device.DedicatedCapacity, SharedCapacity = device.SharedCapacity };
        }

        public static double? Find(Dictionary<string, double> data, string key)
        {
            double value;
            return data.TryGetValue(key, out value) ? value : (double?)null;
        }

        public static double Clamp(double value) { return Math.Min(100, Math.Max(0, value)); }

        public static double? Number(string text)
        {
            double number;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && !double.IsNaN(number) &&
                !double.IsInfinity(number) ? number : (double?)null;
        }

        static string FindNvidia()
        {
            string system = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            string program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"NVIDIA Corporation\NVSMI\nvidia-smi.exe");
            return File.Exists(system) ? system : File.Exists(program) ? program : null;
        }

        string[][] ReadNvidia()
        {
            const string fields = "index,name,driver_version,temperature.gpu,utilization.gpu,utilization.memory,memory.used,memory.total,power.draw,clocks.current.graphics,clocks.current.memory,fan.speed,pci.bus_id";
            try
            {
                using (var process = Process.Start(new ProcessStartInfo(nvidia, "--query-gpu=" + fields + " --format=csv,noheader,nounits") {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
                }))
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    if (!process.WaitForExit(1200)) { process.Kill(); return new string[0][]; }
                    if (process.ExitCode == 0 && output.Wait(250))
                        return output.Result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(line => line.Split(',').Select(field => field.Trim()).ToArray())
                            .Where(row => row.Length == 13).ToArray();
                }
            }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            catch (AggregateException) { }
            return new string[0][];
        }

        public void Dispose() { counters.Dispose(); }
    }

    sealed class PdhQuery : IDisposable
    {
        const uint MoreData = 0x800007D2, DoubleFormat = 0x200, NoCap100 = 0x8000;
        [StructLayout(LayoutKind.Explicit)]
        struct CounterValue
        {
            [FieldOffset(0)] public uint Status;
            [FieldOffset(8)] public double Value;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct CounterItem
        {
            public IntPtr Name;
            public CounterValue Value;
        }
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        static extern uint PdhOpenQuery(string source, IntPtr data, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr data, out IntPtr counter);
        [DllImport("pdh.dll")]
        static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, out uint count, IntPtr items);
        [DllImport("pdh.dll")]
        static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);
        [DllImport("pdh.dll")]
        static extern uint PdhCloseQuery(IntPtr query);

        readonly Dictionary<string, IntPtr> handles = new Dictionary<string, IntPtr>();
        IntPtr query;
        bool collected;
        public PdhQuery() { PdhOpenQuery(null, IntPtr.Zero, out query); }

        public void Add(string key, string path)
        {
            IntPtr handle;
            if (query != IntPtr.Zero && PdhAddEnglishCounter(query, path, IntPtr.Zero, out handle) == 0) handles[key] = handle;
        }

        public void Collect() { collected = query != IntPtr.Zero && PdhCollectQueryData(query) == 0; }

        static bool Valid(CounterValue value)
        {
            return value.Status <= 1 && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value) && value.Value >= 0;
        }

        public Dictionary<string, double> Array(string key)
        {
            var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            IntPtr counter;
            if (!collected || !handles.TryGetValue(key, out counter)) return values;
            uint size = 0, count;
            if (PdhGetFormattedCounterArray(counter, DoubleFormat | NoCap100, ref size, out count, IntPtr.Zero) != MoreData || size == 0)
                return values;
            IntPtr buffer = Marshal.AllocHGlobal(checked((int)size));
            try
            {
                if (PdhGetFormattedCounterArray(counter, DoubleFormat | NoCap100, ref size, out count, buffer) != 0) return values;
                int stride = Marshal.SizeOf(typeof(CounterItem));
                for (int index = 0; index < count; index++)
                {
                    var item = (CounterItem)Marshal.PtrToStructure(IntPtr.Add(buffer, index * stride), typeof(CounterItem));
                    if (item.Name != IntPtr.Zero && Valid(item.Value)) values[Marshal.PtrToStringUni(item.Name)] = item.Value.Value;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return values;
        }

        public double? Value(string key)
        {
            IntPtr counter;
            CounterValue value;
            return collected && handles.TryGetValue(key, out counter) &&
                PdhGetFormattedCounterValue(counter, DoubleFormat | NoCap100, IntPtr.Zero, out value) == 0 && Valid(value)
                ? value.Value : (double?)null;
        }

        public void Dispose()
        {
            if (query != IntPtr.Zero) PdhCloseQuery(query);
            query = IntPtr.Zero;
        }
    }

    static class Dxgi
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Description
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
            public uint Vendor, Device, Subsystem, Revision;
            public UIntPtr DedicatedVideo, DedicatedSystem, SharedSystem;
            public uint LuidLow, LuidHigh, Flags;
        }
        [DllImport("dxgi.dll")]
        static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int Enumerate(IntPtr factory, uint index, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int Describe(IntPtr adapter, out Description description);

        static Delegate Method(IntPtr instance, int slot, Type type)
        {
            IntPtr table = Marshal.ReadIntPtr(instance);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), type);
        }

        public static List<Adapter> ReadAdapters()
        {
            var devices = new List<Adapter>();
            try { Visit((adapter, description) => devices.Add(description), false); }
            catch (COMException) { }
            return devices;
        }

        public static void VisitHardware(Action<IntPtr, Adapter> visit)
        {
            Visit(visit, true);
        }

        static void Visit(Action<IntPtr, Adapter> visit, bool hardwareOnly)
        {
            Guid iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            IntPtr factory;
            Marshal.ThrowExceptionForHR(CreateDXGIFactory1(ref iid, out factory));
            try
            {
                // IDXGIFactory1::EnumAdapters1 and IDXGIAdapter1::GetDesc1 follow inherited COM methods.
                var enumerate = (Enumerate)Method(factory, 12, typeof(Enumerate));
                IntPtr adapter;
                int hardwareIndex = 0;
                for (uint index = 0; enumerate(factory, index, out adapter) >= 0; index++)
                {
                    try
                    {
                        Description desc;
                        var describe = (Describe)Method(adapter, 10, typeof(Describe));
                        if (describe(adapter, out desc) < 0) continue;
                        var initial = (desc.Flags & 2) != 0 ? GraphicsKind.Software :
                            (desc.Flags & 1) != 0 ? GraphicsKind.Virtual : GraphicsKind.Hardware;
                        var identity = GraphicsIdentity.Read(desc.LuidLow, desc.LuidHigh, initial);
                        bool physical = identity.Kind == GraphicsKind.Hardware;
                        if (hardwareOnly && !physical) continue;
                        visit(adapter, new Adapter {
                            Id = string.Format(CultureInfo.InvariantCulture, "luid_0x{0:x8}_0x{1:x8}", desc.LuidHigh, desc.LuidLow),
                            Name = physical || string.IsNullOrWhiteSpace(identity.Name) ? desc.Name.Trim() : identity.Name,
                            Number = physical ? hardwareIndex++ : (int?)null, Kind = identity.Kind, Bus = identity.Bus,
                            DedicatedCapacity = desc.DedicatedVideo.ToUInt64(), SharedCapacity = desc.SharedSystem.ToUInt64()
                        });
                    }
                    finally { Marshal.Release(adapter); }
                }
            }
            finally { Marshal.Release(factory); }
        }
    }
}
