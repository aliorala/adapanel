using AdaPanel.Core.Dtos.Mail;

namespace AdaPanel.Infrastructure.Mail;

/// <summary>postmaster@alan adresinin o anki durumu.</summary>
public enum PostmasterState
{
    /// <summary>Kutu, yönlendirme (alias) ya da liste olarak var.</summary>
    Present,

    /// <summary>Ölçüldü ve yok: DMARC/TLS-RPT raporları bu adrese gidiyor ama kimse almıyor.</summary>
    Missing,

    /// <summary>Ölçülemedi (hesap/liste sorgusu koşmadı ya da başka alan adının çalışma alanı geldi). "Yok" demek değildir.</summary>
    Unknown
}

/// <summary>Otomatik postmaster yönlendirmesinin sonucu.</summary>
public sealed record PostmasterOutcome(MailWorkspaceDto Workspace, bool AliasCreated, string AliasTarget);

/// <summary>
/// postmaster@alan adresi: panelin yazdığı DMARC <c>rua</c> ve TLS-RPT <c>rua</c> kayıtları raporları bu adrese
/// yollar, ama panel bu adresi hiç oluşturmuyordu; raporlar ve RFC 5321 gereği zorunlu postmaster postası
/// sessizce reddediliyordu.
/// <para>
/// Karar: alan adının İLK posta kutusu açılınca, postmaster@alan için kutu/yönlendirme/liste yoksa o kutuya
/// yönlendirme (alias) açılır. Var olan alan adlarında kendiliğinden hiçbir şey değişmez; teşhis eksiği söyler.
/// Müşteri yönlendirmeyi silerse panel yeniden oluşturmaz (yalnız İLK kutu açılışında denenir).
/// Yönlendirme posta kutusu değildir: kutu sayısı ve disk tahsisi kotalarına girmez.
/// </para>
/// </summary>
public static class MailPostmaster
{
    public const string LocalPart = "postmaster";

    /// <summary>Çalışma alanı bu alan adı için postmaster adresinin var olup olmadığını söylüyor mu.</summary>
    public static PostmasterState Evaluate(MailWorkspaceDto workspace, string domain)
    {
        var normalizedDomain = domain.Trim().ToLowerInvariant();
        var address = $"{LocalPart}@{normalizedDomain}";
        if (!string.Equals(workspace.SelectedDomain?.Trim(), normalizedDomain, StringComparison.OrdinalIgnoreCase))
        {
            return PostmasterState.Unknown;
        }

        if (workspace.Accounts.Any(account => Same(account.Address, address))
            || workspace.Aliases.Any(alias => Same(alias.Address, address))
            || workspace.Lists.Any(list => Same(list.Address, address)))
        {
            return PostmasterState.Present;
        }

        // "Yok" demek için hem hesaplar hem listeler ÖLÇÜLMÜŞ olmalı; ölçülmemiş boş liste "yok" kanıtı değildir.
        return workspace.AccountsMeasured && workspace.ListsMeasured ? PostmasterState.Missing : PostmasterState.Unknown;
    }

    /// <summary>
    /// Posta kutusu açıldıktan SONRA çağrılır. Kutu alan adının ilk kutusuysa ve postmaster yoksa yönlendirme açar.
    /// Yönlendirme açılamazsa ya da durum ölçülemezse çalışma alanının uyarılarına ayrı bir kod eklenir
    /// (kutu açma başarılı kalır; "tam oldu" denmez).
    /// </summary>
    public static async Task<PostmasterOutcome> EnsureAfterAccountCreatedAsync(
        MailWorkspaceDto workspace,
        string domain,
        string createdAddress,
        Func<CreateMailAliasRequest, CancellationToken, Task<MailWorkspaceDto>> createAlias,
        CancellationToken cancellationToken = default)
    {
        var normalizedDomain = domain.Trim().ToLowerInvariant();
        var created = createdAddress.Trim().ToLowerInvariant();
        if (!created.Contains('@'))
        {
            created = $"{created}@{normalizedDomain}";
        }

        var unchanged = new PostmasterOutcome(workspace, false, string.Empty);
        if (created.StartsWith(LocalPart + "@", StringComparison.Ordinal))
        {
            return unchanged;
        }

        // Yalnız İLK kutuda: birden çok kutusu olan alan adında müşteri postmaster'ı bilerek silmiş olabilir.
        if (!workspace.AccountsMeasured)
        {
            return WithWarning(workspace, MailPostmasterWarnings.Unverified);
        }

        if (workspace.Accounts.Count != 1 || !Same(workspace.Accounts.First().Address, created))
        {
            return unchanged;
        }

        switch (Evaluate(workspace, normalizedDomain))
        {
            case PostmasterState.Present:
                return unchanged;
            case PostmasterState.Unknown:
                return WithWarning(workspace, MailPostmasterWarnings.Unverified);
        }

        try
        {
            var updated = await createAlias(
                new CreateMailAliasRequest { Domain = normalizedDomain, Address = LocalPart, Target = created },
                cancellationToken);
            updated.Warnings = workspace.Warnings.ToList();
            return new PostmasterOutcome(updated, true, created);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return WithWarning(workspace, MailPostmasterWarnings.AliasNotCreated);
        }
    }

    /// <summary>Teşhis denetimini üretir: ok / fail / unknown (<c>expected</c> = postmaster@alan).</summary>
    public static MailDiagnosticCheckDto BuildCheck(MailWorkspaceDto workspace, string domain)
    {
        var state = Evaluate(workspace, domain);
        return new MailDiagnosticCheckDto
        {
            Key = "postmaster",
            Status = state switch
            {
                PostmasterState.Present => "ok",
                PostmasterState.Missing => "fail",
                _ => "unknown"
            },
            Expected = $"{LocalPart}@{domain.Trim().ToLowerInvariant()}",
            Found = state == PostmasterState.Present ? $"{LocalPart}@{domain.Trim().ToLowerInvariant()}" : string.Empty
        };
    }

    private static PostmasterOutcome WithWarning(MailWorkspaceDto workspace, string code)
    {
        workspace.Warnings = workspace.Warnings.Append(code).Distinct().ToList();
        return new PostmasterOutcome(workspace, false, string.Empty);
    }

    private static bool Same(string? a, string b) => string.Equals(a?.Trim(), b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Posta kutusu açma sonucundaki postmaster uyarı kodları (arayüz <c>panel.mail.warning.*</c> ile çevirir).</summary>
public static class MailPostmasterWarnings
{
    /// <summary>postmaster@alan yönlendirmesi AÇILAMADI; DMARC/TLS-RPT raporları ve postmaster postası kayboluyor.</summary>
    public const string AliasNotCreated = "postmaster_alias_not_created";

    /// <summary>postmaster@alan durumu ölçülemedi; var mı yok mu bilinmiyor.</summary>
    public const string Unverified = "postmaster_unverified";
}
