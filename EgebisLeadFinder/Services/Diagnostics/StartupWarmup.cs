using EgebisLeadFinder.Data;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;

namespace EgebisLeadFinder.Services.Diagnostics;

/// <summary>
/// Uygulama acilir acilmaz ilk kullanicinin odeyecegi "soguk baslangic" bedelini (EF model ve
/// sorgu derlemesi, MVC/Razor hatti, statik dosya ve sikistirma) arka planda oder. Yogun sunucuda
/// ilk sayfa 10-20 sn surebiliyordu; isinma bitince ilk istek de normal hizda acilir.
///
/// Sonra uygulamayi hazir tutar: birkac dakikada bir ayni isi tekrarlar. Sunucu, bir sure kullanilmayan
/// programin bellegini diske (swap) atiyordu; uzun aradan sonraki ilk giriste her sey diskten geri
/// okunurken sayfalar 10-25 sn bekliyordu (sunucu loglari, Aralik 2026). Duzenli dokunulan bellek
/// "kullaniliyor" sayilir ve diske atilmaz. Is milisaniyeler surer. Ayar: Warmup:KeepWarmMinutes (0 = kapali).
/// </summary>
public class StartupWarmup : BackgroundService
{
    /// <summary>Isinma isteklerini isaretleyen baslik: request logu ve Sistem Teshisi bunlari saymaz.</summary>
    public const string Header = "X-Egebis-Warmup";
    public const int DefaultKeepWarmMinutes = 2;

    private readonly IServiceProvider _services;
    private readonly IServer _server;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<StartupWarmup> _logger;

    public StartupWarmup(IServiceProvider services, IServer server, IHostApplicationLifetime lifetime,
        IHttpClientFactory httpFactory, IConfiguration config, ILogger<StartupWarmup> logger)
    {
        _services = services;
        _server = server;
        _lifetime = lifetime;
        _httpFactory = httpFactory;
        _config = config;
        _logger = logger;
    }

    /// <summary>Istek uygulamanin kendi isinma istegi mi? (yalnizca sunucunun kendisinden gelen)</summary>
    public static bool IsWarmupRequest(HttpContext context) =>
        context.Request.Headers.ContainsKey(Header)
        && context.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource();
        using (_lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            await started.Task.WaitAsync(stoppingToken);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await WarmAsync(stoppingToken);
            _logger.LogInformation("Açılış ısınması tamamlandı: {Ms} ms", (int)sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Açılış ısınması tamamlanamadı (uygulama normal çalışır).");
        }

        var minutes = _config.GetValue("Warmup:KeepWarmMinutes", DefaultKeepWarmMinutes);
        if (minutes <= 0) return;

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(minutes));
        var failures = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await WarmAsync(stoppingToken);
                failures = 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Her turda log yazilmaz: sorun surerse ilk ve her 30. denemede bir uyari yeter.
                if (failures++ % 30 == 0)
                    _logger.LogWarning(ex, "Uygulamayı hazır tutma işi çalışamadı (uygulama normal çalışır).");
            }
        }
    }

    /// <summary>En sik acilan sayfalarin yolunu calistirir: veritabani sorgulari, sayfa sablonu, stil dosyalari.</summary>
    private async Task WarmAsync(CancellationToken ct)
    {
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            // Firmalar listesi ve ana sayfa ile ayni sekilli sorgular (kisiler, leadler, sayimlar).
            await db.Companies.AsNoTracking().OrderByDescending(c => c.Score).ThenBy(c => c.Id).Take(20)
                .Include(c => c.Contacts).Include(c => c.Leads).AsSplitQuery().ToListAsync(ct);
            await db.Companies.AsNoTracking().CountAsync(ct);
            await db.Leads.AsNoTracking().OrderBy(x => x.Id).Take(1).ToListAsync(ct);
            await db.AppSettings.AsNoTracking().OrderBy(x => x.Id).Take(1).ToListAsync(ct);
            await db.Users.AsNoTracking().OrderBy(x => x.Id).Take(1).ToListAsync(ct);
        }

        var address = _server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        if (address is null) return;

        var baseUrl = address.Replace("://+", "://localhost").Replace("://*", "://localhost")
            .Replace("://[::]", "://localhost").Replace("://0.0.0.0", "://localhost");
        using var http = _httpFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(60);
        foreach (var path in new[] { "/health", "/Account/Login", "/css/site.css", "/css/theme-ice.css" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + path);
            request.Headers.AcceptEncoding.ParseAdd("br, gzip");
            request.Headers.Add(Header, "1");
            using var response = await http.SendAsync(request, ct);
            await response.Content.ReadAsByteArrayAsync(ct);
        }
    }
}
