namespace Yanki.Search.Tests;

/// <summary>
/// The evidence for the stemmer (docs/m3-plan.md P20 (ej)): words a company's chat uses, each with the inflected forms
/// it usually takes there, written for this test (no downloaded list). One line per word: <c>base: form form …</c>, in
/// Turkish letters; the test folds them through the real analysis chain. A form identical to a form of another common
/// word is left out where the clash is real Turkish ambiguity (noted on the line), because no stemmer can tell the two
/// apart and the line would measure the language, not the rule. Lines are independent: two entries are unrelated words.
/// </summary>
internal static class StemmerExampleList
{
    internal const string Words = """
        toplantı: toplantılar toplantıyı toplantıya toplantıda toplantıdan toplantının toplantısı toplantıları toplantımız toplantıdaki
        görüşme: görüşmeler görüşmeyi görüşmeye görüşmede görüşmeden görüşmenin görüşmesi görüşmemiz
        rapor: raporlar raporu rapora raporda rapordan raporun raporları raporum raporlarını
        fatura: faturalar faturayı faturaya faturada faturadan faturanın faturası faturaları faturamız faturalarını
        vardiya: vardiyalar vardiyayı vardiyaya vardiyada vardiyadan vardiyanın vardiyası vardiyam vardiyalarımız
        izin: izinler izni izne izinde izinden iznin izinleri iznim izinlerini
        bildirim: bildirimler bildirimi bildirime bildirimde bildirimden bildirimin bildirimleri bildirimlerini
        kredi: krediler krediyi krediye kredide krediden kredinin kredisi kredileri kredim kredimiz
        müşteri: müşteriler müşteriyi müşteriye müşteride müşteriden müşterinin müşterisi müşterileri müşterimiz müşterilerimiz
        sipariş: siparişler siparişi siparişe siparişte siparişten siparişin siparişleri siparişim siparişimiz
        ürün: ürünler ürünü ürüne üründe üründen ürünün ürünleri ürünümüz
        proje: projeler projeyi projeye projede projeden projenin projesi projeleri projemiz projedeki
        görev: görevler görevi göreve görevde görevden görevin görevleri görevim
        teklif: teklifler teklifi teklife teklifte tekliften teklifin teklifleri teklifimiz
        sözleşme: sözleşmeler sözleşmeyi sözleşmeye sözleşmede sözleşmeden sözleşmenin sözleşmesi
        ödeme: ödemeler ödemeyi ödemeye ödemede ödemeden ödemenin ödemesi ödemeleri
        hesap: hesaplar hesabı hesaba hesapta hesaptan hesabın hesabım hesapları
        bütçe: bütçeler bütçeyi bütçeye bütçede bütçeden bütçenin bütçesi
        maaş: maaşlar maaşı maaşa maaşta maaştan maaşın maaşım maaşları
        prim: primler primi prime primde primden primin primim
        mesai: mesailer mesaiyi mesaiye mesaide mesaiden mesainin mesaisi
        tatil: tatiller tatili tatile tatilde tatilden tatilin tatilim
        personel: personeli personele personelde personelden personelin
        çalışan: çalışanlar çalışanı çalışana çalışanlara çalışanların çalışanlarımız
        yönetici: yöneticiler yöneticiyi yöneticiye yöneticinin yöneticisi yöneticim
        müdür: müdürler müdürü müdüre müdürün müdürüm müdürle
        ekip: ekipler ekibi ekibe ekipte ekipten ekibin ekibimiz ekiple
        departman: departmanlar departmanı departmana departmanda departmandan departmanın
        şirket: şirketler şirketi şirkete şirkette şirketten şirketin şirketimiz
        ofis: ofisler ofisi ofise ofiste ofisten ofisin ofisimiz ofisteki
        oda: odalar odayı odaya odada odadan odanın odası odam
        masa: masalar masayı masaya masada masadan masanın masası masam
        dosya: dosyalar dosyayı dosyaya dosyada dosyadan dosyanın dosyası dosyaları
        belge: belgeler belgeyi belgeye belgede belgeden belgenin belgesi belgeleri
        mesaj: mesajlar mesajı mesaja mesajda mesajdan mesajın mesajım mesajları
        telefon: telefonlar telefonu telefona telefonda telefondan telefonun telefonum
        adres: adresler adresi adrese adreste adresten adresin adresim
        şifre: şifreler şifreyi şifreye şifrede şifrenin şifresi şifrem
        kullanıcı: kullanıcılar kullanıcıyı kullanıcıya kullanıcının kullanıcısı kullanıcıları
        sunucu: sunucular sunucuyu sunucuya sunucuda sunucudan sunucunun sunucusu
        sistem: sistemler sistemi sisteme sistemde sistemden sistemin sistemimiz
        uygulama: uygulamalar uygulamayı uygulamaya uygulamada uygulamadan uygulamanın uygulaması
        hata: hatalar hatayı hataya hatada hatadan hatanın hatası hataları
        # "sorunun" is also the genitive of "soru": left out of both lines.
        sorun: sorunlar sorunu soruna sorunda sorundan sorunları
        çözüm: çözümler çözümü çözüme çözümde çözümün çözümleri
        destek: destekler desteği desteğe destekte destekten desteğin desteğiniz
        talep: talepler talebi talebe talepte talepten talebin talebim talepleri
        onay: onaylar onayı onaya onayda onaydan onayın onayınız
        iptal: iptali iptale iptalde iptalin
        değişiklik: değişiklikler değişikliği değişikliğe değişiklikte değişikliğin değişiklikleri
        güncelleme: güncellemeler güncellemeyi güncellemeye güncellemede güncellemenin güncellemesi
        bilgi: bilgiler bilgiyi bilgiye bilgide bilgiden bilginin bilgisi bilgileri
        veri: veriler veriyi veriye veride veriden verinin verisi verileri
        tablo: tablolar tabloyu tabloya tabloda tablodan tablonun tablosu
        liste: listeler listeyi listeye listede listeden listenin listesi listemiz
        sunum: sunumlar sunumu sunuma sunumda sunumdan sunumun sunumum
        not: notlar notu nota notta nottan notun notlarım
        karar: kararlar kararı karara kararda karardan kararın kararımız
        konu: konular konuyu konuya konuda konudan konunun konusu konuları
        soru: sorular soruyu soruya soruda sorudan sorusu soruları
        cevap: cevaplar cevabı cevaba cevapta cevabın cevabım
        yanıt: yanıtlar yanıtı yanıta yanıtta yanıtın yanıtınız
        öneri: öneriler öneriyi öneriye öneride önerinin önerisi önerileri
        fikir: fikirler fikri fikre fikirde fikrin fikrim fikirleri
        şikayet: şikayetler şikayeti şikayete şikayette şikayetin şikayetleri
        istek: istekler isteği isteğe istekte isteğin isteğiniz
        süreç: süreçler süreci sürece süreçte süreçten sürecin
        işlem: işlemler işlemi işleme işlemde işlemden işlemin işlemleri
        # Folded, "işe", "işte" and "işim" are "ise", "iste" and "isim" (if; want; name): left out.
        iş: işler işi işten işin işleri
        saat: saatler saati saate saatte saatten saatin
        gün: günler günü güne günde günden günün günleri
        hafta: haftalar haftayı haftaya haftada haftadan haftanın haftası
        ay: aylar ayı aya ayda aydan ayın ayları
        yıl: yıllar yılı yıla yılda yıldan yılın yılları
        tarih: tarihler tarihi tarihe tarihte tarihten tarihin
        takvim: takvimler takvimi takvime takvimde takvimin takvimim
        randevu: randevular randevuyu randevuya randevuda randevunun randevusu
        ziyaret: ziyaretler ziyareti ziyarete ziyarette ziyaretin
        misafir: misafirler misafiri misafire misafirin misafirlerimiz
        eğitim: eğitimler eğitimi eğitime eğitimde eğitimden eğitimin
        kurs: kurslar kursu kursa kursta kurstan kursun
        sınav: sınavlar sınavı sınava sınavda sınavdan sınavın
        sertifika: sertifikalar sertifikayı sertifikaya sertifikanın sertifikası
        kargo: kargolar kargoyu kargoya kargoda kargodan kargonun kargosu
        teslimat: teslimatlar teslimatı teslimata teslimatta teslimatın
        sevkiyat: sevkiyatlar sevkiyatı sevkiyata sevkiyatta sevkiyatın
        depo: depolar depoyu depoya depoda depodan deponun deposu
        stok: stoklar stoğu stoğa stokta stoktan stoğun stokları
        fiyat: fiyatlar fiyatı fiyata fiyatta fiyattan fiyatın fiyatları
        indirim: indirimler indirimi indirime indirimde indirimin
        kampanya: kampanyalar kampanyayı kampanyaya kampanyada kampanyanın kampanyası
        satış: satışlar satışı satışa satışta satıştan satışın satışları
        tedarikçi: tedarikçiler tedarikçiyi tedarikçiye tedarikçinin tedarikçimiz
        banka: bankalar bankayı bankaya bankada bankadan bankanın bankası
        kart: kartlar kartı karta kartta karttan kartın kartım
        para: paralar parayı paraya parada paradan paranın parası param
        döviz: dövizler dövizi dövize dövizde dövizden dövizin
        faiz: faizler faizi faize faizde faizden faizin
        vergi: vergiler vergiyi vergiye vergide vergiden verginin vergisi
        borç: borçlar borcu borca borçta borçtan borcun borcum
        alacak: alacaklar alacağı alacağa alacakta alacağın alacaklarımız
        maliyet: maliyetler maliyeti maliyete maliyette maliyetin
        hedef: hedefler hedefi hedefe hedefte hedeften hedefin hedefimiz
        sonuç: sonuçlar sonucu sonuca sonuçta sonuçtan sonucun sonuçları
        performans: performansı performansa performansta performansın
        kalite: kaliteyi kaliteye kalitede kalitenin kalitesi
        üretim: üretimi üretime üretimde üretimden üretimin
        fabrika: fabrikalar fabrikayı fabrikaya fabrikada fabrikadan fabrikanın fabrikası
        makine: makineler makineyi makineye makinede makinenin makinesi
        arıza: arızalar arızayı arızaya arızada arızanın arızası
        bakım: bakımlar bakımı bakıma bakımda bakımdan bakımın
        servis: servisler servisi servise serviste servisten servisin
        araç: araçlar aracı araca araçta araçtan aracın aracım
        araba: arabalar arabayı arabaya arabada arabadan arabanın arabası arabam
        yol: yollar yolu yola yolda yoldan yolun
        # Folded, "teması" (its theme) is "temasi", also "temas" (contact) + ı: left out.
        tema: temalar temada temayı temanın
        temas: temasa temasta temasın
        tel: teller teli telde
        telaş: telaşı telaşa
        kumaş: kumaşı kumaşlar
        meslek: mesleği meslekte
        meslektaş: meslektaşım meslektaşlar meslektaşımız
        tag: tagler tagi
        blog: bloga blogda blogu
        # The verb "spread" ("yay" is also a spring, the noun); its past must not fall to "ya".
        yay: yaydı yaydım yaydık yaymak
        bina: binalar binayı binaya binada binadan binanın binası
        kat: katlar kata katta kattan katın
        kapı: kapılar kapıyı kapıya kapıda kapıdan kapının kapısı
        asansör: asansörler asansörü asansöre asansörde asansörün
        otopark: otoparkı otoparka otoparkta otoparktan otoparkın
        yemek: yemekler yemeği yemeğe yemekte yemekten yemeğin
        kahve: kahveler kahveyi kahveye kahvede kahvenin kahvesi kahvem
        çay: çaylar çayı çaya çayda çaydan çayın
        su: sular suyu suya suda sudan suyun
        # "öğlenin" is also the genitive of "öğlen": left out.
        öğle: öğleye öğlede öğleden
        sabah: sabahlar sabahı sabaha sabahta sabahtan sabahın
        akşam: akşamlar akşamı akşama akşamda akşamdan akşamın
        gece: geceler geceyi geceye gecede geceden gecenin
        zaman: zamanlar zamanı zamana zamanda zamandan zamanın
        süre: süreler süreyi süreye sürede süreden sürenin süresi
        program: programlar programı programa programda programdan programın
        plan: planlar planı plana planda plandan planın planımız
        ajanda: ajandayı ajandaya ajandada ajandanın ajandası ajandam
        gündem: gündemi gündeme gündemde gündemden gündemin
        madde: maddeler maddeyi maddeye maddede maddenin maddesi
        başlık: başlıklar başlığı başlığa başlıkta başlığın
        açıklama: açıklamalar açıklamayı açıklamaya açıklamada açıklamanın açıklaması
        yorum: yorumlar yorumu yoruma yorumda yorumun yorumunuz
        posta: postalar postayı postaya postada postanın postası
        link: linkler linki linke linkte linkin
        site: siteler siteyi siteye sitede siteden sitenin sitesi
        sayfa: sayfalar sayfayı sayfaya sayfada sayfadan sayfanın sayfası
        ekran: ekranlar ekranı ekrana ekranda ekrandan ekranın
        buton: butonlar butonu butona butonda butonun
        form: formlar formu formda formdan formun
        alan: alanlar alanı alana alanda alandan alanın
        satır: satırlar satırı satıra satırda satırdan satırın
        sayı: sayılar sayıyı sayıya sayıda sayının sayısı
        toplam: toplamı toplamda toplamın
        oran: oranlar oranı orana oranda oranın
        miktar: miktarlar miktarı miktara miktarda miktarın
        tutar: tutarlar tutarı tutara tutarda tutarın
        avans: avanslar avansı avansa avansın
        zam: zamlar zammı zamma zamda zammın
        bordro: bordrolar bordroyu bordroya bordroda bordronun bordrosu
        sigorta: sigortalar sigortayı sigortaya sigortada sigortanın sigortası
        sağlık: sağlığı sağlığa sağlıkta sağlığın sağlığınız
        hastane: hastaneler hastaneyi hastaneye hastanede hastaneden hastanenin
        doktor: doktorlar doktoru doktorda doktordan doktorun
        ilaç: ilaçlar ilacı ilaca ilaçta ilacın ilaçları
        grip: gribi gribe gripten gribin
        ateş: ateşi ateşe ateşte ateşin
        hava: havalar havayı havaya havada havadan havanın havası
        yağmur: yağmurlar yağmuru yağmura yağmurda yağmurdan yağmurun
        trafik: trafiği trafiğe trafikte trafikten trafiğin
        kaza: kazalar kazayı kazaya kazada kazası
        otobüs: otobüsler otobüsü otobüse otobüste otobüsten otobüsün
        metro: metroyu metroya metroda metrodan metronun
        uçak: uçaklar uçağı uçağa uçakta uçaktan uçağın
        bilet: biletler bileti bilete bilette biletin biletim
        otel: oteller oteli otele otelde otelden otelin
        seyahat: seyahatler seyahati seyahate seyahatte seyahatin
        şehir: şehirler şehri şehre şehirde şehirden şehrin
        ülke: ülkeler ülkeyi ülkeye ülkede ülkeden ülkenin ülkesi
        kişi: kişiler kişiyi kişiye kişide kişinin kişisi
        insan: insanlar insanı insana insanda insanın
        arkadaş: arkadaşlar arkadaşı arkadaşa arkadaşta arkadaşın arkadaşım arkadaşlarımız
        aile: aileler aileyi aileye ailede aileden ailenin ailesi
        çocuk: çocuklar çocuğu çocuğa çocukta çocuğun çocuğum
        ev: evler evi eve evde evden evin evim
        anahtar: anahtarlar anahtarı anahtara anahtarda anahtarın
        kilit: kilidi kilide kilitte kilidin
        kitap: kitaplar kitabı kitaba kitapta kitaptan kitabın
        kalem: kalemler kalemi kaleme kalemde kalemin
        kağıt: kağıtlar kağıdı kağıda kağıtta kağıdın
        çanta: çantalar çantayı çantaya çantada çantanın çantası çantam
        kutu: kutular kutuyu kutuya kutuda kutudan kutunun kutusu
        paket: paketler paketi pakete pakette paketten paketin
        koli: koliler koliyi koliye kolide kolinin kolisi
        etiket: etiketler etiketi etikete etikette etiketin
        kod: kodlar kodu koda kodda koddan kodun
        sürüm: sürümler sürümü sürüme sürümde sürümün
        lisans: lisanslar lisansı lisansa lisansın
        yazılım: yazılımlar yazılımı yazılıma yazılımda yazılımın
        bilgisayar: bilgisayarlar bilgisayarı bilgisayara bilgisayarda bilgisayarın bilgisayarım
        yazıcı: yazıcılar yazıcıyı yazıcıya yazıcıda yazıcının
        internet: interneti internete internette internetten internetin
        ağ: ağlar ağı ağa ağda ağdan ağın
        kamera: kameralar kamerayı kameraya kamerada kameranın kamerası
        mikrofon: mikrofonu mikrofona mikrofonda mikrofonun
        ses: sesler sesi sese seste sesten sesin
        video: videolar videoyu videoya videoda videonun videosu
        # "resmi" is also "official": left out.
        resim: resimler resme resimde resmin
        fotoğraf: fotoğraflar fotoğrafı fotoğrafa fotoğrafta fotoğrafın
        kayıt: kayıtlar kaydı kayda kayıtta kaydın kayıtları
        arşiv: arşivi arşive arşivde arşivden arşivin
        yedek: yedekler yedeği yedeğe yedekte yedeğin
        test: testler testi teste testte testten testin
        kontrol: kontroller kontrolü kontrole kontrolde kontrolün
        analiz: analizler analizi analize analizde analizin
        tasarım: tasarımlar tasarımı tasarıma tasarımda tasarımın
        reklam: reklamlar reklamı reklama reklamda reklamın
        marka: markalar markayı markaya markada markanın markası
        duyuru: duyurular duyuruyu duyuruya duyuruda duyurunun duyurusu
        haber: haberler haberi habere haberde haberin
        uyarı: uyarılar uyarıyı uyarıya uyarıda uyarının uyarısı
        alarm: alarmlar alarmı alarma alarmda alarmın
        güvenlik: güvenliği güvenliğe güvenlikte güvenliğin
        yetki: yetkiler yetkiyi yetkiye yetkide yetkinin yetkisi
        erişim: erişimi erişime erişimde erişimin
        rol: roller rolü role rolde rolün
        grup: gruplar grubu gruba grupta gruptan grubun grubumuz
        takım: takımlar takımı takıma takımda takımın takımımız
        lider: liderler lideri lidere liderin
        uzman: uzmanlar uzmanı uzmana uzmanın
        stajyer: stajyerler stajyeri stajyere stajyerin
        danışman: danışmanlar danışmanı danışmana danışmanın
        avukat: avukatlar avukatı avukata avukatın
        muhasebe: muhasebeyi muhasebeye muhasebede muhasebeden muhasebenin
        finans: finansı finansa finansta finanstan
        hukuk: hukuku hukuka hukukta hukuktan hukukun
        denetim: denetimler denetimi denetime denetimde denetimin
        imza: imzalar imzayı imzaya imzada imzanın imzası
        evrak: evraklar evrakı evraka evrakta evrakın
        dilekçe: dilekçeler dilekçeyi dilekçeye dilekçenin dilekçesi
        başvuru: başvurular başvuruyu başvuruya başvuruda başvurunun başvurusu
        ihale: ihaleler ihaleyi ihaleye ihalede ihalenin ihalesi
        yatırım: yatırımlar yatırımı yatırıma yatırımda yatırımın
        ortak: ortaklar ortağı ortağa ortakta ortağın
        gelir: gelirler geliri gelire gelirde gelirin
        gider: giderler gideri gidere giderde giderin
        zarar: zararlar zararı zarara zararda zararın
        ciro: ciroyu ciroya ciroda cironun cirosu
        hisse: hisseler hisseyi hisseye hissede hissenin hissesi
        sermaye: sermayeyi sermayeye sermayede sermayenin sermayesi
        politika: politikalar politikayı politikaya politikada politikanın politikası
        kural: kurallar kuralı kurala kuralda kuralın
        talimat: talimatlar talimatı talimata talimatta talimatın
        prosedür: prosedürler prosedürü prosedüre prosedürde prosedürün
        yönetmelik: yönetmelikler yönetmeliği yönetmeliğe yönetmelikte yönetmeliğin
        risk: riskler riski riske riskte riskin
        fırsat: fırsatlar fırsatı fırsata fırsatın
        dikkat: dikkati dikkate dikkatin
        öncelik: öncelikler önceliği önceliğe öncelikte önceliğin
        ihtiyaç: ihtiyaçlar ihtiyacı ihtiyaca ihtiyaçta ihtiyacın ihtiyacımız
        anlaşma: anlaşmalar anlaşmayı anlaşmaya anlaşmada anlaşmanın anlaşması
        hediye: hediyeler hediyeyi hediyeye hediyenin hediyesi
        ödül: ödüller ödülü ödüle ödülün
        ceza: cezalar cezayı cezaya cezanın cezası
        hasta: hastalar hastayı hastaya hastanın hastası
        bayram: bayramlar bayramı bayrama bayramda bayramdan bayramın
        doğum: doğumu doğuma doğumda doğumun
        durum: durumlar durumu duruma durumda durumdan durumun
        yer: yerler yeri yere yerde yerden yerin
        taraf: taraflar tarafı tarafa tarafta taraftan tarafın tarafımızdan
        şey: şeyler şeyi şeye şeyde şeyin
        örnek: örnekler örneği örneğe örnekte örneğin
        model: modeller modeli modele modelde modelin
        renk: renkler rengi renge renkte rengin
        boyut: boyutlar boyutu boyuta boyutta boyutun
        ölçü: ölçüler ölçüyü ölçüye ölçünün ölçüsü
        hız: hızı hıza hızda hızın
        elektrik: elektriği elektriğe elektrikte elektriğin
        ışık: ışıklar ışığı ışığa ışıkta ışığın
        klima: klimalar klimayı klimaya klimanın kliması
        temizlik: temizliği temizliğe temizlikte temizliğin
        mutfak: mutfağı mutfağa mutfakta mutfaktan mutfağın
        yemekhane: yemekhaneyi yemekhaneye yemekhanede yemekhaneden yemekhanenin
        ekmek: ekmekler ekmeği ekmeğe ekmekte ekmeğin
        dil: diller dili dile dilde dilden dilin
        isim: isimler ismi isme isimde ismin ismim
        numara: numaralar numarayı numaraya numarada numaranın numarası numaram
        kimlik: kimlikler kimliği kimliğe kimlikte kimliğin kimliğim
        pasaport: pasaportlar pasaportu pasaporta pasaportta pasaportun
        vize: vizeler vizeyi vizeye vizede vizenin vizesi
        sabır: sabrı sabra sabrın sabrınız
        vakit: vakitler vakti vakte vakitte vaktin vaktiniz
        hak: haklar hakkı hakka hakta hakkın haklarımız
        metin: metinler metni metne metinde metnin
        kısım: kısımlar kısmı kısımda kısmın
        şekil: şekiller şekli şekle şekilde şeklin
        emir: emirler emri emre emirde emrin
        ağız: ağzı ağza ağızda ağzın
        pazartesi: pazartesiye pazartesiden pazartesinin pazartesileri
        cuma: cumaya cumadan cumanın cumaları cumada
        ocak: ocağı ocağa ocakta ocaktan ocağın
        mart: martta marttan martın marta
        yarın: yarına yarından yarının
        bugün: bugüne bugünden bugünün bugünkü
        dün: dünü düne dünden dünün dünkü
        meeting: meetings meetingi meetinge meetingde meetingden meetingin
        release: releases release'i release'e release'de
        deploy: deploys deploy'u deploy'da deployu deploya deployda
        bug: bugs buglar bugı bugları
        ticket: tickets ticketlar ticketı tickete ticketta ticketın
        sprint: sprints sprintler sprinti sprinte sprintte sprintin
        server: servers serverlar serverı servera serverda serverın
        update: updates update'i updateler
        commit: commits commitler commiti commite commitin
        branch: branches branchler branchi branchte branchin
        build: builds buildler buildi builde buildde buildin
        demo: demolar demoyu demoya demoda demonun demosu
        pilot: pilotlar pilotu pilota pilotta pilotun
        log: logs loglar logu loga logda logdan logun
        excel: excelde excelden exceli excele
        pdf: pdfler pdfi pdfe pdfte pdfin
        mail: mailler maili maile mailde mailden mailin mailim
        id: idler id'si id'yi id'ye id'de idsi idleri
        uuid: uuidler uuid'si uuid'yi
        cloud: cloudda cloudu cloud'a clouddaki cloudlar
        pod: podlar podu poda podda podun
        prod: prodda proda produ prod'a prod'da
        node: nodelar node'u nodeda node'a node'un
        feed: feedler feedi feede feedde feed'i
        thread: threadler threadi threade threadde
        upload: uploadlar uploadu upload'u
        download: downloadlar downloadu
        payload: payloadu payloadlar
        grid: gridde gridi grid'i
        method: methodlar methodu
        field: fieldlar fieldi
        hub: hubda hubı huba
        github: githuba githubda githubdaki
        lab: laba labda labdaki
        flag: flagler flagi
        debug: debugda debugı
        plugin: pluginler plugini
        config: configler configi config'i
        ping: pingler pingi
        string: stringler stringi
        staging: stagingde staging'e stagingi
        trend: trendler trendi
        card: cardlar cardı
        record: recordlar recordu
        keyboard: keyboardu keyboardlar
        lead: leadler leadi
        blob: bloblar blobu
        android: androidde androidi
        command: commandlar commandı
        period: periodu periodlar
        png: pngler png'yi
        jpeg: jpegler jpeg'i
        dialog: dialoglar dialogu
        email: emails emailler emaili emaile
        dashboard: dashboards dashboardlar dashboardu dashboarda dashboardda
        laptop: laptoplar laptopu laptopa laptopta laptopun laptopum
        wifi: wifiyi wifiye wifide wifinin
        vpn: vpnler vpni vpne vpnde vpnin
        tablet: tabletler tableti tablete tablette tabletin
        password: passwords
        customer: customers
        invoice: invoices
        order: orders
        issue: issues
        review: reviews
        report: reports
        project: projects
        feature: features
        task: tasks
        gönder: gönderdim gönderdi gönderiyorum gönderiyor göndereceğim gönderecek gönderdik göndermek gönderin gönderir gönderildi göndersin göndermedim göndermedi
        bekle: bekledim bekledi bekliyorum bekliyor bekleyeceğim bekleyin beklemek bekleriz bekleyelim beklemedim beklemedi
        # "gelirim" and "geleceğim" are also "my income" (gelir) and "my future" (gelecek): left out.
        gel: geldim geldi geliyorum geliyor gelmek geldik gelsin gelmedi gelmedim
        git: gittim gitti gidiyorum gidiyor gideceğim gitmek gittik gidelim gitsin gitmedim gitmedi
        # "yapın" is also "your structure" (yapı): left out.
        yap: yaptım yaptı yapıyorum yapıyor yapacağım yapacak yapmak yaptık yapalım yapıldı yapmadım yapmadı
        bak: baktım baktı bakıyorum bakıyor bakacağım bakar bakın bakmak bakalım bakmadım bakmadı
        ara: aradım aradı arıyorum arıyor arayacağım arayın aramak arar arayalım aramadım aramadı
        konuş: konuştum konuştu konuşuyorum konuşuyor konuşacağım konuşalım konuşmak konuşuruz konuşmadık konuşmadım
        başla: başladım başladı başlıyor başlayacak başlamak başlasın başladık başlamadı
        bitir: bitirdim bitirdi bitiriyorum bitireceğim bitirmek bitirdik bitirmedim bitirmedi
        onayla: onayladım onayladı onaylıyorum onaylayacak onaylandı onaylamak onaylamadı onaylamadım
        et: ettim etti ediyorum ediyor edeceğim etmek edin edelim edildi etmedim etmedi
        hazırla: hazırladım hazırladı hazırlıyorum hazırlayacağım hazırlamak hazırlandı hazırlamadım hazırlamadı
        iste: istedim istedi istiyorum istiyor isteyecek istemek isterim istemedim istemedi
        bil: bildim biliyorum biliyor bilmek bilir bilmiyorum
        anla: anladım anladı anlıyorum anlıyor anlayacak anlamak anlamadım
        söyle: söyledim söyledi söylüyorum söylüyor söyleyeceğim söylemek söyleyin söylemedim söylemedi
        # "yazarım" is also "my author" (yazar): left out.
        yaz: yazdım yazdı yazıyorum yazıyor yazacağım yazmak yazmadım yazmadı
        oku: okudum okudu okuyorum okuyor okuyacağım okumak okuyun okumadım okumadı
        düzelt: düzelttim düzeltti düzeltiyorum düzeltecek düzeltmek düzeltildi düzeltmedim düzeltmedi
        güncelle: güncelledim güncelledi güncelliyorum güncelleyecek güncellemek güncellendi güncellemedim güncellemedi
        ekle: ekledim ekledi ekliyorum ekleyecek eklemek eklendi ekleyin eklemedim eklemedi
        sil: sildim sildi siliyorum silecek silmek silindi silin silmedim silmedi
        paylaş: paylaştım paylaştı paylaşıyorum paylaşacak paylaşmak paylaşın paylaşmadım paylaşmadı
        öde: ödedim ödedi ödüyorum ödeyeceğim ödemek ödendi ödemedim ödemedi
        çalış: çalıştım çalıştı çalışıyorum çalışıyor çalışacağım çalışmak çalışalım çalışmadı çalışmadım
        kullan: kullandım kullandı kullanıyorum kullanıyor kullanacak kullanmak kullanılıyor kullanmadım kullanmadı
        # "alacağım" is also "my receivable" (alacak), "alın" also "forehead": left out.
        al: aldım aldı alıyorum alıyor almak almadım almadı
        # "verin" is also "your data" (veri): left out.
        ver: verdim verdi veriyorum veriyor vereceğim vermek vermedim vermedi
        gör: gördüm gördü görüyorum görüyor göreceğim görmek görmedim görmedi
        düşün: düşündüm düşündü düşünüyorum düşünüyor düşüneceğim düşünmek düşünmedim
        # "sorun" (ask!) is also "problem": left out.
        sor: sordum sordu soruyorum soruyor soracağım sormak sormadım sormadı
        öğren: öğrendim öğrendi öğreniyorum öğrenecek öğrenmek öğrenmedim
        hatırlat: hatırlattım hatırlattı hatırlatıyorum hatırlatacağım hatırlatın hatırlatmadım
        unut: unuttum unuttu unutuyorum unutmak unutma unutmayın
        kaydet: kaydettim kaydetti kaydediyorum kaydedecek kaydetmek kaydedildi kaydetmedim kaydetmedi
        yükle: yükledim yükledi yüklüyorum yükleyecek yüklemek yüklendi yüklemedim yüklemedi
        indir: indirdim indirdi indiriyorum indirecek indirmek indirildi indirmedim indirmedi
        # Folded, "açın" and "açıldı" are "acın" (your pain) and "acildi" (it was urgent): left out.
        aç: açtım açtı açıyorum açıyor açacağım açmak
        kapat: kapattım kapattı kapatıyorum kapatacağım kapatmak kapatın kapatıldı kapatmadım kapatmadı
        çık: çıktım çıktı çıkıyorum çıkıyor çıkacağım çıkmak çıkmadı
        gir: girdim girdi giriyorum giriyor gireceğim girmek girin girmedim girmedi
        bul: buldum buldu buluyorum bulacağım bulmak bulmadım bulmadı
        dene: denedim denedi deniyorum deneyeceğim denemek denemedim denemedi
        incele: inceledim inceledi inceliyorum inceleyecek incelemek incelendi incelemedim incelemedi
        planla: planladım planladı planlıyorum planlayacak planlamak planlandı planlamadım planlamadı
        tamamla: tamamladım tamamladı tamamlıyor tamamlanacak tamamlandı tamamlamadı
        ertele: erteledim erteledi erteliyorum erteleyecek ertelendi ertelemedim ertelemedi
        dinle: dinledim dinledi dinliyorum dinleyecek dinlemek dinlemedim
        hatırla: hatırladım hatırladı hatırlıyorum hatırlamıyorum
        taşı: taşıdım taşıdı taşıyoruz taşıyacak taşımak taşımadım taşımadı
        sat: sattım sattı satıyoruz satacak satmak satıldı satmadık
        kazan: kazandım kazandı kazanıyor kazanacak kazanmak kazanmadı
        """;

    /// <summary>
    /// A second list, written after the first had shaped the protected roots and before the roots were extended to their
    /// final size. The extension made most of its bases protected roots, so the product's figure on it measures the
    /// lexicon; the test also scores it with those bases taken out of the lexicon, which is how the rule does on words
    /// it does not know. Its numbers are reported, not tuned against.
    /// </summary>
    internal const string HeldOut = """
        ekstre: ekstreler ekstreyi ekstreye ekstrede ekstrenin ekstresi
        poliçe: poliçeler poliçeyi poliçeye poliçede poliçenin poliçesi
        abonelik: abonelikler aboneliği aboneliğe abonelikte aboneliğin
        iade: iadeler iadeyi iadeye iadede iadenin iadesi
        kupon: kuponlar kuponu kupona kuponda kuponun
        sepet: sepetler sepeti sepete sepette sepetten sepetin
        aşama: aşamalar aşamayı aşamaya aşamada aşamanın aşaması
        faz: fazlar fazı faza fazda fazın
        versiyon: versiyonlar versiyonu versiyona versiyonda versiyonun
        ortam: ortamlar ortamı ortama ortamda ortamdan ortamın
        cihaz: cihazlar cihazı cihaza cihazda cihazdan cihazın
        donanım: donanımı donanıma donanımda donanımın
        kablo: kablolar kabloyu kabloya kabloda kablonun kablosu
        şarj: şarjı şarja şarjda şarjın
        tuş: tuşlar tuşu tuşa tuşta tuşun
        klavye: klavyeler klavyeyi klavyeye klavyede klavyenin klavyesi
        monitör: monitörler monitörü monitöre monitörde monitörün
        toner: tonerler toneri tonere tonerde tonerin
        zarf: zarflar zarfı zarfa zarfta zarfın
        mühür: mühürler mührü mühre mühürde mührün
        kaşe: kaşeyi kaşeye kaşede kaşenin kaşesi
        noter: noterler noteri notere noterde noterin
        tapu: tapular tapuyu tapuya tapuda tapunun tapusu
        kira: kiralar kirayı kiraya kirada kiranın kirası
        aidat: aidatlar aidatı aidata aidatın
        vade: vadeler vadeyi vadeye vadede vadenin vadesi
        taksit: taksitler taksiti taksite taksitte taksitin
        limit: limitler limiti limite limitte limitin
        teminat: teminatlar teminatı teminata teminatta teminatın
        senet: senetler senedi senede senette senedin
        müşavir: müşavirler müşaviri müşavire müşavirin
        beyanname: beyannameler beyannameyi beyannameye beyannamenin beyannamesi
        kıdem: kıdemi kıdeme kıdemde kıdemin
        terfi: terfiler terfiyi terfiye terfinin terfisi
        atama: atamalar atamayı atamaya atamanın ataması
        mülakat: mülakatlar mülakatı mülakata mülakatta mülakatın
        aday: adaylar adayı adaya adayın
        özgeçmiş: özgeçmişler özgeçmişi özgeçmişe özgeçmişin
        referans: referanslar referansı referansa referansın
        staj: stajlar stajı staja stajda stajın
        mezuniyet: mezuniyeti mezuniyete mezuniyetin
        yönetim: yönetimi yönetime yönetimde yönetimin
        kurul: kurullar kurula kurulda kurulun
        komite: komiteler komiteyi komiteye komitede komitenin komitesi
        strateji: stratejiler stratejiyi stratejiye stratejide stratejinin stratejisi
        vizyon: vizyonu vizyona vizyonun
        rakip: rakipler rakibi rakibe rakipte rakibin
        pazar: pazarlar pazarı pazara pazarda pazarın
        bölge: bölgeler bölgeyi bölgeye bölgede bölgeden bölgenin bölgesi
        bayi: bayiler bayiyi bayiye bayide bayinin bayisi
        şube: şubeler şubeyi şubeye şubede şubenin şubesi
        merkez: merkezler merkezi merkeze merkezde merkezden merkezin
        tesis: tesisler tesisi tesise tesiste tesisin
        hat: hatlar hattı hattın
        nöbet: nöbetler nöbeti nöbete nöbette nöbetin
        mola: molalar molayı molaya molada molanın molası
        güzergah: güzergahlar güzergahı güzergaha güzergahta güzergahın
        durak: duraklar durağı durağa durakta durağın
        yakıt: yakıtı yakıta yakıtın
        lastik: lastikler lastiği lastiğe lastikte lastiğin
        muayene: muayeneyi muayeneye muayenede muayenenin muayenesi
        reçete: reçeteler reçeteyi reçeteye reçetede reçetenin reçetesi
        eczane: eczaneler eczaneyi eczaneye eczanede eczanenin
        aşı: aşılar aşıyı aşıya aşının aşısı
        maske: maskeler maskeyi maskeye maskede maskenin maskesi
        yangın: yangınlar yangını yangına yangında yangının
        tatbikat: tatbikatlar tatbikatı tatbikata tatbikatta tatbikatın
        deprem: depremler depremi depreme depremde depremin
        kesinti: kesintiler kesintiyi kesintiye kesintide kesintinin kesintisi
        ısıtma: ısıtmayı ısıtmaya ısıtmada ısıtmanın ısıtması
        kombi: kombiyi kombiye kombide kombinin kombisi
        anket: anketler anketi ankete ankette anketin
        oylama: oylamalar oylamayı oylamaya oylamada oylamanın oylaması
        ölçüm: ölçümler ölçümü ölçüme ölçümde ölçümün
        grafik: grafikler grafiği grafiğe grafikte grafiğin
        slayt: slaytlar slaytı slayta slaytta slaytın
        şablon: şablonlar şablonu şablona şablonda şablonun
        taslak: taslaklar taslağı taslağa taslakta taslağın
        parola: parolalar parolayı parolaya parolanın parolası
        oturum: oturumlar oturumu oturuma oturumda oturumun
        bağlantı: bağlantılar bağlantıyı bağlantıya bağlantıda bağlantının bağlantısı
        yedekleme: yedeklemeyi yedeklemeye yedeklemede yedeklemenin yedeklemesi
        kurulum: kurulumlar kurulumu kuruluma kurulumda kurulumun
        kanun: kanunlar kanunu kanuna kanunda kanunun
        mahkeme: mahkemeler mahkemeyi mahkemeye mahkemede mahkemenin mahkemesi
        dava: davalar davayı davaya davada davanın davası
        ihtar: ihtarlar ihtarı ihtara ihtarın
        tutanak: tutanaklar tutanağı tutanağa tutanakta tutanağın
        kutlama: kutlamalar kutlamayı kutlamaya kutlamada kutlamanın kutlaması
        piknik: piknikler pikniği pikniğe piknikte pikniğin
        pasta: pastalar pastayı pastaya pastanın pastası
        düğün: düğünler düğünü düğüne düğünde düğünün
        cenaze: cenazeyi cenazeye cenazede cenazenin cenazesi
        taziye: taziyeler taziyeyi taziyeye taziyenin
        tebrik: tebrikler tebriği tebriğe tebriğin
        müjde: müjdeyi müjdeye müjdenin müjdesi
        yolla: yolladım yolladı yolluyorum yollayacak yollamak
        ilet: ilettim iletti iletiyorum iletecek iletmek iletildi
        ulaş: ulaştım ulaştı ulaşıyor ulaşacak ulaşmak
        toparla: toparladım toparladı toparlıyorum toparlayacak toparlamak
        doldur: doldurdum doldurdu dolduruyorum dolduracak doldurmak doldurun
        imzala: imzaladım imzaladı imzalıyorum imzalayacak imzalamak imzalandı
        tıkla: tıkladım tıkladı tıklıyorum tıklayın tıklamak
        yenile: yeniledim yeniledi yeniliyorum yenileyecek yenilemek yenilendi
        kopyala: kopyaladım kopyaladı kopyalıyorum kopyalamak
        ayarla: ayarladım ayarladı ayarlıyorum ayarlayacak ayarlamak ayarlandı
        değiştir: değiştirdim değiştirdi değiştiriyorum değiştirecek değiştirmek değiştirildi
        çöz: çözdüm çözdü çözüyorum çözecek çözmek çözüldü
        karşıla: karşıladım karşıladı karşılıyor karşılayacak karşılamak
        katıl: katıldım katıldı katılıyorum katılacak katılmak
        ayrıl: ayrıldım ayrıldı ayrılıyorum ayrılacak ayrılmak
        getir: getirdim getirdi getiriyorum getirecek getirmek getirin
        götür: götürdüm götürdü götürüyorum götürecek götürmek
        bırak: bıraktım bıraktı bırakıyorum bırakacak bırakmak bırakın
        izle: izledim izledi izliyorum izleyecek izlemek
        seç: seçtim seçti seçiyorum seçecek seçmek seçildi
        """;

    /// <summary>
    /// Fifty of the most common Turkish words (function words, pronouns, the commonest nouns, adjectives and adverbs);
    /// a stem one of them shares with a word of the list is a collision too.
    /// </summary>
    internal const string Common = """
        ve bir bu da de için ile ne o çok daha ben gibi ama var en olarak kadar sonra her mi ki şey yok sen değil olan biz
        iyi şu diye zaman büyük kendi yeni gün iki göre nasıl yıl ya tüm ise onun bana şimdi evet tamam neden siz
        """;
}
