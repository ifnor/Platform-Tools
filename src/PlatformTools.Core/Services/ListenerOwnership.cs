using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

// Passive inspection avoids triggering Access login merely to test readiness.
internal static class ListenerOwnership
{
    public static async Task<bool> IsOwnedAsync(int pid, int port, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) return WindowsOwns(pid, port);
        if (OperatingSystem.IsLinux())
        {
            var sockets = Directory.EnumerateFiles($"/proc/{pid}/fd")
                .Select(path => new FileInfo(path).LinkTarget).Where(target => target is not null).ToHashSet();
            foreach (var row in File.ReadLines($"/proc/{pid}/net/tcp").Skip(1))
            {
                var fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > 9 && fields[1] == $"0100007F:{port:X4}" && fields[3] == "0A"
                    && sockets.Contains($"socket:[{fields[9]}]")) return true;
            }
            return false;
        }
        if (OperatingSystem.IsMacOS())
        {
            using var process = new Process { StartInfo = new ProcessStartInfo("/usr/sbin/lsof")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            foreach (var arg in new[] { "-nP", "-a", "-p", pid.ToString(), $"-iTCP@127.0.0.1:{port}", "-sTCP:LISTEN", "-Fn" })
                process.StartInfo.ArgumentList.Add(arg);
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken);
                var result = await output;
                var stderr = await error;
                if (stderr.Length > 0) throw new IOException("Unable to inspect proxy listener: " + stderr);
                return result.Split('\n').Any(line => line.Trim() == $"n127.0.0.1:{port}");
            }
            finally
            {
                if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
                try { await Task.WhenAll(output, error); } catch (OperationCanceledException) { }
            }
        }
        throw new PlatformNotSupportedException("Cannot verify listener ownership on this platform.");
    }

    private static bool WindowsOwns(int pid, int port)
    {
        var size = 0;
        var result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
        if (result != 122 && result != 0) throw new Win32Exception((int)result);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                result = GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0);
                if (result == 122) continue;
                if (result != 0) throw new Win32Exception((int)result);
                var count = Marshal.ReadInt32(buffer);
                for (var i = 0; i < count; i++)
                {
                    var row = IntPtr.Add(buffer, 4 + i * 24);
                    if (Marshal.ReadInt32(row, 20) == pid && Marshal.ReadInt32(row, 4) == 0x0100007f
                        && (Marshal.ReadByte(row, 8) * 256 + Marshal.ReadByte(row, 9)) == port) return true;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new IOException("TCP listener table changed repeatedly. Retry the connection.");
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int family, int tableClass, uint reserved);
}
