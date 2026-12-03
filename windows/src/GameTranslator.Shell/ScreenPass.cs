// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GameTranslator.Core;

namespace GameTranslator.Shell;

/// <summary>Ekran metni geçişinin dış dünyayla bağlantıları (uygulama TV sunucusunu ve bilgisayar katmanını bağlar).</summary>
public sealed class ScreenPassHooks
{
    /// <summary>Tam kareyi okuyan okuyucu (altyazı okuyucusundan ayrı örnek); yoksa geçiş yapılmaz.</summary>
    public required Func<ITextReader?> Reader { get; init; }
    /// <summary>Seçili çevirmen (yeniden kurulduğunda <see cref="ScreenPass.Invalidate"/> çağrılır).</summary>
    public required Func<ITextTranslator> Translator { get; init; }
    /// <summary>Bu türün çevirisi açık mı (Görev hedefi, Bilgi kutuları, Telefon/bildirimler, Harita/menü açıklamaları).</summary>
    public required Func<ScreenKind, bool> Enabled { get; init; }
    /// <summary>Bölgenin gösterilen bütün öğeleri değişti (TV <c>screen</c> olayı ve bilgisayar katmanı).</summary>
    public required Action<string, IReadOnlyList<ScreenItem>, int> Send { get; init; }
    /// <summary>Bölge boşaldı (TV <c>screen-clear</c> olayı ve bilgisayar katmanı).</summary>
    public required Action<string> Clear { get; init; }
    /// <summary>Altyazı hattı susturuldu (true: menü/harita/telefon) ya da yeniden açıldı; ilk durumda bir kez altyazı temizlenir.</summary>
    public required Action<bool> SubtitleSuppressed { get; init; }
    public Func<double>? Seconds { get; init; }
    public Action<string>? Log { get; init; }
}

/// <summary>
/// Ekran metni geçişi (Mac: NativeApp.runScreenPass): karenin tamamı okunur, <see cref="ScreenText.Analyze"/> yazıları
/// görev hedefi / bilgi kutusu / bildirim / açıklama / telefon konuşmasına ayırır, <see cref="ScreenTracker"/> kararlılığı
/// ölçer, kararlı blok çevrilip bölge adıyla gönderilir. Aynı okuma altyazı hattına da yardım eder: telefon ve bildirim
/// kutularının içindeki satırlar altyazıdan elenir (<see cref="DialogueGate"/>), kırpma okuması tam kare okumasıyla
/// çapraz doğrulanır ve ekran menü/harita/telefondayken altyazı hattı susar.
/// </summary>
public sealed class ScreenPass(ScreenPassHooks hooks)
{
    /// <summary>İki geçiş arası en az süre (Mac: her 3. tik).</summary>
    public const int MinIntervalMs = 800;
    /// <summary>Çapraz doğrulamada kullanılan tam kare okumasının en çok yaşı (sn).</summary>
    public const double CrossCheckFresh = 1.5;
    /// <summary>Dışlanacak alanların en çok yaşı (sn).</summary>
    public const double ExclusionFresh = 3.0;
    /// <summary>TV'de kalma süresi (ms); kutu ekrandan kalkınca izleyici temizler.</summary>
    public const int DisplayMs = 15000;
    /// <summary>Araç bilgi paneli TV'de daha uzun kalır (Mac: 60000).</summary>
    public const int VehicleDisplayMs = 60000;
    /// <summary>Ayna renği yerine "kutusuz yazı" işareti (oyun yazıyı kartsız, sahnenin üstüne yazmış). Mac: plainMirror.</summary>
    internal const string PlainMirror = "plain";
    private static readonly CultureInfo Tr = new("tr-TR");
    /// <summary>Satır başındaki tek harfli simge kalıntısı ("L Lucia only"): A/I dışı tek büyük harf + büyük harfle başlayan sözcük.</summary>
    private static readonly Regex LeadingIconRx = new(@"^[B-HJ-Z]\s+(?=\p{Lu})", RegexOptions.CultureInvariant);

    private readonly object gate = new();
    private readonly ScreenTracker tracker = new();
    private readonly Func<double> seconds = hooks.Seconds ?? (() => Environment.TickCount64 / 1000.0);
    private int busy;
    private long lastStart = long.MinValue / 2;
    private int seq;
    private ITextTranslator? translator;
    private IReadOnlyList<ScreenLine> lastLines = [];
    private IReadOnlyList<ScreenBox> lastExclusions = [];
    private double lastAt = -1000;
    private ScreenBox? lastPhoneBox;
    private bool suppressed;
    /// <summary>Yuva -> gösterilen öğeler (araç paneli, istemler ve liste yuvası hücre başına bir öğe taşır).</summary>
    private readonly Dictionary<string, IReadOnlyList<ScreenItem>> items = [];
    /// <summary>İstem / liste MT önbelleği: kaynak -> Türkçe; boş dize = çeviri kaynakla aynı (ad), atlanır.</summary>
    private readonly Dictionary<string, string> promptCache = [];
    private readonly Dictionary<string, string> menuCache = [];
    private readonly Dictionary<string, ScreenKind> kinds = [];
    private readonly Dictionary<string, int> generations = [];

    /// <summary>Ekran menü/harita/telefondayken altyazı hattı okunmaz.</summary>
    public bool SubtitlesSuppressed { get { lock (gate) return suppressed; } }

    public ScreenMode CurrentMode { get { lock (gate) return tracker.CurrentMode; } }

    private bool AnyEnabled => Enum.GetValues<ScreenKind>().Any(hooks.Enabled);

    /// <summary>Çevirmen yeniden kuruldu (dil, motor değişti): sonraki çeviri yenisini alır.</summary>
    public void Invalidate() { lock (gate) { translator = null; promptCache.Clear(); menuCache.Clear(); } }

    /// <summary>Durdurulunca ya da kaynak değişince: izleyici sıfırlanır, bölgeler temizlenir, susturma kalkar.</summary>
    public void Reset()
    {
        bool wasSuppressed;
        lock (gate)
        {
            tracker.Reset();
            seq++;
            items.Clear(); kinds.Clear(); generations.Clear();
            lastLines = []; lastExclusions = []; lastAt = -1000; lastPhoneBox = null;
            wasSuppressed = suppressed;
            suppressed = false;
        }
        foreach (var region in new[] { "objective", "info", "notify", "description", "phone", "vehicle", "prompt", "menu" }) hooks.Clear(region);
        if (wasSuppressed) hooks.SubtitleSuppressed(false);
    }

    /// <summary>Kare geldi: uygunsa arka planda ekran geçişi başlatır (çağıranı bekletmez).</summary>
    public void Feed(Frame frame)
    {
        if (!AnyEnabled) { ClearIfAllOff(); return; }
        var at = Environment.TickCount64;
        if (at - Volatile.Read(ref lastStart) < MinIntervalMs || Interlocked.Exchange(ref busy, 1) == 1) return;
        lastStart = at;
        int mine;
        lock (gate) mine = seq;
        _ = Task.Run(() =>
        {
            try { Run(frame, mine); }
            catch (Exception error) { hooks.Log?.Invoke($"ekran geçişi başarısız: {error.GetType().Name}: {error.Message}"); }
            finally { Volatile.Write(ref busy, 0); }
        });
    }

    /// <summary>Dört anahtar da kapandıysa bir kez her şey temizlenir ve altyazı hattı serbest kalır.</summary>
    private void ClearIfAllOff()
    {
        bool needed;
        lock (gate) needed = items.Count > 0 || suppressed || tracker.CurrentMode != ScreenMode.Game;
        if (needed) Reset();
    }

    /// <summary>TV bölge adı (Mac: kind.rawValue).</summary>
    private static string WireRegion(ScreenKind kind) => kind switch
    {
        ScreenKind.Objective => "objective",
        ScreenKind.Info => "info",
        ScreenKind.Notify => "notify",
        ScreenKind.Description => "description",
        ScreenKind.Vehicle => "vehicle",
        ScreenKind.Prompt => "prompt",
        ScreenKind.Menu => "menu",
        _ => "phone",
    };

    internal void Run(Frame frame, int mySeq)
    {
        var reader = hooks.Reader();
        if (reader is null) return;
        var started = Environment.TickCount64;
        var reading = reader.ReadLines(frame, deep: false);
        var lines = reading.Lines.Where(line => line.Box is not null && line.Text.Trim().Length > 0)
            .Select(line =>
            {
                var b = line.Box!.Value;
                return new ScreenLine(line.Text.Trim(), ScreenBox.FromEdges(b.Left, b.Top, b.Right, b.Bottom), (float)(line.Confidence ?? 1));
            }).ToList();
        var ms = Environment.TickCount64 - started;
        var result = ScreenText.Analyze(lines, BubbleColor.ForFrame(frame.Pixels, frame.Stride, frame.Width, frame.Height));
        // Liste hücreleri: satır kutusundan (biraz genişletilmiş) zemin/yazı rengi; seçili satır beyaz zemin + koyu yazı çıkar.
        result = WithMenuColors(frame, result);
        // Kart/kutu bölgesinin açık ya da koyu zemini (TV'deki Türkçe kartın temasını seçer).
        var themes = new Dictionary<string, string>();
        foreach (var block in result.Blocks) themes[block.Slot] = ScreenTheme.Of(frame, block.Box);
        // Ayna renkleri: kart zemini ve yazı rengi (notify, description, info, telefon).
        var mirrors = new Dictionary<string, (string Bg, string Fg)>();
        foreach (var block in result.Blocks.Where(b => b.Kind is ScreenKind.Notify or ScreenKind.Description or ScreenKind.Info or ScreenKind.Phone))
        {
            var area = block.Kind == ScreenKind.Phone ? (result.Phone?.Box ?? block.Box) : block.Box;
            // Düz renkli kart yoksa (yazı sahnenin üstünde) Türkçe de kutusuz yazılır.
            if (block.Kind != ScreenKind.Phone && !BubbleColor.IsSolidCard(frame.Pixels, frame.Stride, frame.Width, frame.Height, block.Box.Inset(-0.006, -0.006)))
            {
                mirrors[block.Slot] = (PlainMirror, "#ffffff");
                continue;
            }
            if (BubbleColor.MirrorColors(frame.Pixels, frame.Stride, frame.Width, frame.Height, area) is { } colors) mirrors[block.Slot] = colors;
        }
        Apply(lines, result, themes, ms, mySeq, mirrors);
    }

    private static ScreenAnalysis WithMenuColors(Frame frame, ScreenAnalysis result)
    {
        if (!result.Blocks.Any(b => b.Kind == ScreenKind.Menu)) return result;
        VehicleCell Colored(VehicleCell cell) =>
            BubbleColor.MirrorColors(frame.Pixels, frame.Stride, frame.Width, frame.Height, cell.Box.Inset(-0.004, -0.003)) is { } c
                ? cell with { Bg = c.Bg, Fg = c.Fg }
                : cell;
        ScreenBlock Paint(ScreenBlock block) => block.Kind != ScreenKind.Menu
            ? block
            : (block with { Rows = block.Rows.Select(row => (IReadOnlyList<VehicleCell>)row.Select(Colored).ToList()).ToList() });
        var blocks = result.Blocks.Select(Paint).ToList();
        return result with { Blocks = blocks };
    }

    internal void Apply(IReadOnlyList<ScreenLine> lines, ScreenAnalysis result, IReadOnlyDictionary<string, string> themes, long ms, int mySeq,
        IReadOnlyDictionary<string, (string Bg, string Fg)>? mirrors = null)
    {
        var actions = new List<(ScreenAction Action, int Generation)>();
        bool? suppressChange = null;
        lock (gate)
        {
            if (mySeq != seq) return;
            // Altyazı hattı için: çapraz doğrulama satırları ve dışlanacak alanlar (telefon, bildirim kartları).
            lastLines = lines;
            lastAt = seconds();
            var exclusions = result.Blocks.Where(b => b.Kind is ScreenKind.Notify or ScreenKind.Phone).Select(b => b.Box.Inset(-0.01, -0.01)).ToList();
            if (result.Phone is { } phone) { exclusions.Add(phone.Box); lastPhoneBox = phone.Box; }
            lastExclusions = exclusions;
            hooks.Log?.Invoke($"ekran: OCR {ms} ms, {lines.Count} satır, mod={result.Mode}");
            foreach (var block in result.Blocks)
                hooks.Log?.Invoke($"ekran: blok [{block.Kind}] {(block.Speaker is { } s ? $"({s}) " : "")}{(block.Title is { } t ? $"\"{t}\" " : "")}\"{block.Text}\"");
            var blocks = result.Blocks.Where(b => hooks.Enabled(b.Kind)).ToList();
            var tracked = tracker.Feed(blocks, result.Mode, seconds());
            var suppress = tracker.CurrentMode != ScreenMode.Game;
            if (suppress != suppressed)
            {
                suppressed = suppress;
                suppressChange = suppress;
            }
            foreach (var action in tracked)
            {
                var slot = action is ScreenAction.Clear c ? c.Slot : ((ScreenAction.Translate)action).Block.Slot;
                generations[slot] = generations.GetValueOrDefault(slot) + 1;
                actions.Add((action, generations[slot]));
            }
        }
        if (suppressChange is { } now)
        {
            hooks.Log?.Invoke(now ? $"ekran: mod {CurrentMode} -> altyazı hattı susturuldu" : "ekran: altyazı hattı yeniden açıldı");
            hooks.SubtitleSuppressed(now);
        }
        foreach (var (action, generation) in actions)
        {
            if (action is ScreenAction.Clear clear)
            {
                hooks.Log?.Invoke($"ekran: izleyici temizle [{clear.Slot}]");
                lock (gate) { items.Remove(clear.Slot); kinds.Remove(clear.Slot); }
                Publish(clear.Kind);
            }
            else if (action is ScreenAction.Translate translate)
            {
                hooks.Log?.Invoke($"ekran: izleyici çevir [{translate.Block.Slot}] \"{translate.Block.Text}\"");
                var theme = themes.GetValueOrDefault(translate.Block.Slot, "dark");
                (string Bg, string Fg)? colors = mirrors is not null && mirrors.TryGetValue(translate.Block.Slot, out var found) ? found : null;
                _ = Task.Run(() => TranslateBlock(translate.Block, generation, theme, mySeq, colors));
            }
        }
    }

    private ITextTranslator Translator()
    {
        lock (gate) return translator ??= hooks.Translator();
    }

    /// <summary>Çeviri yok (çevirmen hazır değil/başarısız): null; blok yeniden denensin diye izleyici unutturulur.</summary>
    private async Task<string?> TranslateText(string text)
    {
        try
        {
            var translated = (await Translator().TranslateAsync(GameEnglish.Plain(text)).ConfigureAwait(false)).Trim();
            return translated.Length == 0 ? null : translated;
        }
        catch (Exception error)
        {
            hooks.Log?.Invoke($"ekran: çeviri yapılamadı ({error.GetType().Name})");
            return null;
        }
    }

    private bool Current(string slot, int generation, int mySeq)
    {
        lock (gate) return mySeq == seq && generations.GetValueOrDefault(slot) == generation;
    }

    private void Forget(string slot) { lock (gate) tracker.ForgetShown(slot); }

    /// <summary>Foundation "capitalized": her sözcüğün ilk harfi büyük, kalanı küçük ("OFF-ROAD HANDLING" -> "Off-Road Handling").</summary>
    internal static string Capitalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        var wordStart = true;
        foreach (var ch in text)
        {
            sb.Append(wordStart ? char.ToUpperInvariant(ch) : char.ToLowerInvariant(ch));
            wordStart = !(char.IsLetterOrDigit(ch) || ch == '\'' || ch == '’');
        }
        return sb.ToString();
    }

    /// <summary>Büyük/küçük harf ve aksan farkını yok sayan karşılaştırma biçimi (Mac: folding caseInsensitive + diacriticInsensitive).</summary>
    internal static string Fold(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().ToLowerInvariant();
    }

    private static string TrimEdges(string text)
    {
        var a = 0;
        var b = text.Length;
        while (a < b && (char.IsWhiteSpace(text[a]) || char.IsPunctuation(text[a]))) a++;
        while (b > a && (char.IsWhiteSpace(text[b - 1]) || char.IsPunctuation(text[b - 1]))) b--;
        return text[a..b];
    }

    private static double? Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? null : sorted[sorted.Count / 2];
    }

    /// <summary>Çevrilmiş öğeleri yuvaya koyup türü gönderir (çeviri bu arada eskidiyse atılır).</summary>
    private void Store(ScreenBlock block, int generation, int mySeq, IReadOnlyList<ScreenItem> shown)
    {
        if (!Current(block.Slot, generation, mySeq)) return;
        lock (gate)
        {
            items[block.Slot] = shown;
            kinds[block.Slot] = block.Kind;
        }
        Publish(block.Kind);
    }

    internal async Task TranslateBlock(ScreenBlock block, int generation, string theme, int mySeq, (string Bg, string Fg)? colors = null)
    {
        if (block.Messages.Count > 0) { await TranslatePhone(block, generation, theme, mySeq, colors).ConfigureAwait(false); return; }
        if (block.Kind == ScreenKind.Vehicle) { await TranslateVehicle(block, generation, theme, mySeq).ConfigureAwait(false); return; }
        if (block.Kind == ScreenKind.Prompt) { await TranslatePrompt(block, generation, theme, mySeq).ConfigureAwait(false); return; }
        if (block.Kind == ScreenKind.Menu) { await TranslateMenu(block, generation, theme, mySeq).ConfigureAwait(false); return; }
        // Gövde "\n" ile ayrılmış parçalardan oluşabilir; her parça ayrı çevrilir. Harfsiz parça (para/sayı/kesir) çevirmene gitmez;
        // "GOAL $1,400 / $5,000" için yalnızca sözcük kısmı çevrilir.
        var parts = new List<string>();
        foreach (var rawSegment in block.Text.Split('\n').Where(s => s.Length > 0))
        {
            var segment = ScreenText.NormalizeMoneyFraction(LeadingIconRx.Replace(rawSegment, ""));
            if (ScreenText.IsPassThroughSegment(segment)) { parts.Add(segment); continue; }
            if (ScreenText.SplitWordsAndAmount(segment) is { } split)
            {
                string turkishWords;
                if (split.Words.ToUpperInvariant() == "GOAL") turkishWords = "HEDEF";
                else
                {
                    if (await TranslateText(split.Words).ConfigureAwait(false) is not { } wordsResult) { Forget(block.Slot); return; }
                    turkishWords = split.Words == split.Words.ToUpperInvariant() ? wordsResult.ToUpper(Tr) : wordsResult;
                }
                parts.Add($"{turkishWords} {split.Amount}");
                continue;
            }
            if (await TranslateText(segment).ConfigureAwait(false) is not { } translated) { Forget(block.Slot); return; }
            parts.Add(translated);
        }
        if (parts.Count == 0) { Forget(block.Slot); return; }
        var turkish = string.Join('\n', parts);
        // Başlık ayrı alan: gövde Text'te, çevrilmiş BÜYÜK HARF başlık Title'da.
        string? trTitle = null;
        if (block.Title is { } title) trTitle = (await TranslateText(title).ConfigureAwait(false) ?? title).ToUpper(Tr);
        var item = ScreenItem.Over(block, turkish, block.Text, theme) with { Title = trTitle, TitleSource = trTitle is null ? null : block.Title };
        if (colors is { } c && block.Kind is ScreenKind.Notify or ScreenKind.Description or ScreenKind.Info)
        {
            item = item with { Mirror = true };
            item = c.Bg == PlainMirror ? item with { Plain = true } : item with { Bg = c.Bg, Fg = c.Fg };
        }
        Store(block, generation, mySeq, [item]);
    }

    private static ScreenItem Label(ScreenBlock block, VehicleCell cell, string text, string theme, double line) =>
        new(text, cell.Source, ScreenItem.ToTextBox(cell.Box), line, "label", theme);

    /// <summary>
    /// Araç bilgi paneli: sözlükte olmayan etiket/değer sözcükleri normal çevirmenle çevrilip büyük harfe çevrilir; TV'ye hücre başına
    /// bir "label" öğesi gider (sayı/para/puan değerleri hiç gönderilmez, oyunun yazısı kalır).
    /// </summary>
    private async Task TranslateVehicle(ScreenBlock block, int generation, string theme, int mySeq)
    {
        var shown = new List<ScreenItem>();
        foreach (var cell in block.Rows.SelectMany(r => r))
        {
            var text = cell.Translated;
            if (text is null)
            {
                if (await TranslateText(Capitalize(cell.Source)).ConfigureAwait(false) is not { } vehicleResult) { Forget(block.Slot); return; }
                text = vehicleResult.ToUpper(Tr);
            }
            shown.Add(Label(block, cell, text, theme, cell.Box.Height) with
            {
                Align = cell.IsValue ? "right" : null,
                MaxRight = cell.IsValue ? null : cell.MaxRight,
            });
        }
        Store(block, generation, mySeq, shown);
    }

    /// <summary>
    /// Düğme istemleri: sözlük, yoksa normal çevirmen (BÜYÜK HARF, kaynak başına bellek önbelleği). Çeviri kaynakla aynıysa (ROSCOE gibi
    /// ad) hücre atlanır. Sondaki sayaç ("(0/3)") çevrilmeden korunur.
    /// </summary>
    private async Task TranslatePrompt(ScreenBlock block, int generation, string theme, int mySeq)
    {
        var shown = new List<ScreenItem>();
        foreach (var cell in block.Rows.SelectMany(r => r))
        {
            var text = cell.Translated;
            if (text is null)
            {
                var (baseText, counter) = ScreenText.SplitCounter(cell.Source);
                string? cached;
                lock (gate) promptCache.TryGetValue(baseText, out cached);
                if (cached is null)
                {
                    if (await TranslateText(Capitalize(baseText)).ConfigureAwait(false) is not { } promptResult) { Forget(block.Slot); return; }
                    // Çevirmen istemi mastar verir ("Çevirmek", "Geri almak"): oyun istemi gibi emir kipine çevir.
                    // Önce değişmez küçük harf: çevirmenin ASCII "I" ile başlattığı sözcük "İ" olsun ("Incelemek" -> "İNCELE").
                    var low = TrimEdges(promptResult.ToLowerInvariant());
                    var lastSpace = low.LastIndexOf(' ');
                    var lastWord = lastSpace < 0 ? low : low[(lastSpace + 1)..];
                    if (lastWord.Length >= 6 && (lastWord.EndsWith("mek", StringComparison.Ordinal) || lastWord.EndsWith("mak", StringComparison.Ordinal)))
                        low = low[..^3];
                    var up = low.ToUpper(Tr);
                    cached = Fold(up) == Fold(baseText) ? "" : up;
                    lock (gate) promptCache[baseText] = cached;
                }
                if (cached.Length == 0) continue;   // ad (ROSCOE): çevrilmez
                text = counter is null ? cached : cached + " " + counter;
            }
            shown.Add(Label(block, cell, text, theme, cell.Box.Height) with { Style = "prompt", Side = "left" });
        }
        Store(block, generation, mySeq, shown);
    }

    /// <summary>
    /// Harita/menü listesi: BÜYÜK HARF başlıklar sözlükten (yoksa çevirmen, büyük harf); ad satırları çevirmenle (özel adlar çeviri
    /// kaynakla aynı çıkarsa atlanır). Kaynak başına bellek önbelleği. TV her hücreyi İngilizcenin tam üstüne çizer.
    /// </summary>
    private async Task TranslateMenu(ScreenBlock block, int generation, string theme, int mySeq)
    {
        var shown = new List<ScreenItem>();
        // OCR kutu yüksekliği satırdan satıra ±%20 oynar; yazı boyu titremesin diye başlık ve ad satırları ayrı ayrı medyan alır.
        var all = block.Rows.SelectMany(r => r).ToList();
        var headLine = Median(all.Where(c => c.IsHeader).Select(c => c.Box.Height));
        var itemLine = Median(all.Where(c => !c.IsHeader).Select(c => c.Box.Height));
        foreach (var cell in all)
        {
            var text = cell.Translated;
            if (text is null)
            {
                string? cached;
                lock (gate) menuCache.TryGetValue(cell.Source, out cached);
                if (cached is null)
                {
                    if (await TranslateText(cell.IsHeader ? Capitalize(cell.Source) : cell.Source).ConfigureAwait(false) is not { } menuResult) { Forget(block.Slot); return; }
                    var outText = cell.IsHeader ? menuResult.ToUpper(Tr) : menuResult;
                    cached = Fold(outText) == Fold(cell.Source) ? "" : outText;
                    lock (gate) menuCache[cell.Source] = cached;
                }
                if (cached.Length == 0) continue;   // ad: çevrilmez
                text = cached;
            }
            var item = Label(block, cell, text, theme, (cell.IsHeader ? headLine : itemLine) ?? cell.Box.Height)
                with { Style = "cell", Caps = cell.IsHeader, MaxRight = cell.MaxRight };
            if (cell.Bg is { } bg && cell.Fg is { } fg) item = item with { Bg = bg, Fg = fg };
            shown.Add(item);
        }
        Store(block, generation, mySeq, shown);
    }

    /// <summary>Açık telefon konuşması: her balon ayrı çevrilir; tek "beside" sohbet paneli telefonun yanına gider.</summary>
    private async Task TranslatePhone(ScreenBlock block, int generation, string theme, int mySeq, (string Bg, string Fg)? colors)
    {
        var messages = new List<ScreenMessage>();
        foreach (var message in block.Messages)
        {
            if (await TranslateText(message.Text).ConfigureAwait(false) is not { } translated) { Forget(block.Slot); return; }
            messages.Add(new ScreenMessage(message.FromMe, translated, message.Text));
        }
        if (!Current(block.Slot, generation, mySeq)) return;
        lock (gate)
        {
            var phone = lastPhoneBox ?? block.Box;
            items[block.Slot] = [new ScreenItem("", block.Text, ScreenItem.ToTextBox(phone), block.LineHeight, "beside", theme, block.Speaker, messages)
                { Bg = colors?.Bg, Fg = colors?.Fg }];
            kinds[block.Slot] = block.Kind;
        }
        Publish(block.Kind);
    }

    /// <summary>Bir türün şu an görünen bütün yuvalarını gönderir; hiç yoksa o türü temizler.</summary>
    private void Publish(ScreenKind kind)
    {
        List<ScreenItem> shown;
        lock (gate)
            shown = kinds.Where(pair => pair.Value == kind).Select(pair => pair.Key).Order(StringComparer.Ordinal)
                .SelectMany(slot => items[slot]).ToList();
        if (shown.Count == 0) hooks.Clear(WireRegion(kind));
        else hooks.Send(WireRegion(kind), shown, kind == ScreenKind.Vehicle ? VehicleDisplayMs : DisplayMs);
    }

    // --- Altyazı hattına yardım ---

    /// <summary>
    /// Altyazı kırpmasındaki satırlara diyalog denetimi: kesik önizleme, telefon/bildirim içindeki, ortalanmamış satırlar
    /// elenir. <paramref name="crossCheck"/> açıksa ve yeni tam kare okuması varsa, alt bantta kırpma metnine benzeyen
    /// satır kümesi (daha iyi okunmuş olabilir) onun yerine geçer; kutusu da tam karedeki yerinden alınır.
    /// </summary>
    /// <param name="area">Kırpmanın karedeki yeri; satır kutuları kırpmaya göredir.</param>
    public Reading GateSubtitle(Reading read, TextBox area, bool crossCheck)
    {
        IReadOnlyList<ScreenLine> screen;
        IReadOnlyList<ScreenBox> exclude;
        lock (gate)
        {
            var age = seconds() - lastAt;
            screen = age <= CrossCheckFresh ? lastLines : [];
            exclude = age <= ExclusionFresh ? lastExclusions : [];
        }
        var lines = read.Lines;
        var boxed = new List<(int Index, ScreenLine Line)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Box is not { } box) continue;
            var framed = box.PlacedIn(area);
            boxed.Add((i, new ScreenLine(lines[i].Text, ScreenBox.FromEdges(framed.Left, framed.Top, framed.Right, framed.Bottom), (float)(lines[i].Confidence ?? 1))));
        }
        var verdict = DialogueGate.Evaluate(boxed.Select(b => b.Line).ToList(), exclude);
        var dropped = verdict.Dropped.Select(d => boxed[d.Index].Index).ToHashSet();
        foreach (var d in verdict.Dropped) hooks.Log?.Invoke($"elendi [{d.Reason}] {lines[boxed[d.Index].Index].Text}");
        var kept = lines.Where((_, i) => !dropped.Contains(i)).ToList();
        var result = dropped.Count == 0 ? read : new Reading(kept);
        if (!crossCheck || screen.Count == 0 || result.Lines.Count == 0) return result;
        var cropText = string.Join(' ', result.Lines.Select(l => l.Text)).Trim();
        if (DialogueGate.CrossCheck(cropText, screen, exclude) is not { } hit) return result;
        if (TextMatch.Normalize(hit.Text) == TextMatch.Normalize(cropText)) return result;
        hooks.Log?.Invoke($"tam kare okuması kullanıldı: \"{hit.Text}\" (kırpma: \"{cropText}\")");
        double aw = Math.Max(1e-9, area.Right - area.Left), ah = Math.Max(1e-9, area.Bottom - area.Top);
        var rel = new TextBox((hit.Rect.MinX - area.Left) / aw, (hit.Rect.MinY - area.Top) / ah, (hit.Rect.MaxX - area.Left) / aw, (hit.Rect.MaxY - area.Top) / ah);
        return new Reading([new TextLine(hit.Text, rel)]);
    }
}
