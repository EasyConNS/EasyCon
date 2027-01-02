using OpenCvSharp;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;

namespace EasyCon.Capture;

/// <summary>OpenCV/System.Drawing 标签缓存与位图转换（纯 JSON 模型在 EasyCon.Schema）。</summary>
public static class ImgLabelExecution
{
    private sealed class Cache
    {
        public readonly object Lock = new();
        public string Base64 = string.Empty;
        public Mat? Bgr;
        public Mat? Rgba;
        public Image? Image;
    }

    private static readonly ConditionalWeakTable<ImgLabel, Cache> Caches = new();

    private static Cache GetCache(ImgLabel label) => Caches.GetValue(label, static _ => new Cache());

    public static Image GetImage(this ImgLabel self)
    {
        Cache cache = GetCache(self);
        lock (cache.Lock)
        {
            string current = self.ImgBase64;
            if (cache.Image != null && cache.Base64 == current)
                return cache.Image;
            cache.Image?.Dispose();
            cache.Base64 = current;
            cache.Image = Base64StringToImage(current, self.searchMethod);
            return cache.Image;
        }
    }

    public static void SetImage(this ImgLabel self, Image img)
    {
        if (!self.searchMethod.IsImageMethod()) return;
        self.ImgBase64 = ImageToBase64(img);
        Cache cache = GetCache(self);
        lock (cache.Lock)
        {
            cache.Image?.Dispose();
            cache.Image = null;
            cache.Base64 = self.ImgBase64;
        }
    }

    internal static Rect RoundRect(this ImgLabel self) => new(self.RangeX, self.RangeY, self.RangeWidth, self.RangeHeight);

    internal static Mat GetCachedTargetMat(this ImgLabel self)
    {
        Cache cache = GetCache(self);
        lock (cache.Lock)
        {
            string current = self.ImgBase64;
            if (cache.Bgr == null || cache.Base64 != current)
            {
                ResetMats(cache);
                cache.Base64 = current;
                cache.Bgr = Convert.FromBase64String(current).ToMat();
            }
            return cache.Bgr.Clone();
        }
    }

    internal static Mat GetCachedTargetMatRGBA(this ImgLabel self)
    {
        Cache cache = GetCache(self);
        lock (cache.Lock)
        {
            string current = self.ImgBase64;
            if (cache.Rgba == null || cache.Base64 != current)
            {
                ResetMats(cache);
                cache.Base64 = current;
                cache.Rgba = Cv2.ImDecode(Convert.FromBase64String(current), ImreadModes.Unchanged);
            }
            return cache.Rgba.Clone();
        }
    }

    private static void ResetMats(Cache cache)
    {
        cache.Bgr?.Dispose();
        cache.Rgba?.Dispose();
        cache.Bgr = null;
        cache.Rgba = null;
    }

    private static bool IsBase64String(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (s.Length % 4 != 0) return false;

        try
        {
            _ = Convert.FromBase64String(s);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Image Base64StringToImage(string basestr, SearchMethod method)
    {
        if (IsBase64String(basestr) && method.IsImageMethod())
        {
            byte[] imageBytes = Convert.FromBase64String(basestr);
            using var ms = new MemoryStream(imageBytes);
            using var image = Image.FromStream(ms, true, true);
            return new Bitmap(image);
        }
        else
        {
            var txtImg = new Bitmap(200, 50);
            using Graphics g = Graphics.FromImage(txtImg);
            g.Clear(Color.White);

            var font = new Font("Arial", 20, FontStyle.Bold);
            Brush textBrush = Brushes.Black;

            var point = new PointF(5, 20);
            g.DrawString(basestr, font, textBrush, point);
            return txtImg;
        }
    }

    private static string ImageToBase64(Image bmp)
    {
        var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        byte[] arr = new byte[ms.Length];
        ms.Position = 0;
        ms.Read(arr, 0, (int)ms.Length);
        ms.Close();
        return Convert.ToBase64String(arr);
    }
}