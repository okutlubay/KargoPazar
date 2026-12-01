using System.Text.Json;
using KargoPazar.Data;
using KargoPazar.Middleware;
using KargoPazar.Models.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace KargoPazar.Controllers;

/// <summary>Platform administrator endpoints that read server-side tables (not the demo state).</summary>
[ApiController]
[Authorize]
[Route("api/[controller]")]
public class AdminController : ControllerBase
{
    private readonly AppDbContext _db;

    public AdminController(AppDbContext db) => _db = db;

    public record LeadItem(long Id, string Name, string Email, string? Company, string? Phone, string? Message,
        DateTime CreatedAt, string? Topic, string? Lang, string? Source);

    /// <summary>
    /// Landing contact requests (leads table), newest first, at most `limit` (1-1000, default 500).
    /// Platform administrator only: the rows hold personal data. IP and user agent are not returned.
    /// </summary>
    [HttpGet("leads")]
    public async Task<ActionResult<IEnumerable<LeadItem>>> Leads([FromQuery] int limit = 500)
    {
        if (!this.IsPlatformAdmin()) throw new ApiException(403, ErrorCodes.Forbidden, "Platform administrator only");
        limit = Math.Clamp(limit, 1, 1000);
        var rows = await _db.Leads.AsNoTracking()
            .OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id)
            .Take(limit)
            .Select(l => new { l.Id, l.Name, l.Email, l.Company, l.Phone, l.Message, l.CreatedAt, l.Data })
            .ToListAsync();
        return rows.Select(l =>
        {
            var (topic, lang, source) = Extras(l.Data);
            return new LeadItem(l.Id, l.Name, l.Email, l.Company, l.Phone, l.Message,
                DateTime.SpecifyKind(l.CreatedAt, DateTimeKind.Utc), topic, lang, source);
        }).ToList();
    }

    /// <summary>topic / lang / source from the stored payload; missing or malformed data gives nulls.</summary>
    private static (string? Topic, string? Lang, string? Source) Extras(string? data)
    {
        if (string.IsNullOrEmpty(data)) return (null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null, null);
            string? S(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return (S("topic"), S("lang"), S("source"));
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }
}
