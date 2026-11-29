using System.Globalization;
using System.Text;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// Synthetic workplace chat text in Turkish, deterministic for a seed.
/// </summary>
/// <remarks>
/// <para>
/// Words are drawn from a hand-written vocabulary of everyday and workplace Turkish (function words
/// first, then inflected verbs and nouns) with Zipf weights (rank^-1). Real word sequences matter
/// here, not only letter frequency: SQL Server's Unicode compression switches between character
/// windows, so the cost depends on how ASCII, Latin-1 (ç ö ü) and Latin Extended-A (ğ ı ş İ) letters
/// follow each other inside words.
/// </para>
/// <para>
/// Mixed in: ASCII technical or English words (4 % of tokens), numbers (2 %), a URL (1 % of
/// messages), a trailing emoji (4 % of messages; most are outside the BMP, so a surrogate pair).
/// <see cref="TextStats"/> measures what was produced so the result can be compared with published
/// Turkish letter frequencies instead of being trusted.
/// </para>
/// <para>
/// Length (UTF-16 code units) is log-normal with median 40 and sigma 1.0, clipped to [1, 4000], and
/// 1 % of messages are long pastes, uniform in [400, 4000]. No real corpus was available; this is an
/// assumption, and the spike therefore also reports every cost per length bucket so the result can
/// be re-weighted for another distribution.
/// </para>
/// </remarks>
internal sealed class TurkishText
{
    public const int MaxLength = 4000;

    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private static readonly string[] Vocabulary =
    [
        "bir", "ve", "bu", "da", "de", "ne", "için", "çok", "ben", "o", "ile", "var", "mı", "mi", "daha",
        "tamam", "evet", "şimdi", "gibi", "ama", "sonra", "her", "yok", "değil", "kadar", "biz", "sen",
        "yarın", "artık", "çalışıyorum", "işi", "şöyle", "üzerinde", "doğru", "mısın", "açık", "kısa",
        "yapıldı", "gün", "dışında", "bağlı", "değişti", "sıkıntı", "görüşme", "güzel", "bütün", "söyledi",
        "aynı", "hızlı", "yazılım", "kişi", "üç", "ayrı", "sığdı", "düşük", "böyle", "ışığı", "ağır",
        "şu", "olarak", "bunu", "ki", "en", "hayır", "teşekkürler", "bugün", "toplantı", "iş", "zaten",
        "biraz", "hemen", "yarın", "olur", "oldu", "bence", "nasıl", "neden", "merhaba", "selam",
        "günaydın", "lütfen", "rica", "ederim", "tabii", "aslında", "belki", "galiba", "sanırım", "şey",
        "bakar", "mısın", "musun", "misin", "bakıyorum", "bakabilir", "yapıyorum", "yaptım", "yapalım",
        "yapabilir", "geliyorum", "gidiyorum", "bekliyorum", "biliyorum", "bilmiyorum", "düşünüyorum",
        "gönderdim", "gönderir", "gönderiyorum", "attım", "atar", "aldım", "alıyorum", "olacak", "olmaz",
        "oluyor", "çalışıyor", "çalışmıyor", "açılmıyor", "gelmedi", "geldi", "gitti", "kaldı", "başladı",
        "bitti", "bitirdim", "yazdım", "yazıyorum", "okudum", "kontrol", "ettim", "edelim", "edebilir",
        "eder", "edildi", "yapıldı", "yapılacak", "güncellendi", "kuruldu", "silindi", "eklendi",
        "proje", "rapor", "müşteri", "sunucu", "dosya", "sistem", "hata", "sorun", "çözüm", "durum",
        "konu", "bilgi", "güncelleme", "sürüm", "test", "ekip", "saat", "dakika", "hafta", "ay", "yıl",
        "gün", "akşam", "sabah", "öğle", "öğleden", "toplantısı", "toplantıda", "toplantıya", "raporu",
        "raporda", "dosyayı", "dosyada", "sunucuda", "sunucuya", "sistemde", "hatayı", "sorunu",
        "kullanıcı", "kullanıcılar", "kullanıcının", "yazılım", "bilgisayar", "bilgisayarı", "bağlantı",
        "bağlantısı", "şifre", "erişim", "yetki", "onay", "talep", "kayıt", "kayıtları", "veritabanı",
        "ağ", "yedek", "yedekleme", "kurulum", "ayar", "ayarları", "çıktı", "giriş", "çıkış", "liste",
        "tablo", "sayfa", "ekran", "mesaj", "mesajı", "mail", "e-posta", "telefon", "arama", "aradım",
        "arar", "ararım", "yazar", "yazarım", "söyledim", "söyle", "söyler", "sordum", "sorar",
        "doğru", "yanlış", "iyi", "kötü", "güzel", "önemli", "acil", "hızlı", "yavaş", "kolay", "zor",
        "yeni", "eski", "büyük", "küçük", "açık", "kapalı", "hazır", "uygun", "müsait", "gerekli",
        "ilgili", "göre", "üzerinde", "içinde", "arasında", "sonucu", "başka", "diğer", "tüm", "bütün",
        "hiç", "bazı", "birkaç", "herkes", "kimse", "nerede", "hangi", "kim", "neyse", "ayrıca", "yine",
        "artık", "hâlâ", "henüz", "önce", "geç", "erken", "şöyle", "böyle", "öyle", "gerçekten",
        "kesinlikle", "bayağı", "oldukça", "sadece", "yalnızca", "bile", "eğer", "çünkü", "fakat",
        "ancak", "veya", "ya", "hem", "ise", "işte", "hadi", "peki", "tamamdır", "anladım", "anlamadım",
        "görüşürüz", "kolay", "gelsin", "iyi", "çalışmalar", "geçmiş", "olsun", "sağ", "ol", "sağol",
        "eline", "sağlık", "kusura", "bakma", "özür", "dilerim", "haber", "veririm", "verir", "misiniz",
        "musunuz", "bakabilir", "misiniz", "paylaşır", "paylaştım", "paylaşabilir", "yükledim", "indirdim",
        "açtım", "kapattım", "değiştirdim", "değişiklik", "değişiklikleri", "düzelttim", "düzeltildi",
        "inceledim", "inceleyelim", "inceleme", "planı", "plan", "takvim", "takvimde", "davet", "katıl",
        "katılır", "katılamıyorum", "izin", "izindeyim", "ofiste", "evden", "uzaktan", "çalışıyorum",
        "şirket", "birim", "departman", "müdür", "yönetici", "arkadaşlar", "arkadaşım", "hocam", "abi",
        "abla", "bey", "hanım", "rica", "ediyorum", "teşekkür", "ederiz", "süper", "harika", "mükemmel",
        "sıkıntı", "sıkıntı", "yok", "problem", "arıza", "kesinti", "yavaşlık", "gecikme", "bekleme",
        "fatura", "sipariş", "teklif", "sözleşme", "bütçe", "maliyet", "ödeme", "tahsilat", "muhasebe",
        "insan", "kaynakları", "eğitim", "sunum", "doküman", "belge", "imza", "onaylandı", "reddedildi",
        "öncelik", "yüksek", "düşük", "orta", "şubat", "mart", "nisan", "mayıs", "haziran", "eylül",
        "ekim", "kasım", "aralık", "ocak", "pazartesi", "salı", "çarşamba", "perşembe", "cuma",
        "cumartesi", "pazar", "ışık", "ılık", "ısıtma", "ılımlı", "İstanbul", "İzmir", "Ankara",
        "çağrı", "çağırır", "düğme", "doğrulama", "ağırlık", "öğrenmek", "öğrendim", "göğüs", "dağıtım",
        "dağıttım", "sağlamak", "sağladı", "bağımlılık", "yağmur", "soğuk", "sığmıyor", "değerlendirme",
    ];

    private static readonly string[] AsciiTokens =
    [
        "ok", "PR", "build", "deploy", "merge", "branch", "commit", "release", "log", "API", "VPN", "SQL",
        "Teams", "Excel", "PDF", "link", "meeting", "call", "update", "bug", "ticket", "staging", "prod",
        "server", "backup", "cache", "timeout", "config", "README", "v2", "CI", "issue", "review",
    ];

    private static readonly string[] Emoji = ["👍", "😊", "😂", "🙏", "🎉", "✅", "🔥", "😅", "👀", "❤️"];

    private readonly double[] _cumulative;

    public TurkishText()
    {
        _cumulative = new double[Vocabulary.Length];
        var sum = 0.0;
        for (var i = 0; i < Vocabulary.Length; i++)
        {
            sum += 1.0 / (i + 1);
            _cumulative[i] = sum;
        }

        for (var i = 0; i < _cumulative.Length; i++)
        {
            _cumulative[i] /= sum;
        }
    }

    /// <summary>Draws a length from the default distribution (see the type remarks).</summary>
    public static int NextLength(Random rng)
    {
        if (rng.NextDouble() < 0.01)
        {
            return rng.Next(400, MaxLength + 1);
        }

        var normal = Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
        var length = (int)Math.Round(40.0 * Math.Exp(1.0 * normal));
        return Math.Clamp(length, 1, MaxLength);
    }

    /// <summary>A message with a length drawn from the default distribution.</summary>
    public string Next(Random rng) => Next(rng, NextLength(rng));

    /// <summary>A message of exactly <paramref name="length"/> UTF-16 code units (one fewer if a pair would be cut).</summary>
    public string Next(Random rng, int length)
    {
        var builder = new StringBuilder(length + 32);
        var startOfSentence = true;
        var wordsInSentence = 0;
        var sentenceLength = rng.Next(6, 16);

        if (rng.NextDouble() < 0.01)
        {
            builder.Append("https://intranet.corp.example/")
                .Append(Vocabulary[rng.Next(Vocabulary.Length)].ToLowerInvariant().Replace('ı', 'i'))
                .Append('/')
                .Append(rng.Next(1000, 99999))
                .Append(' ');
        }

        while (builder.Length < length)
        {
            string token;
            var roll = rng.NextDouble();
            if (roll < 0.04)
            {
                token = AsciiTokens[rng.Next(AsciiTokens.Length)];
            }
            else if (roll < 0.06)
            {
                token = rng.Next(1, 2000).ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                token = Word(rng);
            }

            if (startOfSentence && token.Length > 0)
            {
                token = char.ToUpper(token[0], Turkish) + token[1..];
                startOfSentence = false;
            }

            builder.Append(token);
            wordsInSentence++;

            if (wordsInSentence >= sentenceLength)
            {
                var end = rng.NextDouble();
                builder.Append(end < 0.6 ? ". " : end < 0.8 ? "? " : end < 0.9 ? "! " : ", ");
                startOfSentence = end < 0.9;
                wordsInSentence = 0;
                sentenceLength = rng.Next(6, 16);
            }
            else
            {
                builder.Append(rng.NextDouble() < 0.04 ? ", " : " ");
            }
        }

        if (rng.NextDouble() < 0.04 && length >= 4)
        {
            var emoji = Emoji[rng.Next(Emoji.Length)];
            builder.Length = Math.Min(builder.Length, length - emoji.Length - 1);
            builder.Append(' ').Append(emoji);
        }

        if (builder.Length > length)
        {
            builder.Length = length;
        }

        if (builder.Length > 0 && char.IsHighSurrogate(builder[^1]))
        {
            builder.Length--;
        }

        var text = builder.ToString().TrimEnd();
        return text.Length == 0 ? "ok" : text;
    }

    private string Word(Random rng)
    {
        var index = Array.BinarySearch(_cumulative, rng.NextDouble());
        if (index < 0)
        {
            index = ~index;
        }

        return Vocabulary[Math.Min(index, Vocabulary.Length - 1)];
    }
}

/// <summary>Character statistics of generated bodies, to check the generator instead of trusting it.</summary>
internal sealed class TextStats
{
    private const string TurkishLetters = "çğıöşüÇĞİÖŞÜ";

    private readonly long[] _turkish = new long[TurkishLetters.Length];

    public long Messages { get; private set; }

    public long Utf16Units { get; private set; }

    public long Utf8Bytes { get; private set; }

    public long Letters { get; private set; }

    public long NonAsciiLetters { get; private set; }

    public long SurrogatePairs { get; private set; }

    public void Add(string text)
    {
        Messages++;
        Utf16Units += text.Length;
        Utf8Bytes += Encoding.UTF8.GetByteCount(text);
        foreach (var c in text)
        {
            if (char.IsHighSurrogate(c))
            {
                SurrogatePairs++;
            }

            if (!char.IsLetter(c))
            {
                continue;
            }

            Letters++;
            if (c > 127)
            {
                NonAsciiLetters++;
            }

            var index = TurkishLetters.IndexOf(c, StringComparison.Ordinal);
            if (index >= 0)
            {
                _turkish[index]++;
            }
        }
    }

    /// <summary>
    /// Share of each Turkish-specific letter among all letters, in percent. Lower and upper case are summed,
    /// except for the dotless i: its upper case is the ASCII I (indistinguishable from the I of i-less
    /// English words), and the dotted capital İ belongs to i, not to ı. So ı counts lower case only and İ
    /// is reported on its own.
    /// </summary>
    public string LetterShares()
    {
        var letters = (double)Math.Max(1, Letters);
        var parts = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var count = TurkishLetters[i] == 'ı' ? _turkish[i] : _turkish[i] + _turkish[i + 6];
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{TurkishLetters[i]} {100.0 * count / letters:F2}%"));
        }

        parts.Add(string.Create(CultureInfo.InvariantCulture, $"(İ, upper case of i, {100.0 * _turkish[TurkishLetters.IndexOf('İ', StringComparison.Ordinal)] / letters:F2}%)"));
        return string.Join(", ", parts);
    }
}
