using System.Runtime.InteropServices;
using System.Text;

namespace FastDM.Core;

/// <summary>
/// 基于 Windows 原生 DPAPI (CryptProtectData / CryptUnprotectData, CurrentUser 作用域) 的敏感配置加解密工具。
/// 零第三方依赖，并向下兼容旧版明文配置自动平滑迁移。
/// </summary>
public static class SecretProtector
{
    private const string EncryptedPrefix = "dpapi:";
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FastDM.SecretProtector.v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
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

    public static bool IsProtected(string? value) =>
        !string.IsNullOrEmpty(value) &&
        value.StartsWith(EncryptedPrefix, StringComparison.Ordinal);

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;
        if (IsProtected(plainText))
            return plainText;

        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        DATA_BLOB inBlob = default;
        DATA_BLOB entropyBlob = default;
        DATA_BLOB outBlob = default;

        try
        {
            inBlob = AllocBlob(plainBytes);
            entropyBlob = AllocBlob(Entropy);

            if (!CryptProtectData(
                    ref inBlob,
                    "FastDM",
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN,
                    out outBlob))
            {
                return plainText;
            }

            byte[] cipherBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, cipherBytes, 0, outBlob.cbData);
            return EncryptedPrefix + Convert.ToBase64String(cipherBytes);
        }
        finally
        {
            FreeManagedBlob(inBlob);
            FreeManagedBlob(entropyBlob);
            if (outBlob.pbData != IntPtr.Zero)
                LocalFree(outBlob.pbData);
        }
    }

    public static string Unprotect(string? storedValue)
    {
        if (string.IsNullOrEmpty(storedValue))
            return string.Empty;
        if (!IsProtected(storedValue))
            return storedValue; // 兼容旧版明文配置

        byte[] cipherBytes;
        try
        {
            cipherBytes = Convert.FromBase64String(storedValue[EncryptedPrefix.Length..]);
        }
        catch
        {
            return string.Empty;
        }

        DATA_BLOB inBlob = default;
        DATA_BLOB entropyBlob = default;
        DATA_BLOB outBlob = default;

        try
        {
            inBlob = AllocBlob(cipherBytes);
            entropyBlob = AllocBlob(Entropy);

            if (!CryptUnprotectData(
                    ref inBlob,
                    IntPtr.Zero,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN,
                    out outBlob))
            {
                return string.Empty;
            }

            byte[] plainBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            FreeManagedBlob(inBlob);
            FreeManagedBlob(entropyBlob);
            if (outBlob.pbData != IntPtr.Zero)
                LocalFree(outBlob.pbData);
        }
    }

    private static DATA_BLOB AllocBlob(byte[] data)
    {
        IntPtr ptr = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, ptr, data.Length);
        return new DATA_BLOB { cbData = data.Length, pbData = ptr };
    }

    private static void FreeManagedBlob(DATA_BLOB blob)
    {
        if (blob.pbData != IntPtr.Zero)
            Marshal.FreeHGlobal(blob.pbData);
    }
}
