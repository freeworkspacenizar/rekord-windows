using System;
using System.Collections.Specialized;
using System.IO;
using System.Media;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;
using WpfClipboard = System.Windows.Clipboard;
using WpfDataObject = System.Windows.DataObject;

namespace Rekord.SystemServices;

/// <summary>
/// Manages Windows clipboard operations (CF_HDROP file drops, native DIB/PNG screenshot copies)
/// and crisp audio feedback for screenshot captures.
/// </summary>
public static class ClipboardHelper
{
    public static bool CopyFileToClipboard(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        var files = new StringCollection { Path.GetFullPath(filePath) };
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                WpfClipboard.SetFileDropList(files);
                return true;
            }
            catch
            {
                Thread.Sleep(40);
            }
        }
        return false;
    }

    /// <summary>
    /// Encodes an SKBitmap off-thread into PNG bytes + BGRA buffer, then publishes both native
    /// Bitmap/PNG image formats and (optionally) CF_HDROP file drop onto the Windows STA clipboard.
    /// </summary>
    public static async Task<bool> CopyScreenshotAsync(SKBitmap bitmap, string? exportedFilePath = null)
    {
        // Clone pixels on caller thread safely, then encode PNG off the UI thread
        var width = bitmap.Width;
        var height = bitmap.Height;
        if (width <= 0 || height <= 0) return false;

        var copy = bitmap.Copy();
        byte[]? pngBytes = null;
        byte[]? bgraBytes = null;

        await Task.Run(() =>
        {
            try
            {
                using var img = SKImage.FromBitmap(copy);
                using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                pngBytes = data?.ToArray();
                bgraBytes = copy.Bytes;
            }
            finally
            {
                copy.Dispose();
            }
        }).ConfigureAwait(false);

        if (pngBytes is null || bgraBytes is null)
            return false;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return false;

        return await dispatcher.InvokeAsync(() =>
        {
            var dataObj = new WpfDataObject();

            // 1. Standard WPF/Win32 DIB bitmap for universal paste (Word, Paint, Slack, Discord, WhatsApp)
            var bmpSource = BitmapSource.Create(
                width, height,
                96, 96,
                PixelFormats.Bgra32,
                null,
                bgraBytes,
                width * 4
            );
            bmpSource.Freeze();
            dataObj.SetImage(bmpSource);

            // 2. PNG clipboard stream to preserve transparency in modern apps (Figma, Chrome, Discord)
            var pngStream = new MemoryStream(pngBytes, writable: false);
            dataObj.SetData("PNG", pngStream, autoConvert: false);

            // 3. Optional CF_HDROP so Explorer / file-drop targets also receive the exported file
            if (!string.IsNullOrWhiteSpace(exportedFilePath) && File.Exists(exportedFilePath))
            {
                var files = new StringCollection { Path.GetFullPath(exportedFilePath) };
                dataObj.SetFileDropList(files);
            }

            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    WpfClipboard.SetDataObject(dataObj, copy: true);
                    return true;
                }
                catch
                {
                    Thread.Sleep(40);
                }
            }
            return false;
        });
    }

    /// <summary>
    /// Converts an <see cref="SKBitmap"/> to a frozen WPF <see cref="BitmapSource"/> for instant UI display.
    /// </summary>
    public static BitmapSource ToWpfBitmapSource(SKBitmap bitmap)
    {
        var stride = bitmap.RowBytes;
        var bytes = bitmap.Bytes;
        var source = BitmapSource.Create(
            bitmap.Width,
            bitmap.Height,
            96, 96,
            PixelFormats.Bgra32,
            null,
            bytes,
            stride
        );
        source.Freeze();
        return source;
    }

    public static void PlayShutterSound()
    {
        _ = Task.Run(() =>
        {
            try
            {
                // Synthesize a crisp 45 ms soft mechanical shutter click WAV in memory
                const int sampleRate = 22050;
                const int samples = (int)(sampleRate * 0.045);
                using var ms = new MemoryStream(44 + samples * 2);
                using var bw = new BinaryWriter(ms);

                // RIFF header
                bw.Write("RIFF"u8);
                bw.Write(36 + samples * 2);
                bw.Write("WAVE"u8);
                bw.Write("fmt "u8);
                bw.Write(16);
                bw.Write((short)1); // PCM
                bw.Write((short)1); // Mono
                bw.Write(sampleRate);
                bw.Write(sampleRate * 2);
                bw.Write((short)2);
                bw.Write((short)16);
                bw.Write("data"u8);
                bw.Write(samples * 2);

                var rng = new Random(1337);
                for (var i = 0; i < samples; i++)
                {
                    var t = (double)i / samples;
                    var env = Math.Exp(-t * 14.0);
                    var click = Math.Sin(2.0 * Math.PI * 1650.0 * i / sampleRate) * 0.45
                              + (rng.NextDouble() * 2.0 - 1.0) * 0.35;
                    var val = (short)Math.Clamp(click * env * 12000.0, short.MinValue, short.MaxValue);
                    bw.Write(val);
                }
                bw.Flush();
                ms.Position = 0;

                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch
            {
                try { SystemSounds.Asterisk.Play(); } catch { }
            }
        });
    }
}
