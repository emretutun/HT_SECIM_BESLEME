# HT SEÇİM — BESLEME SERVİSİ

Seçim sonuçlarını kaynaktan okuyan, doğrulayan ve API'ye aktaran servis.

Asıl kaynak, arka uç ekibinin **kaynak veritabanıdır** (`webnews_secim`, MariaDB);
servis onu **yalnızca okur**. Yedek yol olarak ajansın klasöre bıraktığı XML
dosyalarını da okuyabilir. Gerçek kaynak yokken **prova** için sahte ama gerçeğe
benzeyen bir seçim gecesi de üretir.

.NET 8 · ASP.NET Core · ayarlar düz metin dosyalarında

---

## Verinin akışı

```
        ┌───────────────────────────────────────────────────────┐
        │  KAYNAK VERİTABANI   webnews_secim (MariaDB)          │
        │  arka uç ekibinin, CANLI — biz yalnızca SELECT atarız │
        └───────────────────────────┬───────────────────────────┘
                                    │  20 sn'de bir, salt okunur
                                    │  tek tutarlı anlık okuma
                                    ▼
        ╔═══════════════════════════════════════════════════════╗
        ║  HT_SECIM_BESLEME                        (bu depo)    ║
        ║                                                       ║
        ║   KAYNAK = SQL : SqlIzleyici → SqlOkuyucu             ║
        ║   KAYNAK = XML : KlasorIzleyici → XmlOkuyucu (yedek)  ║
        ║        → eslesme ile kod çevirisi → denetim           ║
        ║        → karantina → API'ye gönder → nabız            ║
        ║                                                       ║
        ║   ÜRETİCİ (prova): ajansın yerine geçer               ║
        ╚═══════════════════════════┬═══════════════════════════╝
                                    │  POST /api/v1/besleme
                                    │  yazma anahtarı
                                    ▼
        ┌───────────────────────────────────────────────────────┐
        │  HT_SECIM_API                                         │
        │   doğrulama · atomik yazma · TEK sürüm artışı         │
        │   D'Hondt · baraj · TÜRKİYE toplamı · yüzdeler        │
        └──────────┬──────────────────────────┬─────────────────┘
                   │ SQL Server (HT_SECIM)    │ GET /api/v1/surum  (25 sn)
                   ▼                          │ GET /api/v1/veri   (sürüm değişince)
        ┌──────────────────────┐              ▼
        │  ham sayılar         │   ┌──────────────────────────────┐
        └──────────────────────┘   │  HT_SECIM (reji)             │
                                   │  HT_SECIM_C_EKRAN            │
                                   └──────────────┬───────────────┘
                                                  ▼
                                             VIZ ENGINE → YAYIN
```

### İki kural bütün tasarımı belirliyor

**Besleme yalnızca HAM SAYI taşır.** Yüzde, TÜRKİYE toplamı ve milletvekili
dağılımı gönderilmez — hepsini API hesaplar. Tek yerde hesaplanması, ekranın
altıyla üstünün birbiriyle çelişmesini imkânsız kılar.

**Veri atomik değişir.** Aktarım boyunca sürüm artışı baskılanır, iş bitince
bir kez artar. TV tarafı ya tamamen eskiyi ya tamamen yeniyi görür.

---

## Kaynak veritabanı: kurallar

Kaynak **canlı** bir veritabanı ve arka uç ekibine ait. Bu servis ona hiçbir
zaman yazmaz.

- **Yalnızca SELECT.** Okuma `READ ONLY` transaction içinde, kilit tutmayan
  tek tutarlı anlık görüntüyle (`REPEATABLE READ` + `CONSISTENT SNAPSHOT`)
- Bağlantı kullanıcısı **yalnızca SELECT yetkili** olmalı
- Her seçim için iki küçük sorgu; ikisi de tekil index'in ön ekine tam oturur.
  83 il × ~25 kalem dışında satıra dokunulmaz
- Ağır tablolara (`tbl_raw_data`, `tbl_raw_data_abd`, `tbl_secim_parser_log`)
  **hiç gidilmez**
- Tek sorgu `ZAMANASIMI` saniyeyi aşarsa sürücü kendi sorgusunu iptal eder
- Bağlantı bilgisi (şifre dahil) yalnızca `kaynak_db` dosyasında durur ve
  **depoya girmez** (`.gitignore`)

### Yarım okuma ve karantina

Kaynağın parser'ı satırları silip yeniden yazıyor; ara bir ana denk gelinirse
bir ilin oy toplamı geçerli oya eşit olmaz.

- Tutarsız ya da kaynakta olmayan il o tur **gönderilmez** (karantina), geri
  kalan iller gönderilir. API gelmeyen ile dokunmaz: il son sağlam haliyle
  ekranda kalır, kaynakta düzelince sonraki turda o da gelir.
- `KARANTINA_SINIRI`'ndan fazla il aynı anda sorunluysa bu il sorunu değil
  bozuk okumadır: o tur **atlanır**.
- Her seçim ayrı gönderilir; CB'deki bir sorun MV'yi durdurmaz.
- Değişmeyen veri gönderilmez; API sürümü boşuna artmaz.

### Tek satır bütün seçimi durdurmasın

API paketi bütün olarak doğrular: tek satırda oylar geçerli oydan fazlaysa,
açılan sandık toplamı aşıyorsa ya da kullanılan oy seçmen sayısını geçiyorsa
paketin tamamı reddedilir. Yurt dışı, gümrük ve geçmiş seçim satırları toplam
denetiminden bilerek muaf (kaynakta kalıcı olarak tutmayabiliyorlar); onlardan
biri bu sınırları aşarsa 81 ilin güncellemesi de dururdu. Besleme artık API'nin
reddedeceği satırı önceden görür ve **yalnızca onu** karantinaya alır; geri
kalan iller gider, o satır API'de son sağlam haliyle kalır ve uyarı olarak
görünür.

### Milletvekili sayıları

MV seçimlerinde kaynağın yazdığı kazanılan milletvekili sayısı
(`parti_oy.kazanilan_adet`) oy satırıyla birlikte okunur ve API'ye gönderilir.
Ek sorgu yok; aynı sorguya bir kolon eklendi. API bu rakamı kendi il bazlı
hesabı yerine kullanır: resmi dağıtım seçim bölgesi bazında olduğu için
ajansın rakamı resmi sonucu tutar, il toplamından hesap birkaç sandalye şaşar.
Kaynak hiç vekil yazmamışsa (CB, referandum, sayım başlamadı) alan boş gider.

### Nabız

Her turun sonunda API'ye karantinadaki iller ve güncellenemeyen seçimler
bildirilir (`POST /api/v1/besleme/nabiz`), veri değişmese de. Sorun uzun
sürerse reji ve C ekranında **BESLEME UYARISI** olarak görünür. Böylece
dakikalarca değişmeyen rakamlarda "sayım sakin" ile "besleme takıldı" ayırt
edilir.

Nabız kesilirse API bunu da gösterir: iki dakika nabız gelmezse "BESLEME ...
sessiz", API yeniden başladıktan sonra hiç gelmezse "BESLEME'den ... hiç nabız
gelmedi". Yani besleme kapalıyken ekranlar "veri güncel" demeye devam etmez.

### Geçmiş seçimler

Karşılaştırma sahneleri için eski seçimler (MV_2018, CB_2018, MV_2015,
REF_2017) de kaynaktan okunur. Sonuçları değişmediği için **kabul edilene kadar**
okunur, sonra bir daha kaynağa sorgu atılmaz; seçim gecesi kaynağa giden yük
artmaz. Servis yeniden başlayınca bir kez daha okunur (değişmediyse API
sürümü artmaz).

---

## Kurulum

**Gerekenler**

- .NET 8 SDK
- Çalışan [HT_SECIM_API](../HT_SECIM_API) (varsayılan `http://localhost:5188`)
- API veritabanında `sql/05_besleme.sql` ve `sql/06_secim_ittifak.sql`
  çalıştırılmış olmalı
- Kaynak veritabanına ağ erişimi ve **yalnızca SELECT yetkili** bir kullanıcı

**Adımlar**

1. `kaynak_db.ornek` dosyasını aynı klasöre `kaynak_db` adıyla kopyala,
   `KULLANICI` ve `SIFRE` satırlarını doldur. Derlemede exe'nin yanına
   kopyalanır; git'e girmez.
2. `besleme` dosyasında `KAYNAK = SQL` olmalı.
3. Tanımları aktar (aşağıda).
4. Servisi başlat:

```
dotnet run --project HT_SECIM_BESLEME
    kontrol:  http://localhost:5050/durum
```

---

## Tanım aktarımı: `--tanim-aktar`

Kaynaktaki parti, aday ve ittifak tanımlarını API'ye aktarır. Servis değildir;
elle, bir kez çalışır ve çıkar.

```
HT_SECIM_BESLEME.exe --tanim-aktar            DENEME: ne degisecegini yazar, hicbir sey yazmaz
HT_SECIM_BESLEME.exe --tanim-aktar --uygula   API veritabanina yazar (tek transaction, tek surum)
```

`eslesme` dosyasındaki her seçim için (salt okunur tek transaction, hepsi küçük
tanım tabloları) şunları okur: `rel_secim_parti`, `def_partiler`,
`rel_secim_ittifak`, `def_ittifak`.

- **Seçim bazında ittifaklar:** her MV seçiminin (geçmişler dahil) ittifakları
  API'de o seçime ayrı yazılır. 2018 kendi ittifaklarıyla (İYİ Millet'te),
  2015 ittifaksız hesaplanır.
- Partinin **genel** ittifakı en yeni güncel MV seçiminden kurulur.
- API var olan kayıtların adını, rengini, Viz yollarını **değiştirmez**;
  yalnızca eksikleri ekler ve ittifak üyeliğini günceller.
- Değişiklik yoksa "Degisiklik yok" yazar; tekrar çalıştırmak zararsızdır.

Ne zaman çalıştırılır: ilk kurulumda, `eslesme`'ye yeni bir seçim eklendiğinde,
kaynakta ittifak değiştiğinde. Önce `--uygula`'sız çalıştırıp çıktıyı okumak
gerekir.

---

## Ayar dosyaları

Hepsi exe'nin yanında, düz metin, `//` ile yorum. Değişince **yeniden derlemek
gerekmez**, servisi yeniden başlatmak yeter.

| Dosya | Ne için | Depoda |
|---|---|---|
| `besleme` | Genel ayarlar: kaynak, API, doğrulama eşikleri, prova | evet |
| `eslesme` | Kaynağın sayısal kimliklerini bizim kodlara çevirir | evet |
| `kaynak_db` | Kaynak veritabanı bağlantısı, **şifre dahil** | **hayır** |
| `kaynak_db.ornek` | `kaynak_db`'nin boş şablonu | evet |

### `besleme`

| Ayar | Ne için |
|---|---|
| `KAYNAK` | `SQL` (kaynak veritabanı) ya da `XML` (ajans klasörü, yedek yol) |
| `API_ADRES` `API_ANAHTAR` | Gönderim hedefi ve yazma anahtarı |
| `API_OKUMA_ANAHTAR` | Üreticinin hedef veriyi çekerken kullandığı okuma anahtarı |
| `KARANTINA_SINIRI` | Aynı anda bu sayıdan fazla il sorunluysa tur atlanır (0: karantina kapalı) |
| `SICRAMA_UYARI` `ASGARI_IL` | Doğrulama eşikleri |
| `GELEN` `ARSIV` `HATALI` `DESEN` | XML modu: klasörler ve dosya deseni |
| `TARAMA_ARALIK` `SAKINLIK` `BEKLEME_SINIRI` | XML modu: tarama ve yarım dosya koruması |
| `URETICI*` `DALGA` | Prova modu |

### `kaynak_db`

| Ayar | Ne için |
|---|---|
| `SUNUCU` `PORT` `VERITABANI` | Kaynak veritabanı adresi |
| `KULLANICI` `SIFRE` | **Yalnızca SELECT yetkili** kullanıcı |
| `KAYNAK_ID` | `def_secim_source.source_id` — 2 = AA Taksim FTP; 4 ve 9 yedek AA kaynakları. Biri durursa elle diğerine geçilir |
| `ARALIK` | Kaç saniyede bir okunacak (varsayılan 20) |
| `ZAMANASIMI` | Tek sorgu en fazla kaç saniye (varsayılan 10) |
| `TOPLAM_KONTROLU` | 1: ilin oy toplamı geçerli oya eşit değilse il karantinaya alınır |

### `eslesme`

```
SECIM  = MV_2023 = 20 = 4 = DIGER     bizim kod = secim_id = sct_id = taninmayan partilerin kalemi
SECIM  = CB_2023 = 21 = 6             son alan bos: taninmayan aday gelirse tur ATLANIR
GECMIS = MV_2018 = 16 = 4 = DIGER     gecmis secim: kabul edilene kadar okunur
IL     = 251 = 900                    kaynak il_id -> plaka (1..81 ayni, yazilmaz)
PARTI  = 63 = IYI                     kaynak parti_id -> bizim kalem kodu
```

Yeni seçimde **yalnızca bu dosya değişir**; derleme gerekmez. Bizim kod API'de
tanımlı olmalı; yeni seçim eklenince önce `--tanim-aktar` çalıştırılır.

**Dikkat:** bir ittifak üyesi `DIGER`'e giderse oyu ittifak toplamına girmez.
API'de tanımlı olmayan kodun oyu uyarıyla atılır (DIGER'e de gitmez).

---

## XML modu (yedek yol)

`KAYNAK = XML` yapılırsa servis ajansın `GELEN` klasörüne bıraktığı dosyaları
okur. Kaynak veritabanına erişim kesilirse ya da ajanstan doğrudan dosya
alınırsa kullanılır.

```
akis\gelen\  →  oku  →  denetle  →  API'ye gönder  →  akis\arsiv\
                                                   ↘  akis\hatali\
```

### Dosya biçimi

```xml
<besleme kaynak="ANKA" uretim="2027-05-14T21:15:00" sira="412">
  <secim kod="MV_2027">
    <il plaka="6" toplamSandik="12658" acilanSandik="9821"
        secmenSayisi="3985412" gecerliOy="3210554" gecersizOy="41208">
      <oy kod="AKP" sayi="1023441" />
      <oy kod="CHP" sayi="922310" />
    </il>
  </secim>
  <secim kod="CB_2027"> ... </secim>
</besleme>
```

Tek dosyada birden fazla seçim taşınabilir. Yüzdeler, TÜRKİYE satırı (plaka 0)
ve milletvekili sayıları dosyada yoktur; gönderilseler bile yok sayılır.

`Okuyucu/XmlOkuyucu.cs` **uyarlayıcı katmandır**: ajansın biçimi farklıysa
yalnızca bu dosya değişir, doğrulama ve gönderme kodu olduğu gibi kalır.

### FTP'nin klasik tuzağı

Klasörde dosyanın görünmesi, dosyanın **bitmiş** olması demek değil. Servis
iki şartı birden arar:

1. Dosya boyutu `SAKINLIK` saniye boyunca değişmedi
2. Dosya özel erişimle açılabiliyor (başka süreç yazmıyor)

Ajans *"önce `.tmp` yaz, sonra adını değiştir"* yapabiliyorsa `SAKINLIK` 1'e
indirilebilir. `FileSystemWatcher` kullanılmıyor: ağ sürücüsünde olay kaçırıyor;
5 saniyede bir taramak hem ucuz hem güvenilir.

| Durum | Dosya nereye gider |
|---|---|
| Okunamadı / denetimden geçemedi | `akis\hatali\` — dosya suçlu |
| API reddetti | `akis\hatali\` — veri suçlu |
| **API'ye ulaşılamadı** | **yerinde kalır**, sonraki turda yeniden denenir |

---

## Doğrulama

**Serviste:**

| Kontrol | Sonuç |
|---|---|
| Sıra numarası eski ya da tekrar | RED |
| Beklenenden az il (`ASGARI_IL`) | RED |
| Açılan sandıkta ani sıçrama (`SICRAMA_UYARI`) | UYARI |
| İlin oy toplamı geçerli oyu tutmuyor (SQL) | il KARANTİNA |

**API'de:**

| Kontrol | Sonuç |
|---|---|
| Açılan sandık ya da oy geri gitti — XML kaynağı | RED — dosyanın tamamı |
| Açılan sandık ya da oy geri gitti — SQL kaynağı | UYARI ile kabul (ajans düzeltmesi) |
| Kaynakta bir kalemin satırı kalktı, ilin oy toplamı geçerli oyu tutuyor — SQL kaynağı | o kalem sıfırlanır, UYARI (`SATIR KALDIRILDI`) |
| Bir ilin açılan sandığı sıfıra indi ya da il tek başına çöküş eşiğini aştı — SQL kaynağı | il BEKLETİLİR: yazılmaz, diğer iller uygulanır |
| Yaygın çöküş: 10'dan fazla il sorunlu, ya da küçük düşüşler toplamda eşiği aştı | RED |
| Açılan > toplam sandık, oy toplamı > geçerli oy, kullanılan > seçmen | RED |
| Tanımsız seçim ya da il kodu | RED |
| Tanımsız parti/aday kodu | UYARI — o kalem atlanır |

**Gelmeyen kaleme dokunulmaz.** Kaynak bir partiyi o turda göndermediyse
kayıtlı değeri silinmez.

**Tek il bütün seçimi durdurmaz.** İki ayrı koruma var: serviste oy toplamı
tutmayan ya da kaynakta olmayan il karantinaya alınır; API'de açılan sandığı
sıfıra inen ya da çok büyük düşüş gösteren il (yeniden sayım) bekletilir. İkisinde de il son sağlam haliyle ekranda kalır,
diğer iller güncellenir, il düzelince kendiliğinden geri gelir. Sorun 2
dakikadan uzun sürerse reji ve C ekranında BESLEME UYARISI çıkar.

---

## Prova: ÜRETİCİ

Gerçek kaynak yokken akışı taklit eder: mevcut seçim sonucunu hedef alıp
sıfırdan oraya doğru XML dosyası üretir ve `GELEN` klasörüne bırakır. Bunun
için `KAYNAK = XML` ve `URETICI = 1` olmalı.

- **Dalgalar** — doğu illeri önce açılır; sıra `DALGA` satırlarından ayarlanır
- **Eğri** — sayım başta hızlı, sonra yavaşlar
- **Oynama** — ilk sonuçlar gerçek orandan sapar, sandıklar açıldıkça yakınsar

Sapma her (il, parti) için bir kez sabit çekilir; tohum plakadan türetildiği
için **aynı prova her çalıştırmada aynı akar**.

`URETICI_SIFIRLA = 1` provanın başında API'deki sayaçları sıfırlar. **Gerçek
yayında `URETICI = 0` ve `URETICI_SIFIRLA = 0` olmalı.**

---

## Sağlık

`GET http://localhost:5050/durum`

```json
{
  "saglik": "YESIL",
  "sonDosya": { "ad": "...", "yasSaniye": 5.7, "kabul": true, "ilSayisi": 83 },
  "surum": 58,
  "sayaclar": { "kabul": 31, "red": 0, "ustUsteRed": 0 },
  "ayar": { "kaynak": "SQL", "api": "http://localhost:5188" }
}
```

| Renk | Koşul |
|---|---|
| YEŞİL | Son başarılı okuma 2 dakikadan yeni ve kabul edildi |
| SARI | 2-5 dakika, son gönderim reddedildi, ya da henüz veri gelmedi |
| KIRMIZI | 5 dakikadan eski **veya üst üste 3 red** |

SQL modunda kaynak okunup veri bir öncekiyle aynı çıkarsa da başarılı okuma
sayılır: sonuçlar kesinleştikten sonra saatlerce değişmeyebilir, lamba bunu
bayat saymaz.

Üst üste üç red, veri akıyor olsa bile kırmızıdır: **akan ama kabul edilmeyen
veri, hiç akmayan veriden daha tehlikelidir.**

API tarafında da kayıt var: `GET /api/v1/besleme/gecmis` — son denemeler, kabul
mü red mi, neden.

---

## Gece başlamadan: sıfırlama

```
POST /api/v1/besleme/sifirla
{ "secimler": ["CB_2027", "MV_2027"], "onay": "SIFIRLA" }
```

Açılan sandık ve bütün oylar sıfırlanır; **toplam sandık ve seçmen sayısı
kalır.** `onay` alanı tam olarak `"SIFIRLA"` olmalı. Yeni kurulan bir API'de
sentetik başlangıç sayıları da bununla temizlenir; yoksa kaynaktan gelen doğru
veri "çöküş" diye reddedilir.

---

## Kaynak düzeni

```
Cekirdek/
  Ayarlar.cs AyarOkuyucu.cs   besleme dosyası
  KaynakDb.cs                 kaynak_db dosyası (bağlantı)
  Eslesme.cs                  eslesme dosyası (kimlik çevirisi)
  Kayit.cs                    LOG\ altına günlük dosyalar
  Arsiv.cs                    okunan veriyi saklar
  Durum.cs                    sağlık durumu
Model/
  Anlik.cs                    kaynaktan bağımsız anlık görüntü modeli
Okuyucu/
  SqlOkuyucu.cs               UYARLAYICI — kaynak veritabanı (salt okunur)
  XmlOkuyucu.cs               UYARLAYICI — ajans XML biçimi
Gonderici/
  Dogrulayici.cs              servis tarafı denetim
  ApiGonderici.cs             API'ye gönderim
Servis/
  SqlIzleyici.cs              SQL döngüsü: okuma, karantina, nabız, geçmiş seçimler
  KlasorIzleyici.cs           XML döngüsü: klasör tarama
  TanimAktarici.cs            --tanim-aktar komutu
  UreticiServisi.cs           prova döngüsü
Uretici/
  Hedef.cs AkisUretici.cs XmlYazici.cs   prova verisi
```

---

## Seçim gecesi kontrol listesi

- [ ] `kaynak_db` dolu, kullanıcı **yalnızca SELECT** yetkili
- [ ] `besleme`: `KAYNAK = SQL`, `URETICI = 0`, `URETICI_SIFIRLA = 0`
- [ ] Yeni seçim API'de ve `eslesme`'de tanımlı, `--tanim-aktar` çalıştırılmış
- [ ] Gece başında `POST /api/v1/besleme/sifirla` (yalnızca o gecenin seçimleri)
- [ ] `/durum` yeşil, reji ve C ekranında BESLEME UYARISI yok

---

## İlgili projeler

| Proje | Ne yapar |
|---|---|
| `HT_SECIM_API` | API + yönetim paneli + SQL şeması. Bu servisin yazdığı yer |
| `HT_SECIM` | Reji uygulaması — 21 sahne, Viz `MAIN_LAYER` |
| `HT_SECIM_C_EKRAN` | C ekranı — 24 saat dönen şeritler, Viz `FRONT_LAYER` |

Bu servis yalnızca kaynağı (okur) ve API'yi (yazar) tanır; TV tarafındaki iki
uygulamayla doğrudan konuşmaz.
