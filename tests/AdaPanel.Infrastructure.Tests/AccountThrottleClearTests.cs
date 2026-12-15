using AdaPanel.Core.Dtos.Ai;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 53: parola sıfırlama o hesabın bellekteki deneme sayacını da temizler; başka hesabınkine dokunmaz.</summary>
public sealed class AccountThrottleClearTests
{
    private static void Doldur(Guid id)
    {
        for (var i = 0; i < AccountAttemptThrottle.MaxFailures; i++) AccountAttemptThrottle.RegisterFailure(id);
    }

    [Fact]
    public async Task Parola_atamasi_yalniz_o_hesabin_sayacini_temizler()
    {
        using var baglanti = new SqliteConnection("Filename=:memory:");
        baglanti.Open();
        await using var db = new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(baglanti).Options);
        db.Database.EnsureCreated();
        var hedef = new PanelUser { UserName = "hedef", Email = "h@example.test", Role = UserRole.Customer, PasswordHash = "x", IsActive = true };
        var baska = new PanelUser { UserName = "baska", Email = "b@example.test", Role = UserRole.Customer, PasswordHash = "x", IsActive = true };
        db.Users.AddRange(hedef, baska);
        await db.SaveChangesAsync();
        Doldur(hedef.Id);
        Doldur(baska.Id);
        Assert.True(AccountAttemptThrottle.IsBlocked(hedef.Id));

        await PasswordAssignment.ApplyAsync(db, new PasswordHasher<PanelUser>(), new TokenYok(), hedef, "Yeni-Parola-Yeterince-Uzun-1");

        Assert.False(AccountAttemptThrottle.IsBlocked(hedef.Id));
        Assert.True(AccountAttemptThrottle.IsBlocked(baska.Id));
        AccountAttemptThrottle.Reset(baska.Id);
    }

    private sealed class TokenYok : IApiTokenService
    {
        public Task<IReadOnlyList<ApiTokenDto>> GetForUserAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CreatedApiTokenDto> CreateAsync(Guid userId, CreateApiTokenRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeAsync(Guid userId, Guid tokenId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> RevokeAllForUserAsync(Guid userId, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<PanelApiToken?> ValidateAsync(string presentedToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
