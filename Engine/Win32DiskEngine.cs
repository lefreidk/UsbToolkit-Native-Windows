using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace UsbToolkit.Windows.Engine;

public sealed record UsbDriveInfo(
    string DriveLetter,
    string VolumeLabel,
    string FileSystem,
    long TotalBytes,
    long FreeBytes,
    int PhysicalDriveNumber,
    string FriendlyName,
    string BusTypeName,
    bool IsRemovableMedia
)
{
    public string PhysicalPath => PhysicalDriveNumber >= 0
        ? $@"\\.\PhysicalDrive{PhysicalDriveNumber}"
        : DriveLetter;

    public string DisplaySize
    {
        get
        {
            double gb = TotalBytes / (1024.0 * 1024.0 * 1024.0);
            return $"{gb:F1} GB";
        }
    }

    public string DisplayTitle =>
        $"{DriveLetter.TrimEnd('\\')} · {(string.IsNullOrWhiteSpace(VolumeLabel) ? FriendlyName : VolumeLabel)} ({DisplaySize})";
}

public sealed record WriteProgressInfo(
    long BytesWritten,
    long TotalBytes,
    double Percent,
    double MegabytesPerSec,
    string StatusMessage
);

public static class Win32DiskEngine
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    private const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;

    private const uint FSCTL_LOCK_VOLUME = 0x00090018;
    private const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;
    private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
    private const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
    private const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;

    private const int BusTypeUsb = 7;

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_DEVICE_NUMBER
    {
        public uint DeviceType;
        public uint DeviceNumber;
        public uint PartitionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY
    {
        public uint PropertyId;
        public uint QueryType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1)]
        public byte[] AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_DEVICE_DESCRIPTOR_HEADER
    {
        public uint Version;
        public uint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_DEVICE_DESCRIPTOR
    {
        public uint Version;
        public uint Size;
        public byte DeviceType;
        public byte DeviceTypeModifier;
        [MarshalAs(UnmanagedType.U1)]
        public bool RemovableMedia;
        [MarshalAs(UnmanagedType.U1)]
        public bool CommandQueueing;
        public uint VendorIdOffset;
        public uint ProductIdOffset;
        public uint ProductRevisionOffset;
        public uint SerialNumberOffset;
        public int BusType;
        public uint RawPropertiesLength;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped
    );

    public static List<UsbDriveInfo> ScanUsbDrives(bool includeUsbFixedDrives = true)
    {
        var list = new List<UsbDriveInfo>();
        DriveInfo[] drives = DriveInfo.GetDrives();

        // Bounded iteration over OS drive letters
        for (int i = 0; i < drives.Length; i++)
        {
            DriveInfo d = drives[i];
            if (d.DriveType != DriveType.Removable && (!includeUsbFixedDrives || d.DriveType != DriveType.Fixed))
            {
                continue;
            }

            string letter = d.Name.TrimEnd('\\');
            string volumePath = $@"\\.\{letter}";

            int physNum = TryGetPhysicalDriveNumber(volumePath);
            var descriptor = QueryStorageDescriptor(physNum >= 0 ? $@"\\.\PhysicalDrive{physNum}" : volumePath);

            bool isUsbBus = descriptor.BusType == BusTypeUsb;
            if (d.DriveType == DriveType.Fixed && !isUsbBus)
            {
                // Safety guard: never expose internal SATA/NVMe system drives
                continue;
            }

            long totalBytes = 0;
            long freeBytes = 0;
            string label = "";
            string fs = "RAW";

            try
            {
                if (d.IsReady)
                {
                    totalBytes = d.TotalSize;
                    freeBytes = d.TotalFreeSpace;
                    label = d.VolumeLabel;
                    fs = d.DriveFormat;
                }
            }
            catch
            {
                // Unformatted or raw USB media
            }

            if (totalBytes <= 0 && physNum >= 0)
            {
                totalBytes = TryGetPhysicalDiskLength($@"\\.\PhysicalDrive{physNum}");
            }

            string friendly = string.IsNullOrWhiteSpace(descriptor.ProductName)
                ? (isUsbBus ? "USB Mass Storage Drive" : "Removable Drive")
                : descriptor.ProductName;

            list.Add(new UsbDriveInfo(
                DriveLetter: d.Name,
                VolumeLabel: label,
                FileSystem: fs,
                TotalBytes: totalBytes,
                FreeBytes: freeBytes,
                PhysicalDriveNumber: physNum,
                FriendlyName: friendly,
                BusTypeName: isUsbBus ? "USB" : d.DriveType.ToString(),
                IsRemovableMedia: d.DriveType == DriveType.Removable || descriptor.RemovableMedia
            ));
        }

        return list;
    }

    public static Task WriteRawImageToDriveAsync(
        UsbDriveInfo targetDrive,
        string imagePath,
        IProgress<WriteProgressInfo> progress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            if (targetDrive.PhysicalDriveNumber < 0)
            {
                throw new InvalidOperationException("Cannot resolve PhysicalDrive number for selected USB device.");
            }

            if (!File.Exists(imagePath))
            {
                throw new FileNotFoundException("Selected ISO/IMG file was not found.", imagePath);
            }

            var fileInfo = new FileInfo(imagePath);
            long totalBytes = fileInfo.Length;
            if (totalBytes <= 0)
            {
                throw new InvalidOperationException("Source image is empty.");
            }

            if (targetDrive.TotalBytes > 0 && totalBytes > targetDrive.TotalBytes)
            {
                throw new InvalidOperationException("Source image is larger than the target USB capacity.");
            }

            string letter = targetDrive.DriveLetter.TrimEnd('\\');
            string volumePath = $@"\\.\{letter}";
            string physPath = $@"\\.\PhysicalDrive{targetDrive.PhysicalDriveNumber}";

            using SafeFileHandle volumeHandle = CreateFileW(
                volumePath,
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            bool volumeLocked = false;
            try
            {
                if (!volumeHandle.IsInvalid)
                {
                    volumeLocked = DeviceIoControl(volumeHandle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                    DeviceIoControl(volumeHandle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                }

                using SafeFileHandle diskHandle = CreateFileW(
                    physPath,
                    GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_WRITE_THROUGH | FILE_FLAG_NO_BUFFERING,
                    IntPtr.Zero);

                if (diskHandle.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new IOException($"Unable to open {physPath} for raw write (Win32 error {err}). Ensure UsbToolkit is running as Administrator.");
                }

                const int chunkSize = 65536; // 64 KB sector-aligned buffer
                const int sectorSize = 512;
                byte[] buffer = new byte[chunkSize];
                long writtenTotal = 0;
                var startTime = DateTime.UtcNow;

                using FileStream fs = new(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, chunkSize, FileOptions.SequentialScan);
                while (writtenTotal < totalBytes)
                {
                    ct.ThrowIfCancellationRequested();

                    int bytesRead = fs.Read(buffer, 0, chunkSize);
                    if (bytesRead <= 0) break;

                    // Pad tail to 512-byte sector alignment for FILE_FLAG_NO_BUFFERING
                    int alignedToWrite = ((bytesRead + sectorSize - 1) / sectorSize) * sectorSize;
                    if (alignedToWrite > bytesRead)
                    {
                        Array.Clear(buffer, bytesRead, alignedToWrite - bytesRead);
                    }

                    if (!WriteFile(diskHandle, buffer, (uint)alignedToWrite, out uint bytesWritten, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        throw new IOException($"Raw WriteFile failed at offset {writtenTotal} (Win32 error {err}).");
                    }

                    writtenTotal = Math.Min(totalBytes, writtenTotal + bytesRead);
                    double elapsed = Math.Max(0.1, (DateTime.UtcNow - startTime).TotalSeconds);
                    double mbps = (writtenTotal / (1024.0 * 1024.0)) / elapsed;
                    double pct = (writtenTotal * 100.0) / totalBytes;

                    progress.Report(new WriteProgressInfo(
                        BytesWritten: writtenTotal,
                        TotalBytes: totalBytes,
                        Percent: pct,
                        MegabytesPerSec: mbps,
                        StatusMessage: $"Writing {physPath} · {pct:F1}% ({mbps:F1} MB/s)"
                    ));
                }
            }
            finally
            {
                if (volumeLocked && !volumeHandle.IsInvalid)
                {
                    DeviceIoControl(volumeHandle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                }
            }
        }, ct);
    }

    private static int TryGetPhysicalDriveNumber(string devicePath)
    {
        using SafeFileHandle handle = CreateFileW(
            devicePath,
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid) return -1;

        int structSize = Marshal.SizeOf<STORAGE_DEVICE_NUMBER>();
        IntPtr ptr = Marshal.AllocHGlobal(structSize);
        try
        {
            if (DeviceIoControl(handle, IOCTL_STORAGE_GET_DEVICE_NUMBER, IntPtr.Zero, 0, ptr, (uint)structSize, out _, IntPtr.Zero))
            {
                var info = Marshal.PtrToStructure<STORAGE_DEVICE_NUMBER>(ptr);
                return (int)info.DeviceNumber;
            }
            return -1;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static long TryGetPhysicalDiskLength(string physPath)
    {
        using SafeFileHandle handle = CreateFileW(
            physPath,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid) return 0;

        IntPtr ptr = Marshal.AllocHGlobal(8);
        try
        {
            if (DeviceIoControl(handle, IOCTL_DISK_GET_LENGTH_INFO, IntPtr.Zero, 0, ptr, 8, out _, IntPtr.Zero))
            {
                return Marshal.ReadInt64(ptr);
            }
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private sealed record StorageDescriptorResult(int BusType, bool RemovableMedia, string ProductName);

    private static StorageDescriptorResult QueryStorageDescriptor(string devicePath)
    {
        using SafeFileHandle handle = CreateFileW(
            devicePath,
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid) return new StorageDescriptorResult(0, false, "");

        var query = new STORAGE_PROPERTY_QUERY
        {
            PropertyId = 0, // StorageDeviceProperty
            QueryType = 0,  // PropertyStandardQuery
            AdditionalParameters = new byte[1]
        };

        int querySize = Marshal.SizeOf<STORAGE_PROPERTY_QUERY>();
        IntPtr queryPtr = Marshal.AllocHGlobal(querySize);
        const int outBufferSize = 1024;
        IntPtr outPtr = Marshal.AllocHGlobal(outBufferSize);

        try
        {
            Marshal.StructureToPtr(query, queryPtr, false);
            if (!DeviceIoControl(
                    handle,
                    IOCTL_STORAGE_QUERY_PROPERTY,
                    queryPtr,
                    (uint)querySize,
                    outPtr,
                    (uint)outBufferSize,
                    out uint bytesReturned,
                    IntPtr.Zero) || bytesReturned < Marshal.SizeOf<STORAGE_DEVICE_DESCRIPTOR>())
            {
                return new StorageDescriptorResult(0, false, "");
            }

            var desc = Marshal.PtrToStructure<STORAGE_DEVICE_DESCRIPTOR>(outPtr);
            byte[] raw = new byte[bytesReturned];
            Marshal.Copy(outPtr, raw, 0, (int)bytesReturned);

            string vendor = ReadAsciiZ(raw, desc.VendorIdOffset);
            string product = ReadAsciiZ(raw, desc.ProductIdOffset);
            string combined = $"{vendor} {product}".Trim();

            return new StorageDescriptorResult(desc.BusType, desc.RemovableMedia, combined);
        }
        finally
        {
            Marshal.FreeHGlobal(queryPtr);
            Marshal.FreeHGlobal(outPtr);
        }
    }

    private static string ReadAsciiZ(byte[] data, uint offset)
    {
        if (offset == 0 || offset >= data.Length) return "";
        int end = (int)offset;
        while (end < data.Length && data[end] != 0)
        {
            end++;
        }
        return Encoding.ASCII.GetString(data, (int)offset, end - (int)offset).Trim();
    }
}
