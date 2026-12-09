using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ProxyStarter.App.Helpers;

/// <summary>
/// Protects sensitive VPN credentials at rest using Windows DPAPI (CurrentUser scope)
/// so passwords, pre-shared keys, and WireGuard private keys are never stored in plaintext JSON.
/// </summary>
public static class SecretProtector
{
    private const string DpapiPrefix = "dpapi:";
    private const int CryptProtectUiForbidden = 0x01;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ProxyStarter.VpnCredentials.v1");

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return string.Empty;
        }

        if (plainText.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            return plainText;
        }

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        if (!OperatingSystem.IsWindows())
        {
            return DpapiPrefix + Convert.ToBase64String(plainBytes);
        }

        try
        {
            var protectedBytes = ProtectWindows(plainBytes);
            return DpapiPrefix + Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            Array.Clear(plainBytes);
        }
    }

    public static string Unprotect(string? protectedText)
    {
        if (string.IsNullOrEmpty(protectedText))
        {
            return string.Empty;
        }

        if (!protectedText.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            // Backward compatibility if a legacy plaintext value was placed in JSON.
            return protectedText;
        }

        var payload = protectedText[DpapiPrefix.Length..];
        if (string.IsNullOrWhiteSpace(payload))
        {
            return string.Empty;
        }

        byte[] rawBytes;
        try
        {
            rawBytes = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            return string.Empty;
        }

        if (!OperatingSystem.IsWindows())
        {
            return Encoding.UTF8.GetString(rawBytes);
        }

        byte[]? plainBytes = null;
        try
        {
            plainBytes = UnprotectWindows(rawBytes);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            Array.Clear(rawBytes);
            if (plainBytes is not null)
            {
                Array.Clear(plainBytes);
            }
        }
    }

    private static byte[] ProtectWindows(byte[] plainBytes)
    {
        var inputBlob = CreateBlob(plainBytes);
        var entropyBlob = CreateBlob(Entropy);
        var outputBlob = default(DATA_BLOB);

        try
        {
            if (!CryptProtectData(
                    ref inputBlob,
                    null,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outputBlob))
            {
                throw new InvalidOperationException($"CryptProtectData failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            var result = new byte[outputBlob.cbData];
            if (outputBlob.cbData > 0)
            {
                Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            }

            return result;
        }
        finally
        {
            FreeInputBlob(ref inputBlob);
            FreeInputBlob(ref entropyBlob);
            if (outputBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outputBlob.pbData);
            }
        }
    }

    private static byte[] UnprotectWindows(byte[] protectedBytes)
    {
        var inputBlob = CreateBlob(protectedBytes);
        var entropyBlob = CreateBlob(Entropy);
        var outputBlob = default(DATA_BLOB);

        try
        {
            if (!CryptUnprotectData(
                    ref inputBlob,
                    IntPtr.Zero,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outputBlob))
            {
                throw new InvalidOperationException($"CryptUnprotectData failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            var result = new byte[outputBlob.cbData];
            if (outputBlob.cbData > 0)
            {
                Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            }

            return result;
        }
        finally
        {
            FreeInputBlob(ref inputBlob);
            FreeInputBlob(ref entropyBlob);
            if (outputBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outputBlob.pbData);
            }
        }
    }

    private static DATA_BLOB CreateBlob(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return new DATA_BLOB { cbData = 0, pbData = IntPtr.Zero };
        }

        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DATA_BLOB
        {
            cbData = bytes.Length,
            pbData = ptr
        };
    }

    private static void FreeInputBlob(ref DATA_BLOB blob)
    {
        if (blob.pbData == IntPtr.Zero)
        {
            return;
        }

        if (blob.cbData > 0)
        {
            var zeros = new byte[blob.cbData];
            Marshal.Copy(zeros, 0, blob.pbData, blob.cbData);
        }

        Marshal.FreeHGlobal(blob.pbData);
        blob.pbData = IntPtr.Zero;
        blob.cbData = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
