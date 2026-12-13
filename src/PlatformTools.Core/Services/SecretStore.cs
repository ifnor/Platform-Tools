using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PlatformTools.App.Services;

/// <summary>
/// Stores local service credentials/keys using OS user-scoped protection (DPAPI on Windows, 0600 on Unix).
/// Never writes plaintext secrets on Windows and never exposes values in logs, share profiles, or CLI arguments.
/// </summary>
internal sealed class SecretStore(string? directory = null)
{
    private readonly string _directory = directory ?? Path.Combine(AppPaths.Current.ConfigDirectory, "secrets");

    public void Save(string name, string secret)
    {
        var path = SecretPath(name);
        Directory.CreateDirectory(_directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var plaintext = Encoding.UTF8.GetBytes(secret);
        byte[] payload;
        try
        {
            payload = OperatingSystem.IsWindows() ? ProtectWindows(plaintext) : plaintext;
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, payload);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
                if (OperatingSystem.IsWindows()) CryptographicOperations.ZeroMemory(payload);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public string? Load(string name)
    {
        var path = SecretPath(name);
        if (!File.Exists(path)) return null;
        var payload = File.ReadAllBytes(path);
        try
        {
            var plaintext = OperatingSystem.IsWindows() ? UnprotectWindows(payload) : payload;
            try { return Encoding.UTF8.GetString(plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    public void Delete(string name)
    {
        var path = SecretPath(name);
        if (File.Exists(path)) File.Delete(path);
    }

    private string SecretPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64)
            throw new ArgumentException("Invalid secret name.");
        foreach (var ch in name)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-' or '.'))
                throw new ArgumentException("Invalid secret name character.");
        }
        return Path.Combine(_directory, name + ".bin");
    }

    private static byte[] ProtectWindows(byte[] plaintext)
    {
        var input = new DataBlob();
        var output = new DataBlob();
        try
        {
            input.cbData = plaintext.Length;
            input.pbData = Marshal.AllocHGlobal(plaintext.Length);
            Marshal.Copy(plaintext, 0, input.pbData, plaintext.Length);
            if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1 /* CRYPTPROTECT_UI_FORBIDDEN */, ref output))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero) Marshal.FreeHGlobal(input.pbData);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }

    private static byte[] UnprotectWindows(byte[] cipher)
    {
        var input = new DataBlob();
        var output = new DataBlob();
        try
        {
            input.cbData = cipher.Length;
            input.pbData = Marshal.AllocHGlobal(cipher.Length);
            Marshal.Copy(cipher, 0, input.pbData, cipher.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1 /* CRYPTPROTECT_UI_FORBIDDEN */, ref output))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero) Marshal.FreeHGlobal(input.pbData);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
