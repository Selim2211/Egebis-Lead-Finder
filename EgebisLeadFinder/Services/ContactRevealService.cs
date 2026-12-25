using EgebisLeadFinder.Controllers;
using EgebisLeadFinder.Data;
using EgebisLeadFinder.Models;
using Microsoft.EntityFrameworkCore;

namespace EgebisLeadFinder.Services;

/// <summary>Stop: anahtar/kredi/kota sorunu; toplu acmada kalan kisiler denenmez.</summary>
public record RevealOutcome(bool Success, string Message, bool IsError = false, bool Stop = false);

/// <summary>
/// Tek kisinin e-postasini Apollo people/match ile acar (KREDI HARCAR). Firma detayi
/// ve lead karti ayni mantigi kullanir. Acilan profil bilgisi (calisma suresi,
/// konum, baslik) kisiye yazilir; firma puani yeni e-postayla yeniden hesaplanir.
/// </summary>
public class ContactRevealService
{
    private readonly ApplicationDbContext _db;
    private readonly IPersonEmailFinder _emailFinder;
    private readonly LeadScoringService _scoring;
    private readonly EmailVerificationService _verifier;
    private readonly IcpService _icp;
    private readonly ILogger<ContactRevealService> _logger;

    public ContactRevealService(
        ApplicationDbContext db,
        IPersonEmailFinder emailFinder,
        LeadScoringService scoring,
        EmailVerificationService verifier,
        IcpService icp,
        ILogger<ContactRevealService> logger)
    {
        _icp = icp;
        _verifier = verifier;
        _db = db;
        _emailFinder = emailFinder;
        _scoring = scoring;
        _logger = logger;
    }

    public async Task<RevealOutcome> RevealAsync(int contactId, CancellationToken ct)
    {
        var contact = await _db.Contacts
            .Include(c => c.Company!).ThenInclude(c => c.Contacts)
            .FirstOrDefaultAsync(c => c.Id == contactId, ct);

        if (contact?.Company is null)
            return new RevealOutcome(false, "Kişi bulunamadı.", IsError: true);

        if (!string.IsNullOrWhiteSpace(contact.Email))
            return new RevealOutcome(true, $"{contact.Name} için e-posta zaten açık: {contact.Email}");

        if (string.IsNullOrWhiteSpace(contact.ApolloId))
            return new RevealOutcome(false, "Bu kişi için Apollo kimliği yok, e-posta açılamaz.", IsError: true);

        try
        {
            var match = await _emailFinder.MatchByIdAsync(contact.ApolloId, ct);
            if (!match.Found)
                return new RevealOutcome(false, match.Error ?? "Bu kişi için e-posta bulunamadı.", match.IsFailure, match.Stop);

            contact.Email = match.Email;
            contact.Phone ??= match.Phone;
            contact.SourceUrl ??= match.ProfileUrl;
            contact.EmploymentStartDate ??= match.EmploymentStartDate;
            contact.Location ??= match.Location;
            contact.Headline ??= match.Headline;

            // Apollo'nun tam unvani kirpik / bos / firma adi olan unvanin yerine gecer.
            var bestTitle = ContactTitle.Best(contact.Title, match.Title);
            if (bestTitle != contact.Title)
            {
                contact.Title = bestTitle;
                contact.TitleScore = Math.Max(contact.TitleScore, _scoring.ScoreTitle(bestTitle));
            }

            // Gercek isim (soyad artik gizli degil) match'ten gelirse tercih edilir.
            if (!string.IsNullOrWhiteSpace(match.Name))
                contact.Name = match.Name;

            StringLengthGuard.Apply(contact);

            // Kredi harcanarak acilan adres hemen dogrulanir; kullanici sonucu aninda gorsun.
            await _verifier.ApplyAsync(contact, ct);

            // "E-posta bulundu" kriteri artik karsilanabilir; puan yeniden hesaplanir.
            var company = contact.Company;
            await _icp.ScoreAsync(company, CompanyController.ParseAnalysis(company.AiAnalysis), site: null, ct);

            await _db.SaveChangesAsync(ct);
            var status = EmailStatusDisplay.Label(contact.EmailStatus, contact.Email);
            return new RevealOutcome(true, $"{contact.Name} için e-posta açıldı: {contact.Email} ({status})");
        }
        catch (MissingApiKeyException ex)
        {
            return new RevealOutcome(false, ex.Message, IsError: true, Stop: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "E-posta açma başarısız: {ContactId}", contactId);
            return new RevealOutcome(false, $"E-posta açılamadı: {ex.Message}", IsError: true);
        }
    }
}
