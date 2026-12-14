using System.Globalization;
using MySqlConnector;

namespace HT_SECIM_BESLEME.Cekirdek;

/// <summary>
/// Kaynak veritabani baglantisi. Exe'nin yanindaki "kaynak_db" dosyasindan
/// okunur.
///
/// Ayri dosyada durmasinin sebebi sifre: "besleme" dosyasi depoda duruyor,
/// bu dosya DURMUYOR (.gitignore). Depoda yalnizca bos ornegi var
/// (kaynak_db.ornek); kurulumda kopyalanip doldurulur.
///
/// Baglanti string'i tek satir olarak yazilmiyor cunku ayar okuyucu
/// satirlari "=" ile boluyor ve baglanti string'i "=" dolu.
///
/// KAYNAK CANLI BIR VERITABANI. Kullanici yalnizca SELECT yetkili olmali.
/// </summary>
public static class KaynakDb
{
    public static string Sunucu    { get; private set; } = "";
    public static uint Port        { get; private set; } = 3306;
    public static string Veritabani { get; private set; } = "webnews_secim";
    public static string Kullanici { get; private set; } = "";
    private static string sifre = "";

    /// <summary> def_secim_source.source_id. 2 = AA Taksim FTP. </summary>
    public static int KaynakId { get; private set; } = 2;

    /// <summary> Kac saniyede bir okunacak. </summary>
    public static int Aralik { get; private set; } = 20;

    /// <summary> Tek sorgu en fazla kac saniye surebilir. Dolarsa surucu sorguyu iptal eder. </summary>
    public static int Zamanasimi { get; private set; } = 10;

    /// <summary>
    /// Her ilin oy toplami gecerli oya esit mi kontrolu. Kaynak satirlari
    /// silip yeniden yaziyor; tam o ana denk gelen okuma bu kontrolle
    /// yakalanir ve o tur atlanir.
    /// </summary>
    public static bool ToplamKontrolu { get; private set; } = true;

    public static bool Tanimli => Sunucu.Length > 0 && Kullanici.Length > 0;

    public static void Yukle()
    {
        string dosya = Path.Combine(Ayarlar.Kok, "kaynak_db");

        foreach (string[] p in AyarOkuyucu.Satirlar(dosya))
        {
            if (p.Length < 2) continue;

            string deger = p[1];

            switch (p[0].ToUpperInvariant())
            {
                case "SUNUCU":     Sunucu = deger; break;
                case "VERITABANI": if (deger.Length > 0) Veritabani = deger; break;
                case "KULLANICI":  Kullanici = deger; break;

                // Sifrede "=" olabilir; ayar okuyucu onu da bolmustu, geri birlestiriliyor.
                case "SIFRE": sifre = string.Join("=", p.Skip(1)); break;

                case "PORT":
                    if (uint.TryParse(deger, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint port))
                        Port = port;
                    break;

                case "KAYNAK_ID":       KaynakId = Sayi(deger, KaynakId, 1); break;
                case "ARALIK":          Aralik = Sayi(deger, Aralik, 5); break;
                case "ZAMANASIMI":      Zamanasimi = Sayi(deger, Zamanasimi, 2); break;
                case "TOPLAM_KONTROLU": ToplamKontrolu = deger != "0"; break;
            }
        }

        // Sifre gunluge yazilmiyor.
        Kayit.Bilgi("KAYNAK DB",
            $"{Sunucu}:{Port}/{Veritabani} / kullanici {Kullanici} / source_id {KaynakId} / {Aralik} sn");
    }

    public static string BaglantiMetni()
    {
        MySqlConnectionStringBuilder b = new()
        {
            Server = Sunucu,
            Port = Port,
            Database = Veritabani,
            UserID = Kullanici,
            Password = sifre,

            ConnectionTimeout = 5,
            DefaultCommandTimeout = (uint)Zamanasimi,

            // Kaynak tablolar utf8 (3 bayt); Turkce harfler icin yeterli.
            CharacterSet = "utf8",

            // Kaynakta "0000-00-00" tarihli bir satir okumayi patlatmasin.
            ConvertZeroDateTime = true,

            // Tek okuyucu var, 20 sn'de bir baglaniyor. Havuz kucuk tutuluyor:
            // canli veritabaninda bizden kaynakli bos baglanti birikmesin.
            Pooling = true,
            MinimumPoolSize = 0,
            MaximumPoolSize = 2,
            ConnectionIdleTimeout = 60,
            ConnectionReset = true
        };

        return b.ConnectionString;
    }

    private static int Sayi(string deger, int eski, int enAz)
    {
        if (!int.TryParse(deger, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sonuc))
        {
            Kayit.Hata("AYAR OKUNAMADI", $"kaynak_db: '{deger}' sayi degil, {eski} kaldi");
            return eski;
        }

        return sonuc < enAz ? enAz : sonuc;
    }
}
