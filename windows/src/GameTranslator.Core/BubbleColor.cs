// SPDX-License-Identifier: AGPL-3.0-only

namespace GameTranslator.Core;

/// <summary>
/// Telefon balonlarının zemin rengi: oyuncunun balonları MAVİ (beyaz yazı), karşı tarafınkiler beyaz/açık gri (koyu yazı).
/// Konum güvenilmez; renk güvenilir. Mac: mac/BubbleColor.swift. Piksel erişimi çağıranda: BGRA bayt tamponu + satır adımı verilir.
/// </summary>
public static class BubbleColor
{
    /// <summary>Sıkı mavi kuralı: B belirgin baskın ve doygunluk yeterli.</summary>
    public static bool IsBlue(double r, double g, double b)
    {
        var mx = Math.Max(r, Math.Max(g, b));
        var mn = Math.Min(r, Math.Min(g, b));
        if (mx <= 0) return false;
        return b > r + 40 && b > g + 15 && (mx - mn) / mx > 0.25;
    }

    /// <summary>
    /// <paramref name="rect"/>: satır kutusu (kareye göre normalize, sol-üst). Biraz genişletilmiş bölgenin EN SIK rengi (4 bit/kanal kutuları,
    /// kazanan kutunun ortalaması) balon zeminidir; yazı pikselleri azınlıkta kaldığı için dışarıda kalır. null: bölge okunamadı.
    /// </summary>
    /// <param name="bgra">B,G,R,A sıralı satırlar; <paramref name="stride"/> bir satırın bayt uzunluğu.</param>
    public static (double R, double G, double B)? DominantColor(ReadOnlySpan<byte> bgra, int stride, int width, int height, ScreenBox rect)
    {
        const double padX = 0.004;
        double w = width, h = height;
        var x0 = Math.Max(Math.Floor((rect.MinX - padX) * w), 0);
        var y0 = Math.Max(Math.Floor(rect.MinY * h), 0);
        var x1 = Math.Min(Math.Ceiling((rect.MaxX + padX) * w), w);
        var y1 = Math.Min(Math.Ceiling(rect.MaxY * h), h);
        double pw = x1 - x0, ph = y1 - y0;
        if (pw < 2 || ph < 2 || stride < width * 4 || bgra.Length < (long)stride * (height - 1) + width * 4L) return null;
        int cw = (int)Math.Min(pw, 96), ch = (int)Math.Min(ph, 48);
        var count = new int[4096];
        var sum = new long[4096 * 3];
        for (var j = 0; j < ch; j++)
        {
            var sy = Math.Min((int)(y0 + (j + 0.5) * ph / ch), height - 1);
            for (var i = 0; i < cw; i++)
            {
                var sx = Math.Min((int)(x0 + (i + 0.5) * pw / cw), width - 1);
                var o = sy * stride + sx * 4;
                int b = bgra[o], g = bgra[o + 1], r = bgra[o + 2];
                var k = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                count[k]++;
                sum[k * 3] += r; sum[k * 3 + 1] += g; sum[k * 3 + 2] += b;
            }
        }
        var best = 0;
        for (var k = 1; k < 4096; k++) if (count[k] > count[best]) best = k;
        if (count[best] == 0) return null;
        double n = count[best];
        return (sum[best * 3] / n, sum[best * 3 + 1] / n, sum[best * 3 + 2] / n);
    }

    /// <summary>true: mavi (oyuncunun balonu), false: beyaz/gri, null: okunamadı.</summary>
    public static bool? IsBlueBubble(ReadOnlySpan<byte> bgra, int stride, int width, int height, ScreenBox rect) =>
        DominantColor(bgra, stride, width, height, rect) is { } c ? IsBlue(c.R, c.G, c.B) : null;

    /// <summary>
    /// <see cref="ScreenText.Analyze"/>'ın bubbleBlue parametresi için: tam kare BGRA tamponunu yakalayan geri çağrı.
    /// Tampon, analiz bitene kadar geçerli kalmalıdır.
    /// </summary>
    public static Func<ScreenBox, bool?> ForFrame(byte[] bgra, int stride, int width, int height) =>
        rect => IsBlueBubble(bgra, stride, width, height, rect);

    /// <summary>
    /// Kutu bölgesini (kareye göre normalize, sol-üst) en çok <paramref name="maxW"/>×<paramref name="maxH"/> RGB ızgarasına örnekler
    /// (en yakın komşu). null: bölge okunamadı. Mac: CGContext'e çizilen kırpma.
    /// </summary>
    private static (byte[] Rgb, int Count)? SampleRgb(ReadOnlySpan<byte> bgra, int stride, int width, int height, ScreenBox box, int maxW, int maxH)
    {
        double w = width, h = height;
        var x0 = Math.Max(Math.Floor(box.MinX * w), 0);
        var y0 = Math.Max(Math.Floor(box.MinY * h), 0);
        var x1 = Math.Min(Math.Ceiling(box.MaxX * w), w);
        var y1 = Math.Min(Math.Ceiling(box.MaxY * h), h);
        double pw = x1 - x0, ph = y1 - y0;
        if (pw < 2 || ph < 2 || stride < width * 4 || bgra.Length < (long)stride * (height - 1) + width * 4L) return null;
        int cw = (int)Math.Min(pw, maxW), ch = (int)Math.Min(ph, maxH);
        var rgb = new byte[cw * ch * 3];
        var n = 0;
        for (var j = 0; j < ch; j++)
        {
            var sy = Math.Min((int)(y0 + (j + 0.5) * ph / ch), height - 1);
            for (var i = 0; i < cw; i++)
            {
                var sx = Math.Min((int)(x0 + (i + 0.5) * pw / cw), width - 1);
                var o = sy * stride + sx * 4;
                rgb[n++] = bgra[o + 2]; rgb[n++] = bgra[o + 1]; rgb[n++] = bgra[o];
            }
        }
        return (rgb, cw * ch);
    }

    /// <summary>
    /// "Ayna" kartı renkleri: kutu bölgesinin zemin rengi (nicemlenmiş histogramın en sık kutusu) ve yazı rengi (zeminle güçlü
    /// parlaklık farkı olan en sık renk; yoksa beyaz/siyah). "#rrggbb". null: bölge okunamadı.
    /// </summary>
    public static (string Bg, string Fg)? MirrorColors(ReadOnlySpan<byte> bgra, int stride, int width, int height, ScreenBox box) =>
        SampleRgb(bgra, stride, width, height, box, 128, 64) is { } s ? MirrorColorsOf(s.Rgb, s.Count) : null;

    /// <summary>
    /// Bölge düz renkli bir kart mı? Piksellerin en az yarısı baskın renge yakınsa (RGB uzaklığı ≤ 48) kart; değilse oyun yazıyı
    /// doğrudan sahnenin üstüne yazmıştır (kutusuz yazı). Bölge okunamazsa true.
    /// </summary>
    public static bool IsSolidCard(ReadOnlySpan<byte> bgra, int stride, int width, int height, ScreenBox box) =>
        SampleRgb(bgra, stride, width, height, box, 96, 48) is not { } s || IsSolid(s.Rgb, s.Count);

    internal static bool IsSolid(ReadOnlySpan<byte> rgb, int n)
    {
        if (n <= 0 || rgb.Length < n * 3) return true;
        var count = new int[512];
        for (var i = 0; i < n; i++) count[((rgb[i * 3] >> 5) << 6) | ((rgb[i * 3 + 1] >> 5) << 3) | (rgb[i * 3 + 2] >> 5)]++;
        var kb = 0;
        for (var k = 1; k < count.Length; k++) if (count[k] > count[kb]) kb = k;
        int br = ((kb >> 6) & 7) * 32 + 16, bg = ((kb >> 3) & 7) * 32 + 16, bb = (kb & 7) * 32 + 16;
        var near = 0;
        for (var i = 0; i < n; i++)
        {
            int dr = rgb[i * 3] - br, dg = rgb[i * 3 + 1] - bg, db = rgb[i * 3 + 2] - bb;
            if (dr * dr + dg * dg + db * db <= 48 * 48) near++;
        }
        return near >= 0.5 * n;
    }

    /// <summary>Saf mantık: RGB tampon (piksel başına R,G,B) üzerinden zemin ve yazı rengi.</summary>
    internal static (string Bg, string Fg)? MirrorColorsOf(ReadOnlySpan<byte> rgb, int n)
    {
        if (n <= 0 || rgb.Length < n * 3) return null;
        var count = new int[4096];
        var sum = new long[4096 * 3];
        for (var i = 0; i < n; i++)
        {
            int r = rgb[i * 3], g = rgb[i * 3 + 1], b = rgb[i * 3 + 2];
            var k = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
            count[k]++;
            sum[k * 3] += r; sum[k * 3 + 1] += g; sum[k * 3 + 2] += b;
        }
        (double R, double G, double B) Mean(int k) => (sum[k * 3] / (double)count[k], sum[k * 3 + 1] / (double)count[k], sum[k * 3 + 2] / (double)count[k]);
        static double Lum((double R, double G, double B) c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255;
        static string Hex((double R, double G, double B) c)
        {
            static string Part(double v) => ((int)Math.Max(0, Math.Min(255, Math.Round(v, MidpointRounding.AwayFromZero)))).ToString("x2", System.Globalization.CultureInfo.InvariantCulture);
            return "#" + Part(c.R) + Part(c.G) + Part(c.B);
        }
        var kb = 0;
        for (var k = 1; k < count.Length; k++) if (count[k] > count[kb]) kb = k;
        if (count[kb] == 0) return null;
        var bg = Mean(kb);
        var lb = Lum(bg);
        var best = -1;
        for (var k = 0; k < count.Length; k++)
        {
            if (count[k] == 0 || Math.Abs(Lum(Mean(k)) - lb) < 0.35) continue;
            if (best < 0 || count[k] > count[best]) best = k;
        }
        // Yazı pikselleri azınlıktır ama gürültü (tek piksel) olmamalı.
        if (best >= 0 && count[best] >= 0.01 * n) return (Hex(bg), Hex(Mean(best)));
        return (Hex(bg), lb < 0.5 ? "#ffffff" : "#000000");
    }
}
