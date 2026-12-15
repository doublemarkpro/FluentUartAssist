using System.Management;
using FluentUartAssist.Core;

namespace FluentUartAssist;

internal static class PortNames
{
    public static Dictionary<string, string> Read(string[] ports)
    {
        var names = ports.ToDictionary(p => p, p => p);
        try
        {
            using var query = new ManagementObjectSearcher("SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%(COM%)%'");
            using var devices = query.Get();
            foreach (ManagementObject device in devices)
            using (device)
            {
                if (device["Name"] is not string friendly) continue;
                foreach (string port in ports)
                    if (friendly.EndsWith($"({port})", StringComparison.OrdinalIgnoreCase))
                        names[port] = $"{port} · {friendly[..^(port.Length + 2)].Trim()}";
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            // A machine without WMI can still enumerate COM names.
        }
        names.Add(PortOptions.Local, PortOptions.Local);
        return names;
    }
}
