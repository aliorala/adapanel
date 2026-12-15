using System.Text.Json;

namespace AdaPanel.Infrastructure.Ssl;

/// <summary>
/// "Yenileme sonrası IIS bağlamasını yeni sertifikaya taşı" kararı. IIS'e ve sertifika deposuna
/// DOKUNMAZ; yalnız win-acme yenileme kayıtlarının geçmişi ile IIS HTTPS bağlama envanterinden
/// hangi bağlamanın hangi sertifikaya taşınacağını söyler.
/// </summary>
/// <remarks>
/// <para>
/// <b>Canlıda ölçülmüş arıza (15.12.2026):</b> eski panel sürümlerinin kurduğu yenileme
/// kayıtlarının kurulum eklentisi win-acme "None"dır. Yenileme başarılı olur, yeni sertifika
/// <c>LocalMachine\My</c>'a girer, ama IIS bağlaması eski parmak izinde kalır. Kayıtlar
/// DEĞİŞTİRİLMEZ; bağlamayı panel kendisi taşır.
/// </para>
/// <para>
/// <b>Kural, "yeni sertifikayı seç" değil "KENDİ GEÇMİŞİMİZİ izle"dir.</b> Bir bağlama yalnız,
/// üzerindeki sertifika AYNI yenileme kaydının daha eski bir parmak iziyse taşınır. Elle ya da
/// başka araçla bağlanmış, geçmişte olmayan sertifikaya asla dokunulmaz. Herhangi bir koşul
/// sağlanmazsa DOKUNULMAZ (varsayılan reddetmedir).
/// </para>
/// </remarks>
internal static class SslRenewalRebind
{
    /// <summary>Bir win-acme kaydının geçmişten çıkarılan parmak izleri.</summary>
    /// <param name="RenewalId">win-acme kayıt kimliği.</param>
    /// <param name="Production">false = staging kaydı; asla bağlanmaz.</param>
    /// <param name="Current">N: son başarılı geçmişin parmak izi ("" = yok).</param>
    /// <param name="Previous">E: önceki başarılı geçmişlerin parmak izleri.</param>
    internal sealed record RenewalHistory(string RenewalId, bool Production, string Current, IReadOnlyList<string> Previous);

    internal sealed record Update(SslBindingRepairService.BindingSnapshot Binding, string NewThumbprint, string CandidateStore,
        string RenewalId, SslBindingRepairService.CertificateEvidence Candidate, SslBindingRepairService.CertificateEvidence Current);

    internal sealed record Skip(SslBindingRepairService.BindingSnapshot Binding, string Reason);

    internal sealed record PlanResult(IReadOnlyList<Update> Updates, IReadOnlyList<Skip> Skipped);

    internal const string ManagedByWebmail = "managed_by_webmail";
    internal const string NotNewer = "not_newer";

    /// <summary>Hata SAYILMAYAN atlamalar: baska yonetici sahibi ya da aday zaten daha yeni degil.</summary>
    internal static bool IsBenignSkip(string reason) => reason is ManagedByWebmail or NotNewer;

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool IsThumbprint(string? value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);

    /// <summary>Kayıt JSON'larından geçmişi okur. Okunamayan/geçmişsiz kayıt atlanır (yenilenmemiş sayılır).</summary>
    internal static IReadOnlyList<RenewalHistory> ReadHistories(IEnumerable<JsonElement> records, bool production)
    {
        var list = new List<RenewalHistory>();
        foreach (var record in records)
        {
            if (record.ValueKind != JsonValueKind.Object || SslRenewalVerification.String(record, "Id") is not { Length: > 0 } id) continue;
            if (!record.TryGetProperty("History", out var history) || history.ValueKind != JsonValueKind.Array) continue;
            var successful = new List<string[]>();
            foreach (var entry in history.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("Success", out var ok) || ok.ValueKind != JsonValueKind.True) continue;
                if (!entry.TryGetProperty("OrderResults", out var orders) || orders.ValueKind != JsonValueKind.Array) continue;
                var thumbs = orders.EnumerateArray()
                    .Where(o => o.ValueKind == JsonValueKind.Object && o.TryGetProperty("Success", out var s) && s.ValueKind == JsonValueKind.True)
                    .Select(o => SslRenewalVerification.String(o, "Thumbprint")).Where(IsThumbprint).Select(t => t!).ToArray();
                if (thumbs.Length > 0) successful.Add(thumbs);
            }
            if (successful.Count == 0) { list.Add(new(id, production, "", [])); continue; }
            var last = successful[^1];
            // Birden çok sipariş sonucu olan bir geçmiş "tek yeni sertifika" kanıtı değildir.
            var current = last.Length == 1 ? last[0] : "";
            var previous = successful.Take(successful.Count - 1).SelectMany(x => x)
                .Where(t => !Same(t, current)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            list.Add(new(id, production, current, previous));
        }
        return list;
    }

    internal static PlanResult Plan(IReadOnlyList<RenewalHistory> renewals, IReadOnlyList<SslBindingRepairService.BindingSnapshot> inventory,
        Func<string, string, string, SslBindingRepairService.CertificateEvidence?> reader,
        Func<SslBindingRepairService.BindingSnapshot, bool>? ownedByAnotherManager = null)
    {
        var updates = new List<Update>();
        var skipped = new List<Skip>();
        var usable = renewals.Where(r => r.Production && IsThumbprint(r.Current)).ToArray();
        foreach (var binding in inventory)
        {
            var older = usable.Where(r => !Same(r.Current, binding.Thumbprint)
                && r.Previous.Any(p => Same(p, binding.Thumbprint))).ToArray();
            if (older.Length == 0) continue; // Geçmişimizde olmayan sertifika: bizim değil.

            var targets = older.Select(r => r.Current).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (targets.Length > 1) { skipped.Add(new(binding, "ambiguous_renewals")); continue; }
            // Başka bir kaydın GÜNCEL sertifikası olan bağlama, o kaydın kararıdır; belirsizdir.
            if (usable.Any(r => Same(r.Current, binding.Thumbprint))) { skipped.Add(new(binding, "ambiguous_renewals")); continue; }
            // MailEnable webmail kendi kaydiyla (mailenable-webmail-certificates.json) yonettigi baglamayi KENDI
            // esitlemesi tasir; genel adim dokunursa o kayit "changed externally" ile kalici hataya duser.
            if (ownedByAnotherManager?.Invoke(binding) == true) { skipped.Add(new(binding, ManagedByWebmail)); continue; }
            if (string.IsNullOrWhiteSpace(binding.HostName) || binding.HostName.Contains('*')) { skipped.Add(new(binding, "host_not_exact")); continue; }

            var newThumbprint = targets[0];
            var candidate = reader(newThumbprint, binding.HostName, "");
            if (candidate is null) { skipped.Add(new(binding, "candidate_missing")); continue; }
            var current = reader(binding.Thumbprint, binding.HostName, binding.StoreName);
            var block = current is null
                ? SslBindingRepairService.BlockReason(binding, inventory, candidate, null)
                : SslBindingRepairService.BlockReason(binding, inventory, candidate, current);
            if (block.Length > 0 || current is null) { skipped.Add(new(binding, block.Length > 0 ? block : "ssl.repair.no_rollback")); continue; }
            if (candidate.Summary.NotAfterUtc <= current.Summary.NotAfterUtc) { skipped.Add(new(binding, NotNewer)); continue; }
            updates.Add(new(binding, newThumbprint, candidate.StoreName, older[0].RenewalId, candidate, current));
        }
        return new(updates, skipped);
    }
}
