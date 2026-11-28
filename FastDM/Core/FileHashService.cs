using System.IO;
using System.Security.Cryptography;

namespace FastDM.Core;

public sealed record FileHashResult(string Md5, string Sha256, long FileSize);

public static class FileHashService
{
    public static async Task<FileHashResult> ComputeAsync(
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("文件不存在", filePath);

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 256 * 1024,
            useAsync: true);

        long total = fs.Length;
        long processed = 0;
        byte[] buffer = new byte[256 * 1024];

        while (true)
        {
            int read = await fs.ReadAsync(buffer, ct);
            if (read == 0)
                break;

            md5.AppendData(buffer, 0, read);
            sha256.AppendData(buffer, 0, read);
            processed += read;

            if (total > 0)
                progress?.Report(Math.Min(100.0, processed * 100.0 / total));
        }

        progress?.Report(100.0);

        return new FileHashResult(
            Md5: Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
            Sha256: Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant(),
            FileSize: total);
    }

    public static bool? VerifyExpectedHash(FileHashResult actual, string? expectedInput)
    {
        var cleaned = (expectedInput ?? string.Empty).Trim().Replace(" ", "").Replace("-", "").ToLowerInvariant();
        if (string.IsNullOrEmpty(cleaned))
            return null;

        if (cleaned.Length == 32)
            return string.Equals(actual.Md5, cleaned, StringComparison.OrdinalIgnoreCase);

        if (cleaned.Length == 64)
            return string.Equals(actual.Sha256, cleaned, StringComparison.OrdinalIgnoreCase);

        return string.Equals(actual.Md5, cleaned, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(actual.Sha256, cleaned, StringComparison.OrdinalIgnoreCase);
    }
}
