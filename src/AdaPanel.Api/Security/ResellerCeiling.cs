using AdaPanel.Core.Common;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AdaPanel.Api.Security;

/// <summary>
/// YÖNETİCİNİN bayi müşterisi üzerindeki işlemlerinin (plan bağlama, limit verme, devretme) bayi tavanı denetimi.
/// Tek hesap <see cref="ResellerQuotaGuard"/>; burada yalnız yönetici iletisi (hangi bayi, hangi sınır) ve kilit vardır.
/// </summary>
internal static class ResellerCeiling
{
    public const string AdminKey = ResellerQuotaGuard.AdminCeilingKey;

    public static Func<Guid, CancellationToken, Task<string?>> NameOf(HttpContext context)
        => async (id, cancellationToken) =>
            context.RequestServices?.GetService<AdaPanel.Data.Persistence.AdaPanelDbContext>() is { } db
                ? await db.Users.Where(user => user.Id == id).Select(user => user.UserName).FirstOrDefaultAsync(cancellationToken)
                : null;

    /// <summary>Müşterinin sahibi bayi (yoksa null). Yönetici işlemleri bu bayinin kilidini alıp denetler.</summary>
    public static Task<Guid?> OwnerOfAsync(ICustomerScopeService scopes, Guid customerId, CancellationToken cancellationToken)
        => scopes.GetOwnerAsync(customerId, cancellationToken);
}
