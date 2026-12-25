using System.Net;
using EgebisLeadFinder.Configuration;
using EgebisLeadFinder.Data;
using EgebisLeadFinder.Models;
using EgebisLeadFinder.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace EgebisLeadFinder.Tests;

/// <summary>Toplu lead acma: kredi hesabi dogru, onaylanandan fazlasi denenmez, sorun cikinca durur.</summary>
public class BulkRevealTests
{
    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Contact Person(string? apolloId, string? email = null) =>
        new() { Name = "Ayşe Yı***z", ApolloId = apolloId, Email = email };

    [Fact]
    public async Task Hesap_yalnizca_acilmamis_apollo_kisilerini_sayar()
    {
        using var db = Db();
        db.Companies.Add(new Company { Id = 1, Name = "Bir", FitScore = 90, Contacts = { Person("a1"), Person("a2", ""), Person("a3", "x@bir.test"), Person(null) } });
        db.Companies.Add(new Company { Id = 2, Name = "İki", FitScore = 10, Contacts = { Person("b1") } });
        db.Companies.Add(new Company { Id = 3, Name = "Üç" });
        db.Companies.Add(new Company { Id = 4, Name = "Seçilmeyen", Contacts = { Person("d1") } });
        await db.SaveChangesAsync();

        var quote = await new BulkRevealService(db).QuoteAsync(new[] { 1, 2, 3 }, 1, true, default);

        Assert.Equal(3, quote.Credits);
        Assert.Equal(3, quote.Companies);
        Assert.Equal(1, quote.AlreadyOpen);
        Assert.Equal(1, quote.NoApolloId);
        Assert.Equal(1, quote.CompaniesWithoutOpenable);
        Assert.Equal(1, quote.LowFitCompanies);
    }

    [Fact]
    public async Task Kullanicinin_goremedigi_firma_icin_kredi_harcanmaz()
    {
        using var db = Db();
        db.Companies.Add(new Company { Id = 1, Name = "Başkasının", Contacts = { Person("a1") } });
        var run = new SearchRun { Id = 5, UserId = 99 };
        db.SearchRuns.Add(run);
        db.SearchRunCompanies.Add(new SearchRunCompany { SearchRunId = 5, CompanyId = 1 });
        await db.SaveChangesAsync();

        Assert.Equal(0, (await new BulkRevealService(db).QuoteAsync(new[] { 1 }, 7, false, default)).Credits);
        Assert.Equal(1, (await new BulkRevealService(db).QuoteAsync(new[] { 1 }, 99, false, default)).Credits);
    }

    [Fact]
    public async Task Her_kisi_bir_kez_denenir_ve_sonuc_dogru_sayilir()
    {
        var tried = new List<int>();
        var result = await BulkRevealService.RunAsync(new[] { 1, 2, 3 }, id =>
        {
            tried.Add(id);
            return Task.FromResult(new RevealOutcome(id != 2, "mesaj"));
        }, null, default);

        Assert.Equal(new[] { 1, 2, 3 }, tried);
        Assert.Equal(new BulkRevealResult(3, 2, 1, 0, false, null), result);
        Assert.Equal("2 kişinin e-postası açıldı. 1 kişi için e-posta bulunamadı.", result.Summary());
    }

    [Fact]
    public async Task Kredi_bitince_kalan_kisiler_denenmez()
    {
        var calls = 0;
        var result = await BulkRevealService.RunAsync(Enumerable.Range(1, 50).ToList(), _ =>
            Task.FromResult(++calls == 4 ? new RevealOutcome(false, "kredi bitti", true, Stop: true) : new RevealOutcome(true, "")), null, default);

        Assert.Equal(4, calls);
        Assert.Equal(3, result.Opened);
        Assert.Equal(46, result.NotTried);
        Assert.Contains("kredi bitti", result.Summary());
    }

    [Fact]
    public async Task Art_arda_hatada_durur_ama_tek_hatada_devam_eder()
    {
        var calls = 0;
        await BulkRevealService.RunAsync(Enumerable.Range(1, 20).ToList(), _ => { calls++; return Task.FromResult(new RevealOutcome(false, "zaman aşımı", true)); }, null, default);
        Assert.Equal(BulkRevealService.MaxConsecutiveErrors, calls);

        calls = 0;
        await BulkRevealService.RunAsync(Enumerable.Range(1, 20).ToList(), _ => Task.FromResult(new RevealOutcome(++calls % 2 == 0, "", true)), null, default);
        Assert.Equal(20, calls);
    }

    [Fact]
    public async Task Iptal_edilince_kalan_kisiler_icin_kredi_harcanmaz()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var result = await BulkRevealService.RunAsync(new[] { 1, 2, 3, 4 }, _ =>
        {
            if (++calls == 2) cts.Cancel();
            return Task.FromResult(new RevealOutcome(true, ""));
        }, null, cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(2, result.Opened); // istek sirasinda iptal edilen kisi de kaydedilir
        Assert.Equal(2, result.NotTried);
    }

    [Fact]
    public void Ayni_kisi_iki_iste_birden_acilamaz()
    {
        Assert.True(BulkRevealService.TryReserve(new[] { 900001, 900002 }));
        Assert.False(BulkRevealService.TryReserve(new[] { 900003, 900002 }));
        Assert.True(BulkRevealService.TryReserve(new[] { 900003 })); // basarisiz denemede ayrilan birakilir
        BulkRevealService.Release(new[] { 900001, 900002, 900003 });
        Assert.True(BulkRevealService.TryReserve(new[] { 900002 }));
        BulkRevealService.Release(new[] { 900002 });
    }

    [Theory]
    [InlineData(401, "{}", true, true)]
    [InlineData(402, "{}", true, true)]
    [InlineData(429, "{}", true, true)]
    [InlineData(422, "{\"error\":\"You have insufficient credits\"}", true, true)]
    [InlineData(500, "{}", true, false)]
    [InlineData(200, "{\"person\":null}", false, false)]
    [InlineData(200, "{\"person\":{\"email\":\"a@b.test\",\"name\":\"Ayşe Yılmaz\"}}", false, false)]
    public async Task Apollo_cevabi_dogru_siniflanir(int status, string body, bool failure, bool stop)
    {
        var finder = new ApolloPersonEmailFinder(new HttpClient(new Reply(status, body)),
            Options.Create(new ApolloOptions()),
            new FakeSettingsService(new Dictionary<string, string?> { [SettingKeys.ApolloApiKey] = "deneme" }),
            NullLogger<ApolloPersonEmailFinder>.Instance);

        var match = await finder.MatchByIdAsync("a1");

        Assert.Equal(failure, match.IsFailure);
        Assert.Equal(stop, match.Stop);
    }

    private sealed class Reply(int status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
    }
}
