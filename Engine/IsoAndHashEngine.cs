using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UsbToolkit.Windows.Engine;

public sealed record IsoInspectionResult(
    string FileName,
    string FullPath,
    long FileSizeBytes,
    bool IsIso9660,
    string VolumeId,
    bool HasElToritoBoot,
    bool HasMbrSignature,
    bool HasGptHeader,
    string RecommendedScheme,
    string RecommendedTarget,
    string RecommendedFileSystem
)
{
    public string FormattedSize
    {
        get
        {
            double gb = FileSizeBytes / (1024.0 * 1024.0 * 1024.0);
            if (gb >= 1.0) return $"{gb:F2} GB";
            double mb = FileSizeBytes / (1024.0 * 1024.0);
            return $"{mb:F1} MB";
        }
    }
}

public sealed record ChecksumBundle(
    string Md5,
    string Sha1,
    string Sha256,
    string Sha512,
    double ElapsedSeconds
);

public static class IsoAndHashEngine
{
    public static Task<IsoInspectionResult> InspectImageAsync(string filePath, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException("Image file does not exist.", filePath);
            }

            var info = new FileInfo(filePath);
            byte[] header = new byte[Math.Min(40960, (int)info.Length)];

            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int totalRead = 0;
                while (totalRead < header.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = fs.Read(header, totalRead, header.Length - totalRead);
                    if (n <= 0) break;
                    totalRead += n;
                }
            }

            bool hasMbr = header.Length >= 512 && header[510] == 0x55 && header[511] == 0xAA;
            bool hasGpt = header.Length >= 520 && Encoding.ASCII.GetString(header, 512, 8) == "EFI PART";

            bool isIso9660 = false;
            string volumeId = Path.GetFileNameWithoutExtension(filePath);
            if (header.Length >= 0x8000 + 72)
            {
                string magic = Encoding.ASCII.GetString(header, 0x8001, 5);
                if (magic == "CD001")
                {
                    isIso9660 = true;
                    string rawVol = Encoding.ASCII.GetString(header, 0x8028, 32).Trim();
                    if (!string.IsNullOrWhiteSpace(rawVol))
                    {
                        volumeId = rawVol;
                    }
                }
            }

            bool hasElTorito = false;
            if (header.Length >= 0x8800 + 30)
            {
                string bootSig = Encoding.ASCII.GetString(header, 0x8807, 23);
                hasElTorito = bootSig.Contains("EL TORITO", StringComparison.OrdinalIgnoreCase);
            }

            string recScheme = hasGpt || info.Length > 4L * 1024 * 1024 * 1024 ? "GPT" : "MBR";
            string recTarget = recScheme == "GPT" ? "UEFI (non CSM)" : "BIOS or UEFI";
            string recFs = info.Length > 4L * 1024 * 1024 * 1024 ? "NTFS" : "FAT32";

            return new IsoInspectionResult(
                FileName: info.Name,
                FullPath: info.FullName,
                FileSizeBytes: info.Length,
                IsIso9660: isIso9660,
                VolumeId: volumeId,
                HasElToritoBoot: hasElTorito,
                HasMbrSignature: hasMbr,
                HasGptHeader: hasGpt,
                RecommendedScheme: recScheme,
                RecommendedTarget: recTarget,
                RecommendedFileSystem: recFs
            );
        }, ct);
    }

    public static Task<ChecksumBundle> ComputeChecksumsAsync(
        string filePath,
        IProgress<int> progress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException("Image file does not exist.", filePath);
            }

            var started = DateTime.UtcNow;
            long totalLength = new FileInfo(filePath).Length;
            long processed = 0;

            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);

            const int chunkSize = 4 * 1024 * 1024; // 4 MB bounded buffer
            byte[] buffer = new byte[chunkSize];

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, chunkSize, FileOptions.SequentialScan);
            int lastPercent = -1;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = fs.Read(buffer, 0, chunkSize);
                if (read <= 0) break;

                md5.AppendData(buffer, 0, read);
                sha1.AppendData(buffer, 0, read);
                sha256.AppendData(buffer, 0, read);
                sha512.AppendData(buffer, 0, read);

                processed += read;
                int pct = totalLength > 0 ? (int)((processed * 100L) / totalLength) : 100;
                if (pct != lastPercent)
                {
                    lastPercent = pct;
                    progress.Report(pct);
                }
            }

            progress.Report(100);
            double elapsed = (DateTime.UtcNow - started).TotalSeconds;

            return new ChecksumBundle(
                Md5: Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
                Sha1: Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant(),
                Sha256: Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant(),
                Sha512: Convert.ToHexString(sha512.GetHashAndReset()).ToLowerInvariant(),
                ElapsedSeconds: elapsed
            );
        }, ct);
    }
}
