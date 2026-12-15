using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using HT_SECIM_BESLEME.Cekirdek;
using HT_SECIM_BESLEME.Model;

namespace HT_SECIM_BESLEME.Gonderici;

/// <summary>
/// Anlik goruntuyu API'ye gonderir.
///
/// HttpClient TEK ORNEK: her istekte yenisini yaratmak soket tuketir ve
/// gece boyunca binlerce istek atan bir serviste er gec "address already
/// in use" hatasina donusur.
/// </summary>
public sealed class ApiGonderici : IDisposable
{
    private readonly HttpClient istemci;

    private static readonly JsonSerializerOptions Secenekler = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public ApiGonderici()
    {
        istemci = new HttpClient { Timeout = TimeSpan.FromSeconds(Ayarlar.ApiZamanasimi) };
        istemci.DefaultRequestHeaders.Add("X-API-KEY", Ayarlar.ApiAnahtar);
    }

    public sealed class Cevap
    {
        [JsonPropertyName("kabul")]    public bool Kabul { get; set; }
        [JsonPropertyName("surum")]    public int Surum { get; set; }
        [JsonPropertyName("ilSayisi")] public int IlSayisi { get; set; }
        [JsonPropertyName("oySatiri")] public int OySatiri { get; set; }
        [JsonPropertyName("aciklama")] public string Aciklama { get; set; } = "";
        [JsonPropertyName("uyarilar")] public List<string> Uyarilar { get; set; } = new();
    }

    /// <summary>
    /// Gonderir ve cevabi doner.
    ///
    /// API'ye ULASILAMAZSA null doner - bu bir RED DEGIL. Dosya hatali
    /// klasorune atilmamali: suclu dosya degil, baglanti. Cagiran onu
    /// yerinde birakip sonraki turda yeniden deniyor.
    /// </summary>
    public async Task<Cevap?> GonderAsync(Anlik anlik, CancellationToken iptal)
    {
        string adres = Ayarlar.ApiAdres + "/api/v1/besleme";

        object istek = new
        {
            kaynak = anlik.Kaynak,
            uretim = anlik.Uretim,
            sira   = anlik.Sira,
            dosya  = anlik.DosyaAdi,
            secimler = anlik.Secimler.Select(s => new
            {
                kod = s.Kod,
                iller = s.Iller.Select(i => new
                {
                    plaka        = i.Plaka,
                    toplamSandik = i.ToplamSandik,
                    acilanSandik = i.AcilanSandik,
                    secmenSayisi = i.SecmenSayisi,
                    gecersizOy   = i.GecersizOy,
                    gecerliOy    = i.GecerliOy,
                    oylar = i.Oylar.Select(o => new { kod = o.Kod, sayi = o.Sayi, vekil = o.Vekil })
                })
            })
        };

        try
        {
            using HttpResponseMessage cevap =
                await istemci.PostAsJsonAsync(adres, istek, Secenekler, iptal);

            if (!cevap.IsSuccessStatusCode)
            {
                string govde = await cevap.Content.ReadAsStringAsync(iptal);

                Kayit.Hata("API REDDETTI",
                    $"{(int)cevap.StatusCode} {cevap.ReasonPhrase} - {Kisalt(govde)}");

                // Yetki hatasi dosyayla ilgili degil; dosya yerinde kalsin.
                if (cevap.StatusCode == System.Net.HttpStatusCode.Unauthorized) return null;

                return new Cevap { Kabul = false, Aciklama = $"HTTP {(int)cevap.StatusCode}" };
            }

            return await cevap.Content.ReadFromJsonAsync<Cevap>(Secenekler, iptal);
        }
        catch (Exception ex)
        {
            Kayit.Hata("API'YE ULASILAMADI", $"{adres} - {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Gece baslamadan once sayaclari sifirlar.
    ///
    /// Prova sifirdan basliyor ama veritabaninda nihai sonuclar duruyor;
    /// sifirlanmazsa geri gitme korumasi HER dosyayi hakli olarak
    /// reddeder. Gercek secim gecesinde de ayni islem gerekiyor.
    /// </summary>
    public async Task<bool> SifirlaAsync(List<string> secimler, CancellationToken iptal)
    {
        string adres = Ayarlar.ApiAdres + "/api/v1/besleme/sifirla";

        try
        {
            using HttpResponseMessage cevap = await istemci.PostAsJsonAsync(
                adres, new { secimler, onay = "SIFIRLA" }, Secenekler, iptal);

            string govde = await cevap.Content.ReadAsStringAsync(iptal);

            if (!cevap.IsSuccessStatusCode)
            {
                Kayit.Hata("SIFIRLAMA BASARISIZ", $"{(int)cevap.StatusCode} - {Kisalt(govde)}");
                return false;
            }

            Kayit.Uyari("SAYACLAR SIFIRLANDI", Kisalt(govde));
            return true;
        }
        catch (Exception ex)
        {
            Kayit.Hata("SIFIRLAMAYA ULASILAMADI", $"{adres} - {ex.Message}");
            return false;
        }
    }

    public sealed class NabizIl
    {
        public int Plaka { get; set; }
        public string Sebep { get; set; } = "";
        public int Saniye { get; set; }
    }

    public sealed class NabizSecim
    {
        public string Kod { get; set; } = "";
        public string? TurSorunu { get; set; }
        public int TurSorunuSaniye { get; set; }
        public List<NabizIl> Karantina { get; set; } = new();
    }

    /// <summary> Son nabiz hatasi; ayni hata her 20 saniyede gunluge yazilmasin. </summary>
    private string sonNabizHatasi = "";

    /// <summary>
    /// Her turun sonunda API'ye "buradayim, durumum bu" der: karantinadaki
    /// iller ve guncellenemeyen secimler. Veri degismese de gider.
    ///
    /// Basarisiz olursa bir sey olmaz - veri akisi bundan bagimsiz. Eski
    /// API'de bu uc yoksa (404) sessizce gecilir.
    /// </summary>
    public async Task NabizAsync(string kaynak, int aralik, List<NabizSecim> secimler, CancellationToken iptal)
    {
        string adres = Ayarlar.ApiAdres + "/api/v1/besleme/nabiz";

        try
        {
            using HttpResponseMessage cevap = await istemci.PostAsJsonAsync(
                adres, new { kaynak, aralik, secimler }, Secenekler, iptal);

            string hata = cevap.IsSuccessStatusCode || cevap.StatusCode == System.Net.HttpStatusCode.NotFound
                ? "" : $"{(int)cevap.StatusCode} {cevap.ReasonPhrase}";

            NabizHatasi(hata);
        }
        catch (OperationCanceledException) when (iptal.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            NabizHatasi(ex.Message);
        }
    }

    private void NabizHatasi(string hata)
    {
        if (hata == sonNabizHatasi) return;

        if (hata.Length > 0) Kayit.Uyari("NABIZ GONDERILEMEDI", hata);
        sonNabizHatasi = hata;
    }

    private static string Kisalt(string metin)
        => metin.Length <= 200 ? metin : metin[..200] + "...";

    public void Dispose() => istemci.Dispose();
}
