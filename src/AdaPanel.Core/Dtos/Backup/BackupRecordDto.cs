namespace AdaPanel.Core.Dtos.Backup;

public sealed class BackupRecordDto
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string Format { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }

    public long Size { get; set; }

    public string Status { get; set; } = string.Empty;

    /// <summary>
    /// Geri yükleme <see cref="Status"/>'u <c>restored</c>/<c>restored_with_errors</c> yapmadan önceki
    /// ARŞİV durumu (<c>created</c>, <c>created_remote_synced</c> ...). Geri yüklemek arşivi bozmaz;
    /// sağlık kararları (otomasyon uyarısı, saklama) bu alandan okur. Boş = geri yüklenmemiş ya da
    /// bu alandan önceki eski kayıt (o zaman durum olduğu gibi okunur).
    /// </summary>
    public string StatusBeforeRestore { get; set; } = string.Empty;

    /// <summary>
    /// Geri yükleme <see cref="Warnings"/>'i ezmeden önceki ARŞİV uyarıları. <c>null</c> = bilinmiyor (eski kayıt);
    /// bilinmeyen "uyarı yok" sayılmaz: geri yüklenmiş kayıt bu durumda "tam" kabul edilmez.
    /// </summary>
    public List<BackupRestoreWarningDto>? WarningsBeforeRestore { get; set; }

    public string TargetType { get; set; } = "local";

    public string RemoteUri { get; set; } = string.Empty;

    /// <summary>
    /// Uzak nesnenin TEK YÖNLÜ parmak izi: ayardaki adresin SORGUSUNU da kapsar (RemoteUri sorguyu ve
    /// kimliği bilerek atar). Aynı yol + farklı sorgu (?user=a / ?user=b) farklı nesnedir; "üstüne
    /// yazıldı" kararı bununla verilir. Sır içermez (geri çevrilemez, kısaltılmış). Boşsa (eski kayıt)
    /// "üstüne yazıldı" denmez.
    /// </summary>
    public string RemoteObjectKey { get; set; } = string.Empty;

    /// <summary>http/webdav adresi sorgu içeriyordu (RemoteUri sorguyu saklamaz): uzak silme denenmez, söylenir.</summary>
    public bool RemoteUriHadQuery { get; set; }

    /// <summary>
    /// Yedek dosyası AES-256-GCM ile şifreli mi (dosya adı <c>.enc</c> ile biter).
    /// <para>
    /// Bu alan EKRAN İÇİNDİR; geri yüklerken biçim kararı dosyanın kendi başlığından verilir
    /// (eski/elle kopyalanmış dosyalarda kayıt yanılabilir, dosya başlığı yanılmaz).
    /// </para>
    /// <para>
    /// <b>Şifreliyse geri yükleme parola ister ve PAROLA KAYBOLURSA YEDEK GERİ GETİRİLEMEZ.</b>
    /// </para>
    /// </summary>
    public bool Encrypted { get; set; }

    /// <summary>
    /// Yedek dosyası ZSTD ile sıkıştırılmış mı (dosya adı <c>.zst</c> ile biter; şifreliyse
    /// <c>.sql.zst.enc</c>).
    /// <para>
    /// Bu alan da EKRAN İÇİNDİR — <see cref="Encrypted"/> ile aynı disiplin: geri yüklerken
    /// "açılacak mı" kararı dosyanın KENDİ BAŞLIĞINDAN verilir. Sıkıştırma öncesi alınmış eski düz
    /// <c>.sql</c> yedeklerde bu alan yoktur/false'tur ve onlar aynen çalışmaya devam eder.
    /// </para>
    /// </summary>
    public bool Compressed { get; set; }

    /// <summary>This opt-in export already replaced explicit owners with CURRENT_USER; originals cannot be reconstructed from it.</summary>
    public bool PortableDefiners { get; set; }

    /// <summary>
    /// Son geri yüklemenin YARIM KALAN adımları. Boş değilse <see cref="Status"/> da
    /// <c>restored_with_errors</c> olur — "restored" yazıp sorunu yutmak yasaktır.
    /// </summary>
    public List<BackupRestoreWarningDto> Warnings { get; set; } = [];

    /// <summary>
    /// Oluşturma sırasında arşive gerçekten eklenen, boş olmayan veritabanı dökümleri.
    /// Null = eski kayıt veya ölçülmedi; boş liste = ölçüldü ve hiçbir döküm eklenmedi.
    /// Bu liste tek başına arşivin kullanılabilirliğini veya uzak kopyanın başarısını kanıtlamaz.
    /// </summary>
    public List<BackupDatabaseRef>? IncludedDatabases { get; set; }

    /// <summary>
    /// Measured non-database coverage of this snapshot (files, configuration, mail or FTP).
    /// Null means legacy/unmeasured; an empty list means measured without these components.
    /// In an incremental link, files describe the sources scanned at this link's time,
    /// including unchanged or empty sources, rather than just the changed ZIP entries.
    /// </summary>
    public List<BackupComponentRef>? IncludedComponents { get; set; }

    /// <summary>
    /// Geri yükleme üzerine yazmadan önce sitenin O ANKİ içeriğinin taşındığı kardeş klasör.
    /// Kullanıcının "geri yükleme yanlış yedekti" dediğinde döneceği tek yer burasıdır.
    /// </summary>
    public string PreservedPath { get; set; } = string.Empty;

    /// <summary>Last generic ZIP extraction destination. Path continues to identify the backup archive.</summary>
    public string RestoredPath { get; set; } = string.Empty;

    // =================================================================================
    // UZLAŞTIRMA (yedek GERÇEKTEN duruyor mu?)
    //
    // ÖLÇÜLEN HATA: liste, kaydı JSON'dan okuyup olduğu gibi gösteriyordu. Diskten ya da
    // FTP'den ELLE silinmiş bir yedek panelde "geri yüklenebilir" olarak durmaya devam
    // ediyordu; kullanıcı bunu ancak GERİ YÜKLEMEYE ÇALIŞTIĞINDA, yani felaket anında
    // öğreniyordu. Yedeğin var olduğunu SANMAK, hiç yedeğin olmamasından daha tehlikelidir.
    //
    // İki alan ayrı tutuldu çünkü ÖLÇÜM MALİYETLERİ farklı:
    //  - yerel varlık: bir dosya sistemi sorgusu, her listelemede yapılabilir;
    //  - uzak varlık: ağ isteği — her listelemede yapılsa panel yavaşlar ve hedefin hız
    //    sınırına takılırdı. Bu yüzden yalnızca DOĞRULAMA çalıştığında ölçülür ve sonucu
    //    burada SAKLANIR.
    // =================================================================================

    /// <summary>
    /// Yerel dosya listeleme ANINDA yok. Diskte saklanmaz — her listelemede yeniden ölçülür,
    /// yoksa dosyayı geri koyan bir kullanıcı kalıcı "kayıp" damgasıyla kalırdı.
    /// </summary>
    public bool LocalMissing { get; set; }

    /// <summary>
    /// Uzak kopya SON DOĞRULAMADA yoktu. Varsayılan <c>false</c> "yok" değil "ölçülmedi"
    /// anlamına gelir; ikisini karıştırmak, hedefe erişilemeyen bir günde bütün yedekleri
    /// kayıp saymak olurdu.
    /// </summary>
    public bool RemoteMissing { get; set; }

    /// <summary>Uzak kopyanın en son ne zaman ölçüldüğü (hiç ölçülmediyse <c>null</c>).</summary>
    public DateTime? RemoteVerifiedUtc { get; set; }

    /// <summary>
    /// Uzak kopyanın SON KESİN ölçümü. <see cref="BackupPresence"/> değerlerinden biri:
    /// <c>none</c> (bu yedeğin uzak kopyası hiç yok), <c>unknown</c> (ölçülmedi ya da ölçülemedi),
    /// <c>present</c>, <c>missing</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Neden <see cref="RemoteMissing"/> yetmiyor:</b> o alan İKİ değerlidir ve <c>false</c>
    /// hem "ölçtük, duruyor" hem "hiç ölçmedik" anlamına gelir. Arayüz ikisini ayırmak için
    /// <see cref="RemoteVerifiedUtc"/>'nin null olup olmadığına bakmak zorundaydı — yani üç
    /// değerli bir gerçek, iki alana bölünmüş hâlde taşınıyordu ve okuyan taraf birleştirmeyi
    /// unuttuğunda "ölçmedim" sessizce "duruyor" oluyordu.
    /// </para>
    /// <para>
    /// <b>ULAŞILAMADI, "YOK" DEĞİLDİR:</b> hedefe erişilemeyen bir ölçümde bu alan
    /// DEĞİŞTİRİLMEZ — son kesin ölçüm neyse o kalır. Ağ arızasını "yedek silinmiş" diye
    /// yazmak, kullanıcıyı yedeği olmadığına inandırırdı.
    /// </para>
    /// </remarks>
    public string RemoteState { get; set; } = BackupPresence.Unknown;

    /// <summary>
    /// <b>OFF-SITE KOPYA KAYBOLMUŞ:</b> uzak kopya ÖLÇÜLDÜ ve YOK, yerel dosya ise duruyor.
    /// </summary>
    /// <remarks>
    /// Felaket senaryosunun tam ortası: kullanıcı "off-site yedeğim var" sanır, oysa yalnız aynı
    /// makinedeki kopya kalmıştır. Uzak taraf kendi saklama politikasıyla ya da biri FTP
    /// istemcisiyle sildiğinde panel bugüne kadar hiçbir şey söylemiyordu. Yalnız KESİN ölçümde
    /// <c>true</c> olur; "ölçemedim" durumunda ASLA.
    /// </remarks>
    public bool OffsiteCopyLost { get; set; }

    /// <summary>
    /// <b>ARTIK HİÇBİR KOPYA YOK:</b> yerel dosya yok ve (uzak kopya ölçülüp yok bulundu ya da
    /// bu yedeğin hiç uzak kopyası olmadı).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Kayıt yine de SİLİNMEZ.</b> Kullanıcı "silinmişse görünmesin" dedi ama kaydı sessizce
    /// silmek geçmişi yok etmektir: "yedeğim vardı, ne oldu?" sorusunun cevabı kalmaz ve panelin
    /// yedeği kendiliğinden buharlaştırdığı hissi doğar. Doğrusu DAMGALAMAKTIR — kayıt
    /// "artık yok" olarak görünür, silme kararı kullanıcınındır. Aynı disiplin
    /// <c>VerifyBackupsAsync</c>'te de yazılı.
    /// </para>
    /// <para>
    /// "Ölçemedim" hâli buraya GİRMEZ: uzak kopyası olan ama ölçülememiş bir kayıt, yereli
    /// yoksa bile "artık yok" DEĞİLDİR.
    /// </para>
    /// </remarks>
    public bool AllCopiesMissing { get; set; }

    /// <summary>
    /// Arşivin İÇİ ölçüldü mü, ölçüldüyse sağlam mı: <see cref="BackupIntegrity"/> değerlerinden
    /// biri. Varsayılan <c>unknown</c> "bozuk" değil "ölçülmedi" demektir.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Neden SAKLANIYOR (LocalMissing gibi her listelemede türetilmiyor):</b> ölçüm dosyanın
    /// merkezî dizinini okumayı gerektirir — <c>File.Exists</c>'ten pahalıdır ve her liste
    /// çizilişinde yüzlerce arşiv açmak paneli kilitlerdi. Bu yüzden ölçüm YEDEK ALINIRKEN
    /// (bir kez, dosya zaten elde) ve DOĞRULAMA düğmesinde yapılır; sonucu burada durur.
    /// </para>
    /// <para>
    /// <b>Neden <see cref="Status"/> yetmiyor:</b> durum tek bir özet dizedir ve zaten uzak hedef
    /// sonucunu taşıyor (<c>created_remote_failed</c>). Bütünlüğü oraya sıkıştırmak, iki gerçekten
    /// birinin diğerini ezmesi demekti. Ayrı alan, budamanın da bu gerçeği görebilmesini sağlar:
    /// <c>unsound</c> bir arşiv "taze yedek" sayılmaz, yoksa panel onu koruma sanıp GERÇEK
    /// eskileri silerdi.
    /// </para>
    /// </remarks>
    public string IntegrityState { get; set; } = BackupIntegrity.Unknown;

    /// <summary>
    /// "Bozuk" damgasını KİM yazdı: "verify" (Yedekleri doğrula) ya da "create" (oluşturma anı ölçümü).
    /// Boş = bilinmiyor (eski kayıt). Bozuk damgası yalnız onu yazan doğrulama düzelmiş görürse kalkar;
    /// oluşturmada bozuk ölçülen ya da kaynağı bilinmeyen kayıt, sonradan şifrelenip özeti alınsa da KORUNUR.
    /// </summary>
    public string IntegritySource { get; set; } = string.Empty;

    /// <summary>
    /// Arşivin oluşturma anındaki içerik damgası (<c>sha256:…</c>). Okuma anında doğrulanır.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b><see cref="IntegrityState"/> ile aynı şey DEĞİLDİR ve onun yerine geçmez.</b> O, arşivin
    /// YAPISINI ölçer ("boş mu, açılıyor mu"); bu, arşivin AYNI DOSYA olup olmadığını ölçer.
    /// Kurcalanmış bir zip yapısal olarak kusursuzdur — yani <c>sound</c> damgasını alır ve geri
    /// yüklemede saldırganın dosyaları siteye açılırdı.
    /// </para>
    /// <para>
    /// <b>Neden burada, arşivin yanında değil:</b> arşivin yanına yazılan bir <c>.sha256</c>
    /// dosyasını, arşivi değiştirebilen aynı kişi değiştirirdi. Yedek FTP/S3 gibi ÜÇÜNCÜ TARAF bir
    /// hedefte de durduğu için tehdit gerçektir; panelin kendi kaydı ise o hedefin dışındadır.
    /// </para>
    /// <para>
    /// <b>BOŞ OLABİLİR ve bu bir arıza değildir:</b> bu alandan önce alınmış yedeklerde damga yok.
    /// Boşluk "kurcalanmış" ANLAMINA GELMEZ (bkz. <c>BackupIntegrityCheck.NotStamped</c>) —
    /// öyle sayılsaydı eski yedeklerin tamamı felaket anında reddedilirdi.
    /// </para>
    /// </remarks>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>
    /// Bu yedek SİLİNDİ sayılıyor ama UZAK kopyası hedefte kaldı (<see cref="Status"/> =
    /// <c>deleted_remote_failed</c>). Sebep <see cref="Warnings"/> içinde
    /// <c>backup.remote_delete_failed</c> anahtarıyla durur.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ÖLÇÜLEN BOŞLUK:</b> <c>deleted_remote_failed</c> dizesi ne <c>frontend/</c> ne de
    /// <c>AdaPanel.Api</c> altında geçiyordu. Yani panel kaydı işaretliyor, kayıt listede duruyor
    /// ama HİÇBİR EKRAN bunu ayırt etmiyordu: uzak dosya yetim kalıyor ve panel bir daha ondan
    /// söz etmiyordu. Durum dizesini arayüzde ELLE karşılaştırmak yerine ayrı bir alan
    /// verilmesinin sebebi, o dizenin bir daha iki yerde ayrı ayrı yazılmaması.
    /// </para>
    /// <para>
    /// <see cref="LocalMissing"/> ile aynı disiplin: diskte SAKLANMAZ, her listelemede
    /// <see cref="Status"/>'ten türetilir — iki gerçeklik kaynağı olmasın.
    /// </para>
    /// </remarks>
    public bool RemoteDeleteFailed { get; set; }

    // =================================================================================
    // ARTIMSAL (INCREMENTAL) ZİNCİR — Plesk'in kanıtlanmış modeli.
    //
    // Plesk'te bir TAM yedek + ardından gelen ARTIMSAL yedekler bir ZİNCİR oluşturur:
    // artimsal yedek yalnızca "son yedekten beri DEĞİŞEN"i taşır, geri yükleme ise tam
    // yedekten başlayıp halkaları SIRAYLA uygular. Halkalar birbirine BAĞIMLIDIR:
    // ortadaki bir halka giderse ondan SONRAKİ bütün halkalar çöpe döner.
    //
    // Bu alanlar eski kayıtlarda BOŞ kalır ve boş değerler "zincirsiz tekil tam yedek"
    // anlamına gelir — geriye dönük uyumluluk bu yüzden kendiliğinden sağlanır.
    // =================================================================================

    /// <summary>
    /// Zincir kimliği. Aynı <c>ChainId</c>'yi taşıyan kayıtlar TEK bir geri yükleme zinciridir.
    /// Boş ise kayıt zincire ait değildir (tekil, kendi başına yeterli tam yedek).
    /// </summary>
    public string ChainId { get; set; } = string.Empty;

    /// <summary>
    /// Zincirdeki sıra: <c>0</c> TAM yedek, <c>1..n</c> artımsal halkalar. Geri yükleme bu
    /// sıraya göre uygulanır; sıra bozulursa eski dosya yenisinin üzerine yazılır.
    /// </summary>
    public int ChainIndex { get; set; }

    /// <summary>"full" (tam) veya "incremental" (artımsal). Varsayılan tam.</summary>
    public string BackupMode { get; set; } = "full";

    /// <summary>
    /// Bu artımsal halkanın DAYANDIĞI bir önceki halkanın kimliği (tam yedekte boş).
    /// Zincirin kopup kopmadığı bu bağdan ölçülür.
    /// </summary>
    public string BaseBackupId { get; set; } = string.Empty;

    /// <summary>
    /// Site/abonelik arşivinin üretim sırasında doğrulanan abonelik sahibi ("N" biçimi).
    /// Site ataması bu kalıcı kimliği değiştirmez. Boş: sahiplik bilinmiyor veya karma
    /// içerik nedeniyle arşiv yalnız yöneticiye açık; güncel site adından sahip türetilmez.
    /// </summary>
    public string SubscriptionUserId { get; set; } = string.Empty;

    /// <summary>
    /// Yedeğin İÇİNDEKİ mantıksal öğe sayısı (site, veritabanı, posta alanı, FTP hesabı).
    /// Abonelik yedeğinde ekranda "8 öğe" demeyi mümkün kılar; 0 = ölçülmedi.
    /// </summary>
    public int ItemCount { get; set; }

    /// <summary>
    /// SAHİPSİZ abonelik yedeği: abonelik yedeğinin aboneliği ya da saklama programı artık yok.
    /// Hiçbir saklama kuralı bu kaydı kendiliğinden silmez (genel süre abonelik yedeğine
    /// dokunmaz); disk dolarsa silme kararı yöneticinindir. Diskte SAKLANMAZ, liste anında
    /// türetilir (<c>BackupController</c>).
    /// </summary>
    public bool Orphaned { get; set; }

    /// <summary>
    /// Zincirde bu halkadan ÖNCE gelen (dayandığı) bir halka bozuk ölçülmüş: kendi dosyası sağlam
    /// olsa bile bu halka geri yüklenemez. Diskte saklanmaz, liste anında türetilir.
    /// </summary>
    public bool ChainBroken { get; set; }
}
