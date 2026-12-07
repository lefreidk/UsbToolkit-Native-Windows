# UsbToolkit — Native Windows Desktop Edition (.NET 8 WPF + Win32)

- **Tool Name**: UsbToolkit
- **Developer**: Lefreid Khalil
- **Target**: Windows 10 / Windows 11 (x64)
- **Framework**: .NET 8 WPF + Win32 P/Invoke (`kernel32.dll` raw `\\.\PhysicalDrive` & volume locking)

## Capabilities
- **Removable USB Enumeration (`Win32DiskEngine.cs`)**: Lists removable/USB drives with capacity, drive letters, bus speed, and raw `\\.\PhysicalDriveN` streaming with `FSCTL_LOCK_VOLUME` / `FSCTL_DISMOUNT_VOLUME` and `CancellationToken` abort support.
- **ISO-9660 & Checksum Engine (`IsoAndHashEngine.cs`)**: Parses `CD001`, El Torito, MBR `0x55AA`, GPT `EFI PART`, and computes `MD5`, `SHA-1`, `SHA-256`, `SHA-512` asynchronously in 4 MB chunks.
- **Rufus WUE Builder (`WueGenerator.cs`)**: Generates `autounattend.xml` (TPM/Secure Boot/RAM bypass, BypassNRO, BitLocker, Telemetry, Local Account).
- **Ventoy Multi-Boot & Visual Boot Theme (`VentoyEngine.cs`)**: Live 16:9 GRUB2 boot preview with custom wallpaper scaling to `background.png`, `ventoy.json`, `theme.txt`, and ZIP export.

## Build Single-File `UsbToolkit.exe`
```powershell
dotnet publish UsbToolkit.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```
Or open `UsbToolkit.sln` in Visual Studio 2022/2026, or run the included GitHub Actions workflow.
