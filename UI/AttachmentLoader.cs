using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using LocalAIAgent.Core;

namespace LocalAIAgent.UI;

/// <summary>把拖入/粘贴/选择的文件转成图片 Base64 或文本附件。</summary>
public static class AttachmentLoader
{
    private const int MaxImageChars = 12_000_000;
    private const int MaxTextChars = 400_000;
    private const long MaxReadBytes = 5_000_000;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    public static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    public static Attachment? LoadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var name = Path.GetFileName(path);
            if (IsImage(path))
            {
                var bytes = File.ReadAllBytes(path);
                var extension = Path.GetExtension(path).ToLowerInvariant();
                var mime = extension switch
                {
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".gif" => "image/gif",
                    ".webp" => "image/webp",
                    ".bmp" => "image/bmp",
                    _ => "image/png",
                };
                if (extension == ".bmp") (bytes, mime) = ConvertBmpToPng(bytes);
                var dataUrl = "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
                if (dataUrl.Length > MaxImageChars) return null;
                return new Attachment
                {
                    Kind = "image", Name = name, Mime = mime, DataUrl = dataUrl, Size = dataUrl.Length,
                };
            }

            var info = new FileInfo(path);
            if (info.Length > MaxReadBytes) return null;
            var text = DecodeText(File.ReadAllBytes(path));
            if (text is null) return null;
            if (text.Length > MaxTextChars) text = text[..MaxTextChars] + "\n…（已截断）";
            return new Attachment
            {
                Kind = "text", Name = name, Text = text, Size = text.Length,
            };
        }
        catch (Exception ex)
        {
            Log.Warn("读取附件失败 {0}：{1}", path, ex.Message);
            return null;
        }
    }

    public static Attachment? LoadClipboardImage()
    {
        try
        {
            if (!System.Windows.Clipboard.ContainsImage()) return null;
            var image = System.Windows.Clipboard.GetImage();
            if (image is null) return null;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            var dataUrl = "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
            if (dataUrl.Length > MaxImageChars) return null;
            return new Attachment
            {
                Kind = "image", Name = "剪贴板图片.png", Mime = "image/png", DataUrl = dataUrl,
                Size = dataUrl.Length,
            };
        }
        catch (Exception ex)
        {
            Log.Warn("读取剪贴板图片失败：{0}", ex.Message);
            return null;
        }
    }

    private static (byte[] Bytes, string Mime) ConvertBmpToPng(byte[] bytes)
    {
        try
        {
            using var input = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(decoder.Frames[0]));
            using var output = new MemoryStream();
            encoder.Save(output);
            return (output.ToArray(), "image/png");
        }
        catch
        {
            return (bytes, "image/bmp");
        }
    }

    private static string? DecodeText(byte[] bytes)
    {
        try
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                bytes = bytes[3..];
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding("GB18030").GetString(bytes);
            }
        }
        catch
        {
            return null;
        }
    }
}
