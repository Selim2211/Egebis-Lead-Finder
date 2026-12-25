using System.Text.Json;
using EgebisLeadFinder.Configuration;
using EgebisLeadFinder.Data;
using EgebisLeadFinder.Models;
using EgebisLeadFinder.Services;
using EgebisLeadFinder.Services.Auth;
using EgebisLeadFinder.Services.Progress;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EgebisLeadFinder.Controllers;

public class CompanyController : Controller
{
    private readonly ApplicationDbContext _db;
    private readonly LeadDiscoveryService _discovery;
    private readonly LeadScoringService _scoring;
    private readonly IContactEnrichmentService _enrichment;
    private readonly IPersonEmailFinder _emailFinder;
    private readonly ICompanyResearchService _research;
    private readonly JobProgressStore _progress;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ResearchOptions _researchOptions;
    private readonly ISettingsService _settings;
    private readonly IWebScraperService _scraper;
    private readonly IAiService _ai;
    private readonly IcpService _icp;
    private readonly ILogger<CompanyController> _logger;

    public CompanyController(
        ApplicationDbContext db,
        LeadDiscoveryService discovery,
        LeadScoringService scoring,
        IContactEnrichmentService enrichment,
        IPersonEmailFinder emailFinder,
        ICompanyResearchService research,
        JobProgressStore progress,
        IServiceScopeFactory scopeFactory,
        IOptions<ResearchOptions> researchOptions,
        ISettingsService settings,
        IWebScraperService scraper,
        IAiService ai,
        ILogger<CompanyController> logger,
        IcpService icp)
    {
        _icp = icp;
        _settings = settings;
        _scraper = scraper;
        _ai = ai;
        _db = db;
        _discovery = discovery;
        _scoring = scoring;
        _enrichment = enrichment;
        _emailFinder = emailFinder;
        _research = research;
        _progress = progress;
        _scopeFactory = scopeFactory;
        _researchOptions = researchOptions.Value;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Search(string? industry, CancellationToken ct)
    {
        var model = new CompanySearchViewModel();
        // Sektor raporundan gelindi: Yeni Arama Profili penceresi bu sektorle acilir.
        if (!string.IsNullOrWhiteSpace(industry)) model.Criteria.Industry = industry.Trim()[..Math.Min(industry.Trim().Length, 150)];
        await FillSearchPageAsync(model, ct);
        return View(model);
    }

    /// <summary>
    /// NACE kodu kutusunun bilgi baloncugu: kodun adi, aciklamasi ve arama terimleri (yapay zeka; 30 gun onbellek).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> NaceInfo(string? code, [FromServices] NaceLookupService lookup, CancellationToken ct)
    {
        var info = await lookup.LookupAsync(code, ct);
        Response.Headers.CacheControl = "no-store";
        return Json(new
        {
            ok = info.Ok,
            code = info.Code,
            name = info.Name,
            shortName = info.ShortName,
            products = info.Products,
            description = info.Description,
            division = info.DivisionName is null ? null : $"{info.Code[..2]} · {info.DivisionName}",
            terms = info.SearchTerms,
            official = info.Official,
            basis = info.Basis,
            error = info.Error
        });
    }

    /// <summary>Arama sayfasinin ortak verileri: kayitli profiller + Ayarlar'daki arama limitleri.</summary>
    private async Task FillSearchPageAsync(CompanySearchViewModel model, CancellationToken ct)
    {
        var (maxCompanies, region) = await GetSearchLimitsAsync(ct);
        model.MaxCompanies = maxCompanies;
        model.Region = region;
        model.DefaultCountry = region.Name;
        model.Profiles = await VisibleProfilesAsync(ct);
        model.DefaultProfile = await DefaultProfileAsync(ct);
        model.Criteria.ProfileId ??= model.DefaultProfile?.Id;
    }

    /// <summary>Kullanicinin varsayilan arama profili; secilmediyse veya artik gorunmuyorsa null.</summary>
    private async Task<SearchProfile?> DefaultProfileAsync(CancellationToken ct)
    {
        var me = User.UserId();
        if (me is null) return null;
        var id = await _db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.DefaultSearchProfileId).FirstOrDefaultAsync(ct);
        return id is null ? null : await _db.SearchProfiles.AsNoTracking().VisibleTo(me).FirstOrDefaultAsync(p => p.Id == id, ct);
    }

    /// <summary>Kullanicinin gorebildigi arama sablonlari: kendi sablonlari once, sonra herkese acik olanlar.</summary>
    private Task<List<SearchProfile>> VisibleProfilesAsync(CancellationToken ct)
    {
        var me = User.UserId();
        return _db.SearchProfiles.AsNoTracking()
            .VisibleTo(me)
            .Include(p => p.Owner)
            .OrderByDescending(p => p.OwnerUserId == me)
            .ThenByDescending(p => p.CreatedAt)
            .ToListAsync(ct);
    }

    private async Task<(int MaxCompanies, SearchRegion Region)> GetSearchLimitsAsync(CancellationToken ct)
    {
        var max = int.TryParse(await _settings.GetAsync(SettingKeys.SearchMaxCompanies, ct), out var m) && m > 0
            ? Math.Min(m, SettingKeys.SearchMaxCompaniesUpperLimit)
            : SettingKeys.DefaultSearchMaxCompanies;

        return (max, await GetRegionAsync(_settings, ct));
    }

    /// <summary>
    /// Veritabanindaki ulke adlarini bolge anahtarlarina cevirip sayilari toplar
    /// ("Türkiye" → TR). Taninmayan ulkeler atlanir.
    /// </summary>
    public static Dictionary<string, int> CountryCounts(IEnumerable<(string? Country, int Count)> rows)
    {
        var result = new Dictionary<string, int>();

        foreach (var (country, count) in rows)
        {
            var region = SearchRegions.ByCountry(country);
            if (region is null) continue;

            result[region.Key] = result.GetValueOrDefault(region.Key) + count;
        }

        return result;
    }

    /// <summary>Ayarlar'da secili arama bolgesi; secim yoksa Türkiye.</summary>
    public static async Task<SearchRegion> GetRegionAsync(ISettingsService settings, CancellationToken ct)
    {
        var key = await settings.GetAsync(SettingKeys.SearchRegion, ct);
        if (SearchRegions.IsKnown(key)) return SearchRegions.Get(key);

        // Eski kurulumlarda yalnizca ulke adi kayitliydi.
        var country = await settings.GetAsync(SettingKeys.SearchDefaultCountry, ct);
        return SearchRegions.ByCountry(country) ?? SearchRegions.Default;
    }

    /// <summary>
    /// Aramanin kriterlerini kurar. Sektor, NACE, ulke, il ve firma sayisi yalnizca secilen Arama Profili'nden
    /// gelir; profil secilmeden arama baslamaz. Firma adiyla arama varsayilan profilin ulkesinde yapilir.
    /// </summary>
    private async Task<string?> PrepareCriteriaAsync(CompanySearchViewModel model, CancellationToken ct)
    {
        var c = model.Criteria;
        var (maxCompanies, defaultRegion) = await GetSearchLimitsAsync(ct);
        c.SmartSearch = true;

        if (model.SubmitMode == CompanySearchViewModel.ModeCompany)
        {
            if (string.IsNullOrWhiteSpace(c.CompanyName))
                return "Aranacak firma adını yazın.";

            var fallback = await DefaultProfileAsync(ct);
            if (fallback is null)
                return "Firma adıyla aramak için önce Arama Profilleri ekranından varsayılan profil seçin.";

            ApplyRegion(model, ProfileRegion(fallback, defaultRegion));
            c.CompanyName = c.CompanyName.Trim();
            c.Industry = string.Empty;
            c.City = null;
            c.ProfileName = null;
            c.ProfileId = null;
            c.NaceCode = null;
            c.NaceProducts = null;
            c.MaxCompanies = CompanySearchViewModel.NameSearchMaxResults;
            return null;
        }

        c.CompanyName = null;
        if (c.ProfileId is not int profileId)
            return "Aramayı başlatmak için bir Arama Profili seçin.";

        var profile = await _db.SearchProfiles.AsNoTracking().VisibleTo(User.UserId()).FirstOrDefaultAsync(p => p.Id == profileId, ct);
        if (profile is null)
            return "Seçilen arama profili bulunamadı; listeden başka bir profil seçin.";

        ApplyRegion(model, ProfileRegion(profile, defaultRegion));
        // Çok ülkeli profil: ülkeler sırayla taranır (LeadDiscoveryService), il/bölge kullanılmaz.
        c.RegionKeys = SearchRegions.ParseKeys(profile.RegionKeys).Count > 1 ? profile.RegionKeys : null;
        c.Industry = profile.Industry ?? string.Empty;
        c.NaceCode = profile.NaceCode;
        c.NaceProducts = profile.NaceProducts;
        c.City = c.RegionKeys is not null || string.IsNullOrWhiteSpace(profile.City) ? null : profile.City;
        c.MaxCompanies = profile.MaxCompanies is > 0
            ? Math.Min(profile.MaxCompanies.Value, SettingKeys.SearchMaxCompaniesUpperLimit)
            : maxCompanies;
        model.SelectedProfile = profile;

        return await ResolveNaceAsync(c, ct);
    }

    private static SearchRegion ProfileRegion(SearchProfile p, SearchRegion fallback)
    {
        var key = p.RegionKey ?? SearchRegions.ByCountry(p.Country)?.Key;
        return SearchRegions.IsKnown(key) ? SearchRegions.Get(key) : fallback;
    }

    private static void ApplyRegion(CompanySearchViewModel model, SearchRegion region)
    {
        model.Criteria.Country = region.Country;
        model.Criteria.RegionKey = region.Key;
        model.Region = region;
        model.DefaultCountry = region.Name;
    }

    /// <summary>NACE kodu gecerliyse urunleri ve yapay zeka baglamini cozer; sektor bossa kodun adi sektor olur.</summary>
    private async Task<string?> ResolveNaceAsync(SearchCriteria c, CancellationToken ct)
    {
        c.ProductList.Clear();
        c.NaceContext = null;
        if (!string.IsNullOrWhiteSpace(c.NaceCode))
        {
            var info = await HttpContext.RequestServices.GetRequiredService<NaceLookupService>().LookupAsync(c.NaceCode, ct);
            if (!info.Ok) return info.Error;

            c.NaceCode = info.Code;
            c.ProductList = NaceProducts.Resolve(c.NaceProducts, info.Products.Count > 0 ? info.Products : info.SearchTerms);
            c.NaceProducts = string.Join(", ", c.ProductList);
            c.NaceContext = string.IsNullOrWhiteSpace(info.Description)
                ? $"NACE {info.Code}: {info.Name}"
                : $"NACE {info.Code}: {info.Name} — {info.Description}";
            if (string.IsNullOrWhiteSpace(c.Industry))
            {
                var sector = info.ShortName ?? info.Name ?? c.NaceCode;
                c.Industry = sector.Length > 150 ? sector[..150] : sector;
            }
        }
        else
        {
            c.NaceCode = null;
            c.NaceProducts = null;
        }

        if (string.IsNullOrWhiteSpace(c.Industry))
            return "Sektör alanı ya da NACE kodu zorunludur.";

        c.Industry = c.Industry.Trim();
        return null;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Search(CompanySearchViewModel model, CancellationToken ct)
    {
        // Sayfa verileri doldurulurken varsayilan profil secili gelir; ama arama icin profil acikca secilmis olmalidir.
        var postedProfileId = model.Criteria.ProfileId;
        await FillSearchPageAsync(model, ct);
        model.Criteria.ProfileId = postedProfileId;

        var error = await PrepareCriteriaAsync(model, ct);
        if (error is not null)
        {
            model.Error = error;
            return View(model);
        }

        var runs = HttpContext.RequestServices.GetRequiredService<SearchRunService>();
        SearchRun? run = null;
        using var usage = UsageScope.Begin();
        try
        {
            var profile = model.SelectedProfile;
            run = await runs.StartAsync(model.Criteria, profile, User.UserId(), ct);
            model.Result = await _discovery.RunAsync(model.Criteria, ct);
            model.Result.RunId = run.Id;
            model.Result.SerperCredits = usage.SerperCredits;
            model.Result.AiCalls = usage.AiCalls;
            if (profile is not null)
            {
                model.Result.ProfileId = profile.Id;
                model.Result.ProfileName = profile.Name;
            }
            await runs.CompleteAsync(run.Id, model.Result, ct);
            model.FavoriteIds = await HttpContext.RequestServices.GetRequiredService<FavoriteService>()
                .FavoriteIdsAsync(User.UserId(), model.Result.Companies.Select(c => c.Id), ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Firma araması başarısız.");
            if (run is not null) await runs.FailAsync(run.Id, ex.Message, CancellationToken.None, usage);
            model.Error = ex.Message;
        }

        return View(model);
    }

    /// <summary>
    /// Criteria.ProfileName doluysa ayni isimli profili kriterlerle gunceller, yoksa
    /// olusturur. Olusturma tarihi (CreatedAt) ilk kayitta sabitlenir. Ad bossa null.
    /// </summary>
    private async Task<SearchProfile?> SaveProfileAsync(SearchCriteria criteria, int? maxCompanies, CancellationToken ct)
    {
        var name = criteria.ProfileName?.Trim();
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (name.Length > 150) name = name[..150].TrimEnd();

        var me = User.UserId();
        var isAdmin = User.IsAdmin();

        // Duzenleme: kullanicinin duzenleyebildigi ayni Id'li kayit bulunursa yeniden adlandirma dahil
        // uzerine yazilir. Yeni ad kullanicinin baska bir sablonunda varsa o sablon guncellenir.
        SearchProfile? profile = null;
        if (criteria.ProfileId is int editId)
        {
            profile = await _db.SearchProfiles.FirstOrDefaultAsync(p => p.Id == editId, ct);

            // Baskasinin herkese acik sablonu: aynen kullaniliyorsa ona baglanir (sablon degismez,
            // sonuclar yine kisiye ozel); kriter veya ad degistiyse kullanicinin kendi kopyasi olusur.
            if (profile is not null && !profile.CanEdit(me, isAdmin))
            {
                if (profile.IsVisibleTo(me) && profile.Name == name && profile.MaxCompanies == maxCompanies && SameCriteria(profile, criteria))
                    return profile;
                profile = null;
            }

            if (profile is not null
                && await _db.SearchProfiles.AnyAsync(p => p.Name == name && p.OwnerUserId == profile.OwnerUserId && p.Id != editId, ct))
                profile = null;
            if (profile is not null) profile.Name = name;
        }

        profile ??= await _db.SearchProfiles.FirstOrDefaultAsync(p => p.Name == name && p.OwnerUserId == me, ct);
        if (profile is null)
        {
            profile = new SearchProfile { Name = name, OwnerUserId = me };
            _db.SearchProfiles.Add(profile);
        }

        profile.Industry = criteria.Industry;
        profile.NaceCode = criteria.NaceCode;
        profile.NaceProducts = criteria.NaceProducts;
        profile.City = criteria.City;
        profile.Country = criteria.Country;
        profile.RegionKey = criteria.RegionKey;
        profile.RegionKeys = criteria.RegionKeys;
        profile.MaxCompanies = maxCompanies;
        profile.IsPublic = criteria.ProfilePublic;

        await _db.SaveChangesAsync(ct);
        return profile;
    }

    private static bool SameCriteria(SearchProfile p, SearchCriteria c) =>
        string.Equals(p.Industry?.Trim(), c.Industry?.Trim(), StringComparison.OrdinalIgnoreCase)
        && string.Equals(p.NaceCode ?? "", c.NaceCode ?? "", StringComparison.OrdinalIgnoreCase)
        && string.Equals(p.NaceProducts ?? "", c.NaceProducts ?? "", StringComparison.OrdinalIgnoreCase)
        && string.Equals(p.City ?? "", c.City ?? "", StringComparison.OrdinalIgnoreCase)
        && string.Equals(p.RegionKey ?? SearchRegions.ByCountry(p.Country)?.Key, c.RegionKey, StringComparison.OrdinalIgnoreCase)
        && string.Equals(p.RegionKeys ?? "", c.RegionKeys ?? "", StringComparison.OrdinalIgnoreCase);

    private async Task TryFailRunAsync(SearchRunService runs, int runId, string error, UsageScope usage)
    {
        try { await runs.FailAsync(runId, error, CancellationToken.None, usage); }
        catch (Exception ex) { _logger.LogError(ex, "Arama kaydı hataya çevrilemedi (arama #{Run}).", runId); }
    }

    /// <summary>Arama Profili penceresindeki "Kaydet": profili olusturur veya gunceller, arama yapmaz.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveProfile([FromForm] CompanySearchViewModel model, CancellationToken ct)
    {
        var c = model.Criteria;
        if (string.IsNullOrWhiteSpace(c.ProfileName))
            return BadRequest(new { error = "Arama profili için bir ad girin." });

        var (_, defaultRegion) = await GetSearchLimitsAsync(ct);
        // Kıtadan birden çok ülke seçilebilir: ilk ülke ana ülke olur, il/bölge yalnızca tek ülkede saklanır.
        var countries = SearchRegions.ParseKeys(c.RegionKeys);
        if (countries.Count > SearchRegions.MaxCountriesPerSearch)
            return BadRequest(new { error = $"Tek profilde en fazla {SearchRegions.MaxCountriesPerSearch} ülke seçilebilir (her ülke ayrı aranır)." });
        var primary = countries.Count > 0 ? countries[0] : SearchRegions.IsKnown(c.RegionKey) ? SearchRegions.Get(c.RegionKey) : defaultRegion;
        ApplyRegion(model, primary);
        c.RegionKeys = countries.Count > 1 ? string.Join(",", countries.Select(r => r.Key)) : null;
        c.City = c.RegionKeys is not null || string.IsNullOrWhiteSpace(c.City) ? null : c.City.Trim();

        var error = await ResolveNaceAsync(c, ct);
        if (error is not null)
            return BadRequest(new { error });

        var max = model.MaxCompaniesOverride is > 0
            ? Math.Min(model.MaxCompaniesOverride.Value, SettingKeys.SearchMaxCompaniesUpperLimit)
            : (int?)null;
        var profile = (await SaveProfileAsync(c, max, ct))!;
        AuditActionFilter.SetAuditSummary(HttpContext, $"Arama profili kaydedildi: {profile.Name}");
        return Json(SearchProfileDto.From(profile, User.UserId(), User.IsAdmin()));
    }

    /// <summary>Sablonu herkese acar veya kisiye ozel yapar (yalnizca sahibi). Arama sonuclari hic paylasilmaz.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetProfileVisibility(int profileId, bool isPublic, string? returnUrl, CancellationToken ct)
    {
        var profile = await _db.SearchProfiles.FirstOrDefaultAsync(p => p.Id == profileId, ct);
        if (profile is null || !profile.IsVisibleTo(User.UserId())) return NotFound();
        if (!profile.CanEdit(User.UserId(), User.IsAdmin())) return Forbid();

        profile.IsPublic = isPublic;
        await _db.SaveChangesAsync(ct);
        AuditActionFilter.SetAuditSummary(HttpContext,
            $"Arama şablonu {(isPublic ? "herkese açıldı" : "kişiye özel yapıldı")}: {profile.Name}");

        if (WantsJson()) return Json(new { ok = true, isPublic });
        TempData["SettingsSaved"] = isPublic
            ? $"\"{profile.Name}\" şablonu artık tüm kullanıcılara açık (arama sonuçlarınız paylaşılmaz)."
            : $"\"{profile.Name}\" şablonu artık yalnızca size özel.";
        return RedirectToLocal(returnUrl);
    }

    // ============ İlerleme göstergeli (arka planda çalışan) firma araması ============

    /// <summary>
    /// Aramayi arka planda baslatir ve bir is kimligi doner. Tarayici bu kimlikle
    /// <see cref="JobStatus"/>'u yoklayarak yuzde ilerlemeyi gosterir. JavaScript
    /// kapaliysa form dogrudan <see cref="Search"/> POST'una duser (kademeli iyilestirme).
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StartSearch([FromForm] CompanySearchViewModel model, CancellationToken ct)
    {
        var error = await PrepareCriteriaAsync(model, ct);
        if (error is not null)
            return BadRequest(new { error });

        var profile = model.SelectedProfile;

        // Profil tanimli ama puanlama anahtar kelimeleri yoksa (eski profil) yapay zeka bir kez uretir; hata aramayi engellemez.
        try { await HttpContext.RequestServices.GetRequiredService<ProfileSignalService>().EnsureAsync(User.Identity?.Name, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Puanlama anahtar kelimeleri üretilemedi."); }

        var job = _progress.Create();
        var criteria = model.Criteria;
        var resultUrl = Url.Action(nameof(SearchResult), new { jobId = job.Id })!;
        var describe = DescribeSearch(criteria, profile?.Name);
        var actor = AuditActor.From(HttpContext);
        AuditActionFilter.SetAuditSummary(HttpContext, $"Arama başlatıldı: {describe}");
        var audit = HttpContext.RequestServices.GetRequiredService<IAuditLogger>();
        var run = await HttpContext.RequestServices.GetRequiredService<SearchRunService>()
            .StartAsync(criteria, profile, User.UserId(), ct);

        _ = Task.Run(async () =>
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var discovery = scope.ServiceProvider.GetRequiredService<LeadDiscoveryService>();
            var runs = scope.ServiceProvider.GetRequiredService<SearchRunService>();
            var reporter = new Progress<JobStep>(s => _progress.Report(job.Id, s.Percent, s.Stage, s.Detail));
            using var usage = UsageScope.Begin();

            try
            {
                var result = await discovery.RunAsync(criteria, job.Token, reporter);
                result.SerperCredits = usage.SerperCredits;
                result.AiCalls = usage.AiCalls;
                result.RunId = run.Id;
                result.Criteria = criteria;
                if (profile is not null)
                {
                    result.ProfileId = profile.Id;
                    result.ProfileName = profile.Name;
                }

                // Sonuc sayfasi acilmadan once firmalar aramaya (ve profile) baglanir.
                await runs.CompleteAsync(run.Id, result);

                if (result.Cancelled)
                    _progress.MarkCancelled(job.Id, resultUrl, result, $"{result.Processed} firma kaydedildi");
                else
                    _progress.Complete(job.Id, resultUrl, result);

                await audit.LogAsync(result.Cancelled ? "search.cancelled" : "search.finished",
                    $"{(result.Cancelled ? "Arama iptal edildi" : "Arama tamamlandı")}: {describe} — {result.FoundBySearch} bulundu, " +
                    $"{result.Processed} yeni, {result.AlreadyKnown} zaten kayıtlı" +
                    (result.PreFiltered.Count > 0 ? $", {result.PreFiltered.Count} ön elemede elendi" : "") +
                    (result.AbortReason is null ? "" : $" — yarıda kaldı: {result.AbortReason}"),
                    success: result.AbortReason is null, actor: actor);
            }
            catch (MissingApiKeyException ex)
            {
                _progress.Fail(job.Id, ex.Message);
                await TryFailRunAsync(runs, run.Id, ex.Message, usage);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Firma araması başarısız (arka plan).");
                // Ilerleme once "hata" olur: veritabani kaydi basarisiz olsa bile tarayici sonsuza dek beklemez.
                _progress.Fail(job.Id, ex.Message);
                await TryFailRunAsync(runs, run.Id, ex.Message, usage);
            }
        });

        return Json(new { jobId = job.Id, progressUrl = Url.Action(nameof(JobStatus), new { jobId = job.Id }) });
    }

    /// <summary>
    /// Calisan arka plan isini iptal eder (arama, firma analizi, NACE doldurma). Is o ana kadar
    /// yaptigini kaydedip biter; tarayici durum yoklamasinda "cancelled" gorur.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult CancelJob(string jobId)
    {
        var job = _progress.Get(jobId);
        if (job is null)
            return NotFound(new { error = "İş bulunamadı veya süresi doldu." });

        _progress.Cancel(jobId);
        return Json(new { ok = true });
    }

    /// <summary>Bir arka plan isinin anlik durumu (yuzde, asama, hata, sonuc adresi).</summary>
    [HttpGet]
    public IActionResult JobStatus(string jobId)
    {
        var job = _progress.Get(jobId);
        if (job is null)
            return NotFound(new { error = "İş bulunamadı veya süresi doldu." });

        return Json(new
        {
            percent = job.Percent,
            stage = job.Stage,
            detail = job.Detail,
            state = job.State.ToString().ToLowerInvariant(),
            error = job.Error,
            resultUrl = job.ResultUrl
        });
    }

    /// <summary>Tamamlanan aramanin sonuc ozetini gosterir (Search görünümü yeniden kullanılır).</summary>
    [HttpGet]
    public async Task<IActionResult> SearchResult(string jobId, CancellationToken ct)
    {
        var job = _progress.Get(jobId);
        if (job?.Payload is not DiscoveryResult result)
            return RedirectToAction(nameof(Search));

        // Sonuc sayfasinda form aramanin kriterleriyle dolar (sektor, NACE kodu ve secilen urunler korunur).
        var model = new CompanySearchViewModel { Result = result, Criteria = result.Criteria ?? new SearchCriteria() };
        await FillSearchPageAsync(model, ct);
        model.FavoriteIds = await HttpContext.RequestServices.GetRequiredService<FavoriteService>()
            .FavoriteIdsAsync(User.UserId(), result.Companies.Select(c => c.Id), ct);
        return View(nameof(Search), model);
    }

    /// <summary>Bu sure icinde tekrar arastirma istegi atlanir (kredi korumasi).</summary>
    private const int ResearchCacheHours = 24;

    /// <summary>Ön araştırma + finansal analizi arka planda baslatir; is kimligi doner.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StartResearch(int id, bool force, CancellationToken ct)
    {
        var company = await _db.Companies.AsNoTracking()
            .Select(c => new { c.Id, c.RatedAt })
            .FirstOrDefaultAsync(c => c.Id == id, ct);

        if (company is null) return NotFound();

        // Ayni firmayi gun icinde tekrar arastirmak Serper kredisi + AI cagrisi
        // harcar; kullanici bilerek "zorla" demedikce mevcut sonuc korunur.
        if (!force && company.RatedAt is not null
            && company.RatedAt > DateTime.UtcNow.AddHours(-ResearchCacheHours))
        {
            TempData["ResearchInfo"] =
                $"Bu firma {company.RatedAt.Value.ToLocalTime():dd.MM.yyyy HH:mm} tarihinde araştırıldı; " +
                "mevcut sonuç gösteriliyor. Yenilemek için \"Yeniden araştır (zorla)\" seçeneğini kullanın.";

            return Json(new { skipped = true, resultUrl = Url.Action(nameof(Details), new { id }) });
        }

        var job = _progress.Create();
        var resultUrl = Url.Action(nameof(Details), new { id })!;

        _ = Task.Run(async () =>
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var research = scope.ServiceProvider.GetRequiredService<ICompanyResearchService>();
            var reporter = new Progress<JobStep>(s => _progress.Report(job.Id, s.Percent, s.Stage, s.Detail));

            try
            {
                var company = await db.Companies.FirstAsync(c => c.Id == id);
                var result = await research.ResearchAsync(company, job.Token, reporter);

                if (!result.Success)
                {
                    _progress.Fail(job.Id, result.Error ?? "Ön araştırma tamamlanamadı.");
                    return;
                }

                company.RatingJson = result.RawJson;
                company.RatingSignal = result.Evaluation!.Signal.ToString();
                company.RatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();

                _progress.Complete(job.Id, resultUrl);
            }
            catch (OperationCanceledException) when (job.CancelRequested)
            {
                _progress.MarkCancelled(job.Id, resultUrl, detail: "Firma analizi iptal edildi, önceki analiz korundu.");
            }
            catch (MissingApiKeyException ex)
            {
                _progress.Fail(job.Id, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ön araştırma başarısız (arka plan): {CompanyId}", id);
                _progress.Fail(job.Id, $"Ön araştırma başarısız: {ex.Message}");
            }
        });

        return Json(new { jobId = job.Id, progressUrl = Url.Action(nameof(JobStatus), new { jobId = job.Id }) });
    }

    [HttpGet]
    public async Task<IActionResult> Index(string? search, int minScore = 0, bool onlyWithoutLead = false,
        int? profileId = null, string? stage = null, string? signal = null, string? sort = null,
        [FromQuery(Name = "region")] string[]? regions = null, [FromQuery(Name = "city")] string[]? cities = null,
        [FromQuery(Name = "country")] string[]? countries = null, string? nace = null, bool icp = false,
        int page = 1, string? run = null, bool notEvaluated = false, bool fav = false,
        CancellationToken ct = default)
    {
        // Liste puan/uygunluk gosterir: yeniden analizden sonra "geri" ya da yenileme eski kopyayi gostermesin.
        Response.Headers.CacheControl = "no-store";
        var geo = GeoFilter.From(regions, cities, countries);
        if (signal is not ("guclu" or "incelenmeli" or "riskli" or "none")) signal = null;
        sort = CompanySort.Options.Any(o => o.Key == sort) ? sort! : CompanySort.Default;
        nace = NaceCatalog.DivisionCode(nace);
        // Favoriler suzgeci tum (gorunen) firmalar uzerinde calisir: cipteki sayi = listedeki firma.
        var runId = await ResolveRunAsync(fav ? "all" : run, profileId, ct);
        var query = await FilterCompaniesAsync(search, minScore, onlyWithoutLead, profileId, stage, signal, geo, nace, icp, ct,
            runId, notEvaluated, fav);
        var ordered = OrderCompanies(query, sort);

        // Asama, ICP ve "incelenemedi" sayilari tek sorguda: secili aramanin icinden (secili degilse gorunen tum firmalar).
        var counts = await ScopeToRun(_db.Companies.AsNoTracking(), runId)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                All = g.Count(),
                Contacted = g.Count(c => c.ContactedAt != null),
                Mailed = g.Count(c => c.EmailSentAt != null),
                Project = g.Count(c => c.ProjectStartedAt != null),
                Untouched = g.Count(c => c.ContactedAt == null && c.EmailSentAt == null && c.ProjectStartedAt == null),
                Icp = g.Count(c => c.IcpMatch),
                NotEvaluated = g.Count(c => c.EvaluationStatus == EvaluationStatus.NotEvaluated)
            })
            .FirstOrDefaultAsync(ct);
        var me = User.UserId();
        var isAdmin = User.IsAdmin();

        var total = await query.CountAsync(ct);
        page = PagerModel.Clamp(page, total);

        // Il/ulke secimindeki sayilar: diger filtrelerden bagimsiz, tum firmalar uzerinden.
        // Bu sayilar her sayfa acilisinda yeniden hesaplaniyordu; kullanici basina 30 sn onbellekte tutulur
        // (yavas sunucuda sayfa basina 4 veritabani gidis-donusu az).
        geo.CityCounts = await FacetAsync("city", () => VisibleCompanies()
            .Where(c => c.City != null)
            .GroupBy(c => c.City!)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct));

        var countryRows = await FacetAsync("country", () => VisibleCompanies()
            .Where(c => c.Country != null)
            .GroupBy(c => c.Country!)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(ct));

        geo.CountryCounts = CountryCounts(countryRows.Select(r => ((string?)r.Key, r.Count)));

        var runs = HttpContext.RequestServices.GetRequiredService<SearchRunService>();
        var model = new CompanyListViewModel
        {
            Runs = await runs.RecentAsync(me, isAdmin, 30, ct),
            AllCount = runId is null ? counts?.All ?? 0 : await VisibleCompanies().CountAsync(ct),
            RunId = runId,
            NotEvaluated = notEvaluated,
            NotEvaluatedCount = counts?.NotEvaluated ?? 0,
            // Havuz sayilari yalnizca yoneticinin "Tumunu sil" onayinda kullanilir.
            Pool = isAdmin ? await FacetAsync("pool", () => PoolCountsAsync(ct)) : null,
            Search = search,
            MinScore = minScore,
            OnlyWithoutLead = onlyWithoutLead,
            ProfileId = profileId,
            Stage = stage,
            Signal = signal,
            Nace = nace,
            Icp = icp,
            NaceCounts = await FacetAsync("nace", () => VisibleCompanies()
                .Where(c => c.NaceCode != null)
                .GroupBy(c => c.NaceCode!.Substring(0, 2))
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, ct)),
            IcpCount = counts?.Icp ?? 0,
            Sort = sort,
            Geo = geo,
            Pager = new PagerModel { Page = page, TotalItems = total },
            Profiles = await VisibleProfilesAsync(ct),
            Companies = await ordered
                .ThenBy(c => c.Id)
                .Skip((page - 1) * PagerModel.DefaultPageSize)
                .Take(PagerModel.DefaultPageSize)
                .Include(c => c.Contacts)
                .Include(c => c.Leads)
                .AsSplitQuery()
                .ToListAsync(ct)
        };

        var favorites = HttpContext.RequestServices.GetRequiredService<FavoriteService>();
        model.Favorites = fav;
        model.FavoriteIds = await favorites.FavoriteIdsAsync(me, model.Companies.Select(c => c.Id), ct);
        var watchPageIds = model.Companies.Select(c => c.Id).ToList();
        model.WatchedIds = (await _db.CompanyWatches.AsNoTracking()
            .Where(w => w.UserId == me && watchPageIds.Contains(w.CompanyId)).Select(w => w.CompanyId).ToListAsync(ct)).ToHashSet();
        // Kendi favorileri her zaman gorunur firmalardandir (bkz. CompanyVisibility).
        model.FavoriteCount = await _db.FavoriteCompanies.CountAsync(f => f.UserId == me, ct);

        if (runId is int rid)
        {
            model.SelectedRun = model.Runs.FirstOrDefault(r => r.Id == rid)
                ?? await _db.SearchRuns.AsNoTracking().Include(r => r.User).FirstOrDefaultAsync(r => r.Id == rid, ct);
            var pageIds = model.Companies.Select(c => c.Id).ToList();
            model.RunNewIds = (await _db.SearchRunCompanies.AsNoTracking()
                .Where(x => x.SearchRunId == rid && x.IsNew && pageIds.Contains(x.CompanyId))
                .Select(x => x.CompanyId).ToListAsync(ct)).ToHashSet();
        }

        if (counts is not null)
        {
            model.StageCounts[""] = counts.All;
            model.StageCounts[CompanyStage.Contacted] = counts.Contacted;
            model.StageCounts[CompanyStage.Mailed] = counts.Mailed;
            model.StageCounts[CompanyStage.Project] = counts.Project;
            model.StageCounts[CompanyStage.Untouched] = counts.Untouched;
        }

        return View(model);
    }

    /// <summary>Firmalar listesindeki filtrelerle tek sayfalik Excel (her firma tek satir, kisileri hucrede alt alta) veya CSV indirir.</summary>
    [HttpGet]
    public async Task<IActionResult> Export(string format, string? search, int minScore = 0, bool onlyWithoutLead = false,
        int? profileId = null, string? stage = null, string? signal = null, string? sort = null,
        [FromQuery(Name = "region")] string[]? regions = null, [FromQuery(Name = "city")] string[]? cities = null,
        [FromQuery(Name = "country")] string[]? countries = null, string? nace = null, bool icp = false,
        string? run = null, bool notEvaluated = false, bool fav = false, CancellationToken ct = default)
    {
        var geo = GeoFilter.From(regions, cities, countries);
        var runId = await ResolveRunAsync(fav ? "all" : run, profileId, ct);
        if (signal is not ("guclu" or "incelenmeli" or "riskli" or "none")) signal = null;
        sort = CompanySort.Options.Any(o => o.Key == sort) ? sort! : CompanySort.Default;

        var query = await FilterCompaniesAsync(search, minScore, onlyWithoutLead, profileId, stage, signal, geo,
            NaceCatalog.DivisionCode(nace), icp, ct, runId, notEvaluated, fav);
        var companies = await OrderCompanies(query, sort).ThenBy(c => c.Id)
            .Take(ExportService.MaxRows)
            .Include(c => c.Contacts)
            .Include(c => c.Leads)
            .AsSplitQuery()
            .ToListAsync(ct);

        var tables = ExportService.CompanyTables(companies);
        var stamp = DateTime.Now.ToString("yyyy-MM-dd-HHmm");

        return format == "csv"
            ? File(ExportService.ToCsv(tables[0]), "text/csv; charset=utf-8", $"firmalar-{stamp}.csv")
            : File(ExportService.ToXlsx(tables),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"firmalar-{stamp}.xlsx");
    }

    /// <summary>
    /// Hangi aramanin sonuclari gosterilecek? run=all: tum firmalar (havuz), run=5: o arama,
    /// parametre yoksa kullanicinin son aramasi. Profil filtresi secildiyse varsayilan arama uygulanmaz.
    /// </summary>
    private async Task<int?> ResolveRunAsync(string? run, int? profileId, CancellationToken ct)
    {
        if (string.Equals(run, "all", StringComparison.OrdinalIgnoreCase)) return null;
        var runs = HttpContext.RequestServices.GetRequiredService<SearchRunService>();
        // Baskasinin aramasi istenirse (sonuclar kisiye ozel) kullanicinin kendi varsayilanina donulur.
        if (int.TryParse(run, out var id) && id > 0 && await runs.CanViewAsync(id, User.UserId(), User.IsAdmin(), ct)) return id;
        if (profileId is > 0) return null;
        return await runs.DefaultRunIdAsync(User.UserId(), ct);
    }

    /// <summary>"Tum firmalar": kullanicinin gorebildigi firmalar (bkz. CompanyVisibility).</summary>
    private IQueryable<Company> VisibleCompanies() => ScopeToRun(_db.Companies.AsNoTracking(), null);

    /// <summary>Secili aramanin firmalari; arama secili degilse kullanicinin gorebildigi tum firmalar.</summary>
    private IQueryable<Company> ScopeToRun(IQueryable<Company> query, int? runId)
    {
        // Black List'e alinan firmalar listelerde gorunmez (kayit silinmez; listeden cikarilinca geri gelir).
        var hidden = _blacklistedIds;
        if (hidden is { Count: > 0 }) query = query.Where(c => !hidden.Contains(c.Id));

        if (runId is int id)
            return query.Where(c => _db.SearchRunCompanies.Any(x => x.SearchRunId == id && x.CompanyId == c.Id));
        return query.VisibleTo(_db, User.UserId(), User.IsAdmin());
    }

    /// <summary>Bu istekte hesaplanan, Black List'e uyan firma numaralari (null = henuz hesaplanmadi).</summary>
    private List<int>? _blacklistedIds;

    /// <summary>
    /// Black List'teki alan adi veya firma adina uyan firmalarin numaralari. Eslesme aramadakiyle aynidir
    /// (<see cref="SearchBlacklist.Matches"/>); bellekte yapilir, cunku ad eslesmesi Turkce normallestirme gerektirir.
    /// </summary>
    private async Task EnsureBlacklistedIdsAsync(CancellationToken ct)
    {
        if (_blacklistedIds is not null) return;
        var blacklist = SearchBlacklist.Parse(await _settings.GetAsync(SettingKeys.ExtraBlockedDomains, ct));
        if (blacklist.IsEmpty) { _blacklistedIds = new List<int>(); return; }

        var rows = await _db.Companies.AsNoTracking().Select(c => new { c.Id, c.Name, c.Domain }).ToListAsync(ct);
        _blacklistedIds = rows.Where(c => blacklist.Matches(c.Domain, c.Name)).Select(c => c.Id).ToList();
    }

    /// <summary>Firmalar listesi ve disa aktarim ayni suzgeci kullanir: ekranda ne varsa o iner.</summary>
    private async Task<IQueryable<Company>> FilterCompaniesAsync(string? search, int minScore, bool onlyWithoutLead,
        int? profileId, string? stage, string? signal, GeoFilter geo, string? nace, bool icp, CancellationToken ct,
        int? runId = null, bool notEvaluated = false, bool favorites = false)
    {
        await EnsureBlacklistedIdsAsync(ct);
        var query = ScopeToRun(_db.Companies.AsNoTracking(), runId).Where(c => c.Score >= minScore);

        if (favorites)
        {
            var me = User.UserId();
            query = query.Where(c => _db.FavoriteCompanies.Any(f => f.UserId == me && f.CompanyId == c.Id));
        }


        if (notEvaluated) query = query.Where(c => c.EvaluationStatus == EvaluationStatus.NotEvaluated);

        if (nace is not null) query = query.Where(c => c.NaceCode != null && c.NaceCode.StartsWith(nace));
        if (icp) query = query.Where(c => c.IcpMatch);

        if (geo.Countries.Count > 0)
        {
            var names = geo.CountryNames();
            query = query.Where(c => c.Country != null && names.Contains(c.Country));
        }

        if (geo.Regions.Count > 0 || geo.Cities.Count > 0)
        {
            var geoCities = geo.EffectiveCities();
            query = query.Where(c => c.City != null && geoCities.Contains(c.City));
        }

        query = signal switch
        {
            "guclu" => query.Where(c => c.RatingSignal == "Guclu"),
            "incelenmeli" => query.Where(c => c.RatingSignal == "Incelenmeli"),
            "riskli" => query.Where(c => c.RatingSignal == "Riskli"),
            "none" => query.Where(c => c.RatingSignal == null || c.RatingSignal == "Bilinmiyor"),
            _ => query
        };

        query = stage switch
        {
            CompanyStage.Contacted => query.Where(c => c.ContactedAt != null),
            CompanyStage.Mailed => query.Where(c => c.EmailSentAt != null),
            CompanyStage.Project => query.Where(c => c.ProjectStartedAt != null),
            CompanyStage.Untouched => query.Where(c =>
                c.ContactedAt == null && c.EmailSentAt == null && c.ProjectStartedAt == null),
            _ => query
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = $"%{search}%";
            query = query.Where(c =>
                EF.Functions.ILike(c.Name, term) ||
                (c.Industry != null && EF.Functions.ILike(c.Industry, term)) ||
                (c.Domain != null && EF.Functions.ILike(c.Domain, term)));
        }

        if (onlyWithoutLead)
            query = query.Where(c => !c.Leads.Any());

        if (profileId is > 0)
        {
            // Sablon herkese acik olsa da sonuclar kisiye ozel: yalnizca kendi baglari (+ eski sahipsiz baglar).
            var me = User.UserId();
            var companyIds = await _db.CompanySearchProfiles
                .Where(x => x.SearchProfileId == profileId && (x.UserId == me || x.UserId == null))
                .Select(x => x.CompanyId)
                .ToListAsync(ct);
            query = query.Where(c => companyIds.Contains(c.Id));
        }

        return query;
    }

    private static IOrderedQueryable<Company> OrderCompanies(IQueryable<Company> query, string sort)
    {
        return sort switch
        {
            "score_asc" => query.OrderBy(c => c.Score).ThenBy(c => c.Name),
            "newest" => query.OrderByDescending(c => c.CreatedAt),
            "oldest" => query.OrderBy(c => c.CreatedAt),
            "name" => query.OrderBy(c => c.Name),
            "name_desc" => query.OrderByDescending(c => c.Name),
            "contacts" => query.OrderByDescending(c => c.Contacts.Count).ThenByDescending(c => c.Score),
            "city" => query.OrderBy(c => c.City == null).ThenBy(c => c.City).ThenByDescending(c => c.Score),
            _ => query.OrderByDescending(c => c.Score).ThenBy(c => c.Name)
        };
    }

    /// <summary>
    /// Firma kartindaki satis takibi butonlari: iletisim kuruldu / mail atildi /
    /// proje basladi. Ayni butona tekrar basmak isareti kaldirir (yanlis tiklama).
    /// JS acikken fetch ile cagrilir ve JSON doner; kapaliysa sayfaya geri yonlendirir.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleStage(int id, string stage, string? returnUrl, CancellationToken ct)
    {
        var company = await _db.Companies.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (company is null) return NotFound();

        DateTime? Toggle(DateTime? value) => value is null ? DateTime.UtcNow : null;

        switch (stage)
        {
            case CompanyStage.Contacted: company.ContactedAt = Toggle(company.ContactedAt); break;
            case CompanyStage.Mailed: company.EmailSentAt = Toggle(company.EmailSentAt); break;
            case CompanyStage.Project: company.ProjectStartedAt = Toggle(company.ProjectStartedAt); break;
            default: return BadRequest(new { error = "Bilinmeyen aşama." });
        }

        await _db.SaveChangesAsync(ct);

        var at = stage switch
        {
            CompanyStage.Contacted => company.ContactedAt,
            CompanyStage.Mailed => company.EmailSentAt,
            _ => company.ProjectStartedAt
        };

        if (WantsJson())
            return Json(new { active = at is not null, at = at?.ToLocalTime().ToString("dd.MM.yyyy") });

        return RedirectToLocal(returnUrl);
    }

    /// <summary>Firma detayindaki harita karti: acik adresi elle duzeltir (bos = adres silinir, harita ad + sehirle arar).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateAddress(int id, string? address, CancellationToken ct)
    {
        var company = await _db.Companies.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (company is null) return NotFound();

        var value = address?.Trim();
        company.Address = string.IsNullOrEmpty(value) ? null : value.Length > 300 ? value[..300].TrimEnd() : value;
        await _db.SaveChangesAsync(ct);

        AuditActionFilter.SetAuditSummary(HttpContext, company.Address is null
            ? $"Firma adresi silindi: {company.Name}"
            : $"Firma adresi güncellendi: {company.Name}");
        TempData["LocationSaved"] = company.Address is null ? "Adres kaldırıldı; harita firma adı ve şehirle arıyor." : "Adres kaydedildi.";
        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>Firmayi kisileri, lead'leri ve profil baglantilariyla birlikte kalici olarak siler.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteCompany(int id, string? returnUrl, CancellationToken ct)
    {
        var company = await _db.Companies.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (company is null) return NotFound();

        _db.Companies.Remove(company);
        await _db.SaveChangesAsync(ct);
        AuditActionFilter.SetAuditSummary(HttpContext, $"Firma silindi: {company.Name} ({company.Domain})");

        if (WantsJson())
            return Json(new { deleted = true, name = company.Name });

        TempData["SettingsSaved"] = $"\"{company.Name}\" silindi.";
        return RedirectToLocal(returnUrl);
    }

    /// <summary>Arama gecmisinden bir arama kaydini siler (firmalar kalir).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteRun(int id, string? current, CancellationToken ct)
    {
        var uid = Services.Auth.ClaimsPrincipalExtensions.UserId(User);
        var ok = await HttpContext.RequestServices.GetRequiredService<SearchRunService>().DeleteAsync(id, uid, User.IsInRole(nameof(UserRole.Admin)), ct);
        if (ok) AuditActionFilter.SetAuditSummary(HttpContext, $"Arama kaydı silindi (#{id})");
        // Bakilan arama silindiyse tum firmalara don; baska bir arama silindiyse bakilan aramada kal.
        var stay = ok && current != id.ToString() && !string.IsNullOrEmpty(current) ? current : "all";
        return RedirectToAction(nameof(Index), new { run = stay });
    }

    /// <summary>
    /// Tum firmalari ve bagli kayitlari (kisiler, lead'ler, gonderilen mailler, dizi kayitlari,
    /// profil baglari) siler. Geri alinamaz; arayuzde "SİL" yazilarak onaylanir. Salesforce'a
    /// aktarilmis kayitlar orada kalir.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = nameof(UserRole.Admin))]
    public async Task<IActionResult> DeleteAll(string? confirm, CancellationToken ct)
    {
        if (!string.Equals(confirm?.Trim(), "SİL", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(confirm?.Trim(), "SIL", StringComparison.OrdinalIgnoreCase))
        {
            TempData["SettingsError"] = "Silme onaylanmadı.";
            return RedirectToAction(nameof(Index));
        }

        var counts = await PoolCountsAsync(ct);

        // Iliskiler veritabaninda cascade: kisiler, lead'ler, mailler ve dizi kayitlari da gider.
        var deleted = await _db.Companies.ExecuteDeleteAsync(ct);
        AuditActionFilter.SetAuditSummary(HttpContext,
            $"Tüm firmalar silindi: {deleted} firma, {counts.Contacts} kişi, {counts.Leads} lead, {counts.Emails} mail");

        _logger.LogWarning("Tüm firmalar silindi: {Companies} firma, {Contacts} kişi, {Leads} lead, {Emails} mail.",
            counts.Companies, counts.Contacts, counts.Leads, counts.Emails);

        TempData["SettingsSaved"] = $"{deleted} firma, {counts.Contacts} kişi, {counts.Leads} lead ve {counts.Emails} gönderilmiş mail kaydı silindi.";
        return RedirectToAction(nameof(Index), new { run = "all" });
    }

    /// <summary>Audit ve arama listesi icin kisa tanim: "Otomotiv · Almanya · Bavyera (profil: X)".</summary>
    public static string DescribeSearch(SearchCriteria c, string? profileName = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(c.CompanyName)) parts.Add($"firma adı “{c.CompanyName}”");
        if (!string.IsNullOrWhiteSpace(c.Industry)) parts.Add(c.Industry);
        parts.Add(SearchRegions.Describe(c.Regions()));
        if (!string.IsNullOrWhiteSpace(c.City))
        {
            var cities = c.City.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            parts.Add(cities.Length <= 3 ? string.Join(", ", cities) : $"{string.Join(", ", cities.Take(3))} +{cities.Length - 3}");
        }
        var text = string.Join(" · ", parts);
        return profileName is null ? text : $"{text} (profil: {profileName})";
    }

    private async Task<T> FacetAsync<T>(string name, Func<Task<T>> load)
    {
        var cache = HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
        var key = $"company-facet:{name}:{User.UserId()}";
        if (Microsoft.Extensions.Caching.Memory.CacheExtensions.TryGetValue<T>(cache, key, out var hit) && hit is not null) return hit;
        var value = await load();
        Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(cache, key, value, TimeSpan.FromSeconds(30));
        return value;
    }

    internal async Task<PoolCounts> PoolCountsAsync(CancellationToken ct) => new(
        await _db.Companies.CountAsync(ct),
        await _db.Contacts.CountAsync(ct),
        await _db.Leads.CountAsync(ct),
        await _db.SentEmails.CountAsync(ct));

    /// <summary>Firmayi (ve kisilerini) Salesforce'a Account/Contact olarak gonderir.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SyncToSalesforce(
        int id, string? returnUrl, [FromServices] SalesforceSyncRunner salesforce, CancellationToken ct)
    {
        var result = await salesforce.SyncCompanyAsync(id, ct);
        if (result is null) return NotFound();

        if (WantsJson())
            return Json(new { success = result.Success, error = result.Error, salesforceId = result.SalesforceId });

        var name = await _db.Companies.Where(c => c.Id == id).Select(c => c.Name).FirstOrDefaultAsync(ct);
        TempData[result.Success ? "SettingsSaved" : "SettingsError"] = result.Success
            ? $"\"{name}\" Salesforce'a gönderildi. Bundan sonraki değişiklikler otomatik aktarılacak."
            : $"Salesforce'a gönderilemedi: {result.Error}";

        return RedirectToLocal(returnUrl);
    }

    /// <summary>Firmanin alan adini Black List'e ekler; firma aramalarda bir daha cikmaz. Mevcut kayit silinmez.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddToBlacklist(int id, string? returnUrl, CancellationToken ct)
    {
        var company = await _db.Companies.AsNoTracking().Where(c => c.Id == id)
            .Select(c => new { c.Name, c.Domain }).FirstOrDefaultAsync(ct);
        if (company is null) return NotFound();

        var entry = string.IsNullOrWhiteSpace(company.Domain) ? company.Name : company.Domain;
        var current = await _settings.GetAsync(SettingKeys.ExtraBlockedDomains, ct);
        var updated = SearchBlacklist.Add(current, entry);
        await _settings.SetManyAsync(new Dictionary<string, string?> { [SettingKeys.ExtraBlockedDomains] = updated }, ct);

        EgebisLeadFinder.Services.Auth.AuditActionFilter.SetAuditSummary(HttpContext, $"Black List'e eklendi: {entry} ({company.Name})");
        TempData["SettingsSaved"] = "Firma Black List'e eklendi. Soldaki Black List sayfasından geri çıkarabilirsiniz.";
        return RedirectToLocal(returnUrl);
    }

    private bool WantsJson() =>
        Request.Headers.Accept.Any(a => a?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true);

    private IActionResult RedirectToLocal(string? returnUrl) =>
        !string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)
            ? Redirect(returnUrl)
            : RedirectToAction(nameof(Index));

    /// <summary>
    /// Arama sonucu ekranindaki secili firmalari bir arama profilinin listesine ekler.
    /// Firmalar zaten kaydedilmis olur (LeadDiscoveryService her aramada otomatik
    /// kaydeder); bu sadece profile "etiketleme" islemidir.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveToProfile(int profileId, int[] companyIds, CancellationToken ct)
    {
        var me = User.UserId();
        var profile = await _db.SearchProfiles.FindAsync(new object[] { profileId }, ct);
        if (profile is null || !profile.IsVisibleTo(me)) return NotFound();

        if (companyIds.Length > 0)
        {
            var already = await _db.CompanySearchProfiles
                .Where(x => x.SearchProfileId == profileId && x.UserId == me && companyIds.Contains(x.CompanyId))
                .Select(x => x.CompanyId)
                .ToListAsync(ct);

            var toAdd = companyIds.Except(already)
                .Select(id => new CompanySearchProfile { CompanyId = id, SearchProfileId = profileId, UserId = me });

            _db.CompanySearchProfiles.AddRange(toAdd);
            await _db.SaveChangesAsync(ct);
        }

        TempData["SettingsSaved"] = companyIds.Length > 0
            ? $"{companyIds.Length} firma \"{profile.Name}\" profiline kaydedildi."
            : "Hiçbir firma seçilmedi.";

        return RedirectToAction(nameof(Index), new { profileId });
    }

    /// <summary>
    /// Profili siler (firmalari degil — sadece etiketleme kaydini). Yanlislikla
    /// veya test amacli olusturulmus profilleri temizlemek icin.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteProfile(int profileId, CancellationToken ct)
    {
        var profile = await _db.SearchProfiles.FindAsync(new object[] { profileId }, ct);
        if (profile is null || !profile.IsVisibleTo(User.UserId())) return NotFound();
        if (!profile.CanEdit(User.UserId(), User.IsAdmin()))
        {
            TempData["SettingsError"] = "Bu şablon başka bir kullanıcıya ait; yalnızca sahibi silebilir.";
            return RedirectToAction(nameof(Index), new { profileId });
        }

        _db.SearchProfiles.Remove(profile);
        await _db.SaveChangesAsync(ct);

        TempData["SettingsSaved"] = $"\"{profile.Name}\" profili silindi (firmalar silinmedi).";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id, CancellationToken ct)
    {
        var model = await BuildDetailAsync(id, ct);
        if (model is null) return NotFound();
        model.IsFavorite = await HttpContext.RequestServices.GetRequiredService<FavoriteService>()
            .IsFavoriteAsync(User.UserId(), id, ct);
        return View(model);
    }

    /// <summary>Detay ve rapor ekranlarinin ortak modeli.</summary>
    private async Task<CompanyDetailViewModel?> BuildDetailAsync(int id, CancellationToken ct)
    {
        var company = await _db.Companies
            .Include(c => c.Contacts)
            .Include(c => c.Leads)
            .FirstOrDefaultAsync(c => c.Id == id, ct);

        if (company is null) return null;

        var analysis = ParseAnalysis(company.AiAnalysis);
        var breakdown = await _icp.BreakdownAsync(company, analysis, ct);

        var model = new CompanyDetailViewModel
        {
            Company = company,
            Analysis = analysis,
            Leads = company.Leads.OrderByDescending(l => l.CreatedAt).ToList(),
            BestContact = _scoring.PickBestContact(company.Contacts),
            Rating = BuildRatingViewModel(company),
            Breakdown = new ScoreBreakdownViewModel
            {
                Items = breakdown.Items,
                DisqualifiedReason = breakdown.DisqualifiedReason,
                Unverified = breakdown.Unverified,
                // Kayitli puan arama anindaki site verisiyle hesaplandi;
                // burada yeniden hesaplanan degil, kaydedilen puan gosterilir.
                Total = company.Score
            }
        };

        return model;
    }

    // ============ Iki firma karsilastirma (Faz-II madde 3) ============

    /// <summary>Iki firmayi kriterlerimize uygunluk ve genel durum acisindan yan yana gosterir.</summary>
    [HttpGet]
    public async Task<IActionResult> Compare(int? a, int? b, [FromServices] CompanyComparisonService comparer, CancellationToken ct)
    {
        await EnsureBlacklistedIdsAsync(ct);
        var model = new CompareViewModel
        {
            A = a,
            B = b,
            Options = await VisibleCompanies()
                .OrderByDescending(c => c.Score).ThenBy(c => c.Name)
                .Take(500)
                .Select(c => new CompareOption(c.Id, c.Name, c.Domain, c.Score))
                .ToListAsync(ct)
        };

        if (a is int ia && b is int ib)
        {
            if (ia == ib)
                ViewBag.CompareError = "Karşılaştırmak için iki farklı firma seçin.";
            else
            {
                model.Result = await comparer.BuildAsync(ia, ib, User.UserId(), User.IsAdmin(), ct);
                if (model.Result is null) return NotFound();
                AddMissingOption(model, model.Result.A);
                AddMissingOption(model, model.Result.B);
            }
        }

        return View(model);
    }

    private static void AddMissingOption(CompareViewModel model, Company c)
    {
        if (model.Options.All(o => o.Id != c.Id)) model.Options.Insert(0, new CompareOption(c.Id, c.Name, c.Domain, c.Score));
    }

    /// <summary>Karsilastirmaya yapay zeka yorumu ekler (Gemini; ayni iki firma icin 12 saat onbellekte).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CompareAi(int a, int b, [FromServices] CompanyComparisonService comparer, CancellationToken ct)
    {
        var comparison = await comparer.BuildAsync(a, b, User.UserId(), User.IsAdmin(), ct);
        if (comparison is null) return NotFound();

        var ai = await comparer.GenerateAiAsync(comparison, ct);
        AuditActionFilter.SetAuditSummary(HttpContext, $"Firma karşılaştırma yorumu: {comparison.A.Name} / {comparison.B.Name}");
        if (!ai.Success) TempData["SettingsError"] = $"Yapay zekâ yorumu alınamadı: {ai.Error}";
        return RedirectToAction(nameof(Compare), new { a, b });
    }

    /// <summary>Yapay zeka yorumunu arka planda uretir (ilerleme cubugu + iptal); bitince karsilastirmaya doner.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StartCompareAi(int a, int b, [FromServices] CompanyComparisonService comparer, CancellationToken ct)
    {
        var userId = User.UserId();
        var isAdmin = User.IsAdmin();
        var comparison = await comparer.BuildAsync(a, b, userId, isAdmin, ct);
        if (comparison is null) return NotFound(new { error = "Firmalar bulunamadı." });

        var job = _progress.Create();
        var resultUrl = Url.Action(nameof(Compare), new { a, b })!;
        AuditActionFilter.SetAuditSummary(HttpContext, $"Firma karşılaştırma yorumu: {comparison.A.Name} / {comparison.B.Name}");

        _ = Task.Run(async () =>
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<CompanyComparisonService>();
            try
            {
                _progress.Report(job.Id, 30, "Yapay zekâ iki firmayı karşılaştırıyor");
                var fresh = await service.BuildAsync(a, b, userId, isAdmin, job.Token);
                var ai = fresh is null ? new CompareAiResult { Error = "Firmalar bulunamadı." } : await service.GenerateAiAsync(fresh, job.Token);
                if (ai.Success) _progress.Complete(job.Id, resultUrl);
                else _progress.Fail(job.Id, $"Yapay zekâ yorumu alınamadı: {ai.Error}");
            }
            catch (OperationCanceledException) when (job.CancelRequested)
            {
                _progress.MarkCancelled(job.Id, null, detail: "Yorum iptal edildi.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Karşılaştırma yorumu başarısız (arka plan).");
                _progress.Fail(job.Id, ex.Message);
            }
        });

        return Json(new { jobId = job.Id, progressUrl = Url.Action(nameof(JobStatus), new { jobId = job.Id }) });
    }

    /// <summary>Karsilastirma raporunu Excel olarak indirir (yapay zeka yorumu varsa o da eklenir).</summary>
    [HttpGet]
    public async Task<IActionResult> CompareExport(int a, int b, [FromServices] CompanyComparisonService comparer, CancellationToken ct)
    {
        var comparison = await comparer.BuildAsync(a, b, User.UserId(), User.IsAdmin(), ct);
        if (comparison is null) return NotFound();

        var bytes = ExportService.ToXlsx(CompanyComparisonService.ToExport(comparison));
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"karsilastirma-{Slug(comparison.A.Name)}-{Slug(comparison.B.Name)}-{DateTime.Now:yyyy-MM-dd}.xlsx");
    }

    private static string Slug(string name)
    {
        var s = new string(TurkishText.Normalize(name).Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray());
        s = System.Text.RegularExpressions.Regex.Replace(s, "-+", "-").Trim('-');
        return s.Length > 30 ? s[..30].TrimEnd('-') : s;
    }

    /// <summary>
    /// Tek sayfalik, yazdirilabilir firma raporu (gorusmeye goturulebilir).
    /// Detay ekraniyla ayni veriyi kullanir, sade bir duzende basar.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Report(int id, CancellationToken ct)
    {
        var model = await BuildDetailAsync(id, ct);
        return model is null ? NotFound() : View(model);
    }

    /// <summary>
    /// Firma sitesini yeniden okuyup Gemini analizini tekrar dener. Ilk aramada
    /// Gemini kotasi/gecici hatasi yuzunden analiz basarisiz kalan firmalar icin
    /// (bkz. Company.ProcessingError). Arama gibi arka plan isi gerektirmez: tek
    /// firma, tek site okuma + tek AI cagrisi, birkaç saniye surer.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReanalyzeAi(int id, CancellationToken ct)
    {
        var company = await _db.Companies
            .Include(c => c.Contacts)
            .FirstOrDefaultAsync(c => c.Id == id, ct);

        if (company is null) return NotFound();

        if (string.IsNullOrWhiteSpace(company.Website))
        {
            TempData["EnrichError"] = "Firmanın web sitesi kayıtlı değil, analiz edilemez.";
            return RedirectToAction(nameof(Details), new { id });
        }

        try
        {
            var site = await _scraper.ScrapeAsync(company.Website, ct);
            if (!site.Success)
            {
                TempData["EnrichError"] = $"Site okunamadı: {site.Error}";
                return RedirectToAction(nameof(Details), new { id });
            }

            var aiResult = await _ai.AnalyzeCompanyAsync(site.Text, ct);
            if (!aiResult.Success)
            {
                TempData["EnrichError"] = $"Yapay zeka analizi yine başarısız: {aiResult.Error}";
                return RedirectToAction(nameof(Details), new { id });
            }

            company.AiAnalysis = aiResult.RawJson;
            company.ProcessingError = null;

            if (!string.IsNullOrWhiteSpace(aiResult.Analysis!.Industry))
                company.Industry = aiResult.Analysis.Industry;
            if (!string.IsNullOrWhiteSpace(aiResult.Analysis.CompanyName))
                company.Name = aiResult.Analysis.CompanyName;

            StringLengthGuard.Apply(company);
            await _icp.ScoreAsync(company, aiResult.Analysis, site, ct);
            await _icp.RefineNaceWithAiAsync(company, ct);

            await _db.SaveChangesAsync(ct);
            TempData["EnrichSuccess"] = "Yapay zeka analizi yenilendi.";
        }
        catch (MissingApiKeyException ex)
        {
            TempData["EnrichError"] = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Yeniden analiz başarısız: {CompanyId}", id);
            TempData["EnrichError"] = $"Yeniden analiz başarısız: {ex.Message}";
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>
    /// Ikinci adim: bu firma icin karar vericileri arar (LinkedIn + Apollo) ve
    /// bulunan kisileri firmaya ekler. Arama sirasinda calismaz; kullanici bu
    /// firmayi bilerek sectiginde tetiklenir.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Enrich(int id, CancellationToken ct)
    {
        var company = await _db.Companies
            .Include(c => c.Contacts)
            .FirstOrDefaultAsync(c => c.Id == id, ct);

        if (company is null) return NotFound();

        try
        {
            var result = await _enrichment.EnrichAsync(company, ct);

            if (!result.Success)
            {
                TempData["EnrichError"] = result.Error;
            }
            else if (result.Contacts.Count == 0)
            {
                TempData["EnrichInfo"] = "Bu firma için uygun ünvanlı kişi bulunamadı (Apollo ve LinkedIn denendi).";
            }
            else
            {
                var before = company.Contacts.Count;
                company.Contacts = ContactMerger.Merge(company.Contacts, result.Contacts);

                // Yeni bulunan yonetici "IT/SAP yoneticisi bulundu" kriterini
                // karsilayabilir; puan guncel kisi listesiyle yeniden hesaplanir.
                await _icp.ScoreAsync(company, ParseAnalysis(company.AiAnalysis), site: null, ct);

                await _db.SaveChangesAsync(ct);

                var added = company.Contacts.Count - before;
                TempData["EnrichSuccess"] = added > 0
                    ? $"{added} yeni kişi bulundu."
                    : "Bulunan kişiler zaten kayıtlıydı.";
            }
        }
        catch (MissingApiKeyException ex)
        {
            TempData["EnrichError"] = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Zenginleştirme başarısız: {Domain}", company.Domain);
            TempData["EnrichError"] = $"Lead araması başarısız: {ex.Message}";
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>
    /// Kisi bazinda e-posta acma: "Lead'leri Bul" artik butun Apollo adaylarini
    /// kredisiz listeler (isim kismen gizli, e-posta yok); kullanici hangi
    /// kisinin e-postasini acmak istedigine burada karar verir. Sadece bu
    /// cagri kredi harcar (people/match, id ile) — kredi kullanimi boylece
    /// tamamen kullanicinin kontrolundedir.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RevealContactEmail(
        int id, int contactId, [FromServices] ContactRevealService reveal, CancellationToken ct)
    {
        var belongs = await _db.Contacts.AnyAsync(c => c.Id == contactId && c.CompanyId == id, ct);
        if (!belongs) return NotFound();

        var outcome = await reveal.RevealAsync(contactId, ct);
        var key = outcome.Success ? "EnrichSuccess" : outcome.IsError ? "EnrichError" : "EnrichInfo";
        TempData[key] = outcome.Message;

        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>
    /// Toplu acmadan once kredi hesabi: hicbir dis istek atmaz, kredi harcamaz. Onay penceresinin metnini de dondurur.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> RevealQuote([FromQuery] int[]? ids, [FromServices] BulkRevealService bulk,
        [FromServices] ISettingsService settings, CancellationToken ct)
    {
        var (wanted, error) = RevealIds(ids);
        if (error is not null) return BadRequest(new { error });

        var quote = await bulk.QuoteAsync(wanted, User.UserId(), User.IsAdmin(), ct);
        if (quote.Credits == 0)
        {
            var reason = quote.AlreadyOpen > 0
                ? "Açılacak kişi yok: Apollo'da bulunan kişilerin e-postaları zaten açık."
                : "Açılacak kişi yok. Önce firma sayfasındaki \"Lead'leri Bul\" ile kişileri bulun.";
            return Json(new { credits = 0, message = reason });
        }

        if (string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.ApolloApiKey, ct)))
            return BadRequest(new { error = new MissingApiKeyException("Apollo").Message });

        var parts = new List<string>
        {
            $"{quote.Credits} kişinin e-postası Apollo'dan açılacak.",
            $"Bunun için en fazla {quote.Credits} kredi harcanır (kişi başı 1 kredi)."
        };
        if (quote.AlreadyOpen > 0) parts.Add($"E-postası zaten açık olan {quote.AlreadyOpen} kişi atlanır.");
        if (quote.NoApolloId > 0) parts.Add($"Apollo kaydı olmayan {quote.NoApolloId} kişi açılamaz.");
        if (quote.Companies > 1 && quote.CompaniesWithoutOpenable > 0)
            parts.Add($"{quote.CompaniesWithoutOpenable} firmada açılacak kişi yok.");
        if (quote.LowFitCompanies > 0) parts.Add($"Dikkat: {quote.LowFitCompanies} firmanın bize uygunluğu düşük.");

        return Json(new
        {
            credits = quote.Credits,
            title = $"{quote.Credits} kredi harcansın mı?",
            message = string.Join(" ", parts),
            ok = $"{quote.Credits} kredi harca ve aç"
        });
    }

    /// <summary>
    /// Onaylanan toplu acmayi arka planda baslatir (KREDI HARCAR). confirmedCredits kullanicinin onay penceresinde
    /// gordugu sayidir; bu arada daha fazla kisi eklendiyse is baslamaz, yeni sayi icin yeniden onay istenir.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StartRevealMany([FromForm] int[]? ids, [FromForm] int confirmedCredits, [FromForm] string? returnUrl,
        [FromServices] BulkRevealService bulk, CancellationToken ct)
    {
        var (wanted, error) = RevealIds(ids);
        if (error is not null) return BadRequest(new { error });

        var quote = await bulk.QuoteAsync(wanted, User.UserId(), User.IsAdmin(), ct);
        if (quote.Credits == 0) return BadRequest(new { error = "Açılacak kişi yok." });
        if (quote.Credits > confirmedCredits)
            return Conflict(new { error = "Açılacak kişi sayısı değişti. Kredi harcanmadı; yeniden deneyip yeni sayıyı onaylayın." });
        if (!BulkRevealService.TryReserve(quote.ContactIds))
            return Conflict(new { error = "Bu kişilerden bazıları şu an başka bir işlemde açılıyor. Bitince yeniden deneyin." });

        var job = _progress.Create();
        var contactIds = quote.ContactIds;
        var back = Url.IsLocalUrl(returnUrl) ? returnUrl : null;
        var resultUrl = Url.Action(nameof(RevealManyResult), new { jobId = job.Id, returnUrl = back })!;
        AuditActionFilter.SetAuditSummary(HttpContext,
            $"Kişilerin e-postaları toplu açılıyor: {quote.Companies} firma, {quote.Credits} kişi (en fazla {quote.Credits} kredi)");

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await BulkRevealService.RunAsync(contactIds, async contactId =>
                {
                    // Her kisi kendi kapsaminda: biri hata verirse digerlerinin kaydi etkilenmez.
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    return await scope.ServiceProvider.GetRequiredService<ContactRevealService>().RevealAsync(contactId, CancellationToken.None);
                },
                (done, opened) => _progress.Report(job.Id, done * 100 / contactIds.Count, "E-postalar açılıyor…",
                    $"{done + 1} / {contactIds.Count} kişi, {opened} açıldı"),
                job.Token);

                if (result.Cancelled) _progress.MarkCancelled(job.Id, resultUrl, result);
                else _progress.Complete(job.Id, resultUrl, result);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Toplu e-posta açma başarısız.");
                _progress.Fail(job.Id, "Toplu açma yarıda kaldı. Açılan kişiler kaydedildi.");
            }
            finally
            {
                BulkRevealService.Release(contactIds);
            }
        });

        return Json(new { jobId = job.Id, progressUrl = Url.Action(nameof(JobStatus), new { jobId = job.Id }) });
    }

    /// <summary>Toplu acma bitince sonucu bildirim olarak gosterip kullanicinin geldigi sayfaya dondurur.</summary>
    [HttpGet]
    public IActionResult RevealManyResult(string jobId, string? returnUrl)
    {
        if (_progress.Get(jobId)?.Payload is BulkRevealResult result)
            TempData[result.StopReason is not null ? "RevealError" : result.Opened > 0 ? "RevealSuccess" : "RevealInfo"] = result.Summary();
        return Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl!) : RedirectToAction(nameof(Index));
    }

    private static (List<int> Ids, string? Error) RevealIds(int[]? ids)
    {
        var wanted = (ids ?? Array.Empty<int>()).Where(id => id > 0).Distinct().ToList();
        if (wanted.Count == 0) return (wanted, "En az bir firma seçin.");
        return wanted.Count > ExportService.MaxBulkCompanies
            ? (wanted, $"Tek seferde en fazla {ExportService.MaxBulkCompanies} firma seçilebilir.")
            : (wanted, null);
    }

    /// <summary>
    /// Faz-II: bu firma icin ucretsiz kaynaklardan (haber, KAP, resmi kayit linkleri)
    /// on arastirma yapar ve trafik isigi sinyali uretir. Lead puanindan bagimsizdir.
    /// Arama sirasinda calismaz; kullanici bilerek tetikler.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Research(int id, CancellationToken ct)
    {
        var company = await _db.Companies.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (company is null) return NotFound();

        try
        {
            var result = await _research.ResearchAsync(company, ct);

            if (!result.Success)
            {
                TempData["ResearchError"] = result.Error ?? "Ön araştırma tamamlanamadı.";
            }
            else
            {
                company.RatingJson = result.RawJson;
                company.RatingSignal = result.Evaluation!.Signal.ToString();
                company.RatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);

                TempData["ResearchSuccess"] = result.Evaluation.Signal == RatingSignal.Bilinmiyor
                    ? "Ön araştırma yapıldı ama internette yeterli bilgi bulunamadı."
                    : $"Ön araştırma tamamlandı: {result.Evaluation.Signal}.";
            }
        }
        catch (MissingApiKeyException ex)
        {
            TempData["ResearchError"] = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ön araştırma başarısız: {Company}", company.Name);
            TempData["ResearchError"] = $"Ön araştırma başarısız: {ex.Message}";
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>Firma detayindan lead olusturur ve e-mail ekranina gecer.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateLead(int id, int? contactId, CancellationToken ct)
    {
        var company = await _db.Companies
            .Include(c => c.Contacts)
            .Include(c => c.Leads)
            .FirstOrDefaultAsync(c => c.Id == id, ct);

        if (company is null) return NotFound();

        var contact = contactId is not null
            ? company.Contacts.FirstOrDefault(c => c.Id == contactId)
            : _scoring.PickBestContact(company.Contacts);

        // Lead kisi bazlidir: ayni firmada farkli kisilerle ayri lead acilabilir,
        // ayni kisi icin ikinci kez acilmaz (mevcut lead'e gidilir).
        var existing = company.Leads.FirstOrDefault(l => l.ContactId == contact?.Id);
        if (existing is not null)
        {
            TempData["LeadInfo"] = "Bu kişi için zaten bir lead var.";
            return RedirectToAction("Details", "Lead", new { id = existing.Id });
        }

        var lead = new Lead
        {
            CompanyId = company.Id,
            ContactId = contact?.Id,
            Score = company.Score,
            Status = LeadStatus.Incelendi
        };

        _db.Leads.Add(lead);
        await _db.SaveChangesAsync(ct);

        TempData["LeadSuccess"] = "Lead oluşturuldu.";
        return RedirectToAction("Details", "Lead", new { id = lead.Id });
    }

    internal static CompanyAnalysis? ParseAnalysis(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            return JsonSerializer.Deserialize<CompanyAnalysis>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Company.RatingJson + RatingSignal kolonundan detay karti modelini kurar.</summary>
    private RatingViewModel? BuildRatingViewModel(Company company)
    {
        if (string.IsNullOrWhiteSpace(company.RatingJson)) return null;

        CompanyRating? rating;
        try
        {
            rating = JsonSerializer.Deserialize<CompanyRating>(company.RatingJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return null;
        }

        if (rating is null) return null;

        // Yonlu gerekce: yeni satirlarda V2 var; eski satirlarda duz listeyi
        // yonsuz (incelenmeli) EvaluatorNote'a cevir.
        var notes = rating.EvaluatorNotesV2.Count > 0
            ? rating.EvaluatorNotesV2
            : rating.EvaluatorNotes
                .Select(r => new EvaluatorNote { Reason = r, Direction = "incelenmeli" })
                .ToList();

        return new RatingViewModel
        {
            Rating = rating,
            Signal = ParseSignal(company.RatingSignal),
            RatedAt = company.RatedAt,
            Confidence = rating.Confidence,
            StalenessDays = _researchOptions.StalenessDays,
            IsStale = RatingSignalDisplay.IsStale(company.RatedAt, _researchOptions.StalenessDays),
            Notes = notes,
            SourceGroups = rating.SourceSnippets
        };
    }

    private static RatingSignal ParseSignal(string? value) =>
        Enum.TryParse<RatingSignal>(value, ignoreCase: true, out var signal)
            ? signal
            : RatingSignal.Bilinmiyor;
}
