using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HT_SECIM_BESLEME.Cekirdek;
using HT_SECIM_BESLEME.Gonderici;
using HT_SECIM_BESLEME.Model;
using HT_SECIM_BESLEME.Okuyucu;

namespace HT_SECIM_BESLEME.Servis;

/// <summary>
/// Kaynak veritabanini duzenli araliklarla okur, degisiklik varsa API'ye
/// gonderir. KAYNAK = SQL iken calisir; KlasorIzleyici'nin SQL karsiligi.
///
/// HER SECIM AYRI GONDERILIR. CB'de bir sorun MV'yi durdurmamali: biri
/// eksik ya da yarim okunursa yalnizca o atlanir, digeri yayina gider.
/// Her secimin kendi dogrulayicisi var (sira numarasi, ani sicrama).
///
/// DEGISMEYEN VERI GONDERILMEZ. Okunan veri bir onceki kabul edilenle
/// birebir ayniysa API'ye gidilmez; API surumu artmaz, TV'ler bosuna
/// veri indirmez. Reddedilen veri de - kaynak degisene kadar - yeniden
/// gonderilmez; her 20 saniyede ayni redde ugramasi gunlugu bogar.
///
/// Dongu ASLA olmemeli: kaynak veritabani dusse bile servis ayakta
/// kalip geri gelmesini bekler. O sure boyunca ekranda son saglam veri
/// kalir.
///
/// GECMIS SECIMLER (eslesme'de GECMIS satiri): sonuclari degismiyor.
/// Kabul edilene kadar okunur, sonra bir daha kaynaga sorgu atilmaz;
/// boylece secim gecesi kaynaga giden yuk artmaz. Okunamaz ya da
/// reddedilirse her turda degil, GecmisTekrar'da bir yeniden denenir.
/// Servis yeniden baslayinca bir kez daha okunur (degismediyse API
/// surumu artmaz).
///
/// NABIZ: her turun sonunda API'ye karantinadaki iller ve atlanan turlar
/// bildirilir (veri degismese de). Reji ve C ekrani bunu surum cevabinda
/// goruyor; "rakamlar sakin" ile "besleme takildi" ayirt edilebilsin.
/// </summary>
public class SqlIzleyici : BackgroundService
{
    private sealed class SecimDurumu
    {
        public Dogrulayici Dogrulayici { get; } = new();
        public string SonKabulOzeti { get; set; } = "";
        public string SonRedOzeti { get; set; } = "";
        public DateTime SonRedZamani { get; set; }

        /// <summary> Ayni sorun ust uste kac tur. Gunlugu bogmamak icin. </summary>
        public string SonSorun { get; set; } = "";
        public int SorunTekrari { get; set; }

        /// <summary> Karantinadaki iller: plaka -> (sebep, ilk goruldugu an). </summary>
        public SortedDictionary<int, (string Sebep, DateTime Baslangic)> Karantina { get; } = new();

        /// <summary> Secimin tamami neden guncellenemiyor. Sorun yoksa null. </summary>
        public string? TurSorunu { get; set; }
        public DateTime TurSorunuBaslangic { get; set; }

        /// <summary> Gecmis secimin son deneme zamani. </summary>
        public DateTime SonDeneme { get; set; } = DateTime.MinValue;
    }

    private readonly Dictionary<string, SecimDurumu> durumlar = new();
    private readonly SqlOkuyucu okuyucu = new();
    private readonly ApiGonderici gonderici = new();

    private static readonly JsonSerializerOptions ArsivBicimi = new() { WriteIndented = false };

    /// <summary> Reddedilen ayni veri en erken bu kadar sonra yeniden gonderilir. </summary>
    private static readonly TimeSpan RedSonrasiBekleme = TimeSpan.FromMinutes(2);

    /// <summary> Okunamayan / reddedilen gecmis secim en erken bu kadar sonra yeniden denenir. </summary>
    private static readonly TimeSpan GecmisTekrar = TimeSpan.FromMinutes(10);

    public override void Dispose()
    {
        gonderici.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken iptal)
    {
        if (Ayarlar.Kaynak != "SQL")
        {
            Kayit.Ayrinti("SQL IZLEYICI KAPALI", $"KAYNAK = {Ayarlar.Kaynak}");
            return;
        }

        KaynakDb.Yukle();
        Eslesme.Yukle();

        if (!KaynakDb.Tanimli)
        {
            Kayit.Hata("KAYNAK DB TANIMSIZ",
                "exe'nin yanindaki kaynak_db dosyasinda SUNUCU ve KULLANICI dolu olmali (ornek: kaynak_db.ornek)");
            return;
        }

        if (Eslesme.Secimler.Count == 0)
        {
            Kayit.Hata("ESLESME BOS", "eslesme dosyasinda hic SECIM satiri yok");
            return;
        }

        Kayit.Bilgi("SQL IZLEYICI BASLADI",
            string.Join(", ", Eslesme.Secimler.Select(s => $"{s.Kod} ({s.SecimId}/{s.SctId})")));

        while (!iptal.IsCancellationRequested)
        {
            foreach (Eslesme.SecimTanimi secim in Eslesme.Secimler)
            {
                if (iptal.IsCancellationRequested) break;

                if (secim.Gecmis)
                {
                    SecimDurumu g = Durumu(secim.Kod);

                    // Bir kez kabul edildi: bir daha kaynaga gidilmez.
                    if (g.SonKabulOzeti.Length > 0) continue;
                    if (DateTime.Now - g.SonDeneme < GecmisTekrar) continue;

                    g.SonDeneme = DateTime.Now;
                }

                try
                {
                    await IsleAsync(secim, iptal);
                }
                catch (OperationCanceledException) when (iptal.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Baglanti, zaman asimi, sunucu dustu. Veri sorunu degil:
                    // lamba "red" ile degil, verinin yaslanmasiyla sararir.
                    Kayit.Hata("KAYNAK DB'YE ULASILAMADI", $"{secim.Kod} - {IcMesaj(ex)}");
                    TurSorunu(Durumu(secim.Kod), "kaynak DB'ye ulasilamiyor");
                }
            }

            await NabizAsync(iptal);

            try { await Task.Delay(TimeSpan.FromSeconds(KaynakDb.Aralik), iptal); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task IsleAsync(Eslesme.SecimTanimi tanim, CancellationToken iptal)
    {
        SecimDurumu durum = Durumu(tanim.Kod);
        string ad = $"SQL {tanim.Kod}";

        SqlOkuyucu.Sonuc okunan = await okuyucu.OkuAsync(tanim, iptal);

        // --- okuma tutarsiz: tur atlanir, ekranda son saglam veri kalir
        if (okunan.Secim is null)
        {
            string sorun = okunan.Sorun ?? "bilinmeyen sorun";
            SorunBildir(durum, ad, sorun);
            TurSorunu(durum, "tur atlaniyor: " + sorun);
            return;
        }

        durum.SonSorun = "";
        durum.SorunTekrari = 0;

        KarantinaGuncelle(durum, tanim.Kod, okunan.Karantina);

        Anlik anlik = new()
        {
            Kaynak   = $"SQL/{KaynakDb.KaynakId}",
            Uretim   = okunan.SonKayit ?? DateTime.Now,
            Sira     = long.Parse(DateTime.Now.ToString("yyyyMMddHHmmss")),
            DosyaAdi = $"sql_{tanim.Kod}"
        };
        anlik.Secimler.Add(okunan.Secim);

        string ozet = Ozet(okunan.Secim);

        // --- degisiklik yok
        if (ozet == durum.SonKabulOzeti)
        {
            Durum.Ayni(ad, $"degisiklik yok (kaynak son kayit {okunan.SonKayit:HH:mm:ss})");
            TurSorunu(durum, null);
            return;
        }

        // Reddedilen veri hemen yeniden gonderilmez (her 20 sn ayni red
        // gunlugu bogar), ama sonsuza kadar da bekletilmez: API sifirlanmis
        // ya da duzeltilmis olabilir. Kaynak degismese bile birkac dakikada
        // bir yeniden denenir.
        if (ozet == durum.SonRedOzeti && DateTime.Now - durum.SonRedZamani < RedSonrasiBekleme)
        {
            Kayit.Ayrinti("YENIDEN GONDERILMEDI", $"{tanim.Kod} - ayni veri az once reddedildi");
            return;
        }

        foreach (string uyari in okunan.Uyarilar) Kayit.Uyari("ESLESME", uyari);

        // --- servis seviyesi denetim (sira, asgari il, ani sicrama)
        Dogrulayici.Sonuc denetim = durum.Dogrulayici.Denetle(anlik);

        foreach (string uyari in denetim.Uyarilar) Kayit.Uyari("SIÇRAMA", uyari);

        if (!denetim.Gecerli)
        {
            Kayit.Hata("REDDEDILDI", $"{ad} - {denetim.Sebep}");
            durum.SonRedOzeti = ozet;
            durum.SonRedZamani = DateTime.Now;
            Durum.Red(ad, anlik.Sira, denetim.Sebep);
            TurSorunu(durum, "reddedildi: " + denetim.Sebep);
            return;
        }

        // --- API'ye gonder
        ApiGonderici.Cevap? cevap = await gonderici.GonderAsync(anlik, iptal);

        if (cevap is null)
        {
            // API'ye ulasilamadi: hicbir sey hatirlanmiyor, sonraki turda
            // kaynak yeniden okunup yeniden denenecek.
            Kayit.Uyari("GONDERILEMEDI", $"{ad} - sonraki turda yeniden denenecek");
            TurSorunu(durum, "API'ye gonderilemiyor");
            return;
        }

        foreach (string uyari in cevap.Uyarilar) Kayit.Uyari("API UYARISI", uyari);

        if (!cevap.Kabul)
        {
            Kayit.Hata("API REDDETTI", $"{ad} - {cevap.Aciklama}");
            durum.SonRedOzeti = ozet;
            durum.SonRedZamani = DateTime.Now;
            Durum.Red(ad, anlik.Sira, cevap.Aciklama);
            TurSorunu(durum, "API reddetti: " + cevap.Aciklama);
            return;
        }

        durum.SonKabulOzeti = ozet;
        durum.SonRedOzeti = "";
        durum.Dogrulayici.KabulEdildi(anlik);
        TurSorunu(durum, null);

        Durum.Kabul(ad, anlik.Sira, cevap.Surum, cevap.IlSayisi, cevap.Aciklama);
        Kayit.Bilgi("KABUL", $"{ad} / surum {cevap.Surum} / {AcilanOzeti(okunan.Secim)}" +
                             (tanim.Gecmis ? " / gecmis secim, bir daha okunmayacak" : ""));

        Arsiv.Yaz($"sql_{tanim.Kod}.json", JsonSerializer.Serialize(anlik, ArsivBicimi));
    }

    /// <summary>
    /// Tur atlandi. Ayni sorun her 20 saniyede gunluge yazilmaz:
    /// ilk seferde uyari, ucuncu tekrarinda hata (lamba kirmiziya doner),
    /// sonra dakikada bir hatirlatma.
    /// </summary>
    private static void SorunBildir(SecimDurumu durum, string ad, string sorun)
    {
        if (sorun == durum.SonSorun) durum.SorunTekrari++;
        else
        {
            durum.SonSorun = sorun;
            durum.SorunTekrari = 1;
        }

        int tekrar = durum.SorunTekrari;
        int dakikadaBir = Math.Max(1, 60 / KaynakDb.Aralik);

        if (tekrar == 1)
            Kayit.Uyari("TUR ATLANDI", $"{ad} - {sorun}");
        else if (tekrar == 3 || (tekrar > 3 && tekrar % dakikadaBir == 0))
            Kayit.Hata("TUR ATLANIYOR", $"{ad} - {tekrar}. tur - {sorun}");

        Durum.Red(ad, 0, sorun);
    }

    /// <summary>
    /// Karantina listesini bu turun okumasiyla gunceller. Il girerken ve
    /// cikarken gunluge yazilir; suresi nabizla API'ye gider.
    /// </summary>
    private static void KarantinaGuncelle(SecimDurumu durum, string kod, SortedDictionary<int, string> yeni)
    {
        foreach (int plaka in durum.Karantina.Keys.Where(p => !yeni.ContainsKey(p)).ToList())
        {
            TimeSpan sure = DateTime.Now - durum.Karantina[plaka].Baslangic;
            durum.Karantina.Remove(plaka);
            Kayit.Bilgi("KARANTINADAN CIKTI", $"{kod}/{plaka} - {sure.TotalMinutes:0.0} dk sonra");
        }

        foreach (KeyValuePair<int, string> k in yeni)
        {
            if (durum.Karantina.TryGetValue(k.Key, out var eski))
            {
                durum.Karantina[k.Key] = (k.Value, eski.Baslangic);
                continue;
            }

            durum.Karantina[k.Key] = (k.Value, DateTime.Now);
            Kayit.Uyari("KARANTINA", $"{kod}/{k.Key} - {k.Value} (bu il gonderilmiyor, digerleri gidiyor)");
        }
    }

    /// <summary> Secimin tamamini ilgilendiren sorunu ayarlar ya da temizler (null). </summary>
    private static void TurSorunu(SecimDurumu durum, string? sorun)
    {
        if (sorun is not null && durum.TurSorunu is null) durum.TurSorunuBaslangic = DateTime.Now;
        durum.TurSorunu = sorun;
    }

    /// <summary>
    /// Turun sonunda API'ye durum bildirir. Sureler saniye olarak gidiyor,
    /// zaman damgasi degil: iki makinenin saati farkli olabilir.
    /// </summary>
    private async Task NabizAsync(CancellationToken iptal)
    {
        DateTime simdi = DateTime.Now;

        List<ApiGonderici.NabizSecim> secimler = Eslesme.Secimler.Select(t =>
        {
            SecimDurumu d = Durumu(t.Kod);

            return new ApiGonderici.NabizSecim
            {
                Kod = t.Kod,
                TurSorunu = d.TurSorunu,
                TurSorunuSaniye = d.TurSorunu is null ? 0 : (int)(simdi - d.TurSorunuBaslangic).TotalSeconds,
                Karantina = d.Karantina.Select(k => new ApiGonderici.NabizIl
                {
                    Plaka  = k.Key,
                    Sebep  = k.Value.Sebep,
                    Saniye = (int)(simdi - k.Value.Baslangic).TotalSeconds
                }).ToList()
            };
        }).ToList();

        await gonderici.NabizAsync($"SQL/{KaynakDb.KaynakId}", KaynakDb.Aralik, secimler, iptal);
    }

    private SecimDurumu Durumu(string kod)
    {
        if (!durumlar.TryGetValue(kod, out SecimDurumu? d))
        {
            d = new SecimDurumu();
            durumlar[kod] = d;
        }

        return d;
    }

    /// <summary>
    /// Verinin parmak izi. Okuma zamani ve sira gibi her turda degisen
    /// alanlar dahil degil; yalnizca sayilar.
    /// </summary>
    private static string Ozet(AnlikSecim secim)
    {
        StringBuilder sb = new();

        foreach (AnlikIl il in secim.Iller.OrderBy(i => i.Plaka))
        {
            sb.Append(il.Plaka).Append('|').Append(il.ToplamSandik).Append('|').Append(il.AcilanSandik)
              .Append('|').Append(il.SecmenSayisi).Append('|').Append(il.GecerliOy).Append('|').Append(il.GecersizOy);

            foreach (AnlikOy oy in il.Oylar.OrderBy(o => o.Kod, StringComparer.Ordinal))
            {
                sb.Append('|').Append(oy.Kod).Append('=').Append(oy.Sayi);

                // Vekil de ozete giriyor: oy degismeden vekil degisirse gonderilsin.
                if (oy.Vekil is not null) sb.Append('/').Append(oy.Vekil);
            }

            sb.Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static string AcilanOzeti(AnlikSecim secim)
    {
        long acilan = secim.Iller.Sum(i => (long)i.AcilanSandik);
        long toplam = secim.Iller.Sum(i => (long)i.ToplamSandik);

        return toplam > 0 ? $"acilan sandik %{100.0 * acilan / toplam:0.0}" : "sandik bilgisi yok";
    }

    private static string IcMesaj(Exception ex)
    {
        while (ex.InnerException is not null) ex = ex.InnerException;
        return ex.Message;
    }
}
