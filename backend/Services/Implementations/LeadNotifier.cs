using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text;
using System.Xml.Linq;
using KargoPazar.Models.Domain;

namespace KargoPazar.Services.Implementations;

/// <summary>
/// E-mails the team when a landing contact request arrives, so no request goes unnoticed.
/// SMTP settings (e.g. Amazon SES SMTP): Smtp:Host, Smtp:Port (587), Smtp:Username, Smtp:Password,
/// Smtp:From; recipients: Leads:NotifyTo (comma separated). Without SMTP credentials each recipient
/// gets the request through FormSubmit (formsubmit.co, no account; its first e-mail to an address is an
/// activation link that must be clicked once). The address stays on the server, never in the browser.
/// Sending never fails or delays the request: it runs in the background.
/// </summary>
public class LeadNotifier
{
    private readonly IConfiguration _config;
    private readonly ILogger<LeadNotifier> _logger;
    private readonly IHttpClientFactory _http;

    public LeadNotifier(IConfiguration config, ILogger<LeadNotifier> logger, IHttpClientFactory http)
    {
        _config = config;
        _logger = logger;
        _http = http;
    }

    public void Notify(Lead lead, string? topic)
    {
        var host = _config["Smtp:Host"];
        var to = _config["Leads:NotifyTo"];
        var from = _config["Smtp:From"];
        if (string.IsNullOrWhiteSpace(to))
        {
            _logger.LogWarning("New lead {LeadId} ({Topic}) but no lead e-mail recipient is configured (Leads:NotifyTo)", lead.Id, topic);
            return;
        }
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(_config["Smtp:Username"]))
        {
            foreach (var addr in to.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                _ = Task.Run(() => SendViaFormSubmitAsync(addr, lead, topic));
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var msg = new MailMessage { From = new MailAddress(from, "KargoPazar"), Subject = $"[KargoPazar] Yeni talep #{lead.Id}: {topic ?? "iletişim"} – {lead.Name}", BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8 };
                foreach (var addr in to.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) msg.To.Add(addr);
                msg.ReplyToList.Add(new MailAddress(lead.Email, lead.Name));
                msg.Body = new StringBuilder()
                    .AppendLine($"Talep no: {lead.Id}")
                    .AppendLine($"Konu: {topic ?? "-"}")
                    .AppendLine($"Ad: {lead.Name}")
                    .AppendLine($"E-posta: {lead.Email}")
                    .AppendLine($"Şirket: {lead.Company ?? "-"}")
                    .AppendLine($"Telefon: {lead.Phone ?? "-"}")
                    .AppendLine($"Tarih (UTC): {lead.CreatedAt:yyyy-MM-dd HH:mm}")
                    .AppendLine()
                    .AppendLine(lead.Message ?? "")
                    .ToString();
                using var smtp = new SmtpClient(host, _config.GetValue("Smtp:Port", 587))
                {
                    EnableSsl = true,
                    Credentials = new NetworkCredential(_config["Smtp:Username"], _config["Smtp:Password"]),
                    Timeout = 15000
                };
                await smtp.SendMailAsync(msg);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lead {LeadId} notification e-mail failed", lead.Id);
            }
        });
    }
    private async Task SendViaFormSubmitAsync(string to, Lead lead, string? topic)
    {
        try
        {
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://formsubmit.co/ajax/{Uri.EscapeDataString(to)}")
            {
                Content = JsonContent.Create(new Dictionary<string, string>
                {
                    ["_subject"] = $"[KargoPazar] Yeni talep #{lead.Id}: {topic ?? "iletişim"} – {lead.Name}",
                    ["_template"] = "table",
                    ["_captcha"] = "false",
                    ["Talep no"] = lead.Id.ToString(CultureInfo.InvariantCulture),
                    ["Konu"] = topic ?? "-",
                    ["Ad"] = lead.Name,
                    ["email"] = lead.Email,
                    ["Şirket"] = lead.Company ?? "-",
                    ["Telefon"] = lead.Phone ?? "-",
                    ["Mesaj"] = lead.Message ?? "",
                })
            };
            req.Headers.Accept.ParseAdd("application/json");
            // FormSubmit only accepts requests that come from a web page.
            var site = _config["Leads:SiteUrl"] ?? "https://www.kargopazar.com/";
            req.Headers.Referrer = new Uri(site);
            req.Headers.TryAddWithoutValidation("Origin", site.TrimEnd('/'));
            using var res = await client.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode || !(body.Contains("\"success\":\"true\"", StringComparison.Ordinal) || body.Contains("\"success\":true", StringComparison.Ordinal)))
                _logger.LogError("Lead {LeadId} FormSubmit e-mail failed: {Status} {Body}", lead.Id, (int)res.StatusCode, body.Length > 300 ? body[..300] : body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lead {LeadId} FormSubmit e-mail failed", lead.Id);
        }
    }
}

/// <summary>
/// Daily exchange rates from the Central Bank of the Republic of Türkiye (TCMB, forex selling),
/// cached for a few hours. Used by the landing calculator instead of the fixed seed rate.
/// </summary>
public class FxService
{
    private const string Url = "https://www.tcmb.gov.tr/kurlar/today.xml";
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(3);
    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static (DateTime At, string Json)? _cache;

    private readonly IHttpClientFactory _http;
    private readonly ILogger<FxService> _logger;

    public FxService(IHttpClientFactory http, ILogger<FxService> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>{ base: "USD", rates: { TRY, EUR, GBP }, asOf: "yyyy-MM-dd", source: "TCMB" } or null.</summary>
    public async Task<string?> GetJsonAsync()
    {
        if (_cache is { } c && DateTime.UtcNow - c.At < Ttl) return c.Json;
        await Lock.WaitAsync();
        try
        {
            if (_cache is { } c2 && DateTime.UtcNow - c2.At < Ttl) return c2.Json;
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(6);
            var xml = XDocument.Parse(await client.GetStringAsync(Url));
            decimal? Selling(string code)
            {
                var cur = xml.Root?.Elements("Currency").FirstOrDefault(e => (string?)e.Attribute("CurrencyCode") == code);
                var unit = decimal.TryParse((string?)cur?.Element("Unit"), NumberStyles.Number, CultureInfo.InvariantCulture, out var u) && u > 0 ? u : 1;
                return decimal.TryParse((string?)cur?.Element("ForexSelling"), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v > 0 ? v / unit : null;
            }
            var usd = Selling("USD");
            if (usd is null) return _cache?.Json;
            var eur = Selling("EUR");
            var gbp = Selling("GBP");
            var date = (string?)xml.Root?.Attribute("Date");
            var asOf = DateTime.TryParseExact(date, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d.ToString("yyyy-MM-dd") : DateTime.UtcNow.ToString("yyyy-MM-dd");
            var rates = new Dictionary<string, decimal> { ["TRY"] = Math.Round(usd.Value, 4) };
            if (eur is not null) rates["EUR"] = Math.Round(usd.Value / eur.Value, 4);
            if (gbp is not null) rates["GBP"] = Math.Round(usd.Value / gbp.Value, 4);
            var json = System.Text.Json.JsonSerializer.Serialize(new { @base = "USD", rates, asOf, source = "TCMB" });
            _cache = (DateTime.UtcNow, json);
            return json;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TCMB exchange rates could not be loaded");
            return _cache?.Json;
        }
        finally
        {
            Lock.Release();
        }
    }
}
