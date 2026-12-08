using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SystemMonitor
{
    static class GraphicsCheck
    {
        const uint Width = 1024, Height = 1024;
        const int WasStillDrawing = unchecked((int)0x887A000A);

        [StructLayout(LayoutKind.Sequential)]
        struct TextureDescription
        {
            public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Mapping
        {
            public IntPtr Address;
            public uint RowPitch, DepthPitch;
        }

        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(IntPtr adapter, uint driver, IntPtr software, uint flags, IntPtr levels,
            uint count, uint sdkVersion, out IntPtr device, out uint level, out IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int CreateTexture(IntPtr device, ref TextureDescription descriptor, IntPtr initial, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int CreateRenderTarget(IntPtr device, IntPtr texture, IntPtr descriptor, out IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void ClearRenderTarget(IntPtr context, IntPtr view, [MarshalAs(UnmanagedType.LPArray, SizeConst = 4)] float[] rgba);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void CopyResource(IntPtr context, IntPtr destination, IntPtr source);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void Flush(IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int Map(IntPtr context, IntPtr resource, uint subresource, uint mode, uint flags, out Mapping mapping);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void Unmap(IntPtr context, IntPtr resource, uint subresource);

        static T Method<T>(IntPtr instance, int slot) where T : class
        {
            IntPtr table = Marshal.ReadIntPtr(instance);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), typeof(T)) as T;
        }

        public static void Run(CancellationToken token, Action<CheckResult> report)
        {
            bool found = false;
            Dxgi.VisitHardware((adapter, description) =>
            {
                token.ThrowIfCancellationRequested();
                found = true;
                string target = description.Label;
                try { report(TestAdapter(adapter, target, token)); }
                catch (COMException error)
                {
                    bool reset = error.ErrorCode == unchecked((int)0x887A0005) || error.ErrorCode == unchecked((int)0x887A0006) ||
                        error.ErrorCode == unchecked((int)0x887A0007);
                    report(new CheckResult(target, reset ? CheckState.Attention : CheckState.Unavailable,
                        string.Format("Direct3D 11処理が完了しませんでした。HRESULT 0x{0:X8}。{1}", error.ErrorCode, error.Message)));
                }
                catch (TimeoutException error) { report(new CheckResult(target, CheckState.Unavailable, error.Message)); }
            });
            if (!found) report(new CheckResult("GPU", CheckState.Unavailable, "DXGIでハードウェアアダプターを取得できませんでした。"));
        }

        static CheckResult TestAdapter(IntPtr adapter, string target, CancellationToken token)
        {
            IntPtr device = IntPtr.Zero, context = IntPtr.Zero, texture = IntPtr.Zero, staging = IntPtr.Zero, view = IntPtr.Zero;
            try
            {
                uint level;
                Marshal.ThrowExceptionForHR(D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out device, out level, out context));
                // ID3D11Device: CreateTexture2D = 5, CreateRenderTargetView = 9.
                var create = Method<CreateTexture>(device, 5);
                var descriptor = new TextureDescription {
                    Width = Width, Height = Height, MipLevels = 1, ArraySize = 1,
                    Format = 28, SampleCount = 1, BindFlags = 0x20 // R8G8B8A8_UNORM, render target.
                };
                Marshal.ThrowExceptionForHR(create(device, ref descriptor, IntPtr.Zero, out texture));
                Marshal.ThrowExceptionForHR(Method<CreateRenderTarget>(device, 9)(device, texture, IntPtr.Zero, out view));
                descriptor.Usage = 3; // D3D11_USAGE_STAGING
                descriptor.BindFlags = 0;
                descriptor.CpuAccess = 0x20000; // D3D11_CPU_ACCESS_READ
                Marshal.ThrowExceptionForHR(create(device, ref descriptor, IntPtr.Zero, out staging));

                // ID3D11DeviceContext methods in d3d11.h.
                var clear = Method<ClearRenderTarget>(context, 50);
                var copy = Method<CopyResource>(context, 47);
                var flush = Method<Flush>(context, 111);
                var map = Method<Map>(context, 14);
                var unmap = Method<Unmap>(context, 15);
                var row = new byte[Width * 4];
                var colors = new[] { new byte[] { 255, 0, 255, 255 }, new byte[] { 0, 255, 0, 255 }, new byte[] { 255, 255, 0, 0 } };
                foreach (byte[] color in colors)
                {
                    token.ThrowIfCancellationRequested();
                    clear(context, view, color.Select(value => value / 255f).ToArray());
                    copy(context, staging, texture);
                    flush(context);
                    Mapping mapping;
                    var timer = Stopwatch.StartNew();
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        int status = map(context, staging, 0, 1, 0x100000, out mapping);
                        if (status != WasStillDrawing) { Marshal.ThrowExceptionForHR(status); break; }
                        if (timer.ElapsedMilliseconds >= 4000) throw new TimeoutException("GPUから4秒以内にデータを読み戻せませんでした。");
                        token.WaitHandle.WaitOne(10);
                    }
                    try
                    {
                        for (int y = 0; y < Height; y++)
                        {
                            token.ThrowIfCancellationRequested();
                            Marshal.Copy(IntPtr.Add(mapping.Address, checked(y * (int)mapping.RowPitch)), row, 0, row.Length);
                            for (int x = 0; x < row.Length; x++)
                                if (row[x] != color[x % 4]) return new CheckResult(target, CheckState.Failed,
                                    string.Format("GPU描画結果の読み戻しが一致しません。座標 ({0}, {1})。", x / 4, y));
                        }
                    }
                    finally { unmap(context, staging, 0); }
                }
                return new CheckResult(target, CheckState.Passed, "Direct3D 11で描画した1024 × 1024の3パターンをGPUから読み戻し、全画素が一致しました。");
            }
            finally
            {
                foreach (IntPtr pointer in new[] { view, staging, texture, context, device })
                    if (pointer != IntPtr.Zero) Marshal.Release(pointer);
            }
        }
    }

    static class StorageCheck
    {
        const int BlockSize = 1024 * 1024, Blocks = 64;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumePathName(string path, StringBuilder root, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern uint GetDriveType(string root);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetDiskFreeSpaceEx(string path, out ulong available, out ulong total, out ulong totalFree);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(SafeFileHandle file, IntPtr buffer, uint size, out uint written, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle file, IntPtr buffer, uint size, out uint read, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFilePointerEx(SafeFileHandle file, long distance, out long position, uint method);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FlushFileBuffers(SafeFileHandle file);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocation, uint protection);
        [DllImport("kernel32.dll")]
        static extern bool VirtualFree(IntPtr address, UIntPtr size, uint type);

        public static CheckResult Run(string folder, CancellationToken token)
        {
            var root = new StringBuilder(1024);
            if (!Directory.Exists(folder) || !GetVolumePathName(folder, root, (uint)root.Capacity))
                return new CheckResult("ストレージ読み書き", CheckState.Unavailable, "テスト先フォルダーのボリュームを特定できませんでした。");
            string target = "ストレージ読み書き  " + root;
            uint type = GetDriveType(root.ToString());
            if (type != 2 && type != 3) return new CheckResult(target, CheckState.Unavailable, "ローカルの固定またはリムーバブルドライブを選択してください。");
            ulong available, total, free;
            if (!GetDiskFreeSpaceEx(folder, out available, out total, out free))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (available < 2UL * BlockSize * Blocks)
                return new CheckResult(target, CheckState.Unavailable, "テストには128 MiB以上の空き容量が必要です。");
            var buffer = new byte[BlockSize];
            var checksums = new byte[Blocks][];
            string path = Path.Combine(folder, "SystemMonitor-" + Guid.NewGuid().ToString("N") + ".tmp");
            IntPtr aligned = VirtualAlloc(IntPtr.Zero, new UIntPtr(BlockSize), 0x3000, 4); // Page-aligned buffer for unbuffered I/O.
            if (aligned == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                token.ThrowIfCancellationRequested();
                // Create a new file with write-through, no buffering, and automatic deletion when closed.
                using (var file = CreateFile(path, 0xC0010000, 0, IntPtr.Zero, 1, 0xA4000100, IntPtr.Zero))
                {
                    if (file.IsInvalid) return new CheckResult(target, CheckState.Unavailable,
                        "一時ファイルを作成できませんでした。 " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
                    using (var random = RandomNumberGenerator.Create())
                    using (var sha = SHA256.Create())
                    {
                        try
                        {
                            for (int block = 0; block < Blocks; block++)
                            {
                                token.ThrowIfCancellationRequested();
                                random.GetBytes(buffer);
                                checksums[block] = sha.ComputeHash(buffer);
                                Marshal.Copy(buffer, 0, aligned, buffer.Length);
                                uint written;
                                Require(WriteFile(file, aligned, BlockSize, out written, IntPtr.Zero));
                                if (written != BlockSize) return new CheckResult(target, CheckState.Attention, "要求した量のデータを書き込めませんでした。");
                            }
                            Require(FlushFileBuffers(file));
                            long position;
                            Require(SetFilePointerEx(file, 0, out position, 0));
                            for (int block = 0; block < Blocks; block++)
                            {
                                token.ThrowIfCancellationRequested();
                                uint read;
                                Require(ReadFile(file, aligned, BlockSize, out read, IntPtr.Zero));
                                if (read != BlockSize) return new CheckResult(target, CheckState.Attention, "一時ファイルから要求した量のデータを読み戻せませんでした。");
                                Marshal.Copy(aligned, buffer, 0, buffer.Length);
                                if (!checksums[block].SequenceEqual(sha.ComputeHash(buffer)))
                                    return new CheckResult(target, CheckState.Failed, "読み戻したデータのSHA-256が " + block + " MiB地点で一致しませんでした。");
                            }
                        }
                        catch (Win32Exception error)
                        {
                            return new CheckResult(target, error.NativeErrorCode == 23 || error.NativeErrorCode == 1117
                                ? CheckState.Attention : CheckState.Unavailable, "テスト中のI/Oエラー " + error.NativeErrorCode + "。 " + error.Message);
                        }
                    }
                }
                return new CheckResult(target, CheckState.Passed, "Windowsのファイルキャッシュを経由せず、64 MiBの一時ファイルを書き込み、全ブロックのSHA-256一致を確認しました。");
            }
            finally { VirtualFree(aligned, UIntPtr.Zero, 0x8000); }
        }

        static void Require(bool success)
        {
            if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    static class GatewayCheck
    {
        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern IntPtr IcmpCreateFile();
        [DllImport("iphlpapi.dll")]
        static extern bool IcmpCloseHandle(IntPtr handle);
        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint IcmpSendEcho2Ex(IntPtr handle, IntPtr signal, IntPtr callback, IntPtr context,
            uint source, uint destination, byte[] data, ushort count, IntPtr options, IntPtr reply, uint replySize, uint timeout);

        public static long? Ping(IPAddress source, IPAddress destination)
        {
            const int size = 256;
            var payload = new byte[16];
            IntPtr handle = IcmpCreateFile();
            if (handle == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr reply = IntPtr.Zero;
            try
            {
                reply = Marshal.AllocHGlobal(size);
                uint sent = IcmpSendEcho2Ex(handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    BitConverter.ToUInt32(source.GetAddressBytes(), 0), BitConverter.ToUInt32(destination.GetAddressBytes(), 0),
                    payload, (ushort)payload.Length, IntPtr.Zero, reply, size, 800);
                return sent > 0 && Marshal.ReadInt32(reply, 4) == 0 &&
                    Marshal.ReadInt32(reply, 0) == BitConverter.ToInt32(destination.GetAddressBytes(), 0)
                    ? (long?) (uint)Marshal.ReadInt32(reply, 8) : null;
            }
            finally
            {
                if (reply != IntPtr.Zero) Marshal.FreeHGlobal(reply);
                IcmpCloseHandle(handle);
            }
        }
    }
}
