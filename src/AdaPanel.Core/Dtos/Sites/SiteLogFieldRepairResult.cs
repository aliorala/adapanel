namespace AdaPanel.Core.Dtos.Sites;

/// <summary>
/// Günlük alanı onarımının sonucu. <see cref="StateBefore"/>: Ok | BytesFieldMissing | LoggingUnavailable | Unknown.
/// <see cref="Changed"/> false ise hiçbir şey yazılmadı (alan zaten vardı, günlük kapalı/W3C dışı ya da okunamadı).
/// </summary>
public sealed record SiteLogFieldRepairResult(string SiteName, string StateBefore, bool Changed);
