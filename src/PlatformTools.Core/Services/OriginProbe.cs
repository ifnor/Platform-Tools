using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

public static class OriginProbe
{
    public static async Task<string> CheckAsync(string address, string protocol, CancellationToken cancellationToken = default)
    {
        var normalized = ServiceAddress.Normalize(address, protocol) ?? throw new ArgumentException(RuntimeText.T("请输入有效的源站地址和端口。", "Enter a valid origin address and port."));
        var uri = new Uri(normalized);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(uri.DnsSafeHost, uri.Port, timeout.Token);
            return RuntimeText.T("源站 TCP 端口可达；这不代表业务认证或公网链路成功。", "Origin TCP port is reachable; this does not verify application authentication or the public route.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return RuntimeText.T("源站检测超时，请检查地址、防火墙及服务状态。", "Origin check timed out. Check its address, firewall and service status."); }
        catch (SocketException)
        { return RuntimeText.T("源站不可达，请检查地址、端口及服务是否启动。隧道在线不代表源站可用。", "Origin is unreachable. Check the address, port and service. An online tunnel does not guarantee origin availability."); }
    }
}
