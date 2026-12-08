using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SystemMonitor
{
    sealed class NetworkReading
    {
        public string Id, Name, Description;
        public NetworkInterfaceType Type;
        public OperationalStatus Status;
        public long LinkSpeed;
        public long? Received, Sent, ReceiveErrors, SendErrors;
        public double? Receive, Send;
        public IPAddress[] Addresses = new IPAddress[0], Gateways = new IPAddress[0], Dns = new IPAddress[0];
        public IPAddress GatewayV4 { get { return Gateways.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork); } }
        public IPAddress SourceV4 { get { return Addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork); } }
    }

    sealed class NetworkSnapshot
    {
        public DateTime Time;
        public int? WindowsConnectivity;
        public List<NetworkReading> Adapters;
    }

    sealed class NetworkMonitor
    {
        readonly Dictionary<string, Tuple<long, long, double>> previous = new Dictionary<string, Tuple<long, long, double>>();
        static readonly Guid NetworkListManager = new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
        int? connectivity;
        double nextWindowsCheck;

        public NetworkSnapshot Read(double now)
        {
            if (now >= nextWindowsCheck)
            {
                connectivity = ReadWindowsConnectivity();
                nextWindowsCheck = now + 3;
            }
            var snapshot = new NetworkSnapshot { Time = DateTime.Now, WindowsConnectivity = connectivity, Adapters = new List<NetworkReading>() };
            var sampled = new HashSet<string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var entry = new NetworkReading { Id = nic.Id, Name = nic.Name, Description = nic.Description,
                    Status = nic.OperationalStatus, Type = nic.NetworkInterfaceType };
                snapshot.Adapters.Add(entry);
                try
                {
                    entry.LinkSpeed = nic.Speed;
                    var properties = nic.GetIPProperties();
                    entry.Addresses = properties.UnicastAddresses.Select(address => address.Address).ToArray();
                    entry.Gateways = properties.GatewayAddresses.Select(address => address.Address)
                        .Where(address => !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any)).ToArray();
                    entry.Dns = properties.DnsAddresses.ToArray();
                    if (entry.Status != OperationalStatus.Up) continue;
                    var counters = nic.GetIPStatistics();
                    entry.Received = counters.BytesReceived;
                    entry.Sent = counters.BytesSent;
                    entry.ReceiveErrors = counters.IncomingPacketsWithErrors;
                    entry.SendErrors = counters.OutgoingPacketsWithErrors;
                    Tuple<long, long, double> last;
                    if (previous.TryGetValue(nic.Id, out last) && now > last.Item3)
                    {
                        if (entry.Received >= last.Item1) entry.Receive = (entry.Received - last.Item1) / (now - last.Item3);
                        if (entry.Sent >= last.Item2) entry.Send = (entry.Sent - last.Item2) / (now - last.Item3);
                    }
                    previous[nic.Id] = Tuple.Create(entry.Received.Value, entry.Sent.Value, now);
                    sampled.Add(nic.Id);
                }
                catch (NetworkInformationException) { }
            }
            foreach (string id in previous.Keys.Where(id => !sampled.Contains(id)).ToArray()) previous.Remove(id);
            snapshot.Adapters = snapshot.Adapters.OrderByDescending(adapter => adapter.Status == OperationalStatus.Up)
                .ThenByDescending(adapter => adapter.Gateways.Length > 0).ThenBy(adapter => adapter.Name).ToList();
            return snapshot;
        }

        static int? ReadWindowsConnectivity()
        {
            object manager = null;
            try
            {
                Type type = Type.GetTypeFromCLSID(NetworkListManager);
                manager = Activator.CreateInstance(type);
                return Convert.ToInt32(type.InvokeMember("GetConnectivity", BindingFlags.InvokeMethod, null, manager, null));
            }
            catch (COMException) { return null; }
            catch (TargetInvocationException) { return null; }
            catch (MissingMethodException) { return null; }
            finally
            {
                if (manager != null && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager);
            }
        }
    }
}
