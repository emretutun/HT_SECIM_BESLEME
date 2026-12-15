using HT_SECIM_BESLEME.Cekirdek;
using HT_SECIM_BESLEME.Model;
using MySqlConnector;

namespace HT_SECIM_BESLEME.Okuyucu;

/// <summary>
/// Kaynak veritabanindan (webnews_secim, MariaDB) bir secimin il
/// sonuclarini okur ve Anlik modeline cevirir. XmlOkuyucu'nun yaninda
/// ikinci UYARLAYICI: dogrulama ve gonderme kodu kaynagin bicimini
/// hic gormez.
///
/// CANLI VERITABANI KURALLARI
///   - Yalnizca SELECT. Kilit tutmayan, tek tutarli anlik okuma
///     (REPEATABLE READ + CONSISTENT SNAPSHOT, READ ONLY).
///   - Her secim icin iki sorgu; ikisi de tekil index'in on ekine tam
///     oturuyor: (secim_id, sct_id, source_id, il_id, bolge_no, ilce_id,
///     belde_id). 83 il x ~25 kalem disinda satira dokunulmuyor.
///   - tbl_raw_data / tbl_secim_parser_log gibi agir tablolara hic gidilmez.
///   - MariaDB 10.0'da sunucu tarafi sorgu suresi siniri yok; sinir
///     istemcide (DefaultCommandTimeout). Dolarsa surucu KILL QUERY ile
///     kendi sorgusunu iptal eder - kullanici kendi sorgusunu ek yetki
///     olmadan oldurebilir.
///
/// YARIM OKUMA
///   Kaynagin parser'i satirlari silip yeniden yaziyor (secim_master'in
///   autoincrement'i 270 milyon, satir sayisi 92 bin). Tutarli anlik okuma
///   tek bir transaction'in ortasini gormemizi engeller ama parser
///   secim_master ile parti_oy'u ayri transaction'larda yaziyorsa
///   arasina denk gelebiliriz. O durumda bir ilin oy toplami gecerli oya
///   esit olmaz.
///
/// KARANTINA
///   Tutarsiz ya da kaynakta olmayan il bu tur GONDERILMEZ, geri kalan
///   iller gonderilir. API gelmeyen ile dokunmuyor: il son saglam haliyle
///   ekranda kalir, kaynakta duzelince sonraki turda o da gelir. Tek il
///   butun secimi bekletmemeli. Ama KARANTINA_SINIRI'ndan fazla il ayni
///   anda sorunluysa bu il sorunu degil bozuk okumadir: tur ATLANIR.
/// </summary>
public sealed class SqlOkuyucu
{
    public sealed class Sonuc
    {
        /// <summary> Okunan secim. Sorun varsa null. </summary>
        public AnlikSecim? Secim { get; set; }

        /// <summary> Kaynakta bu secime en son ne zaman yazilmis. </summary>
        public DateTime? SonKayit { get; set; }

        /// <summary> Tur neden atlandi. Sorun yoksa null. </summary>
        public string? Sorun { get; set; }

        /// <summary> Turu atlatmayan ama gunluge yazilmasi gerekenler. </summary>
        public List<string> Uyarilar { get; } = new();

        /// <summary> Bu tur gonderilmeyen iller: plaka -> sebep. </summary>
        public SortedDictionary<int, string> Karantina { get; } = new();
    }

    private sealed class MasterSatiri
    {
        public int IlId;
        public int Sandik;
        public int Acilan;
        public long Secmen;
        public long Kullanan;
        public long Gecerli;
    }

    private sealed class OySatiri
    {
        public int IlId;
        public int PartiId;
        public long Oy;
        public int Vekil;
    }

    /// <summary>
    /// Bir secimi okur. Baglanti / sorgu hatasi istisna olarak firlar;
    /// cagiran onu "veri hatasi" degil "kaynaga ulasilamadi" diye ele alir.
    /// </summary>
    public async Task<Sonuc> OkuAsync(Eslesme.SecimTanimi tanim, CancellationToken iptal)
    {
        List<int> iller = Eslesme.KaynakIlleri();

        // Il listesi sayilardan kuruluyor (disaridan metin girmiyor);
        // IN listesi index'in il_id kolonunu esitlik olarak kullandirir.
        string ilListesi = string.Join(",", iller);

        List<MasterSatiri> master = new();
        List<OySatiri> oylar = new();
        DateTime? sonKayit = null;

        await using (MySqlConnection cn = new(KaynakDb.BaglantiMetni()))
        {
            await cn.OpenAsync(iptal);

            await Calistir(cn, "SET TRANSACTION ISOLATION LEVEL REPEATABLE READ", iptal);
            await Calistir(cn, "START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY", iptal);

            try
            {
                await using (MySqlCommand k = Komut(cn, $@"
SELECT il_id, sandik_sayisi, acilan_sandik_sayisi, secmen_sayisi,
       oy_kullanan_secmen_sayisi, gecerli_oy_sayisi, kayit_zamani
  FROM secim_master
 WHERE secim_id = @secim AND sct_id = @tip AND source_id = @kaynak
   AND il_id IN ({ilListesi})
   AND bolge_no = 0 AND ilce_id = 0 AND belde_id = 0", tanim))
                await using (MySqlDataReader r = await k.ExecuteReaderAsync(iptal))
                {
                    while (await r.ReadAsync(iptal))
                    {
                        master.Add(new MasterSatiri
                        {
                            IlId     = Convert.ToInt32(r.GetValue(0)),
                            Sandik   = Convert.ToInt32(r.GetValue(1)),
                            Acilan   = Convert.ToInt32(r.GetValue(2)),
                            Secmen   = Convert.ToInt64(r.GetValue(3)),
                            Kullanan = Convert.ToInt64(r.GetValue(4)),
                            Gecerli  = Convert.ToInt64(r.GetValue(5))
                        });

                        sonKayit = EnGec(sonKayit, r, 6);
                    }
                }

                await using (MySqlCommand k = Komut(cn, $@"
SELECT il_id, parti_id, alinan_oy, kayit_zamani, kazanilan_adet
  FROM parti_oy
 WHERE secim_id = @secim AND sct_id = @tip AND source_id = @kaynak
   AND il_id IN ({ilListesi})
   AND bolge_no = 0 AND ilce_id = 0 AND belde_id = 0", tanim))
                await using (MySqlDataReader r = await k.ExecuteReaderAsync(iptal))
                {
                    while (await r.ReadAsync(iptal))
                    {
                        oylar.Add(new OySatiri
                        {
                            IlId    = Convert.ToInt32(r.GetValue(0)),
                            PartiId = Convert.ToInt32(r.GetValue(1)),
                            Oy      = Convert.ToInt64(r.GetValue(2)),
                            Vekil   = r.IsDBNull(4) ? 0 : Convert.ToInt32(r.GetValue(4))
                        });

                        sonKayit = EnGec(sonKayit, r, 3);
                    }
                }
            }
            finally
            {
                // Yalnizca okuma yapildi; COMMIT snapshot'i birakir.
                try { await Calistir(cn, "COMMIT", CancellationToken.None); } catch { /* baglanti kapanirken zaten biter */ }
            }
        }

        return Cevir(tanim, iller, master, oylar, sonKayit);
    }

    /// <summary>
    /// Ham satirlari Anlik'e cevirir ve tutarliligi denetler.
    /// Veritabanina gitmez; ayri tutuldu ki kural tek yerde okunabilsin.
    /// </summary>
    private static Sonuc Cevir(Eslesme.SecimTanimi tanim, List<int> beklenen,
        List<MasterSatiri> master, List<OySatiri> oylar, DateTime? sonKayit)
    {
        Sonuc sonuc = new() { SonKayit = sonKayit };

        // --- butun iller geldi mi; gelmeyen karantinaya
        HashSet<int> gelen = master.Select(m => m.IlId).ToHashSet();

        foreach (int ilId in beklenen.Where(i => !gelen.Contains(i)))
        {
            int? p = Eslesme.Plaka(ilId);
            if (p is not null) sonuc.Karantina[p.Value] = "kaynakta yok";
        }

        ILookup<int, OySatiri> ilOylari = oylar.ToLookup(o => o.IlId);

        AnlikSecim secim = new() { Kod = tanim.Kod };
        HashSet<int> taninmayan = new();

        // Kaynak bu secim icin kazanilan vekil yaziyor mu. Hicbir satirda
        // yoksa (CB, referandum, sayim baslamadi) vekil hic gonderilmez ve
        // API kendi hesabini kullanir.
        bool vekilVar = oylar.Any(o => o.Vekil > 0);

        foreach (MasterSatiri m in master.OrderBy(m => m.IlId))
        {
            int? plaka = Eslesme.Plaka(m.IlId);
            if (plaka is null) continue;

            List<OySatiri> buIl = ilOylari[m.IlId].ToList();

            // --- yarim okuma: oylar gecerli oyu tutmuyor
            long toplam = buIl.Sum(o => o.Oy);

            // Yalnizca 81 ilde turu atlatir. Yurtdisi / gumruk satirlari
            // kaynakta kalici olarak tutmayabiliyor (2023 MV gumruk: oylar
            // 144.802, gecerli 145.588) - orada sart koymak turu sonsuza
            // kadar atlatirdi. Yarim yazmayi 81 il zaten yakaliyor.
            if (KaynakDb.ToplamKontrolu && toplam != m.Gecerli)
            {
                string fark = $"{tanim.Kod}/{plaka}: oy toplami {toplam}, gecerli oy {m.Gecerli}";

                // Gecmis secim artik duzelmeyecek: karantinaya alinsa il hic
                // gelmezdi (2018 MV Elazig: 4 oy fark). Ozel il gibi gonderilir.
                if (m.IlId >= 1 && m.IlId <= 81 && !tanim.Gecmis)
                {
                    sonuc.Karantina[plaka.Value] = $"oy toplami {toplam}, gecerli oy {m.Gecerli}";
                    continue;
                }

                sonuc.Uyarilar.Add(fark + (tanim.Gecmis
                    ? " (gecmis secim, kaynakta boyle; yine de gonderildi)"
                    : " (ozel il, kaynakta boyle; yine de gonderildi)"));
            }

            // --- API'nin REDDEDECEGI satir: yalnizca o il bekletilir
            //
            // API paketi butun olarak dogrular; tek satirdaki tutarsizlik
            // (oylar gecerli oydan FAZLA, acilan sandik toplamdan fazla,
            // kullanilan oy secmeni asiyor) paketin tamamini reddettirir ve
            // 81 ilin guncellemesi de durur. Yukaridaki toplam denetimi
            // yurt disi / gumruk ve gecmis secim satirlarini bilerek
            // geciriyor; onlardan biri bu sinirlari asarsa butun secim
            // takilirdi. Burada o satir karantinaya alinir, gerisi gider;
            // API'de son saglam haliyle kalir ve uyari olarak gorunur.
            string? red = ApiReddeder(m, toplam);

            if (red is not null)
            {
                sonuc.Karantina[plaka.Value] = red;
                continue;
            }

            AnlikIl il = new()
            {
                Plaka        = plaka.Value,
                ToplamSandik = m.Sandik,
                AcilanSandik = m.Acilan,
                SecmenSayisi = (int)Math.Min(m.Secmen, int.MaxValue),
                GecerliOy    = m.Gecerli,

                // Kaynakta gecersiz oy yok; kullanilan - gecerli.
                GecersizOy   = Math.Max(0, m.Kullanan - m.Gecerli)
            };

            // Ayni kaleme dusen birden fazla kaynak id'si (DIGER) toplaniyor.
            Dictionary<string, long> kalemler = new();
            Dictionary<string, int> vekiller = new();

            foreach (OySatiri o in buIl)
            {
                string? kod = Eslesme.Kalemler.GetValueOrDefault(o.PartiId);

                if (kod is null)
                {
                    taninmayan.Add(o.PartiId);

                    if (tanim.DigerKod.Length == 0)
                    {
                        // CB: bir adayin oyu sessizce kaybolmamali.
                        sonuc.Sorun = $"{tanim.Kod}: eslesmesi olmayan aday parti_id {o.PartiId} " +
                                      "(eslesme dosyasina eklenmeli)";
                        return sonuc;
                    }

                    kod = tanim.DigerKod;
                }

                kalemler[kod] = kalemler.GetValueOrDefault(kod) + o.Oy;
                vekiller[kod] = vekiller.GetValueOrDefault(kod) + o.Vekil;
            }

            foreach (KeyValuePair<string, long> k in kalemler.OrderBy(k => k.Key, StringComparer.Ordinal))
                il.Oylar.Add(new AnlikOy
                {
                    Kod   = k.Key,
                    Sayi  = k.Value,
                    Vekil = vekilVar ? vekiller.GetValueOrDefault(k.Key) : null
                });

            secim.Iller.Add(il);
        }

        if (taninmayan.Count > 0)
            sonuc.Uyarilar.Add($"{tanim.Kod}: eslesmesi olmayan parti_id {Liste(taninmayan.Order())} " +
                               $"-> {tanim.DigerKod}");

        // --- cok il birden sorunluysa bu il sorunu degil bozuk okuma
        if (sonuc.Karantina.Count > 0 &&
            (Ayarlar.KarantinaSiniri <= 0 || sonuc.Karantina.Count > Ayarlar.KarantinaSiniri))
        {
            KeyValuePair<int, string> ilk = sonuc.Karantina.First();

            sonuc.Sorun = $"{tanim.Kod}: {sonuc.Karantina.Count} il sorunlu " +
                          $"(ilk: {ilk.Key} {ilk.Value}; sinir {Ayarlar.KarantinaSiniri})";
            return sonuc;
        }

        secim.KarantinaSayisi = sonuc.Karantina.Count;
        sonuc.Secim = secim;
        return sonuc;
    }

    /// <summary>
    /// API'nin ic tutarlilik denetiminin (BeslemeDeposu.IcTutarlilik) aynisi.
    /// Satir orada reddedilecekse sebebini, yoksa null doner.
    /// </summary>
    private static string? ApiReddeder(MasterSatiri m, long oyToplami)
    {
        if (m.Sandik > 0 && m.Acilan > m.Sandik)
            return $"acilan sandik ({m.Acilan}) toplamdan ({m.Sandik}) fazla";

        if (m.Gecerli > 0 && oyToplami > m.Gecerli)
            return $"oy toplami ({oyToplami}) gecerli oydan ({m.Gecerli}) fazla";

        long secmen   = Math.Min(m.Secmen, int.MaxValue);
        long gecersiz = Math.Max(0, m.Kullanan - m.Gecerli);

        if (secmen > 0 && oyToplami + gecersiz > secmen)
            return $"kullanilan oy ({oyToplami + gecersiz}) secmen sayisini ({secmen}) asiyor";

        return null;
    }

    private static MySqlCommand Komut(MySqlConnection cn, string sql, Eslesme.SecimTanimi tanim)
    {
        MySqlCommand k = new(sql, cn);

        k.Parameters.AddWithValue("@secim", tanim.SecimId);
        k.Parameters.AddWithValue("@tip", tanim.SctId);
        k.Parameters.AddWithValue("@kaynak", KaynakDb.KaynakId);

        return k;
    }

    private static async Task Calistir(MySqlConnection cn, string sql, CancellationToken iptal)
    {
        await using MySqlCommand k = new(sql, cn);
        await k.ExecuteNonQueryAsync(iptal);
    }

    private static DateTime? EnGec(DateTime? simdiki, MySqlDataReader r, int sutun)
    {
        if (r.IsDBNull(sutun)) return simdiki;

        DateTime zaman = r.GetDateTime(sutun);
        return simdiki is null || zaman > simdiki ? zaman : simdiki;
    }

    private static string Liste(IEnumerable<int> sayilar)
    {
        List<int> l = sayilar.ToList();
        string metin = string.Join(", ", l.Take(10));
        return l.Count > 10 ? metin + "..." : metin;
    }
}
