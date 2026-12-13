using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

internal sealed class SystemCommandRunner(bool interactiveElevation) : ISystemCommandRunner
{
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    public async Task<SystemCommandResult> RunAsync(SystemServiceCommand command, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(command.Executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        if (command.Elevated && OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                if (!interactiveElevation) throw new InvalidOperationException("请在管理员终端运行此操作 / Run this operation from an administrator terminal.");
                info.UseShellExecute = true; info.Verb = "runas";
            }
        }
        else if (command.Elevated && OperatingSystem.IsLinux() && GetEffectiveUserId() != 0)
        {
            if (!interactiveElevation) throw new InvalidOperationException("请使用 sudo 运行 service --apply；status/plan 不需提权 / Use sudo for service --apply; status/plan need no elevation.");
            if (!File.Exists("/usr/bin/pkexec")) throw new InvalidOperationException("缺少 pkexec，请在终端使用 sudo 执行 CLI 服务操作 / pkexec is unavailable; run the CLI operation with sudo.");
            info.FileName = "/usr/bin/pkexec";
            info.ArgumentList.Clear();
            info.ArgumentList.Add("/usr/bin/env"); info.ArgumentList.Add("DEBIAN_FRONTEND=noninteractive");
            info.ArgumentList.Add(command.Executable);
            foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        }
        if (!info.UseShellExecute)
        {
            info.RedirectStandardOutput = true; info.RedirectStandardError = true;
            info.StandardOutputEncoding = Encoding.UTF8; info.StandardErrorEncoding = Encoding.UTF8;
            info.Environment["DEBIAN_FRONTEND"] = "noninteractive";
            info.Environment["LC_ALL"] = "C";
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = info };
        try { if (!process.Start()) throw new InvalidOperationException("Cannot start system command."); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { throw new InvalidOperationException("已取消管理员授权，未执行操作 / Administrator authorization was cancelled.", ex); }
        var output = info.UseShellExecute ? Task.FromResult("") : ReadBoundedAsync(process.StandardOutput);
        var error = info.UseShellExecute ? Task.FromResult("") : ReadBoundedAsync(process.StandardError);
        try { await process.WaitForExitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            // Only read-only detection receives a cancellable token; installers are always awaited.
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            await Task.WhenAll(output, error);
            throw;
        }
        var errorText = await error;
        if (info.UseShellExecute && process.ExitCode is not (0 or 3010))
            errorText = "管理员进程未成功完成。请查看 Windows OpenSSH/DISM 系统日志；也可在管理员终端执行界面显示的命令。 / The elevated operation failed. Check Windows OpenSSH/DISM logs or run the displayed command in an administrator terminal.";
        return new(process.ExitCode, await output, errorText);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var buffer = new char[2048];
        var output = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
        {
            output.Append(buffer, 0, count);
            if (output.Length > 16000) output.Remove(0, output.Length - 16000);
        }
        return output.ToString();
    }
}
