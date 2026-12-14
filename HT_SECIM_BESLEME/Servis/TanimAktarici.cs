using System.Net.Http.Json;
using System.Text.Json;
using HT_SECIM_BESLEME.Cekirdek;
using MySqlConnector;

namespace HT_SECIM_BESLEME.Servis;

/// <summary>
/// Kaynak veritabanindaki TANIMLARI okuyup API'ye gonderir.
///
/// Elle, bir kez calistirilir - servis degil:
///
///     HT_SECIM_BESLEME.exe --tanim-aktar            DENEME: ne degisecegini yazar
///     HT_SECIM_BESLEME.exe --tanim-aktar --uygula   bizim veritabanina yazar
///
/// eslesme dosyasindaki HER secim icin (salt okunur tek transaction,
/// hepsi kucuk tanim tablolari, secim_id index'iyle):
///     rel_secim_parti     secime katilan partiler (CB'de adaylar)
///     def_partiler        adlari, renkleri
///     rel_secim_ittifak   secimin ittifaklari ve uye parti id'leri
///     def_ittifak         ittifak adi, rengi
///
/// Her MV seciminin (GECMIS dahil) ittifaklari API'de o secime ayri yazilir
/// (SecimIttifak): 2018 kendi ittifaklariyla, 2015 ittifaksiz hesaplanir.
/// Partinin genel ittifaki (Parti.ittifakKod) ise en yeni GUNCEL (SECIM
/// satiri) milletvekili seciminden kurulur.
///
/// Kaynak veritabanina YALNIZCA SELECT atilir (READ ONLY transaction).
/// API var olan kayitlarin adini, rengini, Viz yollarini DEGISTIRMEZ;
/// yalnizca eksikleri ekler, Parti.ittifakKod'u ve secim bazinda uyeligi
/// gunceller.
/// </summary>
public static class TanimAktarici
{
    private sealed record PartiBilgi(string Kisa, string Ad, string Renk);

    public static async Task<int> CalistirAsync(bool uygula)
    {
        KaynakDb.Yukle();
        Eslesme.Yukle();

        if (!KaynakDb.Tanimli)
        {
            Yaz("HATA", "kaynak_db dosyasi tanimsiz (SUNUCU / KULLANICI bos)");
            return 2;
        }

        // CB 1. tur (6) ve MV (4). Halk oylamasinda parti / aday yok.
        List<Eslesme.SecimTanimi> secimler = Eslesme.Secimler
            .Where(s => s.SctId == 4 || s.SctId == 6)
            .ToList();

        if (secimler.Count == 0)
        {
            Yaz("HATA", "eslesme dosyasinda MV ya da CB secimi yok");
            return 2;
        }

        // Genel uyelik yalnizca guncel (GECMIS olmayan) MV seciminden: gecmis
        // secimin ittifaklari onu ezmemeli (onlar API'de kendi secimine yazilir).
        int? uyelikSecimi = secimler.Where(s => s.SctId == 4 && !s.Gecmis).Select(s => (int?)s.SecimId).Max();

        Yaz("TANIM AKTARIMI", string.Join(", ", secimler.Select(s => $"{s.Kod} ({s.SecimId})")) +
                              $" - {(uygula ? "UYGULA" : "DENEME")}");

        List<object> gonderilecek = new();

        await using (MySqlConnection cn = new(KaynakDb.BaglantiMetni()))
        {
            await cn.OpenAsync();
            await Calistir(cn, "SET TRANSACTION ISOLATION LEVEL REPEATABLE READ");
            await Calistir(cn, "START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY");

            try
            {
                foreach (Eslesme.SecimTanimi secim in secimler)
                {
                    bool mv = secim.SctId == 4;

                    // --- katilan partiler / adaylar
                    List<int> katilanlar = new();

                    await using (MySqlCommand k = new(
                        "SELECT parti_id FROM rel_secim_parti WHERE secim_id = @s ORDER BY parti_id", cn))
                    {
                        k.Parameters.AddWithValue("@s", secim.SecimId);
                        await using MySqlDataReader r = await k.ExecuteReaderAsync();
                        while (await r.ReadAsync()) katilanlar.Add(Convert.ToInt32(r.GetValue(0)));
                    }

                    // --- ittifaklar (yalnizca MV)
                    List<(int ItfId, List<int> Uyeler)> uyelikler = new();

                    if (mv)
                    {
                        await using MySqlCommand k = new(
                            "SELECT itf_id, itf_parti_list FROM rel_secim_ittifak WHERE secim_id = @s", cn);
                        k.Parameters.AddWithValue("@s", secim.SecimId);
                        await using MySqlDataReader r = await k.ExecuteReaderAsync();
                        while (await r.ReadAsync())
                            uyelikler.Add((Convert.ToInt32(r.GetValue(0)), Sayilar(r.IsDBNull(1) ? "" : r.GetString(1))));
                    }

                    // Listeler sayilardan kuruluyor, disaridan metin girmiyor.
                    List<int> tumPartiler = katilanlar.Concat(uyelikler.SelectMany(u => u.Uyeler)).Distinct().ToList();

                    Dictionary<int, PartiBilgi> partiBilgi = new();

                    if (tumPartiler.Count > 0)
                    {
                        await using MySqlCommand k = new(
                            "SELECT parti_id, parti_adi_kisa, parti_adi, parti_tv_renk FROM def_partiler " +
                            $"WHERE parti_id IN ({string.Join(",", tumPartiler)})", cn);
                        await using MySqlDataReader r = await k.ExecuteReaderAsync();
                        while (await r.ReadAsync())
                            partiBilgi[Convert.ToInt32(r.GetValue(0))] = new PartiBilgi(Metin(r, 1), Metin(r, 2), Metin(r, 3));
                    }

                    Dictionary<int, (string Ad, string KisaEn, string Renk)> itfBilgi = new();

                    if (uyelikler.Count > 0)
                    {
                        await using MySqlCommand k = new(
                            "SELECT itf_id, itf_adi, itf_adi_kisa_en, itf_tv_renk FROM def_ittifak " +
                            $"WHERE itf_id IN ({string.Join(",", uyelikler.Select(u => u.ItfId).Distinct())})", cn);
                        await using MySqlDataReader r = await k.ExecuteReaderAsync();
                        while (await r.ReadAsync())
                            itfBilgi[Convert.ToInt32(r.GetValue(0))] = (Metin(r, 1), Metin(r, 2), Metin(r, 3));
                    }

                    // --- API'ye gidecek bicim
                    gonderilecek.Add(new
                    {
                        kod = secim.Kod,
                        tip = mv ? "MV" : "CB",
                        uyelikKaynagi = mv && secim.SecimId == uyelikSecimi,
                        partiler = tumPartiler.Select(pid =>
                        {
                            PartiBilgi p = partiBilgi.GetValueOrDefault(pid) ?? new PartiBilgi($"PARTI {pid}", "", "");
                            string? kod = Eslesme.Kalemler.GetValueOrDefault(pid);

                            return new
                            {
                                kaynakId = pid,
                                kisaAd   = p.Kisa,
                                ad       = p.Ad,
                                renk     = p.Renk,
                                kod      = kod == secim.DigerKod ? null : kod
                            };
                        }).ToList(),
                        ittifaklar = uyelikler.Select(u =>
                        {
                            var itf = itfBilgi.GetValueOrDefault(u.ItfId, ($"ITTIFAK {u.ItfId}", "", ""));
                            return new { kaynakId = u.ItfId, ad = itf.Item1, kisaEn = itf.Item2, renk = itf.Item3, uyeler = u.Uyeler };
                        }).ToList()
                    });

                    Yaz("KAYNAK", $"{secim.Kod}: {katilanlar.Count} {(mv ? "parti" : "aday")}, {uyelikler.Count} ittifak" +
                                  (mv && secim.SecimId == uyelikSecimi && uyelikler.Count > 0 ? " (uyelik buradan)" : ""));

                    foreach (var (itfId, uyeler) in uyelikler)
                        Yaz("KAYNAK", $"    {itfBilgi.GetValueOrDefault(itfId).Ad}: " +
                            string.Join(", ", uyeler.Select(pid => partiBilgi.TryGetValue(pid, out PartiBilgi? p) ? $"{p.Kisa} ({pid})" : pid.ToString())));
                }

                await Calistir(cn, "COMMIT");
            }
            catch
            {
                try { await Calistir(cn, "ROLLBACK"); } catch { }
                throw;
            }
        }

        // --- API'ye gonder
        using HttpClient istemci = new() { Timeout = TimeSpan.FromSeconds(Ayarlar.ApiZamanasimi) };
        istemci.DefaultRequestHeaders.Add("X-API-KEY", Ayarlar.ApiAnahtar);

        using HttpResponseMessage cevap = await istemci.PostAsJsonAsync(
            Ayarlar.ApiAdres + "/api/v1/besleme/tanimlar",
            new { dene = !uygula, secimler = gonderilecek });

        string govde = await cevap.Content.ReadAsStringAsync();

        if (!cevap.IsSuccessStatusCode)
        {
            Yaz("API HATASI", $"{(int)cevap.StatusCode} {cevap.ReasonPhrase} - {govde}");
            return 1;
        }

        using JsonDocument j = JsonDocument.Parse(govde);
        JsonElement k0 = j.RootElement;

        foreach (JsonElement d in k0.GetProperty("degisiklikler").EnumerateArray())
            Yaz(uygula ? "DEGISTI" : "DEGISECEK", d.GetString() ?? "");

        foreach (JsonElement d in k0.GetProperty("uyarilar").EnumerateArray())
            Yaz("UYARI", d.GetString() ?? "");

        JsonElement gerekli = k0.GetProperty("eslesmeGerekli");
        if (gerekli.GetArrayLength() > 0)
        {
            Yaz("ESLESME", "GEREKLI - bu satirlar eslesme dosyasinda degismeli (ittifak uyesi ya da CB adayi).");
            Yaz("ESLESME", "Sira: once --uygula, sonra eslesme, sonra beslemeyi yeniden baslat.");
            foreach (JsonElement s in gerekli.EnumerateArray()) Yaz("ESLESME", "    " + s.GetString());
        }

        JsonElement istege = k0.GetProperty("eslesmeIstege");
        if (istege.GetArrayLength() > 0)
        {
            Yaz("ESLESME", "ISTEGE BAGLI - bugun DIGER'e gidiyor; ayri gosterilecekse eslesme'de bu koda cevrilir:");
            foreach (JsonElement s in istege.EnumerateArray()) Yaz("ESLESME", "    " + s.GetString());
        }

        string aciklama = k0.GetProperty("aciklama").GetString() ?? "";
        Yaz("SONUC", aciklama);
        return aciklama.StartsWith("Veritabani hatasi") ? 1 : 0;
    }

    private static List<int> Sayilar(string liste) =>
        liste.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
             .Select(x => int.TryParse(x, out int n) ? n : -1)
             .Where(n => n > 0)
             .ToList();

    private static string Metin(MySqlDataReader r, int i) => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i)) ?? "";

    private static async Task Calistir(MySqlConnection cn, string sql)
    {
        await using MySqlCommand k = new(sql, cn);
        await k.ExecuteNonQueryAsync();
    }

    private static void Yaz(string baslik, string metin)
    {
        // Kayit hem konsola hem LOG klasorune yaziyor.
        if (baslik.Contains("HATA")) Kayit.Hata(baslik, metin);
        else if (baslik is "ESLESME" or "UYARI") Kayit.Uyari(baslik, metin);
        else Kayit.Bilgi(baslik, metin);
    }
}
