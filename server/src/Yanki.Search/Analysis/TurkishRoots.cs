namespace Yanki.Search.Analysis;

/// <summary>
/// The protected roots of <see cref="TextStemmer"/> (docs/m3-plan.md P20 (ej)): base forms a company's chat uses, written
/// for this project from knowledge of the language (no outside word list), in Turkish letters and lower case; the lexicon
/// folds them the way the analysis chain does. A word in these lists is never stripped, and stripping never goes below
/// the longest of them that begins a token. Nominal: nouns, adjectives, adverbs, pronoun forms, numbers, names of
/// places and loan words (a nominal suffix may stop at one). Verbal: verb roots as the imperative writes them (only a
/// verbal suffix stops at one). A word may be in both. Order inside a list carries no meaning; duplicates are harmless.
/// </summary>
internal static class TurkishRoots
{
    /// <summary>Nominal roots, whitespace-separated.</summary>
    internal const string Nominal = """
        toplantı görüşme sunum rapor özet tutanak gündem ajanda karar madde konu başlık açıklama yorum not soru cevap
        yanıt öneri fikir görüş şikayet talep istek rica onay ret red iptal erteleme değişiklik güncelleme düzeltme hata
        sorun problem çözüm destek yardım bilgi veri belge doküman döküman dosya klasör ek resim fotoğraf görsel video ses
        kayıt mesaj posta eposta mail telefon numara adres konum harita link bağlantı site sayfa ekran pencere menü buton
        düğme liste tablo grafik şema form alan satır sütun hücre kolon sayı rakam toplam ortalama oran yüzde adet miktar
        tutar birim fiyat ücret maaş prim bordro avans zam mesai vardiya nöbet izin tatil sağlık sigorta emeklilik kıdem
        tazminat personel çalışan eleman işçi memur yönetici müdür şef lider uzman sorumlu stajyer danışman asistan
        sekreter muhasebe muhasebeci finans hukuk avukat denetim denetçi kalite üretim fabrika tesis hat makine ekipman
        cihaz araç arıza bakım onarım servis tamir parça yedek malzeme hammadde ambalaj paket koli palet kutu etiket barkod
        seri kod şifre parola kullanıcı yetki erişim rol grup ekip takım departman bölüm şube şirket firma kurum kuruluş
        holding merkez ofis bina kat oda salon masa sandalye dolap çekmece kapı asansör otopark yemekhane mutfak kafeterya
        çay kahve su yemek öğle öğlen akşam sabah gece hafta ay yıl gün saat dakika saniye zaman süre tarih takvim program
        plan oturum müşteri sipariş ürün hizmet proje görev iş işlem süreç teklif sözleşme ödeme tahsilat borç alacak
        hesap bakiye bütçe maliyet indirim kampanya satış alım tedarik tedarikçi depo stok envanter sevkiyat teslimat kargo
        nakliye lojistik fatura irsaliye makbuz fiş çek senet dekont havale banka kasa vezne nakit para kur döviz faiz
        vade taksit kart limit hedef sonuç başarı performans kredi bildirim bildiri duyuru uyarı alarm ilan haber bülten
        basın röportaj açılış kapanış tören kutlama davet etkinlik organizasyon randevu ziyaret misafir konuk ziyaretçi
        seyahat gezi yolculuk bilet rezervasyon otel konaklama transfer uçuş sefer vize pasaport kimlik ehliyet ruhsat
        plaka sertifika diploma belgelendirme lisans patent marka logo tasarım içerik reklam pazarlama tanıtım broşür
        katalog afiş pano sosyal medya hesap takipçi paylaşım beğeni abone üyelik profil ayar tema dil sürüm versiyon
        yazılım donanım uygulama sistem sunucu bilgisayar dizüstü masaüstü tablet yazıcı tarayıcı monitör klavye fare
        kablo şarj batarya pil internet ağ modem bulut depolama disk bellek işlemci yedekleme arşiv veritabanı sorgu
        giriş çıkış  test deneme kontrol inceleme değerlendirme analiz araştırma geliştirme iyileştirme
        planlama hazırlık hazırlama düzenleme ayarlama kurulum yükleme indirme gönderim  teslim iade değişim
        garanti şartname ihale yatırım yatırımcı hisse ortak ortaklık sermaye kâr kar zarar gelir gider ciro vergi kdv
        stopaj beyanname müşavir yönetmelik prosedür politika kural talimat yönerge mevzuat kanun yasa fıkra dava
        mahkeme icra ihtar noter vekalet imza kaşe mühür evrak dilekçe başvuru dosya  katılım katılımcı üye
        başkan başkanlık yönetim kurul komite komisyon heyet meclis genel özel resmi kişisel ortak tüm bütün
        strateji vizyon misyon değer ilke amaç gaye neden sebep etken faktör etki sonuç fayda yarar zarar risk fırsat
        tehdit tehlike güvenlik emniyet tedbir önlem dikkat özen ilgi alaka sorumluluk yükümlülük hak adalet eşitlik
        özgürlük kural düzen sıra  sıralama öncelik aciliyet önem gereklilik ihtiyaç gereksinim istek beklenti
        memnuniyet şikâyet itiraz anlaşma uzlaşma müzakere pazarlık indirim promosyon hediye ikram ödül ceza uyarı
        disiplin soruşturma savunma tutanak rapor  çalışma mesleki eğitim kurs seminer webinar atölye sınav
        ders okul üniversite fakülte öğrenci öğretmen hoca kitap defter kalem silgi kağıt çanta zarf dosya kutu
        anahtar kilit cüzdan gözlük şemsiye bardak fincan tabak çatal kaşık bıçak şişe poşet çöp kova lamba ışık priz
        kamera mikrofon hoparlör kulaklık şarj adaptör kumanda klima kombi kalorifer petek radyatör musluk lavabo
        tuvalet banyo duş havlu sabun deterjan temizlik hijyen maske eldiven dezenfektan kolonya mendil peçete
        """ + " " + """
        insan kişi adam kadın erkek çocuk bebek anne baba kardeş abla abi ağabey eş arkadaş dost komşu akraba aile ev yuva
        patron hanım bey hanımefendi beyefendi doktor hemşire mühendis teknisyen operatör şoför kurye garson aşçı
        temizlikçi bekçi resepsiyon resepsiyonist kasiyer satıcı alıcı tüccar esnaf çiftçi işveren işsiz emekli
        şey yer durum hal  taraf yan ön arka üst alt iç dış orta köşe kenar baş son başlangıç bitiş yol kapı duvar
        tavan zemin bahçe sokak cadde bulvar mahalle şehir ilçe il ülke dünya devlet hükümet bakanlık bakan belediye
        valilik vali kaymakam polis asker hastane eczane market mağaza dükkan restoran lokanta kafe havalimanı
        havaalanı istasyon durak gar liman köprü tünel otoyol kavşak  ana anı ani anlam anket ayar ayrıntı
        detay örnek model tip tür çeşit biçim şekil renk boyut ölçü ağırlık uzunluk genişlik yükseklik derinlik hacim
        alan kapasite hız sıcaklık derece basınç enerji elektrik doğalgaz yakıt benzin mazot motorin akaryakıt
        kafa göz kulak burun ağız diş el kol bacak ayak sırt bel karın kalp mide ağrı grip ateş öksürük nezle hastalık
        ilaç reçete muayene tedavi ameliyat aşı virüs salgın karantina sağlıklı hasta  
        sevgi saygı güven korku endişe merak mutluluk üzüntü öfke heyecan sabır şans umut hayal rüya gerçek yalan doğru
        ekmek çorba pilav makarna salata meyve sebze elma armut portakal mandalina muz üzüm domates biber patates soğan
        sarımsak peynir yumurta zeytin bal reçel tatlı pasta kek kurabiye börek simit poğaça döner kebap köfte pizza
        hamburger sandviç tost kahvaltı süt şeker tuz yağ et tavuk balık pirinç un bulgur mercimek fasulye nohut
        hava yağmur kar rüzgar rüzgâr güneş bulut fırtına sis kırağı buz don mevsim ilkbahar yaz sonbahar kış deniz göl
        nehir dağ orman ağaç çiçek toprak taş kum
        araba otobüs minibüs taksi metro metrobüs tramvay tren uçak gemi vapur feribot bisiklet motosiklet kamyon
        kamyonet tır trafik kaza park otopark lastik yedek motor fren direksiyon koltuk bagaj
        """ + " " + """
        pazartesi salı çarşamba perşembe cuma cumartesi pazar ocak şubat mart nisan mayıs haziran temmuz ağustos eylül
        ekim kasım aralık bayram ramazan kurban yılbaşı hafta sonra önce şimdi bugün yarın dün öbür gün gündüz
        bir iki üç dört beş altı yedi sekiz dokuz on yirmi otuz kırk elli altmış yetmiş seksen doksan yüz bin milyon
        milyar ilk ikinci üçüncü dördüncü beşinci yarım çeyrek buçuk
        ve veya ya yahut ise ama fakat ancak lakin çünkü için ile gibi kadar göre dolayı rağmen beri hemen artık henüz zaten
        hala hâlâ yine tekrar bile sadece yalnız hep hiç asla belki galiba herhalde mutlaka kesinlikle tabii elbette
        evet hayır tamam olur peki teşekkür teşekkürler merhaba selam günaydın iyi kötü çok az daha en pek gayet
        oldukça epey hayli biraz birkaç bazı her hiçbir herkes hepsi hiçbiri kimse birisi biri birileri
        ne nerede nereye nereden nasıl neden niye niçin hangi kim kaç ne zaman
        ben sen o biz siz onlar beni seni onu bizi sizi onları bana sana ona bize size onlara bende sende onda bizde
        sizde onlarda benden senden ondan bizden sizden onlardan benim senin onun bizim sizin onların benimle seninle
        onunla bizimle sizinle onlarla kendi kendim kendin kendisi kendimiz kendiniz kendileri bu şu bunu şunu buna
        şuna bunda şunda bundan şundan bunun şunun bunlar şunlar bunları şunları bunlara şunlara bunların şunların
        burada şurada orada buraya şuraya oraya buradan şuradan oradan burası şurası orası
        yeni eski büyük küçük güzel hızlı yavaş kolay zor önemli acil gerekli uygun hazır eksik fazla yanlış açık kapalı
        aktif pasif uzun kısa yüksek düşük sonraki önceki diğer başka aynı farklı benzer tam boş dolu temiz kirli sıcak
        soğuk ılık yakın uzak geç erken net belli belirsiz mümkün imkansız zorunlu normal standart teknik idari mali
        yasal güncel geçerli geçersiz başarılı başarısız memnun mutlu üzgün yorgun meşgul müsait sakin sessiz gürültülü
        ucuz pahalı bedava ücretsiz ücretli kalın ince ağır hafif geniş dar derin sığ yumuşak sert keskin kör tatlı acı
        tuzlu ekşi taze bayat canlı ölü genç yaşlı zengin fakir güçlü zayıf akıllı zeki çalışkan tembel dürüst nazik
        kibar kaba sabırlı sabırsız dikkatli dikkatsiz düzenli düzensiz sağlam bozuk kırık eksiksiz hatasız hatalı
        beyaz siyah kırmızı mavi yeşil sarı turuncu mor pembe gri kahverengi lacivert
        ak kara ad at ok iz ip uç öz ön on su el ev iş ek ay an ağ af ilk
        istanbul ankara izmir bursa antalya adana konya kocaeli gaziantep kayseri mersin eskişehir samsun trabzon
        diyarbakır erzurum malatya sakarya tekirdağ manisa denizli muğla aydın  edirne bolu düzce zonguldak
        türkiye avrupa amerika asya almanya ingiltere fransa
        lira dolar euro avro kuruş cent
        """ + " " + """
        meeting release update deadline call email report schedule agenda manager team project customer order invoice
        status issue ticket bug feature sprint task review feedback request approval budget target sales support service
        server client backend frontend database query cache token api endpoint deploy build branch commit merge push pull
        repo script test  code login logout password user account admin dashboard document file folder link page
        site web mobile app online offline note  slide  draft version backup error warning log  job
        demo pilot launch plan  meeting call standup retro roadmap milestone backlog story epic board
        excel word pdf zoom wifi vpn usb laptop
        """ + " " + """
        abonelik adaptör aday aidat akış aktarım algoritma ambar analist anlaşmazlık antivirüs arayüz arka arşivleme
        asgari azami aşama atama avantaj ayrıcalık azalma bağış bant başarım başkent beyan bilanço bilgilendirme
        bilirkişi birikim birleşme blok borsa brifing cari cetvel çağrı çalıştay çarpan  çizelge çizim dağıtım
        dağıtıcı damga danışma davetiye değerleme değişken denge dernek devir devre dijital dilim direktör dizin
        doğrulama dolaşım dosyalama döküm dönem dönüş dönüşüm düzey ekonomi ekstre elektronik emanet emisyon endeks
        enflasyon entegrasyon eşik etap faaliyet fark fon formül fuar gecikme gelişme genelge gereç gerekçe  gişe
        girişim gizlilik görüntü görünüm gözetim güncellik güvence hakediş harcama hareket hasar hasılat hazine
        hesaplama hücre içerik ihracat ithalat ikame ilerleme iletişim iletim ilgili imalat istatistik istifa işletme
        işveren itiraz izleme kademe kambiyo kanal kapsam karakter karşılık katkı katman kaynak kayıp kesim kılavuz
        kıyaslama kira kiracı komut konfigürasyon kontenjan kontrat koordinasyon koordinatör kopya kota kriter
        kullanım kuyruk küme makro marj materyal mesafe meslek metot metrik mevduat mimari modül mutabakat mülkiyet
        müracaat navlun nitelik norm numune nüsha operasyon optimizasyon otomasyon ödenek öğe ölçek ölçüm önizleme
        örgüt özellik parametre parti pay paydaş peşinat platform poliçe portal portföy pozisyon protokol prototip
        proforma randıman referans rehber revizyon rota sabit saha sahne sahip sapma sarf sayaç sayım sektör senaryo
        sergi sevk sınıf sınır sirküler şablon şart tahmin tahsis tanım tarife tasarruf taslak taşeron tebligat
        teknoloji telafi teminat tempo terfi teşvik tüketim uyum uzlaşı ünite üretici varlık vekil  yapı yarışma
        yazışma yeterlilik yevmiye yöntem yük zimmet arama toplama bekleme giriş çıkış alış  bakış görüş uçuş gidiş
        satıcı alıcı yazar  kesim satım seçim gönderim kurulum ölçüm çözüm yatırım üretim tüketim iletim eğitim
        yönetim öğretim dağıtım bildiri anlatım yapım  okuma yazma
        işletim eklenti uzantı sürücü yama istemci sekme kutucuk imleç çözünürlük piksel font kenar boşluk dipnot
        paragraf cümle kelime sözcük harf işaret sembol tuş kısayol tercih seçenek çerez önbellek sıkıştırma
        şifreleme virüs zararlı saldırı açık zafiyet yetkilendirme olay tetikleyici betik terminal konsol kütüphane
        bağımlılık dal birleştirme derleme hata ayıklama uç nokta günlük
        alet alışveriş altın amaç armağan arsa aşk avlu ayna ayakkabı bahar balkon bardak barış basamak baskı
        battaniye bayrak beden bedel boya bulmaca buz cam can cep cilt çaba çağ çare çarşı çatı çevre çift çizgi
        çorap daire davranış defa değer delik demir deneyim deri dert deva devam dilek dinlenme direk dizi doğa döşeme
        duygu düşünce düzen eğlence elbise emek endişe eser eşya etek evlilik eylem fayda fener film gazete gelecek
        gelenek genişlik gezi gıda giysi gömlek güç gülümseme hafıza halk hamle hayat hayvan heves hikaye hüzün
        ihtimal ilgi ilişki imkan inanç iplik kader kanat kapak kavram kazanç kemer kese kıyafet koku konser koşul
        köy kuş lezzet maç manzara masraf mektup merdiven mesele metal meydan miras mod mum mücadele müzik nefes
        nesne nokta nüfus oyun oyuncak ödev öğün özlem palto pantolon parmak perde plaj puan radyo rahat ruh saç
        sahil sanat sandık savaş seçim sevinç seviye sıkıntı sigara sinema sofra söz spor sünger şaka şapka şarkı
        şiir tahta tane tarla tat tavsiye tecrübe tekne tel tema temel tepki terlik ters tiyatro top toplum toz
        tutum uyku uzay üniforma vatan vücut yaprak yarar yarış yaş yatak yazı yetenek yıldız yorgan yüzük zafer
        zevk zil zorluk ada ata kuzu kurt kuru 
        ayrı belirli bol çabuk çeşitli değişik derhal doğal dolaylı düz eşit fazladan harika gizli gündelik güvenli
        kapsamlı karışık kesin mevcut muhtemel olası pratik sade sağ sol sıradan sık sürekli şahsi toplu yeterli
        yeterince yoğun zararlı aceleci anlık aylık haftalık yıllık saatlik dakik detaylı ayrıntılı tamamen kısmen
         tümü beraber birlikte ayrıca özellikle genellikle bazen nadiren acele yavaşça hızlıca dikkatlice iyice
        hakkında hatta yeniden gerçekten aslında sanırım lütfen rica  kolaylıklar geçmiş
        var yok değil mi diye olarak bakkal zeka okey kampüs
        acenta adalet afet ahşap aksaklık akşamüstü alışkanlık ambulans amir anlayış apartman arkadaşlık atık atölye
        avuç aydınlatma ayrılık azim bağımsızlık balon banyo baraj batı bavul bayan beceri belde benzinlik berber
        bilim bisküvi bitki bodrum boğaz bornoz bulaşık buzdolabı cami cumhuriyet çalışma çamaşır çanak çarşaf
        çekiliş çerçeve çevirmen çiftlik çikolata çim çivi çukur damat dans davul dekor demlik desen dışarı doğu
        dolmuş dondurma dönemeç dua düdük eczacı efendi eğim ekin elçi elektrikçi emlak enerji fakülte fayans fidan
        fırın fırça futbol galeri garaj gazeteci  genç gölge gönüllü görevli gümrük güney güvercin hamal harç
        helikopter heykel hizmetli ırmak  iklim ilkokul inşaat ipek iskele izci jandarma kabin kafes kahraman
        kalabalık kale kanepe kantin kapıcı karakol karpuz kasap kavanoz kayık kazak kedi kemik kepçe kılıç
        kırtasiye kibrit kilim kimya kitapçı koltuk konak konferans kontrolör korna koridor kuyu kuyumcu küpe
        kütüphane lise madalya makas maket manav mangal marangoz matbaa mekan memleket mesken metre mezar mezun mısır
        mikrop minder misafirhane mobilya muhtar müze müzisyen nakış nalbur nişan nöbetçi okyanus orkestra otomobil
        oturma oyuncu ödünç ördek pamuk pansiyon pide pul ray sağanak sakal sandalet sanayi saray satranç seçmen semt
        seyirci sıra sicil sinek sosis şampuan şantiye şelale şömine taburet tamirci tarım taşıt tava televizyon
        tencere tepsi terzi tohum tornavida tuğla turist turşu uçurum ufuk usta uydu ütü vagon valiz vatandaş vazo
        yaka yapıştırıcı yastık yayın yayınevi yazlık yelek yetkili yolcu yüzme zabıta zincir kuzey güneybatı
        adil akıllı alçak anlamlı aptal ayıp bağımsız basit belirsiz benzersiz bilgili cesur cimri çağdaş çirkin
        değerli deli dinç eğlenceli emin endişeli fena gerçekçi gergin güvenilir haklı ilginç kararlı kaygılı kızgın
        komik korkunç kutsal lüks meraklı modern mükemmel olumlu olumsuz önemsiz özgür parlak pozitif negatif samimi
        sağır sevimli sıkıcı sıkı şık şaşkın şeffaf şiddetli tehlikeli tuhaf ünlü vahşi yaramaz yararlı yasak yaygın
        
        
        kanal sohbet ileti gelen giden harici dahili eşleşme kısıt kısıtlama bağlam işbirliği geribildirim hatırlatıcı
        hatırlatma zamanlama çeviri altyapı anasayfa benzerlik teyit kusur zahmet mersi pardon tabi aynen valla vallahi
        inşallah maşallah hadi haydi bence acaba nedense neyse herhangi birçok çoğu hepimiz hepiniz birbiri epeyce
        süper berbat müthiş muhtemelen şimdilik nihayet önceden sonradan  yani mesela dolayısıyla itibaren
        itibariyle boyunca üzere dair ilişkin yönelik karşın karşı hariç dahil kanka
        ahize akım alfabe alkol amca ansiklopedi arı arpa artı ayran ayva badem bakla balina bambu basket bekar beşik
        beton bez bıyık biber bilezik bilye bisiklet bluz boğa boks bomba boncuk bot bölme bulgur bulut burç burs
        buzul bülbül cacık cadı cankurtaran ceket cennet cephe ceviz cezve cıvata ciğer cila cins çadır çakı çakmak
        çamur çapa çatal çekiç çekirdek çelik çene çerez çeşme çete çiftçi çilek çini çizme çoban çöl çömlek çuval
        dalgıç dam dana dede defter dere dergi dev dikiş dinozor dirsek dişçi dizel dokuma dolma dudak duman dut
        dürbün elmas enginar erik eşarp eşek fanus fasulye fesleğen fil filtre fındık fıstık fok  fular gaz
        gemici gitar gofret goril göl gönye gübre gümüş güreş hakem halat hamak hamam hamur hap hasır hayalet helva
        hendek hindi hırka horoz hortum ıhlamur ıspanak ızgara iğne ihtiyar inci incir inek istakoz iskelet jilet
        jöle kabak kafatası kalas kaldırım kalıp kamış kanarya kanca kandil kanguru kaplan kaplıca karga karınca
        karides kartal kartpostal kase kask kasket kaşar kavak kavun kayak kaykay kayısı keçi keman kepenk kereste
        kertenkele kestane keten kına kırlangıç kısrak kıyma kızak kiraz kirpi kitaplık koala kolye konserve kontak
        kovan köpük kömür köstebek kristal kukla kulübe kumbara kumru kundura kupa kurbağa kuşak kutup küf kül
        kürek kürk lahana lahmacun lale leblebi leğen limon lokum maden mama mandal mantar mantı  maydanoz
        maymun mayonez meşe mercan mermer mermi midye mimar misket mozaik mücevher mürekkep naylon nane nar nergis
        nine odun oklava olta ordu otlak örümcek pancar papağan papatya paraşüt parfüm patlıcan pelikan penguen
        peri pervane pijama pipo pire pırasa plastik pompa porselen pudra puro radar raket rende robot roman ruj
        saksı salça salıncak salkım salyangoz sandal sapan sardalya sarmaşık saz sedye semaver serçe sevgili sıçan
        sığır sincap sirke soba sopa soya sucuk sumak sürahi süpürge süs şahin şal şalgam şebeke şeftali şehriye
        şerbet şerit şifa şimşek şırınga tabela taç tahıl tank tarak tarçın tavşan tebeşir teneke tenis tepe terazi
        tereyağı termos testere teyze tilki timsah tırnak toka tokmak topaç torba torpil tulum turna turp tutkal
        tünel tüp tüy uçurtma vantilatör vida vişne yağmurluk yayla yazıhane yelken yelpaze yengeç yosun yumak yumruk
        yün zambak zebra zeytinyağı zümrüt
        temas kumaş telaş teras atlas sırdaş yoldaş meslektaş ananas proses stres faks tag blog tab thread
        id uuid guid cloud pod prod node feed upload download payload workload load grid hybrid method field hub
        github gitlab lab flag debug plug plugin config ping string staging testing logging routing tracking hosting
        streaming onboarding trend weekend card record standard keyboard head lead seed speed blob crud android
        command append period png jpeg ssd hdd dialog catalog changelog
        
        """;

    /// <summary>Verb roots, whitespace-separated (the imperative: "gönder", "bekle", "git").</summary>
    internal const string Verbal = """
        al ver gel git gör bak yap et ol bil bul koy kal çık gir dur otur kalk yat uyu başla bitir bit dön döndür gönder
        yolla at tut çek it aç kapa kapat yaz oku sil ekle çıkar değiştir değiş güncelle düzelt kaydet yükle indir
        paylaş ara bekle dinle konuş söyle anlat sor cevapla yanıtla anla öğren öğret düşün hatırla hatırlat unut iste
        sev beğen kullan çalış dene incele onayla reddet ertele planla hazırla düzenle sun öde sat kirala harca kazan
        kaybet getir götür taşı gez yürü koş bin in uç sür kır boz onar kur yetiş yetiştir başar katıl ayrıl bas tıkla
        seç kopyala yapıştır kes aktar bağla  kop kopar sustur sus bul  yerleş yerleştir topla  say
        hesapla ölç tart böl çarp yükselt düşür artır azalt bitir tamamla gecik geciktir hızlandır yavaşla bırak
         sakla göster gizle aç ört sar boya temizle yıka sil süpür ütüle pişir ye iç doy  uyan kalk giyin
        soyun gül ağla bağır fısılda sesle çağır  karşıla uğurla  geç geçir atla zıpla kaç yakala tut
        bekle sabret dayan kat katla ekle çıkar sök tak takıl as indir çevir döndür doldur boşalt dök taşı sığ sığdır
        bağır yaz düz düzle ayarla kur    yolla ilet ilet ulaş ulaştır eriş bil bildir duyur 
        sor sorgula araştır incele denetle doğrula onayla imzala mühürle onaylat gönder gir çık oyna izle seyret dinle
        oku öğren anla kavra çöz çözümle düşün tasarla çiz boya yaz oluştur yarat üret geliştir iyileştir yenile
        güncelle değiştir dönüştür çevir  özetle anlat açıkla tanımla tanıt sun göster öner  iste 
          kutla  karşıla ağırla   yedir içir besle büyü büyüt küçült kısalt uzat
        ertele öne al geri al vazgeç bırak kes durdur başlat sürdür  bitir kapat aç yakala kaçır yetiş otur kalk
        dinlen çalış uğraş yorul uyu uyan kalk  giyin çık git gel dön   yaklaş uzaklaş yaşa öl doğ
        evlen boşan taşın yerleş kirala  sat al öde borçlan  ver  et ol eyle
        abart açıkla ağırla aktar algıla anımsa araştır artır as ata aydınlat ayıkla ayır ayrıştır bağışla başvur
        batır becer belirle belirt benze besle bilgilendir birleştir boşalt bozul büyüt çalıştır çarp çevir çoğalt
        danış dağıt değerlendir değin denetle derle destekle devral dinlen doğrula donat durdur eğit eleştir engelle
        eşle eşleştir etkile filtrele gerçekleştir gözle grupla güven hallet hedefle ısıt ilgilen işle kaçır kalkın
        kapsa karıştır karşılaştır kaydır keşfet kıyasla kilitle kolaylaştır koru kurtar kutla listele ödüllendir
        önle örgütle özetle puanla raporla sergile sınırla sırala tanı tekrarla toparla uyar uygula uzat üstlen
        yararlan yay yayınla yazdır yoğunlaş yönet yönlendir yürüt inan sevin üzül kız kork özle kaybol duy kaldır
        yüz dal ilet ulaş tıkla imzala yolla yenile doldur değiştir karşıla götür getir seç izle ayarla kopyala
        çöz katıl ayrıl bırak tut iste sor bekle öde ödet sun söyle konuş anlat dinle
         alış alıştır anlaş aldat aş ayıl  benzet boğ bozdur böl büyü çal dağıl daral davran değ diz
        diren dokun dol don dondur dök döv düş düşle ezber eğil erit ez gerile giy göç göm güldür hisset ısır incit
        inle iyileş kandır kapan kapla karala kas kay kaz kırp kıs kokla kon kov kucakla kuşat küs öp öv sal san
        sars ser sinirlen sok söndür süz şaş tep tırman tüket uy uyandır üşü üz yağ yak yala yan yanıl yen yık
        yorul  yüksel
        
        haberleş görüş buluş yazış tanış uğra hastalan çök işaretle etiketle tara faturala biriktir
        
        """;
}
