using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UsbToolkit.Windows.Engine;

public sealed record VentoyThemePreset(
    string Id,
    string Name,
    string ResourceUri,
    string AccentHex
);

public sealed record VentoyIsoEntry(
    string FileName,
    string FullPath,
    long SizeBytes,
    string Alias,
    bool Persistent
);

public sealed class VentoyConfig
{
    public string ThemeId { get; set; } = "obsidian_grid";
    public string? CustomBackgroundPath { get; set; }
    public string DisplayMode { get; set; } = "GUI";
    public string Resolution { get; set; } = "1920x1080";
    public string DefaultImage { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 10;
    public bool EnablePersistence { get; set; } = false;
    public int PersistenceSizeMb { get; set; } = 4096;
    public string AccentColor { get; set; } = "#c1f477";
    public string MenuLabel { get; set; } = "UsbToolkit Multi-Boot · Lefreid Khalil";
}

public static class VentoyEngine
{
    public static readonly IReadOnlyList<VentoyThemePreset> Presets = new[]
    {
        new VentoyThemePreset(
            Id: "obsidian_grid",
            Name: "Obsidian Grid",
            ResourceUri: "pack://application:,,,/Assets/boot_bg_obsidian_grid.jpg",
            AccentHex: "#c1f477"
        ),
        new VentoyThemePreset(
            Id: "circuit_dark",
            Name: "Circuit Dark",
            ResourceUri: "pack://application:,,,/Assets/boot_bg_circuit_dark.jpg",
            AccentHex: "#8bbcff"
        ),
        new VentoyThemePreset(
            Id: "aurora_slate",
            Name: "Aurora Slate",
            ResourceUri: "pack://application:,,,/Assets/boot_bg_aurora_slate.jpg",
            AccentHex: "#e7bd79"
        )
    };

    public static string BuildVentoyJson(VentoyConfig config, IReadOnlyList<VentoyIsoEntry> isos)
    {
        var menuAliases = new List<object>();
        var persistenceList = new List<object>();

        foreach (var iso in isos)
        {
            if (!string.IsNullOrWhiteSpace(iso.Alias))
            {
                menuAliases.Add(new { image = $"/{iso.FileName}", alias = iso.Alias });
            }
            if (iso.Persistent && config.EnablePersistence)
            {
                persistenceList.Add(new
                {
                    image = $"/{iso.FileName}",
                    backend = $"/persistence/{Path.GetFileNameWithoutExtension(iso.FileName)}.dat"
                });
            }
        }

        var root = new Dictionary<string, object>
        {
            ["control"] = new object[]
            {
                new { VTOY_DEFAULT_MENU_MODE = config.DisplayMode == "GUI" ? "1" : "0" },
                new { VTOY_MENU_TIMEOUT = config.TimeoutSeconds.ToString() },
                new { VTOY_DEFAULT_IMAGE = string.IsNullOrWhiteSpace(config.DefaultImage) ? "" : $"/{config.DefaultImage}" }
            },
            ["theme"] = new
            {
                file = "/ventoy/theme/usbtoolkit/theme.txt",
                gfxmode = config.Resolution,
                display_mode = config.DisplayMode,
                ventoy_left = "8%",
                ventoy_top = "92%",
                ventoy_color = config.AccentColor
            }
        };

        if (menuAliases.Count > 0) root["menu_alias"] = menuAliases;
        if (persistenceList.Count > 0) root["persistence"] = persistenceList;

        return JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
    }

    public static string BuildGrubThemeTxt(VentoyConfig config)
    {
        return $@"# UsbToolkit Ventoy GRUB2 Theme
# Developer: Lefreid Khalil
title-text: ""{config.MenuLabel}""
title-color: ""#f0f4f6""
desktop-image: ""background.png""
desktop-color: ""#0b0f12""
terminal-box: ""terminal_box_*.png""
terminal-left: ""0""
terminal-top: ""0""
terminal-width: ""100%""
terminal-height: ""100%""

+ boot_menu {{
  left = 10%
  top = 20%
  width = 80%
  height = 56%
  item_color = ""#bdc8d0""
  selected_item_color = ""{config.AccentColor}""
  item_height = 36
  item_padding = 12
  item_spacing = 8
}}

+ label {{
  left = 10%
  top = 84%
  width = 80%
  align = ""center""
  color = ""#8795a1""
  text = ""Enter: Boot  |  F1: Help  |  F2: Browse  |  F5: Tools""
}}
";
    }

    public static async Task ExportVentoyPackZipAsync(
        string outputZipPath,
        VentoyConfig config,
        IReadOnlyList<VentoyIsoEntry> isos,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Render 1920x1080 PNG bytes on a helper STA or directly via WPF BitmapSource
        byte[] bgPngBytes = RenderBackgroundPngBytes(config);

        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(outputZipPath)) File.Delete(outputZipPath);

            using var archive = ZipFile.Open(outputZipPath, ZipArchiveMode.Create);

            WriteUtf8Entry(archive, "ventoy/ventoy.json", BuildVentoyJson(config, isos));
            WriteUtf8Entry(archive, "ventoy/theme/usbtoolkit/theme.txt", BuildGrubThemeTxt(config));
            WriteBytesEntry(archive, "ventoy/theme/usbtoolkit/background.png", bgPngBytes);
            WriteUtf8Entry(archive, "README-VENTOY.txt", BuildReadme(config, isos));
        }, ct);
    }

    private static byte[] RenderBackgroundPngBytes(VentoyConfig config)
    {
        BitmapImage source = new();
        source.BeginInit();
        source.CacheOption = BitmapCacheOption.OnLoad;

        if (!string.IsNullOrWhiteSpace(config.CustomBackgroundPath) && File.Exists(config.CustomBackgroundPath))
        {
            source.UriSource = new Uri(config.CustomBackgroundPath, UriKind.Absolute);
        }
        else
        {
            var preset = Presets[0];
            foreach (var p in Presets)
            {
                if (p.Id == config.ThemeId)
                {
                    preset = p;
                    break;
                }
            }
            source.UriSource = new Uri(preset.ResourceUri, UriKind.Absolute);
        }

        source.DecodePixelWidth = 1920;
        source.EndInit();

        BitmapSource outputBitmap = source;
        if (source.PixelWidth != 1920 || source.PixelHeight != 1080)
        {
            double scaleX = 1920.0 / Math.Max(1, source.PixelWidth);
            double scaleY = 1080.0 / Math.Max(1, source.PixelHeight);
            outputBitmap = new TransformedBitmap(source, new ScaleTransform(scaleX, scaleY));
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(outputBitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static void WriteUtf8Entry(ZipArchive archive, string entryPath, string content)
    {
        var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        using var stream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteBytesEntry(ZipArchive archive, string entryPath, byte[] bytes)
    {
        var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string BuildReadme(VentoyConfig config, IReadOnlyList<VentoyIsoEntry> isos)
    {
        var sb = new StringBuilder();
        sb.AppendLine("UsbToolkit Ventoy Visual Boot Pack");
        sb.AppendLine("Developer: Lefreid Khalil");
        sb.AppendLine();
        sb.AppendLine("Installation:");
        sb.AppendLine("1. Copy the extracted 'ventoy' folder to the root of your Ventoy USB partition.");
        sb.AppendLine($"2. Resolution: {config.Resolution} ({config.DisplayMode})");
        sb.AppendLine($"3. Queued ISOs ({isos.Count}):");
        foreach (var iso in isos)
        {
            sb.AppendLine($"   - /{iso.FileName} ({iso.Alias})");
        }
        return sb.ToString();
    }
}
