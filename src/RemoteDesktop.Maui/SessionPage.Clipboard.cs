namespace RemoteDesktop.Maui;

/// <summary>Image clipboard PC ⇄ phone (text goes through MAUI's Clipboard in SessionPage).</summary>
public partial class SessionPage
{
    private const int MaxClipboardImageBytes = 16 * 1024 * 1024;

#if ANDROID
    private static global::Android.Content.ClipboardManager? NativeClipboard =>
        global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.ClipboardService)
            as global::Android.Content.ClipboardManager;

    /// <summary>PC copied a picture → put it on the phone clipboard as a content:// image.</summary>
    private void SetPhoneClipboardImage(byte[] png)
    {
        try
        {
            var ctx = global::Android.App.Application.Context;
            var dir = new Java.IO.File(ctx.CacheDir, "clipboard");
            dir.Mkdirs();
            foreach (var old in dir.ListFiles() ?? Array.Empty<Java.IO.File>()) old.Delete();   // keep only the latest
            var file = new Java.IO.File(dir, $"pc-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            File.WriteAllBytes(file.AbsolutePath, png);
            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(ctx, ctx.PackageName + ".fileprovider", file);
            var clip = global::Android.Content.ClipData.NewUri(ctx.ContentResolver, "Gambar dari PC", uri);
            NativeClipboard!.PrimaryClip = clip;
            ShowStatus("Gambar dari PC disalin ke HP");
            HideStatusSoon();
        }
        catch { /* clipboard image is best-effort */ }
    }

    /// <summary>If the phone clipboard holds an image, return it as PNG bytes (else null).</summary>
    private static byte[]? GetPhoneClipboardImagePng()
    {
        try
        {
            var clip = NativeClipboard?.PrimaryClip;
            if (clip is null || clip.ItemCount == 0) return null;
            var uri = clip.GetItemAt(0)?.Uri;
            if (uri is null) return null;
            var resolver = global::Android.App.Application.Context.ContentResolver!;
            var type = resolver.GetType(uri) ?? "";
            if (!type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            using var input = resolver.OpenInputStream(uri);
            if (input is null) return null;
            using var bmp = global::Android.Graphics.BitmapFactory.DecodeStream(input);
            if (bmp is null) return null;
            using var ms = new MemoryStream();
            bmp.Compress(global::Android.Graphics.Bitmap.CompressFormat.Png!, 100, ms);
            return ms.Length <= MaxClipboardImageBytes ? ms.ToArray() : null;
        }
        catch { return null; }
    }
#else
    private void SetPhoneClipboardImage(byte[] png) { }
    private static byte[]? GetPhoneClipboardImagePng() => null;
#endif
}
