using System.Globalization;

namespace HT_SECIM_BESLEME.Cekirdek;

/// <summary>
/// Kaynak veritabaninin kimliklerini bizim kodlara ceviren tablo.
/// Exe'nin yanindaki "eslesme" dosyasindan okunur.
///
/// Kaynakta her sey sayi: secim 20, il 251, parti 63. Bizde ise
/// MV_2023, 900, IYI. Bu ceviri kodda degil dosyada duruyor: yeni secimde
/// kaynak yeni id'ler uretecek ve o gece birinin derleme yapmasi
/// gerekmemeli, iki satir eklemesi yetmeli.
///
/// Bicim:
///   SECIM = MV_2023 = 20 = 4 = DIGER    bizim kod, secim_id, sct_id, taninmayan partilerin toplanacagi kalem
///   SECIM = CB_2023 = 21 = 6            son alan bos: taninmayan aday gelirse tur ATLANIR
///   GECMIS = MV_2018 = 16 = 4 = DIGER   SECIM ile ayni; sonucu degismeyen eski secim:
///                                       kabul edilene kadar okunur, sonra bir daha sorgu atilmaz
///   IL    = 251 = 900                   kaynak il_id -> plaka (1..81 zaten ayni, yazilmaz)
///   PARTI = 63 = IYI                    kaynak parti_id -> kalem kodu
/// </summary>
public static class Eslesme
{
    /// <param name="Gecmis">
    /// Sonucu artik degismeyen eski secim (karsilastirma sahneleri icin).
    /// Her turda okunmaz: kabul edilince bir daha kaynaga gidilmez.
    /// </param>
    public sealed record SecimTanimi(string Kod, int SecimId, int SctId, string DigerKod, bool Gecmis = false);

    public static List<SecimTanimi> Secimler { get; } = new();

    /// <summary> 1..81 disindaki kaynak il_id'leri (yurtdisi, gumruk). </summary>
    public static Dictionary<int, int> OzelIller { get; } = new();

    public static Dictionary<int, string> Kalemler { get; } = new();

    public static void Yukle()
    {
        Secimler.Clear();
        OzelIller.Clear();
        Kalemler.Clear();

        string dosya = Path.Combine(Ayarlar.Kok, "eslesme");

        foreach (string[] p in AyarOkuyucu.Satirlar(dosya))
        {
            string tur = p[0].ToUpperInvariant();

            switch (tur)
            {
                case "SECIM":
                case "GECMIS":
                    if (p.Length >= 4 && p[1].Length > 0 &&
                        Sayi(p[2], out int secimId) && Sayi(p[3], out int sctId))
                    {
                        string diger = p.Length >= 5 ? p[4] : "";
                        Secimler.Add(new SecimTanimi(p[1], secimId, sctId, diger, tur == "GECMIS"));
                    }
                    else Kayit.Hata("ESLESME SATIRI BOZUK", string.Join(" = ", p));
                    break;

                case "IL":
                    if (p.Length >= 3 && Sayi(p[1], out int ilId) && Sayi(p[2], out int plaka))
                        OzelIller[ilId] = plaka;
                    else Kayit.Hata("ESLESME SATIRI BOZUK", string.Join(" = ", p));
                    break;

                case "PARTI":
                    if (p.Length >= 3 && Sayi(p[1], out int partiId) && p[2].Length > 0)
                        Kalemler[partiId] = p[2];
                    else Kayit.Hata("ESLESME SATIRI BOZUK", string.Join(" = ", p));
                    break;
            }
        }

        Kayit.Bilgi("ESLESME",
            $"{Secimler.Count(s => !s.Gecmis)} secim + {Secimler.Count(s => s.Gecmis)} gecmis / " +
            $"{OzelIller.Count} ozel il / {Kalemler.Count} kalem");
    }

    /// <summary> Kaynak il_id'sinin plakasi. Bizde karsiligi yoksa null. </summary>
    public static int? Plaka(int ilId)
    {
        if (ilId >= 1 && ilId <= 81) return ilId;
        return OzelIller.TryGetValue(ilId, out int plaka) ? plaka : null;
    }

    /// <summary> Okunacak butun kaynak il_id'leri: 81 il + ozel iller. </summary>
    public static List<int> KaynakIlleri()
    {
        List<int> liste = Enumerable.Range(1, 81).ToList();
        liste.AddRange(OzelIller.Keys.Where(k => k < 1 || k > 81));
        return liste;
    }

    private static bool Sayi(string metin, out int deger)
        => int.TryParse(metin, NumberStyles.Integer, CultureInfo.InvariantCulture, out deger);
}
