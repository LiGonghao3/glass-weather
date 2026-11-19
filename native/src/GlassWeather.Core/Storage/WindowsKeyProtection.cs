using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GlassWeather.Core.Storage;

[SupportedOSPlatform("windows")]
internal static partial class WindowsKeyProtection
{
    private const uint UiForbidden = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Length;
        public nint Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CryptProtectData(ref Blob input, string? description, nint entropy, nint reserved,
        nint prompt, uint flags, out Blob output);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    private static partial int CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved,
        nint prompt, uint flags, out Blob output);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);

    internal static byte[] Protect(byte[] bytes) => Transform(bytes, true);
    internal static byte[] Unprotect(byte[] bytes) => Transform(bytes, false);

    private static unsafe byte[] Transform(byte[] bytes, bool protect)
    {
        fixed (byte* pointer = bytes)
        {
            var input = new Blob { Length = bytes.Length, Data = (nint)pointer };
            Blob output;
            var result = protect
                ? CryptProtectData(ref input, null, 0, 0, 0, UiForbidden, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, UiForbidden, out output);
            if (result == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var data = new byte[output.Length];
                Marshal.Copy(output.Data, data, 0, data.Length);
                return data;
            }
            finally
            {
                if (!protect) CryptographicOperations.ZeroMemory(new Span<byte>((void*)output.Data, output.Length));
                LocalFree(output.Data);
            }
        }
    }
}

internal static class QWeatherKey
{
    internal static string Encode(string? key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI requires Windows.");
        var bytes = Encoding.UTF8.GetBytes(key);
        try { return "dpapi-u:" + Convert.ToBase64String(WindowsKeyProtection.Protect(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static string Decode(string? encoded, string profile)
    {
        if (string.IsNullOrEmpty(encoded)) return "";
        byte[]? plain = null;
        try
        {
            if (encoded.StartsWith("plain:", StringComparison.Ordinal))
                plain = Convert.FromBase64String(encoded[6..]);
            else if (OperatingSystem.IsWindows() && encoded.StartsWith("dpapi-u:", StringComparison.Ordinal))
                plain = WindowsKeyProtection.Unprotect(Convert.FromBase64String(encoded[8..]));
            else if (OperatingSystem.IsWindows() && encoded.StartsWith("dpapi:", StringComparison.Ordinal))
                plain = DecodeChromium(Convert.FromBase64String(encoded[6..]), profile);
            return plain == null ? "" : Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or Win32Exception or FormatException or
            JsonException or IOException or UnauthorizedAccessException)
        {
            return "";
        }
        finally
        {
            if (plain != null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] DecodeChromium(byte[] encrypted, string profile)
    {
        if (!encrypted.AsSpan().StartsWith("v10"u8))
            return WindowsKeyProtection.Unprotect(encrypted);

        const int prefixLength = 3;
        const int nonceLength = 12;
        const int tagLength = 16;
        if (encrypted.Length < prefixLength + nonceLength + tagLength)
            throw new CryptographicException("Invalid OSCrypt payload.");
        using var localState = JsonDocument.Parse(File.ReadAllText(Path.Combine(profile, "Local State")));
        var wrapped = Convert.FromBase64String(localState.RootElement.Get("os_crypt").Text("encrypted_key") ?? "");
        if (!wrapped.AsSpan().StartsWith("DPAPI"u8))
            throw new CryptographicException("Invalid OSCrypt key.");
        var key = WindowsKeyProtection.Unprotect(wrapped[5..]);
        var output = new byte[encrypted.Length - prefixLength - nonceLength - tagLength];
        try
        {
            using var aes = new AesGcm(key, tagLength);
            aes.Decrypt(encrypted.AsSpan(prefixLength, nonceLength), encrypted.AsSpan(prefixLength + nonceLength, output.Length),
                encrypted.AsSpan(encrypted.Length - tagLength, tagLength), output);
            return output;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(output);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
