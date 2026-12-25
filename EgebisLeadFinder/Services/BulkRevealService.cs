using System.Collections.Concurrent;
using EgebisLeadFinder.Data;
using EgebisLeadFinder.Models;
using Microsoft.EntityFrameworkCore;

namespace EgebisLeadFinder.Services;

/// <summary>Toplu acmadan ONCE gosterilen hesap: kac kisi acilacak, en fazla kac kredi gider.</summary>
public record BulkRevealQuote(
    int Companies, int AlreadyOpen, int NoApolloId, int CompaniesWithoutOpenable, int LowFitCompanies, IReadOnlyList<int> ContactIds)
{
    /// <summary>Kisi basi en fazla 1 kredi.</summary>
    public int Credits => ContactIds.Count;
}

/// <summary>Toplu acmanin sonucu. StopReason doluysa is erken kesildi, kalan kisiler denenmedi.</summary>
public record BulkRevealResult(int Total, int Opened, int NotFound, int Failed, bool Cancelled, string? StopReason)
{
    public int NotTried => Total - Opened - NotFound - Failed;

    public string Summary()
    {
        var parts = new List<string> { $"{Opened} kişinin e-postası açıldı." };
        if (NotFound > 0) parts.Add($"{NotFound} kişi için e-posta bulunamadı.");
        if (Failed > 0) parts.Add($"{Failed} kişide hata oluştu.");
        if (Cancelled) parts.Add("İşlem iptal edildi.");
        if (NotTried > 0) parts.Add($"{NotTried} kişi denenmedi, kredi harcanmadı.");
        if (StopReason is not null) parts.Add("Durma nedeni: " + StopReason);
        return string.Join(" ", parts);
    }
}

/// <summary>
/// Secilen firmalardaki e-postasi acilmamis Apollo kisilerini toplu acar (KREDI HARCAR). Kullanici once
/// <see cref="QuoteAsync"/> ile en fazla kac kredi gidecegini gorur; onaylanan sayidan fazlasi asla denenmez.
/// </summary>
public class BulkRevealService
{
    /// <summary>Art arda bu kadar hata olursa is durur (Apollo'ya ulasilamiyor demektir).</summary>
    public const int MaxConsecutiveErrors = 3;

    // Su an baska bir toplu iste acilmakta olan kisiler: ayni kisiye iki kez kredi harcanmasin.
    private static readonly ConcurrentDictionary<int, byte> InProgress = new();

    private readonly ApplicationDbContext _db;

    public BulkRevealService(ApplicationDbContext db) => _db = db;

    public async Task<BulkRevealQuote> QuoteAsync(IReadOnlyCollection<int> companyIds, int? userId, bool isAdmin, CancellationToken ct)
    {
        var companies = await _db.Companies.AsNoTracking()
            .Where(c => companyIds.Contains(c.Id))
            .VisibleTo(_db, userId, isAdmin)
            .Select(c => new { c.Id, c.FitScore })
            .ToListAsync(ct);
        var ids = companies.Select(c => c.Id).ToList();

        // E-posta alani sifreli oldugundan bosluk denetimi bellekte yapilir.
        var people = await _db.Contacts.AsNoTracking()
            .Where(c => ids.Contains(c.CompanyId))
            .OrderByDescending(c => c.TitleScore).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.CompanyId, c.ApolloId, c.Email })
            .ToListAsync(ct);

        var closed = people.Where(p => string.IsNullOrWhiteSpace(p.Email)).ToList();
        var openable = closed.Where(p => !string.IsNullOrWhiteSpace(p.ApolloId)).ToList();
        var withOpenable = openable.Select(p => p.CompanyId).ToHashSet();

        return new BulkRevealQuote(
            companies.Count,
            people.Count - closed.Count,
            closed.Count - openable.Count,
            companies.Count(c => !withOpenable.Contains(c.Id)),
            companies.Count(c => withOpenable.Contains(c.Id) && c.FitScore is int fit && fit < FitDisplay.LowThreshold),
            openable.Select(p => p.Id).ToList());
    }

    /// <summary>Kisileri bu is icin ayirir; biri baska bir iste aciliyorsa hicbirini ayirmaz ve false doner.</summary>
    public static bool TryReserve(IReadOnlyList<int> contactIds)
    {
        var taken = new List<int>();
        foreach (var id in contactIds)
        {
            if (InProgress.TryAdd(id, 0)) { taken.Add(id); continue; }
            Release(taken);
            return false;
        }
        return true;
    }

    public static void Release(IEnumerable<int> contactIds)
    {
        foreach (var id in contactIds) InProgress.TryRemove(id, out _);
    }

    /// <summary>
    /// Kisileri sirayla acar. Iptal yalnizca iki kisi ARASINDA etkilidir: kredisi harcanmis cevap kaydedilmeden is kesilmez.
    /// Anahtar/kredi/kota hatasinda (Stop) veya art arda hatalarda kalan kisiler denenmez.
    /// </summary>
    public static async Task<BulkRevealResult> RunAsync(
        IReadOnlyList<int> contactIds, Func<int, Task<RevealOutcome>> reveal, Action<int, int>? report, CancellationToken cancel)
    {
        int opened = 0, notFound = 0, failed = 0, streak = 0;

        for (var i = 0; i < contactIds.Count; i++)
        {
            if (cancel.IsCancellationRequested)
                return new BulkRevealResult(contactIds.Count, opened, notFound, failed, true, null);

            report?.Invoke(i, opened);
            var outcome = await reveal(contactIds[i]);

            if (outcome.Success) { opened++; streak = 0; }
            else if (outcome.IsError || outcome.Stop) { failed++; streak++; }
            else { notFound++; streak = 0; }

            if (outcome.Stop || streak >= MaxConsecutiveErrors)
                return new BulkRevealResult(contactIds.Count, opened, notFound, failed, false, outcome.Message);
        }

        return new BulkRevealResult(contactIds.Count, opened, notFound, failed, false, null);
    }
}
