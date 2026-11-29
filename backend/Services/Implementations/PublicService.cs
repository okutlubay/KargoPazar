using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KargoPazar.Data;
using KargoPazar.Middleware;
using KargoPazar.Models.Domain;
using KargoPazar.Models.DTOs;
using KargoPazar.Models.Enums;
using KargoPazar.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace KargoPazar.Services.Implementations;

/// <summary>Unauthenticated endpoints used by the landing page.</summary>
public partial class PublicService : IPublicService
{
    private const int MaxTrackTokens = 25;

    private readonly AppDbContext _db;
    private readonly StateStore _store;
    private readonly ICollectionRegistry _registry;
    private readonly ISeedService _seed;
    private readonly LeadNotifier _notifier;

    public PublicService(AppDbContext db, StateStore store, ICollectionRegistry registry, ISeedService seed, LeadNotifier notifier)
    {
        _db = db;
        _store = store;
        _registry = registry;
        _seed = seed;
        _notifier = notifier;
    }

    /// <summary>
    /// Carrier fields the landing may see: names, colors, coverage, transit days, on-time rates and
    /// service features. Cost inputs (base / perLb tables, residential fee, fuel, volume tiers) and the
    /// rate cards (markups, agreements) are never sent; prices come from POST /api/public/quote.
    /// </summary>
    private static readonly HashSet<string> PrivateCarrierFields = new(StringComparer.Ordinal) { "fuelPct", "volumeTiers", "addressCorrectionFee" };
    private static readonly HashSet<string> PrivateServiceFields = new(StringComparer.Ordinal) { "base", "perLb", "resFee" };

    public static string PublicCarrierJson(string carrierJson)
    {
        if (JsonNode.Parse(carrierJson) is not JsonObject c) return carrierJson;
        foreach (var f in PrivateCarrierFields) c.Remove(f);
        if (c["services"] is JsonArray services)
            foreach (var s in services.OfType<JsonObject>())
                foreach (var f in PrivateServiceFields) s.Remove(f);
        return c.ToJsonString();
    }

    public async Task<string> GetPricingConfigJsonAsync()
    {
        await _seed.EnsureSeededAsync();
        var carriers = (await _store.ReadCollectionAsync(_registry.Find("carriers")!)).Select(PublicCarrierJson).ToList();
        var countries = await _store.ReadCollectionAsync(_registry.Find("countries")!);
        var zipCity = await _store.ReadCollectionAsync(_registry.Find("zip_city")!);

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, StateMapper.WriterOptions))
        {
            w.WriteStartObject();
            WriteArray(w, "carriers", carriers);
            WriteArray(w, "countries", countries);
            WriteArray(w, "zipCity", zipCity);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // Parsed carriers + rate cards for quotes, reloaded at most every 30 s (panel edits show up quickly).
    private static (DateTime At, JsonArray Carriers, JsonObject? RateCards)? _tariffCache;
    private static readonly SemaphoreSlim TariffLock = new(1, 1);
    private static readonly TimeSpan TariffTtl = TimeSpan.FromSeconds(30);

    private async Task<(JsonArray Carriers, JsonObject? RateCards)> TariffAsync()
    {
        if (_tariffCache is { } c && DateTime.UtcNow - c.At < TariffTtl) return (c.Carriers, c.RateCards);
        await TariffLock.WaitAsync();
        try
        {
            if (_tariffCache is { } c2 && DateTime.UtcNow - c2.At < TariffTtl) return (c2.Carriers, c2.RateCards);
            await _seed.EnsureSeededAsync();
            var rows = await _store.ReadCollectionAsync(_registry.Find("carriers")!);
            var carriers = new JsonArray(rows.Select(r => JsonNode.Parse(r)).ToArray());
            var rcJson = await _db.AppDocuments.AsNoTracking().Where(d => d.Name == "rate_cards").Select(d => d.Data).FirstOrDefaultAsync();
            var rateCards = rcJson is null ? null : JsonNode.Parse(rcJson) as JsonObject;
            _tariffCache = (DateTime.UtcNow, carriers, rateCards);
            return (carriers, rateCards);
        }
        finally
        {
            TariffLock.Release();
        }
    }

    /// <summary>Drops the cached tariff (tests, or after a reseed).</summary>
    public static void ClearTariffCache() => _tariffCache = null;

    private static readonly string[] Hubs = { "NJ01", "LA01" };
    private static readonly HashSet<string> Plans = new(StringComparer.Ordinal) { "starter", "professional", "enterprise" };
    private const double CubicCmPerCubicIn = 16.387064;

    public async Task<object> QuoteAsync(QuoteRequest req)
    {
        var zip = (req.Zip ?? "").Trim();
        if (!ZipFormat().IsMatch(zip)) throw new ApiException(400, ErrorCodes.Validation, "zip must be a 5 digit US ZIP code");
        var p = req.Pkg ?? throw new ApiException(400, ErrorCodes.Validation, "pkg is required");
        static double Clamp(double v, double max) => double.IsFinite(v) ? Math.Clamp(v, 0, max) : 0;
        var pkg = new Package(Clamp(p.LengthIn, 200), Clamp(p.WidthIn, 200), Clamp(p.HeightIn, 200), Clamp(p.WeightLb, 1000));
        if (pkg.WeightLb <= 0) throw new ApiException(400, ErrorCodes.Validation, "pkg.weightLb must be greater than 0");
        var state = (req.State ?? "").Trim().ToUpperInvariant();
        if (state.Length > 2) state = state[..2];
        var plan = req.Plan is not null && Plans.Contains(req.Plan) ? req.Plan : "starter";
        var (carriers, rateCards) = await TariffAsync();

        if (string.Equals(req.Mode, "firstMile", StringComparison.Ordinal))
        {
            var origin = (req.Origin ?? "").Trim().ToUpperInvariant();
            if (origin.Length != 2 || !origin.All(char.IsAsciiLetterUpper)) throw new ApiException(400, ErrorCodes.Validation, "origin must be a 2 letter country code");
            var weightKg = RateEngine.Round2(pkg.WeightLb / RateEngine.LbPerKg);
            var cm3 = pkg.LengthIn * pkg.WidthIn * pkg.HeightIn * CubicCmPerCubicIn;
            var nj = RateEngine.ZoneFor("NJ01", zip);
            var la = RateEngine.ZoneFor("LA01", zip);
            var bestHub = la < nj ? "LA01" : "NJ01";
            // Headline: door to door with the direct last mile (App.vue quoteFirstMile, volumetric /5000).
            var direct = RateEngine.FirstMile(carriers, rateCards, origin, weightKg, RateEngine.Round2(cm3 / 5000), bestHub, "direct", zip, state, pkg, plan);
            // Packages: first mile to each hub (volumetric /6000) + that hub's last mile rate shop (calcCompare.js).
            var packages = Hubs.ToDictionary(h => h, h => new
            {
                firstMile = RateEngine.FirstMile(carriers, rateCards, origin, weightKg, RateEngine.Round2(cm3 / 6000), h, "store", null, null, pkg, plan),
                quotes = RateEngine.RateShop(carriers, h, zip, state, pkg, true, plan, rateCards),
            });
            return new { direct, packages };
        }

        var hubs = (req.Hubs is { Length: > 0 } ? req.Hubs : Hubs).Where(h => Hubs.Contains(h)).Distinct().ToArray();
        if (hubs.Length == 0) throw new ApiException(400, ErrorCodes.Validation, "hubs must contain NJ01 and/or LA01");
        return new { quotes = hubs.ToDictionary(h => h, h => RateEngine.RateShop(carriers, h, zip, state, pkg, true, plan, rateCards)) };
    }

    [GeneratedRegex(@"^\d{5}$")]
    private static partial Regex ZipFormat();

    private static void WriteArray(Utf8JsonWriter w, string name, List<string> items)
    {
        w.WritePropertyName(name);
        w.WriteStartArray();
        foreach (var i in items) w.WriteRawValue(i);
        w.WriteEndArray();
    }

    [GeneratedRegex(@"[\s,;]+")]
    private static partial Regex TokenSplit();

    /// <summary>Same matching as trackLookup() in the panel: tracking no or shipment id, then order id / channel order no, then reference.</summary>
    public async Task<string> TrackJsonAsync(string? query)
    {
        var tokens = TokenSplit().Split(query ?? "").Select(t => t.Trim()).Where(t => t.Length > 0 && t.Length <= 64)
            .Distinct().Take(MaxTrackTokens).ToList();
        if (tokens.Count == 0) throw ApiException.BadRequest(ErrorCodes.Validation, "Tracking number required");
        await _seed.EnsureSeededAsync();

        var upper = tokens.Select(t => t.ToUpperInvariant()).ToList();
        var shipments = _db.Collection("shipments").AsNoTracking();

        var direct = await shipments
            .Where(s => upper.Contains(EF.Property<string>(s, "tracking_no")) || upper.Contains(EF.Property<string>(s, "id"))
                        || tokens.Contains(EF.Property<string>(s, "tracking_no")) || tokens.Contains(EF.Property<string>(s, "id")))
            .Select(s => EF.Property<string>(s, "data")).ToListAsync();
        var directDocs = direct.Select(d => JsonNode.Parse(d)!.AsObject()).Where(s => !IsTest(s)).ToList();

        var carriers = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var c in await _store.ReadCollectionAsync(_registry.Find("carriers")!))
            if (JsonNode.Parse(c) is JsonObject co && co["code"]?.GetValueKind() == JsonValueKind.String)
                carriers[co["code"]!.GetValue<string>()] = co;

        List<JsonObject>? workspaceShipments = null;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, StateMapper.WriterOptions))
        {
            w.WriteStartArray();
            foreach (var tok in tokens)
            {
                var t = tok.ToUpperInvariant();
                var matches = directDocs.Where(s => Eq(s["trackingNo"], t) || Eq(s["id"], t)).ToList();

                if (matches.Count == 0)
                {
                    var order = await _db.Collection("orders").AsNoTracking()
                        .Where(o => EF.Property<string>(o, "id") == tok || EF.Property<string>(o, "id") == t
                                    || EF.Property<string>(o, "channel_order_no") == tok || EF.Property<string>(o, "channel_order_no") == t)
                        .Select(o => new { Id = EF.Property<string>(o, "id"), ShipmentId = EF.Property<string>(o, "shipment_id") })
                        .FirstOrDefaultAsync();
                    if (order is not null)
                    {
                        var rows = await shipments
                            .Where(s => EF.Property<string>(s, "order_id") == order.Id || (order.ShipmentId != null && EF.Property<string>(s, "id") == order.ShipmentId))
                            .Select(s => EF.Property<string>(s, "data")).ToListAsync();
                        matches = rows.Select(d => JsonNode.Parse(d)!.AsObject()).Where(s => !IsTest(s))
                            .OrderByDescending(s => s["createdAt"]?.ToString(), StringComparer.Ordinal).Take(1).ToList();
                    }
                }

                if (matches.Count == 0)
                {
                    var rows = await shipments
                        .Where(s => EF.Property<string>(s, "reference") == tok || EF.Property<string>(s, "reference") == t)
                        .Select(s => EF.Property<string>(s, "data")).Take(5).ToListAsync();
                    matches = rows.Select(d => JsonNode.Parse(d)!.AsObject()).Where(s => !IsTest(s)).Take(1).ToList();
                }

                if (matches.Count == 0)
                {
                    // Workspace accounts keep their shipments in app_records (see Workspace).
                    workspaceShipments ??= (await _db.AppRecords.AsNoTracking()
                            .Where(r => r.Collection.StartsWith(Workspace.StoragePrefix) && !r.Collection.StartsWith(Workspace.EphemeralStoragePrefix) && r.Collection.EndsWith(":shipments"))
                            .Select(r => r.Data).ToListAsync())
                        .Select(d => JsonNode.Parse(d)!.AsObject()).Where(s => !IsTest(s)).ToList();
                    matches = workspaceShipments.Where(s => Eq(s["trackingNo"], t) || Eq(s["id"], t)).ToList();
                    if (matches.Count == 0) matches = workspaceShipments.Where(s => Eq(s["orderId"], t) || Eq(s["reference"], t))
                        .OrderByDescending(s => s["createdAt"]?.ToString(), StringComparer.Ordinal).Take(1).ToList();
                }

                if (matches.Count == 0)
                {
                    w.WriteStartObject();
                    w.WriteString("query", tok);
                    w.WriteBoolean("found", false);
                    w.WriteNull("shipment");
                    w.WriteEndObject();
                    continue;
                }
                foreach (var m in matches)
                {
                    w.WriteStartObject();
                    w.WriteString("query", tok);
                    w.WriteBoolean("found", true);
                    w.WritePropertyName("shipment");
                    PublicShipment(m, carriers).WriteTo(w);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static bool IsTest(JsonObject s) => s["test"] is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    private static bool Eq(JsonNode? n, string upper) =>
        n is JsonValue v && v.GetValueKind() is JsonValueKind.String or JsonValueKind.Number
        && string.Equals(v.ToString().ToUpperInvariant(), upper, StringComparison.Ordinal);

    // Removed everywhere in the public view (customer / recipient contact data).
    private static readonly HashSet<string> ContactKeys = new(StringComparer.Ordinal) { "email", "phone" };
    // Removed from the recipient address: who and where exactly (city/state/zip/country stay).
    private static readonly string[] RecipientKeys = { "name", "company", "line1", "line2" };
    // Internal cost / margin data.
    private static readonly string[] InternalKeys = { "cost", "pricing", "walletCharge", "account", "scaleReading" };

    /// <summary>Stored shipment shape minus personal and internal fields, plus carrierName/serviceName.</summary>
    private static JsonObject PublicShipment(JsonObject s, Dictionary<string, JsonObject> carriers)
    {
        var view = s.DeepClone().AsObject();
        StripContacts(view);
        foreach (var k in InternalKeys) view.Remove(k);
        if (view["to"] is JsonObject to) foreach (var k in RecipientKeys) to.Remove(k);

        string? carrierCode = s["carrier"]?.GetValueKind() == JsonValueKind.String ? s["carrier"]!.GetValue<string>() : null;
        string? serviceCode = s["service"]?.GetValueKind() == JsonValueKind.String ? s["service"]!.GetValue<string>() : null;
        JsonNode? carrierName = null, serviceName = null;
        if (carrierCode is not null && carriers.TryGetValue(carrierCode, out var carrier))
        {
            carrierName = carrier["name"]?.DeepClone();
            if (carrier["services"] is JsonArray services)
                foreach (var sv in services)
                    if (sv is JsonObject so && so["code"]?.ToString() == serviceCode) { serviceName = so["name"]?.DeepClone(); break; }
        }
        view["carrierName"] = carrierName ?? s["carrier"]?.DeepClone();
        view["serviceName"] = serviceName ?? s["service"]?.DeepClone();
        return view;
    }

    private static void StripContacts(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var k in o.Select(kv => kv.Key).Where(ContactKeys.Contains).ToList()) o.Remove(k);
                foreach (var kv in o) StripContacts(kv.Value);
                break;
            case JsonArray a:
                foreach (var x in a) StripContacts(x);
                break;
        }
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailPattern();

    private static string? Field(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Known fields go to typed columns; the whole payload (topic, lang, consent, ...) to data.</summary>
    public async Task<long> CreateLeadAsync(JsonElement payload, string? ip, string? userAgent)
    {
        if (payload.ValueKind != JsonValueKind.Object) throw ApiException.BadRequest(ErrorCodes.Validation, "JSON object expected");
        var raw = payload.GetRawText();
        if (raw.Length > 20_000) throw ApiException.BadRequest(ErrorCodes.Validation, "payload too large");
        var name = Field(payload, "name")?.Trim() ?? "";
        var email = Field(payload, "email")?.Trim() ?? "";
        var company = Field(payload, "company");
        var phone = Field(payload, "phone");
        var message = Field(payload, "message");
        if (name.Length is 0 or > 160) throw ApiException.BadRequest(ErrorCodes.Validation, "name is required (max 160 chars)");
        if (email.Length > 190 || !EmailPattern().IsMatch(email)) throw ApiException.BadRequest(ErrorCodes.Validation, "a valid email is required");
        if (company is { Length: > 160 }) throw ApiException.BadRequest(ErrorCodes.Validation, "company max 160 chars");
        if (phone is { Length: > 40 }) throw ApiException.BadRequest(ErrorCodes.Validation, "phone max 40 chars");
        if (message is { Length: > 4000 }) throw ApiException.BadRequest(ErrorCodes.Validation, "message max 4000 chars");

        var lead = new Lead
        {
            Name = name,
            Email = email,
            Company = string.IsNullOrWhiteSpace(company) ? null : company.Trim(),
            Phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim(),
            Message = string.IsNullOrWhiteSpace(message) ? null : message.Trim(),
            Ip = ip is { Length: > 64 } ? ip[..64] : ip,
            UserAgent = userAgent is { Length: > 255 } ? userAgent[..255] : userAgent,
            CreatedAt = DateTime.UtcNow,
            Data = raw
        };
        _db.Leads.Add(lead);
        await _db.SaveChangesAsync();
        _notifier.Notify(lead, Field(payload, "topic"));
        return lead.Id;
    }
}
