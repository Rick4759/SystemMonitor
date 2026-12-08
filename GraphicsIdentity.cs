using System;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SystemMonitor
{
    enum GraphicsKind { Unknown, Hardware, Virtual, Software }

    sealed class GraphicsIdentity
    {
        [StructLayout(LayoutKind.Sequential)]
        struct OpenAdapter { public uint Low, High, Handle; }

        [StructLayout(LayoutKind.Sequential)]
        struct Query { public uint Handle, Type; public IntPtr Data; public uint Size; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct AdapterName
        {
            public uint Type, Size, Low, High, Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Path;
        }

        [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapter adapter);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref uint handle);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref Query query);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref AdapterName value);

        public GraphicsKind Kind;
        public string Name, Bus;

        public static GraphicsIdentity Read(uint low, uint high, GraphicsKind fallback, uint physicalIndex = 0)
        {
            var result = new GraphicsIdentity { Kind = fallback };
            var adapter = new OpenAdapter { Low = low, High = high };
            if (D3DKMTOpenAdapterFromLuid(ref adapter) != 0) return result;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                buffer = Marshal.AllocHGlobal(28);
                // KMTQAITYPE_ADAPTERTYPE supplies software and indirect-display flags.
                if (TryQuery(adapter, 15, buffer, 4))
                {
                    int flags = Marshal.ReadInt32(buffer);
                    if ((flags & 4) != 0) result.Kind = GraphicsKind.Software;
                    else if ((flags & 0xC0) != 0) result.Kind = GraphicsKind.Virtual;
                }
                if (result.Kind == GraphicsKind.Software)
                {
                    Marshal.WriteInt32(buffer, unchecked((int)physicalIndex));
                    // KMTQAITYPE_PHYSICALADAPTERDEVICEIDS: index, vendor, device, and bus information.
                    if (TryQuery(adapter, 31, buffer, 28) && Marshal.ReadInt32(buffer, 4) == 0x1414 && Marshal.ReadInt32(buffer, 8) == 0x8C)
                        result.Name = "Microsoft Basic Render Driver (WARP)";
                    return result;
                }
                var name = new AdapterName { Type = 4, Size = (uint)Marshal.SizeOf(typeof(AdapterName)), Low = low, High = high };
                if (DisplayConfigGetDeviceInfo(ref name) == 0 && !string.IsNullOrEmpty(name.Path))
                {
                    if (name.Path.StartsWith(@"\\?\ROOT#DISPLAY#", StringComparison.OrdinalIgnoreCase)) result.Kind = GraphicsKind.Virtual;
                    result.Name = RegistryName(name.Path);
                    if (result.Kind == GraphicsKind.Unknown && name.Path.StartsWith(@"\\?\PCI#", StringComparison.OrdinalIgnoreCase))
                        result.Kind = GraphicsKind.Hardware;
                }
                if (result.Kind == GraphicsKind.Hardware && TryQuery(adapter, 6, buffer, 12)) // KMTQAITYPE_ADAPTERADDRESS
                    result.Bus = string.Format(CultureInfo.InvariantCulture, "{0:x2}:{1:x2}.{2:x}", Marshal.ReadInt32(buffer),
                        Marshal.ReadInt32(buffer, 4), Marshal.ReadInt32(buffer, 8));
                return result;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                D3DKMTCloseAdapter(ref adapter.Handle);
            }
        }

        static bool TryQuery(OpenAdapter adapter, uint type, IntPtr buffer, uint size)
        {
            var query = new Query { Handle = adapter.Handle, Type = type, Data = buffer, Size = size };
            return D3DKMTQueryAdapterInfo(ref query) == 0;
        }

        static string RegistryName(string path)
        {
            if (!path.StartsWith(@"\\?\", StringComparison.Ordinal)) return null;
            string[] parts = path.Substring(4).Split('#');
            if (parts.Length < 4) return null;
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + string.Join("\\", parts, 0, 3)))
                {
                    if (key == null) return null;
                    string label = Convert.ToString(key.GetValue("FriendlyName") ?? key.GetValue("DeviceDesc"));
                    return label.Substring(label.LastIndexOf(';') + 1).Trim();
                }
            }
            catch (System.Security.SecurityException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }
}
