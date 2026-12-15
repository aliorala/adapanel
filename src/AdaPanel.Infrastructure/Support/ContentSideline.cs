namespace AdaPanel.Infrastructure.Support;

/// <summary>Yana alınmış tek bir üst düzey girdi (dosya ya da klasör).</summary>
/// <param name="Name">Girdinin kök içindeki adı; geri koyarken aynı ada dönülür.</param>
/// <param name="SidelinePath">Girdinin şu an durduğu yer.</param>
/// <param name="IsDirectory">Klasör mü? Geri koyarken doğru taşıma çağrısını seçmek için gerekir.</param>
public sealed record SidelinedEntry(string Name, string SidelinePath, bool IsDirectory);

/// <summary>
/// "Bir klasörün üzerine yazmadan ÖNCE mevcut içeriği yana al" kuralının TEK uygulaması.
/// <para>
/// Panelde bu iş üç ayrı yerde ayrı ayrı yazılmıştı ve her biri farklı derecede eksikti:
/// site göçü içeriği kardeş <c>_goc_yedek_</c> klasörüne taşıyordu (doğru), bileşen kurulumu
/// yalnızca bilinen veri klasörlerini koruyordu (kısmen doğru), uygulama kurulumu ise yalnızca
/// 5 sabit DOSYA adını yedekleyip geri alırken KLASÖRLERİ özyinelemeli siliyordu (veri kaybı).
/// Aynı kuralın üç kopyası, birini düzeltip diğerini unutmanın yoludur.
/// </para>
/// <para>
/// KURAL: taşıma başarısızsa üzerine yazma İŞLEMİ BAŞLAMAZ. Veriyi koruyamıyorsak, koruduğumuzu
/// sanarak devam etmek en kötü seçenektir — kullanıcı "yedeklendi/kuruldu" yazısına güvenir.
/// </para>
/// </summary>
public static class ContentSideline
{
    /// <summary>
    /// Köke KARDEŞ (kökün DIŞINDA) bir yana-alma klasörü yolu üretir. Kökün içinde olsaydı
    /// "klasörü boşalt" işlemi kendi yedeğini de kapsar ve yeni içerikle karışırdı.
    /// </summary>
    public static string BuildSiblingPath(string root, string label)
    {
        var trimmed = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Sürücü kökünde ("C:\") kardeş klasör diye bir şey yoktur; oraya kurulum/geri yükleme
        // yapılmasına da izin verilmemeli. Sessizce "C_yedek_..." üretip şaşırtmaktansa reddet.
        if (Path.GetDirectoryName(trimmed) is null)
        {
            throw new IOException($"'{root}' bir sürücü kökü; yana alma klasörü oluşturulamaz.");
        }

        return $"{trimmed}_{label}_{DateTime.Now:yyyyMMdd_HHmmss}";
    }

    /// <summary>
    /// <paramref name="root"/> içindeki seçili ÜST DÜZEY girdileri (dosya + klasör)
    /// <paramref name="sidelineDirectory"/> altına TAŞIR ve taşınanların listesini döner.
    /// <para>
    /// Herhangi bir taşıma başarısız olursa o ana kadar taşınanlar YERİNE KONUR ve
    /// <see cref="IOException"/> fırlatılır: çağıran işi hiç başlatmamış olur.
    /// </para>
    /// </summary>
    public static IReadOnlyList<SidelinedEntry> MoveAside(
        string root,
        string sidelineDirectory,
        Func<FileSystemInfo, bool>? selector = null)
    {
        var moved = new List<SidelinedEntry>();
        if (!Directory.Exists(root))
        {
            return moved;
        }

        var candidates = new DirectoryInfo(root)
            .EnumerateFileSystemInfos()
            .Where(item => selector is null || selector(item))
            .ToArray();
        if (candidates.Length == 0)
        {
            return moved;
        }

        Directory.CreateDirectory(sidelineDirectory);
        foreach (var item in candidates)
        {
            var destination = Path.Combine(sidelineDirectory, item.Name);
            try
            {
                if (item is DirectoryInfo directory)
                {
                    Directory.Move(directory.FullName, destination);
                }
                else
                {
                    File.Move(item.FullName, destination);
                }

                moved.Add(new SidelinedEntry(item.Name, destination, item is DirectoryInfo));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Yarım kalmış bir "yana alma" en kötü durumdur: kök ne eski ne yeni hâldedir.
                // Önce geri sar, sonra çağırana "başlama" de.
                MoveBack(root, moved);
                throw new IOException(
                    $"'{item.FullName}' yana alınamadı ({exception.Message}). " +
                    $"Yana alma klasörü: {sidelineDirectory}",
                    exception);
            }
        }

        return moved;
    }

    /// <summary>
    /// <see cref="MoveAside"/> ile alınan girdileri kökteki yerlerine geri taşır.
    /// <para>
    /// FIRLATMAZ: geri koyma zaten bir hata yolunda çağrılır ve orada ikinci bir istisna asıl
    /// hatayı gizler. Başarısız girdiler <paramref name="onFailure"/> ile bildirilir; VERİ
    /// KAYBOLMAZ, yana alma klasöründe durmaya devam eder.
    /// </para>
    /// </summary>
    public static void MoveBack(
        string root,
        IEnumerable<SidelinedEntry> entries,
        Action<SidelinedEntry, Exception>? onFailure = null,
        Action<SidelinedEntry, Exception>? onInheritanceFailure = null)
    {
        Directory.CreateDirectory(root);
        foreach (var entry in entries)
        {
            var target = Path.Combine(root, entry.Name);
            try
            {
                // Araya giren işlem aynı adla BOŞ bir kabuk bırakmış olabilir (kurulum paketi
                // klasörü açar, dosyayı yazamaz); taşımayı engellemesin.
                if (entry.IsDirectory)
                {
                    if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any())
                    {
                        Directory.Delete(target);
                    }

                    Directory.Move(entry.SidelinePath, target);
                }
                else
                {
                    if (File.Exists(target))
                    {
                        File.Delete(target);
                    }

                    File.Move(entry.SidelinePath, target);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                onFailure?.Invoke(entry, exception);
                continue;
            }

            // Yana alma klasörü sertleşmiş olabilir: taşınan girdinin MİRAS ACE'leri o klasörden gelmiştir.
            // Geri konunca hedef klasörden yeniden kurulur (havuz/IIS izni geri gelir); açık ACE'ler korunur.
            foreach (var (failedPath, failure) in RestoreInheritance(target))
            {
                onInheritanceFailure?.Invoke(entry, new IOException($"{failedPath}: {failure.Message}", failure));
            }
        }
    }

    /// <summary>
    /// Klasörü siler; bağlantıları (junction/symlink) TAKİP ETMEZ, yalnız bağlantının kendisini kaldırır (hedefin içeriğine dokunmaz).
    /// <c>Directory.Delete(recursive)</c> içinde junction bulunan klasörde "Parametre hatalı" ile düşüyordu.
    /// </summary>
    public static void DeleteTreeWithoutFollowingLinks(string path)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0 };
        var directory = new DirectoryInfo(path);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            directory.Delete(); // bağlantının kendisi
            return;
        }

        foreach (var child in directory.EnumerateFileSystemInfos("*", options).ToArray())
        {
            if (child is DirectoryInfo subdirectory)
            {
                DeleteTreeWithoutFollowingLinks(subdirectory.FullName);
            }
            else
            {
                if ((child.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    child.Attributes &= ~FileAttributes.ReadOnly;
                }

                child.Delete();
            }
        }

        if ((directory.Attributes & FileAttributes.ReadOnly) != 0)
        {
            directory.Attributes &= ~FileAttributes.ReadOnly;
        }

        directory.Delete();
    }

    /// <summary>
    /// <paramref name="root"/> altındaki girdileri BAĞLANTILARA (junction/symlink/reparse point) GİRMEDEN gezer; bağlantının kendisi
    /// de döndürülmez (üzerinde işlem yapılmasın). Hidden/System dosyalar ATLANMAZ. Erişilemeyen klasör
    /// <paramref name="onError"/> ile bildirilir, gezinti devam eder.
    /// </summary>
    public enum EntryKind { Normal, Link, Unknown }

    /// <summary>
    /// Saf ayrım: yeniden ayrıştırma noktası olup hedefi OLAN (junction/symlink) = Link; hedefi olmayan DOSYA (ör. veri tekilleştirme)
    /// = Normal (atlanmaz); hedefi olmayan KLASÖR = Unknown (emin olunamaz, girilmez).
    /// </summary>
    public static EntryKind ClassifyEntry(FileAttributes attributes, bool isDirectory, bool hasLinkTarget)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0)
        {
            return EntryKind.Normal;
        }

        if (hasLinkTarget)
        {
            return EntryKind.Link;
        }

        return isDirectory ? EntryKind.Unknown : EntryKind.Normal;
    }

    public static IEnumerable<FileSystemInfo> WalkWithoutLinks(string root, Action<string, Exception>? onError = null)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            FileSystemInfo[] children;
            try
            {
                children = directory.EnumerateFileSystemInfos("*", options).ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                onError?.Invoke(directory.FullName, exception);
                continue;
            }

            foreach (var child in children)
            {
                bool hasTarget;
                try { hasTarget = child.LinkTarget is not null; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    onError?.Invoke(child.FullName, exception);
                    continue;
                }

                var kind = ClassifyEntry(child.Attributes, child is DirectoryInfo, hasTarget);
                if (kind == EntryKind.Link)
                {
                    continue; // gerçek bağlantı: girme, dokunma
                }

                if (kind == EntryKind.Unknown)
                {
                    // Hedefi okunamayan yeniden ayrıştırma noktalı KLASÖR: girmek güvenli mi bilinmiyor; çağıran hata sayar.
                    onError?.Invoke(child.FullName, new IOException("Directory is a reparse point whose target could not be determined."));
                    continue;
                }

                yield return child;
                if (child is DirectoryInfo subdirectory)
                {
                    pending.Push(subdirectory);
                }
            }
        }
    }

    /// <summary>
    /// Girdinin (ve altındakilerin) MİRAS ACE'lerini bulunduğu klasörden YENİDEN kurar; AÇIK (explicit) ACE'ler ve KORUMALI
    /// (protected) girdiler olduğu gibi kalır. Bağlantılara (junction/symlink) girilmez ve dokunulmaz. Tek bir girdinin hatası
    /// kalanları durdurmaz; hatalar döner.
    /// Taşıma, girdinin eski miras ACE'lerini olduğu gibi taşır; yana alma klasörü sertleştirilmişse bunlar yalnız
    /// SYSTEM/Administrators'tır ve geri konan sitenin havuz kimliği dosyaya erişemez.
    /// </summary>
    public static IReadOnlyList<(string Path, Exception Failure)> RestoreInheritance(string path)
    {
        var failures = new List<(string, Exception)>();
        if (!OperatingSystem.IsWindows())
        {
            return failures;
        }

        void Reinherit(FileSystemInfo item)
        {
            try
            {
                if (item is DirectoryInfo directory)
                {
                    var security = directory.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
                    if (security.AreAccessRulesProtected)
                    {
                        return; // yöneticinin bilerek kıstığı (korumalı) girdi OLDUĞU GİBİ kalır
                    }

                    // Önce korumalı + miras ACE'leri sil (açıklar kalır), sonra korumayı kaldır: sistem ebeveynden yeniden miras ettirir.
                    security.SetAccessRuleProtection(true, false);
                    security.SetAccessRuleProtection(false, false);
                    directory.SetAccessControl(security);
                }
                else if (item is FileInfo file)
                {
                    var security = file.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
                    if (security.AreAccessRulesProtected)
                    {
                        return;
                    }

                    security.SetAccessRuleProtection(true, false);
                    security.SetAccessRuleProtection(false, false);
                    file.SetAccessControl(security);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failures.Add((item.FullName, exception));
            }
        }

        FileSystemInfo top = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (!top.Exists || (top.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return failures; // yok ya da bağlantı: dokunma
        }

        Reinherit(top);
        if (top is DirectoryInfo)
        {
            foreach (var item in WalkWithoutLinks(path, (failedPath, exception) => failures.Add((failedPath, exception))))
            {
                Reinherit(item);
            }
        }

        return failures;
    }

    /// <summary>
    /// İçi boşalan yana-alma klasörünü siler. Boş DEĞİLSE dokunmaz: içinde kalan her şey geri
    /// konamamış müşteri verisidir ve silinmesi kaybın kendisi olur.
    /// </summary>
    public static void RemoveIfEmpty(string? sidelineDirectory)
    {
        if (string.IsNullOrWhiteSpace(sidelineDirectory) || !Directory.Exists(sidelineDirectory))
        {
            return;
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(sidelineDirectory).Any())
            {
                Directory.Delete(sidelineDirectory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Boş klasör silinemediyse zararı yok; bir dahaki sefere kalır.
        }
    }
}
