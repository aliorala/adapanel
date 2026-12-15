namespace AdaPanel.Core.Dtos.Sites;

/// <summary>WordPress otomatik güncelleme aç/kapat isteği. Komut metni KULLANICIDAN gelmez; yalnız bu bayrak gelir.</summary>
public sealed class WordPressAutoUpdateRequest
{
    public bool Enabled { get; set; }
}

/// <summary>Üç sabit adımdan birinin sonucu (çekirdek sabiti, eklentiler, temalar).</summary>
public sealed class WordPressAutoUpdateStepDto
{
    /// <summary>"core", "plugins" ya da "themes".</summary>
    public string Name { get; set; } = string.Empty;

    public int ExitCode { get; set; }

    public bool Succeeded { get; set; }

    public string Output { get; set; } = string.Empty;

    public string Error { get; set; } = string.Empty;
}

/// <summary>
/// Aç/Kapat sonucu. Her adım AYRI raporlanır: kısmi başarı <see cref="Succeeded"/>=false ve
/// <see cref="PartiallyApplied"/>=true ile görünür, başarı gibi gösterilmez.
/// </summary>
public sealed class WordPressAutoUpdateResultDto
{
    public bool Enabled { get; set; }

    public WordPressAutoUpdateStepDto[] Steps { get; set; } = [];

    /// <summary>Üç adım da başardı.</summary>
    public bool Succeeded { get; set; }

    /// <summary>En az biri başardı ama hepsi değil.</summary>
    public bool PartiallyApplied { get; set; }

    /// <summary>"wp.autoupdate_done", "wp.autoupdate_partial" ya da "wp.autoupdate_failed".</summary>
    public string MessageKey { get; set; } = string.Empty;
}

/// <summary>
/// Sitedeki GERÇEK otomatik güncelleme durumu. Her parça için "ölçüldü mü" ayrı taşınır:
/// okunamayan parça "kapalı" diye gösterilmez.
/// </summary>
public sealed class WordPressAutoUpdateStatusDto
{
    /// <summary>WP_AUTO_UPDATE_CORE değeri: "true", "false", "minor" ya da sabit tanımsızsa "default" (yalnız küçük sürümler).</summary>
    public string CoreValue { get; set; } = string.Empty;

    public bool CoreMeasured { get; set; }

    public int PluginsTotal { get; set; }

    public int PluginsOn { get; set; }

    public bool PluginsMeasured { get; set; }

    public int ThemesTotal { get; set; }

    public int ThemesOn { get; set; }

    public bool ThemesMeasured { get; set; }

    /// <summary>Üç parça da ölçüldü ve hepsi açık.</summary>
    public bool AllEnabled { get; set; }

    /// <summary>Üç parça da ölçüldü ve hepsi kapalı.</summary>
    public bool AllDisabled { get; set; }
}
