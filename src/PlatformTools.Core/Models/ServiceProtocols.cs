using System;
using System.Collections.Generic;
using System.Linq;

namespace PlatformTools.App.Models;

public sealed record ServiceProtocol(string Id, int OriginPort, int ClientPort, bool IsWeb = false)
{
    public string DefaultAddress => $"{Id}://localhost:{OriginPort}";
    public string AccessCommand => Id == "rdp" ? "rdp" : "tcp";
}

public sealed record TcpPreset(string Id, string Name, int OriginPort, int ClientPort);

public static class ServiceProtocols
{
    public static IReadOnlyList<ServiceProtocol> All { get; } = Array.AsReadOnly(new[]
    {
        new ServiceProtocol("http", 8080, 8080, true), new ServiceProtocol("https", 443, 8443, true),
        new ServiceProtocol("ssh", 22, 2222), new ServiceProtocol("rdp", 3389, 13389),
        new ServiceProtocol("tcp", 3306, 13306), new ServiceProtocol("smb", 445, 8445)
    });
    public static IReadOnlyList<TcpPreset> TcpPresets { get; } = Array.AsReadOnly(new[]
    {
        new TcpPreset("", "TCP", 3306, 13306), new TcpPreset("mysql", "MySQL", 3306, 13306),
        new TcpPreset("postgresql", "PostgreSQL", 5432, 15432), new TcpPreset("redis", "Redis", 6379, 16379),
        new TcpPreset("sqlserver", "SQL Server", 1433, 11433)
    });
    public static ServiceProtocol? Find(string? id) => All.FirstOrDefault(p => p.Id == id);
    public static TcpPreset? FindPreset(string? id) => TcpPresets.FirstOrDefault(p => p.Id == (id ?? ""));
    public static bool IsWeb(string? id) => Find(id)?.IsWeb == true;
}
