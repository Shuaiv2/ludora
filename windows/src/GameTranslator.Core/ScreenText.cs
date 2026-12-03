// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;

namespace GameTranslator.Core;

/// <summary>Tam kare OCR'ından gelen tek satır. Kutu tüm karede normalize (0..1), başlangıç SOL-ÜST. Mac: ScreenLine.</summary>
/// <param name="BlueBubble">Yalnızca telefon balonu: zemin MAVİ mi? null: bilinmiyor (analyze'ın bubbleBlue geri çağrısı/konum kuralı kullanılır).</param>
public sealed record ScreenLine(string Text, ScreenBox Rect, float Confidence = 1, bool? BlueBubble = null);

public enum ScreenMode { Game, Map, Menu, Phone }

public enum ScreenKind { Objective, Info, Notify, Description, Phone, Vehicle, Prompt, Menu }

/// <summary>
/// Araç bilgi panelindeki, düğme isteminde ya da sol listedeki tek hücre (etiket ya da sözcük değer). Sayı/para/puan değerleri
/// hücre olmaz (dokunulmaz). Mac: VehicleCell.
/// </summary>
/// <param name="Translated">Sözlükten gelen BÜYÜK HARF Türkçe; null ise normal çevirmenle çevrilir.</param>
/// <param name="MaxRight">Yalnızca etiket: Türkçenin sağa uzayabileceği en uzak kenar (değerin sol kenarından 0.02 önce), normalize.</param>
/// <param name="IsHeader">Yalnızca liste (Menu): BÜYÜK HARF başlık hücresi mi (ör. STORY) — yoksa görev/öğe adı.</param>
public sealed record VehicleCell(ScreenBox Box, string Source, string? Translated, bool IsValue, double? MaxRight = null, bool IsHeader = false)
{
    /// <summary>Yalnızca liste (Menu): hücre zemin/yazı rengi ("#rrggbb"); uygulama kareden örnekler, testte null.</summary>
    public string? Bg { get; init; }
    public string? Fg { get; init; }
}

/// <summary>Telefon konuşmasındaki tek balon. <c>FromMe</c>: oyuncunun kendi yanıtı.</summary>
public sealed record PhoneMessage(bool FromMe, string Text);

/// <summary>Elde tutulan telefon (mesaj listesi ya da açık konuşma). <c>IsList</c>: hiçbir şey çevrilmez.</summary>
public sealed record PhoneInfo(ScreenBox Box, bool IsList);

/// <summary>Sınıflandırılmış ekran metni bloğu. Mac: ScreenBlock.</summary>
public sealed record ScreenBlock(ScreenKind Kind, string Text, string? Title, string? Speaker, ScreenBox Box, double LineHeight, string Slot)
{
    /// <summary>Yalnızca açık telefon konuşması: sıralı mesajlar (Text = hepsi "\n" ile birleşik).</summary>
    public IReadOnlyList<PhoneMessage> Messages { get; init; } = [];

    /// <summary>Yalnızca araç paneli (Vehicle), düğme istemleri (Prompt) ve sol liste (Menu): satırlar halinde hücreler.</summary>
    public IReadOnlyList<IReadOnlyList<VehicleCell>> Rows { get; init; } = [];

    /// <summary>
    /// Araç paneli / istemler / liste için izleyici anahtarı: her hücrenin kanonik (sözlük çevirisi ya da sadeleşmiş kaynak) metni.
    /// Liste kayınca aynı satırlar başka yere gelir: ilk satırın yaklaşık yeri imzaya girer; seçili (açık zeminli) hücreler de girer.
    /// </summary>
    internal string VehicleSignature
    {
        get
        {
            var cells = Rows.SelectMany(r => r).ToList();
            var sig = string.Join("|", cells.Select(c => c.Translated ?? TextMatch.Normalize(c.Source)));
            if (Kind != ScreenKind.Menu || Rows.Count == 0 || Rows[0].Count == 0) return sig;
            var y = Rows[0][0].Box.MinY;
            var selected = new List<string>();
            for (var i = 0; i < cells.Count; i++)
            {
                var h = cells[i].Bg;
                if (h is { Length: 7 } && int.TryParse(h.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var v)
                    && ((v >> 16) & 255) * 0.2126 + ((v >> 8) & 255) * 0.7152 + (v & 255) * 0.0722 > 140)
                    selected.Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return sig + "@" + ((int)Math.Round(y / 0.03, MidpointRounding.AwayFromZero)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "#" + string.Join(",", selected);
        }
    }
}

public sealed record ScreenAnalysis(ScreenMode Mode, IReadOnlyList<ScreenBlock> Blocks, PhoneInfo? Phone);

/// <summary>
/// Tam kare OCR satırlarından oyun içi metin bloklarını çıkaran saf mantık. Mac: mac/ScreenText.swift.
/// Oyun modunda yalnızca objective/info/notify üretilir; serbest metin (tabela, reklam panosu) asla çevrilmez.
/// </summary>
public static class ScreenText
{
    internal sealed class L
    {
        public string Text = "";
        public string Raw = "";
        public double X0, Y0, X1, Y1;
        public double H => Y1 - Y0;
        public double Cx => (X0 + X1) / 2;
        public int Words => InfoBox.WordCount(Text);
    }

    private static Regex Rx(string p) => new(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MapPromptRx = Rx(@"(ADD MARKER|RECENTER|CLOSE MENU|2D VIEW|3D VIEW|SET DESTINATION|REMOVE DESTINATION)");
    private static readonly Regex MenuSelectRx = Rx(@"^\W*SELECT\b");
    private static readonly Regex MenuBackRx = Rx(@"^\W*(BACK|EXIT)\b");
    private static readonly Regex ToastRx = Rx(@"(Uzaktan\s*Oynama|Remote\s*Play)");
    private static readonly Regex MoneyRx = Rx(@"^\W{0,2}[\$€£]?\s*\d[\d,\.]*\W*$");
    private static readonly Regex ClockRx = Rx(@"^\s*\d{1,2}\s*[:.]\s*\d{2}\s*([ap]\.?m\.?)?\s*$");
    private static readonly Regex DistanceRx = Rx(@"^\s*\d+([.,]\d+)?\s*(ft|mi|m|km|yd|yds)\.?\s*$");
    private static readonly Regex GpsRx = Rx(@"^\s*(turn|keep|continue|head|take|make a|bear|merge)\s+(left|right|straight|u-?turn|ahead)\b");
    private static readonly Regex CallRx = Rx(@"(incoming call|dialing|dialling|calling\.|call ended|missed call|call failed|^\s*\d{1,2}\s*[:=]\s*\d{2}\b)");
    private static readonly Regex ArrowRx = Rx(@"^\s*[→➜➔>»]");

    internal static bool IsCall(string t) => CallRx.IsMatch(t);
    internal static bool HasLower(string s) => s.Any(char.IsLower);
    internal static bool IsCapsOnly(string s) => s.Any(char.IsLetter) && !HasLower(s);

    /// <summary>Tüm satırlara bakarak ekran modu (ham metinle; BÜYÜK HARF istemleri bu yüzden görülür).</summary>
    public static ScreenMode DetectMode(IReadOnlyList<ScreenLine> lines)
    {
        var texts = lines.Where(l => l.Confidence >= 0.3).Select(l => l.Text.Trim(' ', '\t'));
        if (texts.Any(MapPromptRx.IsMatch)) return ScreenMode.Map;
        var lowRight = lines.Where(l => l.Rect.MinY > 0.84 && l.Rect.MinX > 0.7).Select(l => l.Text).ToList();
        if (lowRight.Any(MenuSelectRx.IsMatch) && lowRight.Any(MenuBackRx.IsMatch)) return ScreenMode.Menu;
        return ScreenMode.Game;
    }

    /// <summary>Ortak elemeler: düşük güven, PS bildirimi, kenara değen, para/saat/mesafe/GPS, arama arayüzü, ok istemi.</summary>
    internal static List<L> Prepare(IReadOnlyList<ScreenLine> lines)
    {
        var res = new List<L>();
        foreach (var line in lines)
        {
            if (line.Confidence < 0.5) continue;
            var raw = line.Text.Trim();
            if (ToastRx.IsMatch(raw)) continue;
            var r = line.Rect;
            if (!(r.MinX >= 0.003 && r.MaxX <= 0.997 && r.MinY >= 0 && r.MaxY <= 1.0)) continue;
            var text = InfoBox.StripLeadingIcon(InfoBox.StripTrailingGlyph(OcrNoise.Clean(GlyphNormalizer.Normalize(raw))));
            if (text.Length == 0 || !text.Any(char.IsLetter)) continue;
            if (MoneyRx.IsMatch(text) || ClockRx.IsMatch(text) || DistanceRx.IsMatch(text) || GpsRx.IsMatch(text)) continue;
            if (IsCall(text) || ArrowRx.IsMatch(raw)) continue;
            res.Add(new L { Text = text, Raw = InfoBox.StripLeadingIcon(GlyphNormalizer.Normalize(raw)), X0 = r.MinX, Y0 = r.MinY, X1 = r.MaxX, Y1 = r.MaxY });
        }
        return res;
    }

    /// <summary>
    /// Satırları bloklara gruplar: sol ya da orta hizalı, dikeyde bitişik (boşluk &lt; 1 satır yüksekliği), benzer yükseklik.
    /// Soldaki öğretici kutularda satır başındaki simge ikinci satırı sağa iter; sol kenarı gruptan en çok 0.035 içeride olan satır da kabul edilir.
    /// </summary>
    internal static List<List<L>> Group(IEnumerable<L> items)
    {
        var groups = new List<List<L>>();
        foreach (var it in items.OrderBy(i => i.Y0))
        {
            (int Idx, double Gap)? best = null;
            for (var i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                var p = g[^1];
                var gap = it.Y0 - p.Y1;
                var rf = Math.Max(Math.Max(p.H, it.H), 0.001);
                if (!(gap >= -0.2 * rf && gap < 1.0 * rf)) continue;
                var ratio = Math.Min(p.H, it.H) / rf;
                if (ratio < 0.55) continue;
                var gx0 = g.Min(x => x.X0);
                var left = Math.Abs(it.X0 - p.X0) < 0.015 || Math.Abs(it.X0 - gx0) < 0.015;
                var center = Math.Abs(it.Cx - p.Cx) < 0.015;
                var indent = gx0 < 0.08 && it.X0 >= gx0 - 0.01 && it.X0 <= gx0 + 0.035;
                if (!(left || center || indent)) continue;
                if (best is null || gap < best.Value.Gap) best = (i, gap);
            }
            if (best is { } b) groups[b.Idx].Add(it); else groups.Add([it]);
        }
        return groups;
    }

    private sealed class Cand(List<L> lines)
    {
        public List<L> Lines { get; } = lines;
        public string Text => GlyphNormalizer.StripIconRemnants(InfoBox.Join(Lines.Select(l => l.Text)));
        public double X0 => Lines.Min(l => l.X0);
        public double X1 => Lines.Max(l => l.X1);
        public double Y0 => Lines.Min(l => l.Y0);
        public double Y1 => Lines.Max(l => l.Y1);
        public double Lh { get { var h = Lines.Select(l => l.H).Order().ToList(); return h[h.Count / 2]; } }
        public ScreenBox Rect => ScreenBox.FromEdges(X0, Y0, X1, Y1);
    }

    private static bool IsCapitalizedName(string s)
    {
        var w = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (w.Length is < 1 or > 2) return false;
        return w.All(x => char.IsUpper(x[0]) && x.All(c => char.IsLetter(c) || c == '\'' || c == '-'));
    }

    /// <summary>
    /// Tam kare satırlarından ekran modu + bloklar (+ telefon). <paramref name="bubbleBlue"/>: telefon konuşmasında bir satır kutusunun
    /// balon zemini mavi mi (oyuncunun balonu)? null döner ya da verilmezse konum kuralı (IsMine) kullanılır. Yalnızca açık konuşma
    /// bulunduğunda çağrılır (bkz. <see cref="BubbleColor.ForFrame"/>).
    /// </summary>
    public static ScreenAnalysis Analyze(IReadOnlyList<ScreenLine> input, Func<ScreenBox, bool?>? bubbleBlue = null)
    {
        var bm = DetectMode(input);
        var lines = input;
        ScreenBlock? vehicle = null;
        if (bm == ScreenMode.Game && DetectVehicle(lines) is { } veh)
        {
            // Araç paneli satırlarını (başlık, noktalar, R3, logo gürültüsü dahil) diğer sınıflayıcılardan al.
            vehicle = veh.Block;
            lines = lines.Where((_, i) => !veh.Claimed.Contains(i)).ToList();
        }
        // Düğme istemleri (sağ alt): tüm modlarda; kullanılan satırlar başka bloğa girmez.
        var promptDet = DetectPrompts(lines);
        if (bm != ScreenMode.Map && DetectPhone(lines) is { } det)
        {
            var (info, chain) = det;
            var pb = info.IsList ? new List<ScreenBlock>() : PhoneBlocks(chain, info.Box, bubbleBlue);
            if (promptDet is { } pp) pb.Add(pp.Block);
            return new ScreenAnalysis(ScreenMode.Phone, pb.OrderBy(b => b.Box.MinY).ToList(), info);
        }
        if (promptDet is { } claimedByPrompt) lines = lines.Where((_, i) => !claimedByPrompt.Claimed.Contains(i)).ToList();
        var items = Prepare(lines);
        List<ScreenBlock> blocks;
        if (bm == ScreenMode.Game)
        {
            blocks = GameBlocks(items);
            if (vehicle is not null) blocks.Add(vehicle);
        }
        else
        {
            blocks = DescriptionBlocks(items);
            // Sol sütundaki liste (görev/öğe adları): açıklama kartının kullandığı satırlar listeye girmez.
            if (DetectMenu(items, blocks.Select(b => b.Box).ToList()) is { } menu) blocks.Add(menu);
        }
        if (promptDet is { } pr) blocks.Add(pr.Block);
        return new ScreenAnalysis(bm, blocks.OrderBy(b => b.Box.MinY).ToList(), null);
    }

    // --- Düğme istemleri (sağ alt) ---

    /// <summary>Sözlükte bulanık eşleşme (OCR gürültüsüne karşı ≥0.85); en yakın uzunluktaki anahtar kazanır. Anahtarlar TextMatch.Normalize biçimindedir.</summary>
    private static string? Lookup(IReadOnlyDictionary<string, string> glossary, string normalized)
    {
        if (glossary.TryGetValue(normalized, out var exact)) return exact;
        string? best = null;
        var bestDistance = int.MaxValue;
        foreach (var (key, value) in glossary)
        {
            if (!TextMatch.IsSimilar(normalized, key, 0.85)) continue;
            var d = Math.Abs(key.Length - normalized.Length);
            if (best is null || d < bestDistance) { best = value; bestDistance = d; }
        }
        return best;
    }

    private static int LetterCount(string s) => s.Count(char.IsLetter);

    /// <summary>İngilizce istem -> BÜYÜK HARF Türkçe. Anahtarlar TextMatch.Normalize biçimindedir.</summary>
    internal static readonly Dictionary<string, string> PromptGlossary = new()
    {
        ["add marker"] = "İŞARET EKLE", ["set destination"] = "HEDEF BELİRLE", ["remove destination"] = "HEDEFİ KALDIR", ["recenter"] = "ORTALA",
        ["close menu"] = "MENÜYÜ KAPAT", ["2d view"] = "2B GÖRÜNÜM", ["3d view"] = "3B GÖRÜNÜM", ["back"] = "GERİ", ["exit"] = "ÇIK",
        ["select"] = "SEÇ", ["scroll"] = "KAYDIR", ["send"] = "GÖNDER", ["rerack"] = "YERİNE KOY", ["put down"] = "BIRAK", ["put away"] = "KALDIR",
        ["lower"] = "İNDİR", ["lift"] = "KALDIR", ["throw"] = "FIRLAT", ["move hands"] = "ELLERİ OYNAT", ["leave and dress"] = "GİYİN VE ÇIK",
        ["leave"] = "AYRIL", ["zoom"] = "YAKINLAŞTIR", ["scrub"] = "OVALA", ["adjust"] = "AYARLA", ["greet"] = "SELAMLA",
        ["open buckme"] = "BUCKME'Yİ AÇ", ["get up"] = "KALK", ["buy"] = "SATIN AL", ["close"] = "KAPAT", ["take"] = "AL", ["pick up"] = "AL",
        ["drop"] = "BIRAK", ["enter"] = "GİR", ["talk"] = "KONUŞ", ["interact"] = "ETKİLEŞİM", ["skip"] = "ATLA", ["confirm"] = "ONAYLA",
        ["cancel"] = "İPTAL", ["continue"] = "DEVAM", ["retry"] = "TEKRAR DENE", ["sit"] = "OTUR", ["stand up"] = "AYAĞA KALK", ["hold"] = "BASILI TUT",
        ["aim"] = "NİŞAN AL", ["crouch"] = "ÇÖMEL", ["jump"] = "ZIPLA", ["sprint"] = "KOŞ", ["hide"] = "SAKLAN", ["search"] = "ARA", ["call"] = "ARA",
        ["answer"] = "YANITLA", ["hang up"] = "KAPAT", ["reply"] = "YANITLA", ["change"] = "DEĞİŞTİR", ["equip"] = "KUŞAN", ["remove"] = "ÇIKAR",
        ["try on"] = "DENE", ["pay"] = "ÖDE", ["deposit"] = "YATIR", ["withdraw"] = "ÇEK", ["previous"] = "ÖNCEKİ", ["next"] = "SONRAKİ",
        ["stow longarms"] = "UZUN SİLAHLARI KALDIR", ["manage"] = "YÖNET",
        // Kayıtlı GTA 6 karelerinde görülen ek istem/etiketler.
        ["reps"] = "TEKRAR", ["drink"] = "İÇ", ["eat"] = "YE", ["sleep"] = "UYU", ["open"] = "AÇ", ["remove marker"] = "İŞARETİ KALDIR",
        ["options"] = "SEÇENEKLER", ["defuse"] = "ETKİSİZ HALE GETİR", ["provoke"] = "KIŞKIRT", ["taunt"] = "ALAY ET",
        ["view comments"] = "YORUMLARI GÖR", ["damage"] = "HASAR", ["range"] = "MENZİL", ["accuracy"] = "İSABET", ["handling"] = "KULLANIM",
        ["capacity"] = "KAPASİTE", ["very low"] = "ÇOK DÜŞÜK", ["low"] = "DÜŞÜK", ["medium"] = "ORTA", ["high"] = "YÜKSEK", ["very high"] = "ÇOK YÜKSEK",
        ["phone"] = "TELEFON", ["reminders"] = "HATIRLATICILAR", ["photo studio"] = "FOTOĞRAF STÜDYOSU", ["marked bills"] = "İŞARETLİ PARA",
        ["jewelry"] = "MÜCEVHER", ["narcotics"] = "UYUŞTURUCU", ["stash"] = "ZULA", ["stash bag"] = "ZULA ÇANTASI", ["teller"] = "VEZNEDAR",
        ["local"] = "YEREL", ["vehicle"] = "ARAÇ", ["mods"] = "MODİFİYE", ["you okay"] = "İYİ MİSİN?", ["deadlifts"] = "DEADLIFT",
        ["tactical rifle"] = "TAKTİK TÜFEK", ["wear"] = "GİY", ["look"] = "BAK", ["travel"] = "YOLCULUK YAP", ["take photo"] = "FOTOĞRAF ÇEK", ["examine"] = "İNCELE", ["flip"] = "ÇEVİR", ["undo"] = "GERİ AL", ["show text"] = "METNİ GÖSTER", ["previous tab"] = "ÖNCEKİ SEKME", ["next tab"] = "SONRAKİ SEKME", ["pilot"] = "PİLOT", ["alarm"] = "ALARM", ["tab"] = "SEKME",
    };

    /// <summary>Marka/karakter adları ve tabela parçaları: istem değildir, çevrilmez.</summary>
    internal static readonly HashSet<string> PromptSkip = ["fleeca", "apoc", "ubermacht", "übermacht", "vapid", "lucia", "jason", "moses", "ckr",
        "b a n k", "glory", "kingfishers", "hawk little mediator", "willard", "buckme"];

    private static readonly Regex CounterRx = Rx(@"\s*(\(\s*\d+\s*/\s*\d+\s*\))\s*$");
    private static readonly Regex GlyphTokenRx = Rx(@"^(?:[OXx0QDAΔ©®◯○●×✕△□▽⊗⊙]|\(|\)|\(\w{1,2}\)?|\w\)|[LR][123]|[^\p{L}\p{N}]+)$");

    /// <summary>"TAKE AMMO PACK (0/3)" -> ("TAKE AMMO PACK", "(0/3)"); sayaç yoksa ikinci değer null.</summary>
    public static (string Base, string? Counter) SplitCounter(string text)
    {
        var t = text.Trim(' ', '\t');
        var m = CounterRx.Match(t);
        if (!m.Success) return (t, null);
        return (t[..m.Index].Trim(' ', '\t'), m.Groups[1].Value.Replace(" ", ""));
    }

    /// <summary>OCR'ın istem satırına eklediği denetleyici simgesi belirteçlerini (O, ©, ®, X, (, L3, R3 ...) baştan/sondan atar.</summary>
    public static string StripPromptGlyphs(string text)
    {
        var toks = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        // Sayaç ("(0/3)") sondaki simge sayılmaz.
        static bool IsGlyph(string t) => !CounterRx.IsMatch(t) && GlyphTokenRx.IsMatch(t);
        while (toks.Count > 1 && IsGlyph(toks[^1])) toks.RemoveAt(toks.Count - 1);
        while (toks.Count > 1 && IsGlyph(toks[0])) toks.RemoveAt(0);
        // Son sözcüğe yapışık simge ("BACK©")
        if (toks.Count > 0 && toks[^1].Length > 3 && "©®◯○●×".Contains(toks[^1][^1])) toks[^1] = toks[^1][..^1];
        return string.Join(' ', toks);
    }

    /// <summary>İstem sözlük çevirisi (sayaç korunur); yoksa null.</summary>
    public static string? PromptTranslation(string text)
    {
        var (b, counter) = SplitCounter(text);
        var n = TextMatch.Normalize(b);
        if (n.Length == 0) return null;
        var found = Lookup(PromptGlossary, n);
        if (found is null) return null;
        return counter is null ? found : found + " " + counter;
    }

    /// <summary>
    /// Sağ alttaki (x≥0.55, y≥0.55) BÜYÜK HARF 1-5 sözcüklü satırlar; her satır bir hücre. Açıklama kartı başlıkları
    /// (hemen altında küçük harfli gövde satırı olan BÜYÜK HARF satırlar) istem değildir.
    /// </summary>
    internal static (ScreenBlock Block, HashSet<int> Claimed)? DetectPrompts(IReadOnlyList<ScreenLine> lines)
    {
        var claimed = new HashSet<int>();
        var rows = new List<IReadOnlyList<VehicleCell>>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (!(l.Confidence >= 0.5 && l.Rect.MinX >= 0.55 && l.Rect.MinY >= 0.55 && l.Rect.MaxX <= 0.997 && l.Rect.MaxY <= 1.0)) continue;
            var stripped = StripPromptGlyphs(l.Text.Trim());
            var (baseText, _) = SplitCounter(stripped);
            var wordCount = baseText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (!IsCapsOnly(baseText) || LetterCount(baseText) < 3 || wordCount is < 1 or > 5) continue;
            if (PromptSkip.Contains(TextMatch.Normalize(baseText))) continue;
            if (MoneyRx.IsMatch(baseText) || ClockRx.IsMatch(baseText) || DistanceRx.IsMatch(baseText) || MoneyRx.IsMatch(stripped)) continue;
            // Açıklama başlığı: hemen altında (≤1.5 satır) sola hizalı küçük harfli gövde satırı var.
            var isTitle = false;
            for (var j = 0; j < lines.Count && !isTitle; j++)
            {
                var o = lines[j];
                if (j == i || o.Confidence < 0.5 || !HasLower(o.Text)) continue;
                var gap = o.Rect.MinY - l.Rect.MaxY;
                isTitle = gap >= -0.004 && gap < 1.5 * Math.Max(l.Rect.Height, o.Rect.Height) && Math.Abs(o.Rect.MinX - l.Rect.MinX) <= 0.05;
            }
            if (isTitle) continue;
            claimed.Add(i);
            rows.Add([new VehicleCell(l.Rect, stripped, PromptTranslation(stripped), false)]);
        }
        if (rows.Count == 0) return null;
        rows = rows.OrderBy(r => r[0].Box.MinY).ToList();
        var cells = rows.SelectMany(r => r).ToList();
        var box = cells.Skip(1).Aggregate(cells[0].Box, (a, c) => a.Union(c.Box));
        var hs = cells.Select(c => c.Box.Height).Order().ToList();
        return (new ScreenBlock(ScreenKind.Prompt, string.Join('\n', cells.Select(c => c.Source)), null, null, box, hs[hs.Count / 2], "prompt") { Rows = rows }, claimed);
    }

    // --- Para kesri ("$1,400 / $5,000") ---

    private static readonly Regex MoneyFracRx = Rx(@"([\$€£]\s?\d[\d,\.]*)\s*(?:\s[1|Il!/]\s|[|/])\s*([\$€£]\s?\d[\d,\.]*)");
    private static readonly Regex WordsAmountRx = Rx(@"^([\p{L}][\p{L}' \-]*?)\s+([\$€£]\s?\d.*|\d[\d,\.]*(?:\s*/.*)?)$");

    /// <summary>OCR'ın "&lt;para&gt; 1 &lt;para&gt;" / "&lt;para&gt; | &lt;para&gt;" okumasını "&lt;para&gt; / &lt;para&gt;" yapar.</summary>
    public static string NormalizeMoneyFraction(string text) => MoneyFracRx.Replace(text, "$1 / $2");

    /// <summary>Harf içermeyen (para/sayı/eğik çizgi) parça çevirmene gitmez, olduğu gibi geçer.</summary>
    public static bool IsPassThroughSegment(string seg) => !seg.Any(char.IsLetter);

    /// <summary>"GOAL $1,400 / $5,000" -> ("GOAL", "$1,400 / $5,000"): yalnızca sözcük kısmı çevrilir, sayılar aynen kalır.</summary>
    public static (string Words, string Amount)? SplitWordsAndAmount(string seg)
    {
        var m = WordsAmountRx.Match(seg.Trim(' ', '\t'));
        if (!m.Success) return null;
        var amount = m.Groups[2].Value;
        // Tutar kısmında harf olmamalı
        if (amount.Any(char.IsLetter)) return null;
        return (m.Groups[1].Value, amount);
    }

    // --- Araç bilgi paneli (GTA 6) ---

    /// <summary>İngilizce -> BÜYÜK HARF Türkçe. Anahtarlar TextMatch.Normalize biçimindedir.</summary>
    internal static readonly Dictionary<string, string> VehicleGlossary = new()
    {
        ["access"] = "ERİŞİM", ["locked"] = "KİLİTLİ", ["unlocked"] = "AÇIK", ["security"] = "GÜVENLİK", ["alarmed"] = "ALARMLI",
        ["tracker"] = "TAKİP CİHAZI", ["none"] = "YOK", ["sell value"] = "SATIŞ DEĞERİ", ["cost to register"] = "KAYIT ÜCRETİ",
        ["speed"] = "HIZ", ["acceleration"] = "HIZLANMA", ["asphalt handling"] = "ASFALT YOL TUTUŞU", ["off road handling"] = "ARAZİ YOL TUTUŞU",
        ["strength"] = "DAYANIKLILIK", ["rating"] = "PUAN", ["key cloner"] = "ANAHTAR KOPYALAYICI", ["standard"] = "STANDART",
        ["basic"] = "TEMEL", ["advanced"] = "GELİŞMİŞ", ["owned"] = "SAHİPLİ", ["stolen"] = "ÇALINTI", ["registered"] = "KAYITLI",
        ["unregistered"] = "KAYITSIZ",
    };

    /// <summary>Sözlük çevirisi (OCR gürültüsüne karşı ≥0.85 bulanık eşleşme); yoksa null.</summary>
    public static string? VehicleTranslation(string text)
    {
        var n = TextMatch.Normalize(text);
        return n.Length == 0 ? null : Lookup(VehicleGlossary, n);
    }

    private readonly record struct VehicleCand(int I, ScreenBox R, string Text);

    /// <summary>
    /// Sağ yarıda sol hizalı (x0 ±0.006) ≥4 BÜYÜK HARF etiket sütunu, en az 2'si sözlükte; aynı satırlarda sağda değerler.
    /// İlk bilinen etiketin üstündeki sütun satırları marka/model başlığıdır (çevrilmez ama panelin parçası sayılır).
    /// </summary>
    internal static (ScreenBlock Block, HashSet<int> Claimed)? DetectVehicle(IReadOnlyList<ScreenLine> lines)
    {
        var cands = new List<VehicleCand>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (!(l.Confidence >= 0.5 && l.Rect.MinX >= 0.5 && l.Rect.MaxX <= 0.997)) continue;
            var t = l.Text.Trim();
            if (IsCapsOnly(t) && LetterCount(t) >= 3) cands.Add(new VehicleCand(i, l.Rect, t));
        }
        if (cands.Count < 4) return null;
        var best = new List<VehicleCand>();
        foreach (var a in cands)
        {
            var m = cands.Where(c => Math.Abs(c.R.MinX - a.R.MinX) <= 0.006).ToList();
            var known = m.Count(c => VehicleTranslation(c.Text) is not null);
            var bestKnown = best.Count(c => VehicleTranslation(c.Text) is not null);
            if (m.Count > best.Count || (m.Count == best.Count && known > bestKnown)) best = m;
        }
        if (best.Count < 4 || best.Count(c => VehicleTranslation(c.Text) is not null) < 2) return null;
        best = best.OrderBy(c => c.R.MinY).ToList();
        var firstKnown = best.FindIndex(c => VehicleTranslation(c.Text) is not null);
        if (firstKnown < 0) return null;
        var header = best.Take(firstKnown).ToList();
        var rowsC = new List<VehicleCand>();
        foreach (var c in best.Skip(firstKnown))
        {
            if (rowsC.Count > 0 && c.R.MinY - rowsC[^1].R.MaxY > 0.08) break;
            rowsC.Add(c);
        }
        var colX = best[0].R.MinX;
        var memberIdx = best.Select(c => c.I).ToHashSet();
        var claimed = header.Select(c => c.I).ToHashSet();
        var rows = new List<IReadOnlyList<VehicleCell>>();
        var rowBoxes = new List<ScreenBox>();
        var withValues = 0;
        foreach (var lab in rowsC)
        {
            var values = new List<(int Index, ScreenLine Line)>();
            for (var i = 0; i < lines.Count; i++)
            {
                var l = lines[i];
                if (memberIdx.Contains(i) || l.Confidence < 0.3 || l.Rect.MinX < 0.5 || l.Rect.MinX < lab.R.MaxX - 0.002) continue;
                var ov = Math.Min(l.Rect.MaxY, lab.R.MaxY) - Math.Max(l.Rect.MinY, lab.R.MinY);
                if (ov >= 0.5 * Math.Min(l.Rect.Height, lab.R.Height)) values.Add((i, l));
            }
            values = values.OrderBy(v => v.Line.Rect.MinX).ToList();
            var known = VehicleTranslation(lab.Text);
            if (known is null && values.Count == 0) continue;   // bilinmeyen ve değersiz satır panel satırı değil
            claimed.Add(lab.I);
            var cells = new List<VehicleCell>
            {
                new(lab.R, lab.Text, known, false, values.Count > 0 ? values[0].Line.Rect.MinX - 0.02 : null),
            };
            foreach (var (index, line) in values)
            {
                claimed.Add(index);
                var t = line.Text.Trim();
                // Sayı, para, puan: dokunulmaz. Küçük harfli gürültü (logo) da hücre olmaz.
                if (!(IsCapsOnly(t) && LetterCount(t) >= 3 && LetterCount(t) > t.Count(char.IsNumber))) continue;
                cells.Add(new VehicleCell(line.Rect, t, VehicleTranslation(t), true));
            }
            rows.Add(cells);
            rowBoxes.Add(lab.R);
            if (values.Count > 0) withValues++;
        }
        if (rows.Count < 2 || withValues < 2 || !rows.SelectMany(r => r).Any(c => c.Translated is not null)) return null;
        // Panel bölgesindeki artakalan satırlar (sayfa noktaları, R3, logo gürültüsü): panele aittir, başka blok olmaz.
        var top = best[0].R.MinY - 0.12;
        var bottom = rowsC[^1].R.MaxY + 0.01;
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.Rect.MinX >= colX - 0.03 && l.Rect.MinY >= top && l.Rect.MaxY <= bottom) claimed.Add(i);
        }
        var all = rows.SelectMany(r => r).ToList();
        var box = all.Skip(1).Aggregate(all[0].Box, (a, c) => a.Union(c.Box));
        var hs = rowBoxes.Select(b => b.Height).Order().ToList();
        var block = new ScreenBlock(ScreenKind.Vehicle, string.Join('\n', all.Select(c => c.Source)), null, null, box, hs[hs.Count / 2], "vehicle") { Rows = rows };
        return (block, claimed);
    }

    // --- Telefon ---

    private static readonly HashSet<string> PhoneHeaders = ["suggested", "messages", "message", "contacts", "recent", "recents", "favorites", "favourites", "calls"];
    private static readonly Regex TruncRx = Rx(@"(\.\.\.|…|\s\.)\s*$");
    private static readonly HashSet<string> PhoneSystemLabels = ["new message", "new messages", "today", "yesterday", "scroll", "send", "reply"];

    private static string TrimNonLetters(string s)
    {
        int a = 0, b = s.Length;
        while (a < b && !char.IsLetter(s[a])) a++;
        while (b > a && !char.IsLetter(s[b - 1])) b--;
        return s[a..b];
    }

    private static string TrimNonLettersKeepSpace(string s)
    {
        bool Junk(char c) => !char.IsLetter(c) && !char.IsWhiteSpace(c);
        int a = 0, b = s.Length;
        while (a < b && Junk(s[a])) a++;
        while (b > a && Junk(s[b - 1])) b--;
        return s[a..b];
    }

    /// <summary>
    /// Dar dikey sütun: ≥5 üst üste kısa satır. Liste yapısı (başlık sözcüğü ya da ≥2 "..." ile biten önizleme) varsa liste; yoksa
    /// ancak sağ altta BACK istemi, ≥4 cümle benzeri satır ve kesik satırsız ise açık konuşma.
    /// </summary>
    internal static (PhoneInfo Info, List<L> Chain)? DetectPhone(IReadOnlyList<ScreenLine> lines)
    {
        var cand = new List<L>();
        foreach (var line in lines)
        {
            if (!(line.Confidence >= 0.3 && line.Rect.Width <= 0.16 && line.Rect.MinX >= 0.003 && line.Rect.MaxX <= 0.997)) continue;
            var raw = line.Text.Trim();
            if (ToastRx.IsMatch(raw) || MapPromptRx.IsMatch(raw) || MenuSelectRx.IsMatch(raw) || MenuBackRx.IsMatch(raw)) continue;
            var t = InfoBox.StripLeadingIcon(GlyphNormalizer.Normalize(raw));
            if (!t.Any(char.IsLetter)) continue;
            if (MoneyRx.IsMatch(t) || ClockRx.IsMatch(t) || DistanceRx.IsMatch(t)) continue;
            var r = line.Rect;
            cand.Add(new L { Text = t, Raw = t, X0 = r.MinX, Y0 = r.MinY, X1 = r.MaxX, Y1 = r.MaxY });
        }
        var chains = new List<List<L>>();
        foreach (var it in cand.OrderBy(c => c.Y0))
        {
            (int, double)? best = null;
            for (var i = 0; i < chains.Count; i++)
            {
                var p = chains[i][^1];
                var gap = it.Y0 - p.Y1;
                var mh = Math.Max(p.H, it.H);
                if (!(gap >= -0.6 * mh && gap <= Math.Max(0.05, 3.2 * mh) && Math.Abs(it.Cx - p.Cx) <= 0.10)) continue;
                if (best is null || gap < best.Value.Item2) best = (i, gap);
            }
            if (best is { } b) chains[b.Item1].Add(it); else chains.Add([it]);
        }
        List<L>? chain = null;
        foreach (var c in chains) if (chain is null || c.Count > chain.Count) chain = c;
        if (chain is null || chain.Count < 5 || chain[^1].Y1 - chain[0].Y0 < 0.18) return null;
        var texts = chain.Select(c => c.Text).ToList();
        var hasHeader = texts.Any(t => PhoneHeaders.Contains(TrimNonLetters(t.ToLowerInvariant())));
        var truncated = texts.Count(TruncRx.IsMatch);
        var rect = chain.Skip(1).Aggregate(new ScreenBox(chain[0].X0, chain[0].Y0, chain[0].X1 - chain[0].X0, chain[0].H),
            (a, c) => a.Union(new ScreenBox(c.X0, c.Y0, c.X1 - c.X0, c.H)));
        var box = rect.Inset(-0.03, -0.02).Intersection(new ScreenBox(0, 0, 1, 1)) ?? rect;
        if (hasHeader || truncated >= 2) return (new PhoneInfo(box, true), chain);
        // Açık konuşma
        var backPrompt = lines.Any(l => l.Rect.MinY > 0.84 && l.Rect.MinX > 0.7 && MenuBackRx.IsMatch(l.Text));
        var sentences = chain.Count(c => c.Words >= 3 && HasLower(c.Text));
        var words = chain.Sum(c => c.Words);
        var cx = chain.Sum(c => c.Cx) / chain.Count;
        if (!(backPrompt && truncated == 0 && chain.Count >= 4 && sentences >= 2 && words >= 8 && cx >= 0.3)) return null;
        return (new PhoneInfo(box, false), chain);
    }

    /// <summary>Açık konuşma: dikey boşluğu ≥0.8 satır yüksekliği olan ya da sol kenarı ≥0.03 kayan satırlar ayrı balondur.</summary>
    private static List<ScreenBlock> PhoneBlocks(List<L> chainIn, ScreenBox box, Func<ScreenBox, bool?>? bubbleBlue)
    {
        var chain = chainIn.OrderBy(c => c.Y0).ToList();
        chain.RemoveAll(c => PhoneSystemLabels.Contains(TrimNonLettersKeepSpace(c.Text.ToLowerInvariant())));
        // Üstteki kısa özel ad satırı konuşmanın başlığıdır (karşı taraf): gönderen olarak taşınır, gövdeye girmez.
        string? speaker = null;
        if (chain.Count >= 2 && IsCapitalizedName(chain[0].Text) && chain[1].Y0 - chain[0].Y1 > 0.02)
        {
            speaker = chain[0].Text;
            chain.RemoveAt(0);
        }
        // Renk ipucu (satır başına): mavi = oyuncu. Yan yana iki satırın rengi farklıysa ya da (renk biliniyorsa) aralarında boşluk
        // varsa ayrı balondur.
        var hint = chain.Select(c => bubbleBlue?.Invoke(new ScreenBox(c.X0, c.Y0, c.X1 - c.X0, c.H))).ToList();
        var groups = new List<List<L>>();
        var groupHints = new List<List<bool?>>();
        for (var i = 0; i < chain.Count; i++)
        {
            var it = chain[i];
            if (groups.Count > 0)
            {
                var p = groups[^1][^1];
                var ph = groupHints[^1][^1];
                var sameColor = ph is null || hint[i] is null || ph == hint[i];
                var hasColor = ph is not null && hint[i] is not null;
                var gap = it.Y0 - p.Y1;
                var close = gap < 0.8 * Math.Max(p.H, 0.001) && (!hasColor || gap < 0.2 * Math.Max(p.H, 0.001));
                if (sameColor && close && Math.Abs(it.X0 - p.X0) < 0.03)
                {
                    groups[^1].Add(it); groupHints[^1].Add(hint[i]);
                    continue;
                }
            }
            groups.Add([it]); groupHints.Add([hint[i]]);
        }
        var msgs = new List<PhoneMessage>();
        ScreenBox? rect = null;
        var lhs = new List<double>();
        for (var gi = 0; gi < groups.Count; gi++)
        {
            var c = new Cand(groups[gi]);
            var ctext = c.Text;
            if (InfoBox.WordCount(ctext) < 2 || !HasLower(ctext)) continue;
            var known = groupHints[gi].Where(h => h is not null).Select(h => h!.Value).ToList();
            var mine = known.Count == 0 ? IsMine(c.Rect, box) : known.Count(k => k) * 2 > known.Count;
            msgs.Add(new PhoneMessage(mine, ctext));
            rect = rect is { } r0 ? r0.Union(c.Rect) : c.Rect;
            lhs.Add(c.Lh);
        }
        if (rect is not { } rr || msgs.Count == 0) return [];
        lhs.Sort();
        return [new ScreenBlock(ScreenKind.Phone, string.Join('\n', msgs.Select(m => m.Text)), null, speaker, rr, lhs[lhs.Count / 2], "phone") { Messages = msgs }];
    }

    /// <summary>Balon telefon kutusunun merkezinin sağındaysa ve sağ kenara sola olduğundan yakınsa oyuncunundur (sağa yaslı).</summary>
    internal static bool IsMine(ScreenBox bubble, ScreenBox box) =>
        bubble.MidX > box.MidX && (box.MaxX - bubble.MaxX) < (bubble.MinX - box.MinX);

    // --- Oyun modu ---

    private static List<ScreenBlock> GameBlocks(List<L> items)
    {
        // Küçük harfsiz satırlar (tabela) en baştan dışarıda.
        var cands = Group(items.Where(i => HasLower(i.Text))).Select(g => new Cand(g)).ToList();
        var res = new List<ScreenBlock>();

        // Bildirim: gönderen satırı (1-2 büyük harfli sözcük, mesajdan sağa girintili, daha küçük) + mesaj bloğu
        var used = new HashSet<int>();
        for (var si = 0; si < cands.Count; si++)
        {
            var s = cands[si];
            if (!(s.Lines.Count == 1 && s.X0 > 0.74 && s.Y0 >= 0.75 && s.Y0 <= 0.97 && IsCapitalizedName(s.Text))) continue;
            var mi = -1;
            for (var k = 0; k < cands.Count; k++)
            {
                var m = cands[k];
                var gap = m.Y0 - s.Y1;
                var off = s.X0 - m.X0;
                if (k != si && !used.Contains(k) && gap >= -0.005 && gap < 1.3 * Math.Max(s.Lh, m.Lh) && off >= 0.012 && off <= 0.06
                    && s.Lh <= 0.92 * m.Lh && m.X1 >= 0.9 && m.X1 <= 0.997 && m.X0 > 0.74) { mi = k; break; }
            }
            if (mi < 0) continue;
            var mc = cands[mi];
            var mtext = mc.Text;
            if (InfoBox.WordCount(mtext) < 2) continue;
            used.Add(si); used.Add(mi);
            res.Add(new ScreenBlock(ScreenKind.Notify, mtext, null, s.Text, mc.Rect.Union(s.Rect), mc.Lh, "notify-bottom"));
        }
        cands = cands.Where((_, i) => !used.Contains(i)).ToList();

        foreach (var c in cands)
        {
            var text = c.Text;
            // Küçük harfle başlayan blok bir parçadır (kesik tabela/pano ya da simge arkasından kalan yazı): çevrilmez.
            if (text.Length > 0 && char.IsLower(text[0])) continue;
            var words = InfoBox.WordCount(text);
            var cxMid = (c.X0 + c.X1) / 2;
            // Salt ad/etiket ("Key Lento Coffee Morning"): çevrilmez.
            var nameLike = InfoBox.IsNameLabel(text);
            if (c.Lines.Count == 1 && words >= 2 && Math.Abs(cxMid - 0.5) <= 0.12 && c.Y0 > 0.93)
            {
                if (nameLike) continue;
                res.Add(new ScreenBlock(ScreenKind.Objective, text, null, null, c.Rect, c.Lh, "objective"));
            }
            else if (c.X0 < 0.08 && c.Y0 >= 0.18 && c.Y0 <= 0.55 && words >= 3 && InfoBox.IsSentenceLike(text))
            {
                if (nameLike) continue;
                // Tüm sözcükleri büyük harfle başlayan satır cümle değil, ad/ürün adıdır ("Bandeau, Shrug & Cargos").
                if (!text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(w => char.IsLower(w[0]))) continue;
                res.Add(new ScreenBlock(ScreenKind.Info, text, null, null, c.Rect, c.Lh, "info"));
            }
            else if (c.X0 > 0.74)
            {
                if (c.Y0 >= 0.75 && c.Y0 <= 0.97 && c.X1 >= 0.9 && words >= 2)
                    // gönderensiz bildirim ("Workout Incomplete / Gains lost")
                    res.Add(new ScreenBlock(ScreenKind.Notify, text, null, null, c.Rect, c.Lh, "notify-bottom"));
                else if (c.Y0 >= 0.20 && c.Y0 <= 0.45 && c.X1 >= 0.93 && c.Lines.Count <= 2 && words >= 2)
                    res.Add(new ScreenBlock(ScreenKind.Notify, text, null, null, c.Rect, c.Lh, "notify-top"));
            }
        }
        return res.OrderBy(b => b.Box.MinY).ToList();
    }

    // --- Harita / menü listesi (sol sütun, yerinde çeviri) ---

    /// <summary>Sol sütun BÜYÜK HARF başlıkları: İngilizce -> BÜYÜK HARF Türkçe. Anahtarlar TextMatch.Normalize biçimindedir.</summary>
    internal static readonly Dictionary<string, string> MenuGlossary = new()
    {
        ["story"] = "HİKÂYE", ["optional"] = "İSTEĞE BAĞLI", ["lucia only"] = "YALNIZCA LUCIA", ["jason only"] = "YALNIZCA JASON",
        ["personal"] = "KİŞİSEL", ["vehicles"] = "ARAÇLAR", ["weapons"] = "SİLAHLAR", ["items"] = "EŞYALAR", ["services"] = "HİZMETLER",
        ["transport"] = "ULAŞIM",
    };

    /// <summary>Başlık sözlük çevirisi (OCR gürültüsüne karşı ≥0.85 bulanık eşleşme); yoksa null.</summary>
    public static string? MenuTranslation(string text)
    {
        var n = TextMatch.Normalize(text);
        return n.Length == 0 ? null : Lookup(MenuGlossary, n);
    }

    /// <summary>Simge artığı sayılmayacak gerçek kısa sözcükler ("Go Home", "To Do").</summary>
    private static readonly HashSet<string> ShortRealWords = ["go", "to", "be", "do", "on", "in", "at", "no", "up", "as", "an", "if", "it", "is", "me", "my", "we", "so", "or", "of", "by", "i"];

    /// <summary>
    /// Satır başındaki simge artıklarını (madde işareti, "-", "a"/"Er" gibi 1-2 harfli belirteç) atar; kutunun sol kenarı
    /// atılan karakter oranında sağa kayar (simge yazının solundadır).
    /// </summary>
    internal static (string Text, double X0) MenuClean(string text, double x0, double x1)
    {
        var orig = text.Trim(' ', '\t');
        var start = 0;
        while (start < orig.Length && !char.IsLetter(orig[start]) && !char.IsNumber(orig[start]) && orig[start] != '$') start++;
        var t = orig[start..];
        var space = t.IndexOf(' ');
        if (space > 0)
        {
            var first = t[..space];
            var rest = t[(space + 1)..].TrimStart(' ');
            if (rest.Length > 0 && char.IsUpper(rest[0])
                && ((first.Length <= 2 && (char.IsLower(first[0]) || !ShortRealWords.Contains(first.ToLowerInvariant())))
                    || (first.Length <= 3 && first.Any(ch => !char.IsLetter(ch)))))
                t = rest;
        }
        t = t.Trim(' ', '\t');
        if (orig.Length == 0 || t.Length >= orig.Length) return (t, x0);
        return (t, x0 + (x1 - x0) * (orig.Length - t.Length) / orig.Length);
    }

    private sealed record MenuCand(string Text, double X0, double Y0, double X1, double Y1, bool Header)
    {
        public double H => Y1 - Y0;
    }

    private static bool Intersects(ScreenBox a, ScreenBox b) => a.MinX < b.MaxX && b.MinX < a.MaxX && a.MinY < b.MaxY && b.MinY < a.MaxY;

    /// <summary>
    /// Haritanın/menünün sol sütunundaki liste: BÜYÜK HARF başlıklar (STORY, OPTIONAL) ve görev/öğe adları. Her satır bir hücre.
    /// Ad satırlarından ≥3'ü sol kenarda (±0.03) hizalıysa liste sayılır; değilse null. <paramref name="avoid"/>: açıklama kartı kutuları.
    /// </summary>
    internal static ScreenBlock? DetectMenu(List<L> items, IReadOnlyList<ScreenBox> avoid)
    {
        var titles = new List<MenuCand>();
        var headers = new List<MenuCand>();
        foreach (var it in items)
        {
            if (!(it.X0 < 0.40)) continue;
            var itemBox = ScreenBox.FromEdges(it.X0, it.Y0, it.X1, it.Y1);
            if (avoid.Any(a => Intersects(a.Inset(-0.005, -0.005), itemBox))) continue;
            var (cleaned, cx0) = MenuClean(it.Text, it.X0, it.X1);
            if (LetterCount(cleaned) < 3 || MapPromptRx.IsMatch(cleaned) || MenuSelectRx.IsMatch(cleaned) || MenuBackRx.IsMatch(cleaned)) continue;
            var words = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (IsCapsOnly(cleaned))
            {
                if (words <= 4) headers.Add(new MenuCand(cleaned, cx0, it.Y0, it.X1, it.Y1, true));
            }
            else if (words <= 8 && char.IsUpper(cleaned[0]) && !".!".Contains(cleaned[^1]))
                titles.Add(new MenuCand(cleaned, cx0, it.Y0, it.X1, it.Y1, false));
        }
        // Ad satırlarının en kalabalık sol hizası.
        (double X, int N)? align = null;
        foreach (var a in titles)
        {
            var n = titles.Count(o => Math.Abs(o.X0 - a.X0) <= 0.03);
            if (align is null || n > align.Value.N || (n == align.Value.N && a.X0 < align.Value.X)) align = (a.X0, n);
        }
        if (align is not { } col0 || col0.N < 3 || col0.X > 0.20) return null;
        var col = titles.Where(o => Math.Abs(o.X0 - col0.X) <= 0.03).ToList();
        var top = col.Min(o => o.Y0) - 0.12;
        var bottom = col.Max(o => o.Y1) + 0.02;
        var heads = headers.Where(o => o.X0 <= col0.X + 0.03 && o.Y0 >= top && o.Y1 <= bottom);
        var cells = col.Concat(heads).OrderBy(o => o.Y0).ToList();
        // Üst üste binen satır (çift okuma) tek hücre olur.
        var kept = new List<MenuCand>();
        foreach (var c in cells)
        {
            if (kept.Count > 0)
            {
                var p = kept[^1];
                if (Math.Min(p.Y1, c.Y1) - Math.Max(p.Y0, c.Y0) > 0.5 * Math.Min(p.H, c.H)) continue;
            }
            kept.Add(c);
        }
        var maxRight = Math.Min(0.42, kept.Max(o => o.X1) + 0.02);
        var rows = kept.Select(c => (IReadOnlyList<VehicleCell>)[new VehicleCell(
            new ScreenBox(c.X0, c.Y0, c.X1 - c.X0, c.H), c.Text, c.Header ? MenuTranslation(c.Text) : null, false, maxRight, c.Header)]).ToList();
        var flat = rows.SelectMany(r => r).ToList();
        var box = flat.Skip(1).Aggregate(flat[0].Box, (a, c) => a.Union(c.Box));
        var hs = flat.Select(c => c.Box.Height).Order().ToList();
        return new ScreenBlock(ScreenKind.Menu, string.Join('\n', flat.Select(c => c.Source)), null, null, box, hs[hs.Count / 2], "menu") { Rows = rows };
    }

    // --- Harita / menü ---

    private static List<ScreenBlock> DescriptionBlocks(List<L> items)
    {
        var cands = Group(items.Where(i => HasLower(i.Text))).Select(g => new Cand(g)).ToList();
        var caps = items.Where(i => IsCapsOnly(i.Text) && i.Text.Count(char.IsLetter) >= 3
            && !MapPromptRx.IsMatch(i.Text) && !MenuSelectRx.IsMatch(i.Text) && !MenuBackRx.IsMatch(i.Text)).ToList();
        var res = new List<ScreenBlock>();
        foreach (var c in cands)
        {
            // İlk satır başlık gibiyse (≤6 sözcük, noktalamasız, ardından BÜYÜK harfle başlayan satır) gövdeden ayrı parça olur.
            var segments = new List<List<L>> { c.Lines };
            if (c.Lines.Count >= 2 && c.Lines[0].Words <= 6 && c.Lines[0].Text.Length > 0
                && !".!?\"”’:".Contains(c.Lines[0].Text[^1]) && c.Lines[1].Text.Length > 0 && char.IsUpper(c.Lines[1].Text[0]))
                segments = [[c.Lines[0]], c.Lines.Skip(1).ToList()];
            var text = string.Join('\n', segments.Select(s => InfoBox.Join(s.Select(l => l.Text))));
            var flat = InfoBox.Join(c.Lines.Select(l => l.Text));
            var words = InfoBox.WordCount(flat);
            // Cümle gibi: noktalama ile biter (liste öğeleri bitmez), ≥4 sözcük.
            if (words < 4 || flat.Length == 0 || !".!?\"”’".Contains(flat[^1])) continue;
            if (!(c.Lines.Count >= 2 || words >= 6)) continue;
            string? title = null;
            var box = c.Rect;
            L? t = null;
            foreach (var cp in caps)
            {
                if (cp.Y1 <= c.Y0 + 0.004 && c.Y0 - cp.Y1 < 1.5 * Math.Max(cp.H, c.Lh) && Math.Abs(cp.X0 - c.X0) <= 0.05 && cp.Words >= 1
                    && (t is null || t.Y1 < cp.Y1)) t = cp;
            }
            if (t is not null)
            {
                title = t.Raw.Trim(' ', '\t');
                box = box.Union(new ScreenBox(t.X0, t.Y0, t.X1 - t.X0, t.H));
            }
            res.Add(new ScreenBlock(ScreenKind.Description, text, title, null, box, c.Lh, "description"));
        }
        return res.OrderBy(b => b.Box.MinY).ToList();
    }
}

public abstract record ScreenAction
{
    public sealed record Translate(ScreenBlock Block) : ScreenAction;
    public sealed record Clear(string Slot, ScreenKind Kind) : ScreenAction;
}

/// <summary>
/// Blok kararlılığı: yuva başına izleyici. Aynı metin (≥0.85 benzer) 2 ardışık tam kare geçişinde görülünce çevrilir;
/// kesintisiz <see cref="ClearAfter"/> sn kaybolunca temizlenir. Ekranda kalan aynı metin yeniden gönderilmez.
/// Mod değişince (2 ardışık geçiş) o modda üretilmeyen türler hemen temizlenir. Zaman dışarıdan verilir. Mac: ScreenTracker.
/// </summary>
public sealed class ScreenTracker
{
    public const double ClearAfter = 2.0;
    public const double Similarity = 0.85;
    /// <summary>Mod değişimi için gereken ardışık geçiş sayısı (game↔menu titremesini önler).</summary>
    public const int ModeConfirm = 2;

    private sealed class Track(ScreenKind kind)
    {
        public ScreenKind Kind = kind;
        public string Candidate = "";
        public int Stable;
        public string? Shown;
        public bool Visible;
        public double? AbsentSince;
        /// <summary>Bu görünürlük döneminde yuvada gösterilmiş sürümler (titreyen kısa sondaki sözcük yeniden gönderilmesin).</summary>
        public HashSet<string> History = [];
        /// <summary>Telefon konuşması: gösterilen mesaj sayısı ve son mesaj.</summary>
        public int ShownCount;
        public string ShownLast = "";
    }

    private readonly Dictionary<string, Track> tracks = [];
    private ScreenMode mode = ScreenMode.Game;
    private ScreenMode? pendingMode;
    private int pendingCount;

    /// <summary>Hata ayıklama/susturma için: onaylanmış (debounce edilmiş) mod.</summary>
    public ScreenMode CurrentMode => mode;

    public void Reset() { tracks.Clear(); mode = ScreenMode.Game; pendingMode = null; pendingCount = 0; }

    private static bool Produces(ScreenMode m, ScreenKind k) => m switch
    {
        ScreenMode.Game => k is ScreenKind.Objective or ScreenKind.Info or ScreenKind.Notify or ScreenKind.Vehicle or ScreenKind.Prompt,
        ScreenMode.Map or ScreenMode.Menu => k is ScreenKind.Description or ScreenKind.Prompt or ScreenKind.Menu,
        _ => k is ScreenKind.Phone or ScreenKind.Prompt,
    };

    /// <summary>Bu geçişte görünen blokları ver; yapılacak eylemler döner.</summary>
    public List<ScreenAction> Feed(IEnumerable<ScreenBlock> blocks, ScreenMode newMode, double now)
    {
        var actions = new List<ScreenAction>();
        if (newMode == mode) { pendingMode = null; pendingCount = 0; }
        else
        {
            if (pendingMode == newMode) pendingCount++; else { pendingMode = newMode; pendingCount = 1; }
            if (pendingCount >= ModeConfirm)
            {
                // Mod 2 ardışık geçişte görüldü: yeni modda üretilmeyen türleri hemen kaldır.
                foreach (var (slot, t) in tracks.ToList().Where(kv => !Produces(newMode, kv.Value.Kind)).Select(kv => (kv.Key, kv.Value)))
                {
                    if (t.Visible) actions.Add(new ScreenAction.Clear(slot, t.Kind));
                    tracks.Remove(slot);
                }
                mode = newMode;
                pendingMode = null; pendingCount = 0;
            }
        }
        var seen = new HashSet<string>();
        foreach (var b in blocks)
        {
            // Aynı yuvada birden fazla blok varsa ilk (en üstteki) alınır.
            if (!seen.Add(b.Slot)) continue;
            if (!tracks.TryGetValue(b.Slot, out var t)) t = new Track(b.Kind);
            t.AbsentSince = null;
            if (b.Kind is ScreenKind.Vehicle or ScreenKind.Prompt or ScreenKind.Menu)
            {
                // Araç paneli / istemler / liste: kanonik hücre metni birebir aynı 2 ardışık geçişte kararlı; sayfa/içerik değişince yeniden gönder.
                var sig = b.VehicleSignature;
                if (SameSignature(b.Kind, sig, t.Candidate)) t.Stable++; else t.Stable = 1;
                t.Candidate = sig;
                if (t.Stable >= 2 && !(t.Visible && t.Shown is { } shownSig && SameSignature(b.Kind, sig, shownSig)))
                {
                    t.Shown = sig; t.Visible = true;
                    actions.Add(new ScreenAction.Translate(b));
                }
                tracks[b.Slot] = t;
                continue;
            }
            var norm = TextMatch.Normalize((b.Title is null ? "" : b.Title + " ") + b.Text);
            if (t.Candidate.Length > 0 && TextMatch.IsSimilar(t.Candidate, norm, Similarity)) t.Stable++; else t.Stable = 1;
            t.Candidate = norm;   // her zaman en son okunanı tut (kayarak gelen bildirim tamamlanınca güncellensin)
            var lastNorm = TextMatch.Normalize(b.Messages.Count > 0 ? b.Messages[^1].Text : "");
            // Yeni mesaj göründü ya da son mesaj değişti (kaydırma): metin ≥0.85 benzese de yeniden gönder.
            var grown = t.Visible && b.Messages.Count > 0
                && (b.Messages.Count > t.ShownCount || !TextMatch.IsSimilar(t.ShownLast, lastNorm, Similarity));
            if (t.Stable >= 2)
            {
                if (t.Visible && !grown && t.Shown is { } s && TextMatch.IsSimilar(s, norm, Similarity) && norm.Length < s.Length + 3)
                {
                    // aynı metin ekranda (uzamadı): yeniden gönderme
                }
                else if (t.Visible && t.Shown is { } s2 && norm.Length > 0 && s2.StartsWith(norm + " ", StringComparison.Ordinal))
                {
                    // yalnızca sondaki sözcükler düştü (OCR titremesi): yeniden gönderme
                }
                else if (t.Visible && t.History.Contains(norm))
                {
                    // bu görünürlük döneminde zaten gösterilmiş sürüm: yeniden gönderme
                }
                else
                {
                    t.Shown = norm; t.Visible = true; t.History.Add(norm);
                    t.ShownCount = b.Messages.Count; t.ShownLast = lastNorm;
                    actions.Add(new ScreenAction.Translate(b));
                }
            }
            tracks[b.Slot] = t;
        }
        foreach (var (slot, t) in tracks.ToList().Where(kv => !seen.Contains(kv.Key)).Select(kv => (kv.Key, kv.Value)))
        {
            t.Candidate = ""; t.Stable = 0;
            t.AbsentSince ??= now;
            if (t.Visible && now - t.AbsentSince.Value >= ClearAfter)
            {
                actions.Add(new ScreenAction.Clear(slot, t.Kind));
                tracks.Remove(slot);
            }
            else if (!t.Visible && now - t.AbsentSince.Value >= ClearAfter) tracks.Remove(slot);
        }
        return actions;
    }

    /// <summary>
    /// Liste: seçili (beyaz zeminli) satırın OCR'ı geçişten geçişe titrer ("Stanier"/"Staniel"); birebir eşitlik hiç kararlı olmaz
    /// ve satır hiç gönderilmez. Liste için seçim aynı, hücre sayısı aynı + ≥0.9 benzerlik yeterlidir.
    /// </summary>
    private static bool SameSignature(ScreenKind kind, string a, string c)
    {
        if (a == c) return true;
        if (kind != ScreenKind.Menu || a.Length == 0 || c.Length == 0) return false;
        if (a.Split('#')[^1] != c.Split('#')[^1] || a.Split('|').Length != c.Split('|').Length) return false;
        return TextMatch.IsSimilar(a, c, 0.9);
    }

    /// <summary>Çeviri başarısızsa aynı blok yeniden denensin.</summary>
    public void ForgetShown(string slot)
    {
        if (tracks.TryGetValue(slot, out var t)) { t.Shown = null; t.Visible = false; t.History = []; }
    }
}

/// <summary>
/// Altyazı bandı (kırpma) OCR'ından gelen satırlar için diyalog denetimi: kesik önizleme, telefon/bildirim içindeki satır,
/// ortalanmamış satır elenir; tam kare okuması ile çapraz doğrulama yapılır. Kutular tüm karede normalize, sol-üst başlangıç.
/// Mac: DialogueGate.
/// </summary>
public static class DialogueGate
{
    public enum Reason { EllipsisPreview, InsideExcluded, OffCenter, ObjectiveBand }

    /// <summary>Satır kutusunun ≥%60'ı dışlanan bir alanın içinde mi (telefon alanı, bildirim kartı).</summary>
    internal static bool IsInside(ScreenBox r, IEnumerable<ScreenBox> areas)
    {
        var a = Math.Max(r.Width * r.Height, 1e-9);
        return areas.Any(area => r.Intersection(area) is { } i && i.Width * i.Height / a >= 0.6);
    }

    private static readonly Regex EllipsisRx = new(@"(\.\.\.|…)\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex CommaEllipsisRx = new(@",\s*(\.\.\.|…)\s*$", RegexOptions.CultureInvariant);

    public static Reason? ReasonFor(ScreenLine line, IReadOnlyList<ScreenBox> exclude)
    {
        var r = line.Rect;
        var text = line.Text.Trim();
        if (IsInside(r, exclude)) return Reason.InsideExcluded;
        if (r.MinY >= 0.94) return Reason.ObjectiveBand;
        double cx = r.MidX, w = r.Width;
        if (Math.Abs(cx - 0.5) > 0.12 && w <= 0.35) return Reason.OffCenter;
        // "Welcome to BuckMe, ..." gibi kesik önizleme. Gerçek diyalogda sona yaslanan "you know..." satırı korunur:
        // yalnızca ", ..." ile biten ya da ≥3 sözcüğü çok dar (<0.15) kutuya sığdırılmış satır kesik sayılır.
        if (EllipsisRx.IsMatch(text))
        {
            if (CommaEllipsisRx.IsMatch(text)) return Reason.EllipsisPreview;
            if (w < 0.15 && InfoBox.WordCount(text) >= 3) return Reason.EllipsisPreview;
        }
        return null;
    }

    /// <summary>Korunan satırların indeksleri ve elenenler.</summary>
    public static (List<int> Kept, List<(int Index, Reason Reason)> Dropped) Evaluate(IReadOnlyList<ScreenLine> lines, IReadOnlyList<ScreenBox> exclude)
    {
        var kept = new List<int>();
        var dropped = new List<(int, Reason)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (ReasonFor(lines[i], exclude) is { } r) dropped.Add((i, r)); else kept.Add(i);
        }
        return (kept, dropped);
    }

    /// <summary>
    /// Son tam kare geçişinde (≤~1 sn önce) alt bantta ortalanmış satır kümesi kırpma metnine ≥0.6 benziyorsa o metin döner.
    /// </summary>
    public static (string Text, ScreenBox Rect)? CrossCheck(string cropText, IReadOnlyList<ScreenLine> screen, IReadOnlyList<ScreenBox> exclude)
    {
        var target = TextMatch.Normalize(cropText);
        if (target.Length == 0) return null;
        var cands = new List<(string Text, ScreenBox Rect)>();
        foreach (var l in screen)
        {
            if (!(l.Confidence >= 0.5 && l.Rect.MinY >= 0.70 && l.Rect.MaxY <= 0.94)) continue;
            if (ReasonFor(l, exclude) is not null) continue;
            var text = OcrNoise.Clean(GlyphNormalizer.Normalize(l.Text.Trim()));
            if (text.Length == 0 || SubtitleFilter.LineReason(text, new SubtitleFilter.Options()) is not null) continue;
            cands.Add((text, l.Rect));
        }
        cands = cands.OrderBy(c => c.Rect.MinY).ToList();
        var groups = new List<List<(string Text, ScreenBox Rect)>>();
        foreach (var c in cands)
        {
            if (groups.Count > 0 && c.Rect.MinY - groups[^1][^1].Rect.MaxY < Math.Max(groups[^1][^1].Rect.Height, c.Rect.Height)) groups[^1].Add(c);
            else groups.Add([c]);
        }
        (string Text, ScreenBox Rect, double Score)? best = null;
        foreach (var g in groups)
        {
            var text = InfoBox.Join(g.Select(c => c.Text));
            var n = TextMatch.Normalize(text);
            if (!TextMatch.IsSimilar(n, target, 0.6)) continue;
            var score = Similarity(n, target);
            if (best is null || score > best.Value.Score) best = (text, g.Skip(1).Aggregate(g[0].Rect, (a, c) => a.Union(c.Rect)), score);
        }
        return best is { } b ? (b.Text, b.Rect) : null;
    }

    private static double Similarity(string a, string b)
    {
        double lo = 0, hi = 1;
        for (var i = 0; i < 8; i++)
        {
            var mid = (lo + hi) / 2;
            if (TextMatch.IsSimilar(a, b, mid)) lo = mid; else hi = mid;
        }
        return lo;
    }
}
