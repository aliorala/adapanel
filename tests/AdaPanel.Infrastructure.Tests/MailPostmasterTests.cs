using AdaPanel.Core.Dtos.Mail;
using AdaPanel.Infrastructure.Mail;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 10: panelin DNS'e yazdığı postmaster@alan adresi gerçekten var olur (ilk kutuda otomatik yönlendirme),
/// başarısızlık ayrı uyarıyla söylenir, var olan alan adlarına kendiliğinden dokunulmaz.
/// </summary>
public sealed class MailPostmasterTests
{
    private const string Domain = "ornek.com";

    private static MailWorkspaceDto Workspace(string[] accounts, string[]? aliases = null, string[]? lists = null, bool measured = true, bool listsMeasured = true) => new()
    {
        SelectedDomain = Domain,
        AccountsMeasured = measured,
        ListsMeasured = listsMeasured,
        Accounts = accounts.Select(a => new MailAccountDto { Address = a }).ToList(),
        Aliases = (aliases ?? []).Select(a => new MailAliasDto { Address = a, Target = accounts.FirstOrDefault() ?? "" }).ToList(),
        Lists = (lists ?? []).Select(a => new MailListDto { Address = a }).ToList()
    };

    private sealed class AliasRecorder
    {
        public List<CreateMailAliasRequest> Calls { get; } = [];
        public Exception? Failure { get; init; }

        public Task<MailWorkspaceDto> Create(CreateMailAliasRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            if (Failure is not null) throw Failure;
            return Task.FromResult(Workspace([$"ilk@{Domain}"], [$"postmaster@{Domain}"]));
        }
    }

    [Fact]
    public async Task FirstMailbox_WithoutPostmaster_GetsAForwardToItself()
    {
        var recorder = new AliasRecorder();
        var sonuc = await MailPostmaster.EnsureAfterAccountCreatedAsync(Workspace([$"ilk@{Domain}"]), Domain, "ilk", recorder.Create);

        Assert.True(sonuc.AliasCreated);
        var call = Assert.Single(recorder.Calls);
        Assert.Equal("postmaster", call.Address);
        Assert.Equal($"ilk@{Domain}", call.Target);
        Assert.Equal(Domain, call.Domain);
        Assert.Empty(sonuc.Workspace.Warnings);
    }

    [Fact]
    public async Task ForwardFailure_IsReportedAsASeparateWarning_AndMailboxCreationStaysSuccessful()
    {
        var recorder = new AliasRecorder { Failure = new InvalidOperationException("sunucu reddetti") };
        var sonuc = await MailPostmaster.EnsureAfterAccountCreatedAsync(Workspace([$"ilk@{Domain}"]), Domain, "ilk", recorder.Create);

        Assert.False(sonuc.AliasCreated);
        Assert.Contains(MailPostmasterWarnings.AliasNotCreated, sonuc.Workspace.Warnings);
        Assert.Single(sonuc.Workspace.Accounts);
    }

    [Fact]
    public async Task Cancellation_IsNotSwallowedAsAWarning()
    {
        var recorder = new AliasRecorder { Failure = new OperationCanceledException() };
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            MailPostmaster.EnsureAfterAccountCreatedAsync(Workspace([$"ilk@{Domain}"]), Domain, "ilk", recorder.Create));
    }

    [Theory]
    [InlineData("alias")]
    [InlineData("list")]
    public async Task ExistingPostmaster_IsLeftAlone(string kind)
    {
        // Kutu yeni açılmış ilk kutu olsa da postmaster zaten başka biçimde varsa dokunulmaz.
        var ws = kind == "alias"
            ? Workspace([$"ilk@{Domain}"], aliases: [$"postmaster@{Domain}"])
            : Workspace([$"ilk@{Domain}"], lists: [$"Postmaster@{Domain}"]);
        var recorder = new AliasRecorder();

        var sonuc = await MailPostmaster.EnsureAfterAccountCreatedAsync(ws, Domain, "ilk", recorder.Create);

        Assert.Empty(recorder.Calls);
        Assert.False(sonuc.AliasCreated);
    }

    [Fact]
    public void Diagnostics_WithPostmasterMailbox_IsOk()
    {
        Assert.Equal("ok", MailPostmaster.BuildCheck(Workspace([$"ilk@{Domain}", $"postmaster@{Domain}"]), Domain).Status);
    }

    [Fact]
    public async Task SecondMailbox_DoesNotRecreateAForwardTheCustomerRemoved()
    {
        var recorder = new AliasRecorder();
        var sonuc = await MailPostmaster.EnsureAfterAccountCreatedAsync(
            Workspace([$"ilk@{Domain}", $"ikinci@{Domain}"]), Domain, "ikinci", recorder.Create);

        Assert.Empty(recorder.Calls);
        Assert.Empty(sonuc.Workspace.Warnings);
    }

    [Fact]
    public async Task CreatingPostmasterItself_NeverAddsAnAlias()
    {
        var recorder = new AliasRecorder();
        await MailPostmaster.EnsureAfterAccountCreatedAsync(Workspace([$"postmaster@{Domain}"]), Domain, "postmaster", recorder.Create);
        Assert.Empty(recorder.Calls);
    }

    [Fact]
    public async Task UnmeasuredAccounts_AreReportedNotGuessed()
    {
        var recorder = new AliasRecorder();
        var sonuc = await MailPostmaster.EnsureAfterAccountCreatedAsync(
            Workspace([$"ilk@{Domain}"], measured: false), Domain, "ilk", recorder.Create);

        Assert.Empty(recorder.Calls);
        Assert.Contains(MailPostmasterWarnings.Unverified, sonuc.Workspace.Warnings);
    }

    [Theory]
    [InlineData(true, true, "fail")]
    [InlineData(false, true, "unknown")]
    [InlineData(true, false, "unknown")]
    public void Diagnostics_SaysMissingOnlyWhenMeasured(bool accountsMeasured, bool listsMeasured, string expected)
    {
        var check = MailPostmaster.BuildCheck(Workspace([$"ilk@{Domain}"], measured: accountsMeasured, listsMeasured: listsMeasured), Domain);
        Assert.Equal("postmaster", check.Key);
        Assert.Equal(expected, check.Status);
        Assert.Equal($"postmaster@{Domain}", check.Expected);
    }

    [Fact]
    public void Diagnostics_ForAnotherDomainsWorkspace_IsUnknown_NotOk()
    {
        var ws = Workspace([$"postmaster@{Domain}"]);
        ws.SelectedDomain = "baska.com";
        Assert.Equal("unknown", MailPostmaster.BuildCheck(ws, Domain).Status);
    }

    [Fact]
    public void Diagnostics_WithPostmasterPresent_IsOk()
    {
        Assert.Equal("ok", MailPostmaster.BuildCheck(Workspace([$"ilk@{Domain}"], aliases: [$"postmaster@{Domain}"]), Domain).Status);
    }
}
