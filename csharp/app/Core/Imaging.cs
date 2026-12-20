using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace FaceGallery.Core;

/// <summary>BGRA pixels, already rotated upright.</summary>
public sealed record Pixels(byte[] Bgra, int Width, int Height);

public sealed record DecodedImage(Pixels Pixels, int OriginalWidth, int OriginalHeight, DateTime? Taken);

public sealed record VideoInfo(int Width, int Height, TimeSpan Duration, DateTime? Taken, MediaComposition Composition);

/// <summary>Decoding goes through Windows' own codecs, so no unsigned native libraries ship with the app.</summary>
public static class Imaging
{
    public static async Task<DecodedImage> LoadAsync(string path, int maxSide, bool readDate = false)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var stream = fs.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var pixels = await ReadAsync(decoder, maxSide);
        var taken = readDate ? await ReadTakenAsync(decoder) : null;
        return new(pixels, (int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight, taken);
    }

    static async Task<Pixels> ReadAsync(BitmapDecoder decoder, int maxSide)
    {
        double scale = Math.Min(1.0, (double)maxSide / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        uint w = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale)), h = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale));
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        bool swapped = decoder.OrientedPixelWidth != decoder.PixelWidth;
        return new(data.DetachPixelData(), (int)(swapped ? h : w), (int)(swapped ? w : h));
    }

    static async Task<DateTime?> ReadTakenAsync(BitmapDecoder decoder)
    {
        try
        {
            var props = await decoder.BitmapProperties.GetPropertiesAsync(["System.Photo.DateTaken"]);
            if (props.TryGetValue("System.Photo.DateTaken", out var v) && v.Value is DateTimeOffset d && d.Year > 1900) return d.LocalDateTime;
        }
        catch { /* format without metadata support (BMP, GIF) */ }
        return null;
    }

    public static async Task<byte[]> EncodeJpegAsync(Pixels p, int maxSide)
    {
        using var mem = new InMemoryRandomAccessStream();
        var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.82f, Windows.Foundation.PropertyType.Single) };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, mem, options);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)p.Width, (uint)p.Height, 96, 96, p.Bgra);
        double scale = Math.Min(1.0, (double)maxSide / Math.Max(p.Width, p.Height));
        if (scale < 1)
        {
            encoder.BitmapTransform.ScaledWidth = Math.Max(1, (uint)(p.Width * scale));
            encoder.BitmapTransform.ScaledHeight = Math.Max(1, (uint)(p.Height * scale));
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        await encoder.FlushAsync();
        mem.Seek(0);
        var bytes = new byte[mem.Size];
        await mem.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        return bytes;
    }

    /// <summary>Square crop around a face with margin, clamped to the image.</summary>
    public static Pixels CropFace(Pixels p, float x, float y, float w, float h)
    {
        int side = Math.Max(1, Math.Min((int)(Math.Max(w, h) * 1.5f), Math.Min(p.Width, p.Height)));
        int left = Math.Clamp((int)(x + w / 2 - side / 2f), 0, p.Width - side);
        int top = Math.Clamp((int)(y + h / 2 - side / 2f), 0, p.Height - side);
        var dst = new byte[side * side * 4];
        for (int r = 0; r < side; r++)
            System.Buffer.BlockCopy(p.Bgra, ((top + r) * p.Width + left) * 4, dst, r * side * 4, side * 4);
        return new(dst, side, side);
    }

    public static async Task<VideoInfo> OpenVideoAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        var props = await file.Properties.GetVideoPropertiesAsync();
        DateTime? taken = null;
        var extra = await props.RetrievePropertiesAsync(["System.Media.DateEncoded"]);
        if (extra.TryGetValue("System.Media.DateEncoded", out var v) && v is DateTimeOffset d && d.Year > 1970) taken = d.LocalDateTime;

        var clip = await MediaClip.CreateFromFileAsync(file);
        var enc = clip.GetVideoEncodingProperties();
        int w = (int)enc.Width, h = (int)enc.Height;
        if (props.Orientation is VideoOrientation.Rotate90 or VideoOrientation.Rotate270) (w, h) = (h, w);
        if (w == 0 || h == 0) throw new InvalidDataException("No readable video stream");
        var comp = new MediaComposition();
        comp.Clips.Add(clip);
        return new(w, h, clip.OriginalDuration, taken, comp);
    }

    /// <summary>Picture nearest to a moment. Key frames only: many times cheaper than decoding up to the exact frame.</summary>
    public static async Task<Pixels> VideoFrameAsync(VideoInfo v, TimeSpan at, int maxSide)
    {
        double s = Math.Min(1.0, (double)maxSide / Math.Max(v.Width, v.Height));
        using var img = await v.Composition.GetThumbnailAsync(at, Math.Max(2, (int)(v.Width * s)), Math.Max(2, (int)(v.Height * s)), VideoFramePrecision.NearestKeyFrame);
        return await ReadAsync(await BitmapDecoder.CreateAsync(img), maxSide);
    }
}
