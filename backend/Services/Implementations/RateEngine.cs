using System.Text.Json.Nodes;

namespace KargoPazar.Services.Implementations;

/// <summary>
/// Server side port of the platform pricing in frontend/src/shared/rateEngine.js (quoteService,
/// eligibleServices, rateShop, firstMileQuote) for the public landing quotes. Only the platform
/// price path is ported (plan markup, carrier agreement tier discount, min label fee): landing
/// visitors have no customer card, own carrier account or dynamic override. Arithmetic uses
/// doubles and JS rounding so results match the browser engine to the cent.
/// Tariff inputs (carrier cost tables, markups, agreements) never leave the server: callers get
/// <see cref="PublicQuote"/> / <see cref="PublicFirstMile"/> with sell prices only.
/// </summary>
public static class RateEngine
{
    private const double JsEpsilon = 2.220446049250313e-16;
    private const int DimDivisor = 139;
    public const double LbPerKg = 2.20462;

    /// <summary>zoneTable[hub][first ZIP digit] (shared/carriers.js ZONE_TABLE).</summary>
    private static readonly Dictionary<string, int[]> ZoneTable = new()
    {
        ["NJ01"] = new[] { 2, 2, 3, 4, 5, 6, 6, 7, 8, 8 },
        ["LA01"] = new[] { 8, 8, 8, 7, 7, 6, 5, 5, 4, 2 },
    };

    private static readonly (string? Hub, int From, int To, int Zone)[] ZoneOverrides =
    {
        (null, 967, 968, 8), (null, 995, 999, 8), ("LA01", 970, 994, 4),
    };

    private static readonly HashSet<string> UsHubs = new() { "NJ01", "LA01" };

    /// <summary>PLATFORM_RATES defaults, overridden by rate_cards.platform.</summary>
    private static readonly Dictionary<string, double> DefaultMarkup = new() { ["starter"] = 0.28, ["professional"] = 0.2, ["enterprise"] = 0.14 };

    private static readonly Dictionary<string, int> FirstMileDays = new() { ["GB"] = 5, ["TR"] = 6, ["DE"] = 5 };

    // ---- JS compatible helpers -------------------------------------------------------------

    /// <summary>Math.round((n + Number.EPSILON) * 100) / 100</summary>
    public static double Round2(double n) => JsRound((n + JsEpsilon) * 100) / 100;

    private static double Round4(double n) => JsRound((n + JsEpsilon) * 10000) / 10000;

    private static double JsRound(double x) => Math.Floor(x + 0.5);

    private static double Num(JsonNode? n)
    {
        if (n is null) return 0;
        try
        {
            var v = n.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.Number => n.GetValue<double>(),
                System.Text.Json.JsonValueKind.String => double.TryParse(n.GetValue<string>(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0,
                _ => 0,
            };
            return double.IsFinite(v) ? v : 0;
        }
        catch { return 0; }
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static JsonNode? ZoneVal(JsonNode? map, int zone) => map?[zone.ToString()];

    // ---- engine ----------------------------------------------------------------------------

    public static int ZoneFor(string hub, string? toZip)
    {
        var digits = new string((toZip ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length == 0 || !ZoneTable.TryGetValue(hub, out var table)) return 5;
        if (digits.Length >= 3)
        {
            var zip3 = int.Parse(digits[..3]);
            foreach (var o in ZoneOverrides)
                if ((o.Hub is null || o.Hub == hub) && zip3 >= o.From && zip3 <= o.To) return o.Zone;
        }
        return table[digits[0] - '0'];
    }

    public static string ZoneGroup(int zone) => zone <= 4 ? "near" : zone <= 6 ? "mid" : "far";

    public static (double ActualLb, int DimWeightLb, int BillableLb) BillableWeight(Package pkg)
    {
        double l = pkg.LengthIn, w = pkg.WidthIn, h = pkg.HeightIn, actual = pkg.WeightLb;
        var dim = l > 0 && w > 0 && h > 0 ? (int)Math.Ceiling(Round4(l * w * h / DimDivisor)) : 0;
        var ceilActual = (int)Math.Ceiling(Round4(actual));
        return (actual, dim, Math.Max(Math.Max(ceilActual, dim), 1));
    }

    private static double Markup(JsonObject? rateCards, string plan)
    {
        var m = rateCards?["platform"]?["markup"];
        if (m?[plan] is { } v) return Num(v);
        if (DefaultMarkup.TryGetValue(plan, out var d)) return d;
        return m?["starter"] is { } s ? Num(s) : DefaultMarkup["starter"];
    }

    private static double MinLabelFee(JsonObject? rateCards) =>
        rateCards?["platform"]?["minLabelFee"] is { } v ? Num(v) : 0.35;

    private static double AgreementDiscount(JsonObject? rateCards, string carrierCode)
    {
        if (rateCards?["carrierAgreements"] is not JsonArray list) return 0;
        var a = list.FirstOrDefault(x => Str(x?["carrier"]) == carrierCode);
        return a is null ? 0 : Num(a["activeTierDiscountPct"]);
    }

    /// <summary>quoteService platform path (insured = false, declared value 0).</summary>
    public static PublicQuote? QuoteService(JsonObject carrier, JsonObject service, string hub, string? toZip, Package pkg, bool residential, string plan, JsonObject? rateCards)
    {
        var zone = ZoneFor(hub, toZip);
        if (ZoneVal(service["base"], zone) is null) return null;
        var (actualLb, dimWeightLb, billableLb) = BillableWeight(pkg);
        var carrierCode = Str(carrier["code"]) ?? "";
        var serviceCode = Str(service["code"]) ?? "";

        var tierDisc = AgreementDiscount(rateCards, carrierCode);
        var baseRaw = Num(ZoneVal(service["base"], zone)) + Num(ZoneVal(service["perLb"], zone)) * Math.Max(0, billableLb - 1);
        if (tierDisc != 0) baseRaw *= 1 - tierDisc;
        var b = Round2(baseRaw);
        var fuel = Round2(b * Num(carrier["fuelPct"]));
        var resFee = residential ? Round2(Num(service["resFee"])) : 0;
        var cost = Round2(b + fuel + resFee);
        var sell = Round2(Math.Max(cost * (1 + Markup(rateCards, plan)), cost + MinLabelFee(rateCards)));

        var eta = Num(ZoneVal(service["transitDays"], zone));
        var onTime = ZoneVal(carrier["onTimeByZone"], zone);
        return new PublicQuote
        {
            Key = $"{carrierCode}-{serviceCode}",
            CarrierCode = carrierCode,
            CarrierName = Str(carrier["name"]) ?? carrierCode,
            ServiceCode = serviceCode,
            ServiceName = Str(service["name"]) ?? serviceCode,
            Level = Str(service["level"]) ?? "standard",
            Hub = hub,
            Zone = zone,
            ZoneGroup = ZoneGroup(zone),
            ActualLb = actualLb,
            DimWeightLb = dimWeightLb,
            BillableLb = billableLb,
            SellPrice = sell,
            Insurance = 0,
            Total = sell,
            EtaDays = eta == 0 ? null : eta,
            OnTimePct = onTime is null ? null : Num(onTime),
            Source = "platform",
        };
    }

    public static IEnumerable<(JsonObject Carrier, JsonObject Service)> EligibleServices(JsonArray carriers, string hub, string? toState, bool residential)
    {
        foreach (var node in carriers)
        {
            if (node is not JsonObject c || Str(c["status"]) != "active") continue;
            if (Str(c["type"]) == "international") continue;
            var code = Str(c["code"]);
            if (code == "EVRI" && UsHubs.Contains(hub)) continue;
            if (c["coverage"] is JsonArray cov && cov.Count > 0 && !cov.Any(x => Str(x) == toState)) continue;
            if (c["originHubs"] is JsonArray oh && oh.Count > 0 && !oh.Any(x => Str(x) == hub)) continue;
            if (c["services"] is not JsonArray services) continue;
            foreach (var sn in services)
            {
                if (sn is not JsonObject s) continue;
                if (s["active"] is JsonValue a && a.TryGetValue<bool>(out var act) && !act) continue;
                if (Bool(s["residentialOnly"]) && !residential) continue;
                if (Bool(s["commercialOnly"]) && residential) continue;
                yield return (c, s);
            }
        }
    }

    /// <summary>rateShop without own accounts: sorted by total, then eta, then key.</summary>
    public static List<PublicQuote> RateShop(JsonArray carriers, string hub, string? toZip, string? toState, Package pkg, bool residential, string plan, JsonObject? rateCards)
    {
        var quotes = new List<PublicQuote>();
        foreach (var (c, s) in EligibleServices(carriers, hub, toState, residential))
            if (QuoteService(c, s, hub, toZip, pkg, residential, plan, rateCards) is { } q) quotes.Add(q);
        quotes.Sort((a, b) =>
        {
            var t = a.Total.CompareTo(b.Total);
            if (t != 0) return t;
            var e = (a.EtaDays ?? 0).CompareTo(b.EtaDays ?? 0);
            return e != 0 ? e : string.CompareOrdinal(a.Key, b.Key);
        });
        return quotes;
    }

    /// <summary>firstMileQuote for one parcel (dropoff handover).</summary>
    public static PublicFirstMile FirstMile(JsonArray carriers, JsonObject? rateCards, string origin, double weightKg, double volumetricKg, string destHub, string lastMile, string? toZip, string? toState, Package pkg, string plan)
    {
        var fm = rateCards?["firstMile"] as JsonObject;
        var o = (fm?[origin] ?? fm?["default"]) as JsonObject;
        const int n = 1;
        var pickup = Round2(Num(o?["dropoffPerParcel"]) * n);
        var consolidation = Round2(Num(o?["consolidationPerParcel"]) * n);
        var rawKg = Math.Max(Math.Max(weightKg, volumetricKg), Num(o?["minAirKg"]));
        var chargeableKg = Math.Ceiling(Round4(rawKg * 2)) / 2;
        var air = o?["airPerKg"];
        var airRate = Num(air?[destHub] ?? air?["NJ01"]);
        var airFreight = Round2(chargeableKg * airRate);
        var customsFee = Round2(Num(fm?["customs"]?["singleParcelFee"]));

        double lastMileAmt;
        double lastMileDays = 0;
        if (lastMile == "store")
        {
            lastMileAmt = Round2(Num(fm?["lastMile"]?["store"]?["perParcel"]) * n);
        }
        else
        {
            var d = fm?["lastMile"]?["direct"];
            PublicQuote? lmq = null;
            if (!string.IsNullOrEmpty(toZip))
            {
                var c = carriers.OfType<JsonObject>().FirstOrDefault(x => Str(x["code"]) == Str(d?["carrier"]));
                var s = (c?["services"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => Str(x["code"]) == Str(d?["service"]));
                if (c is not null && s is not null) lmq = QuoteService(c, s, destHub, toZip, pkg, true, plan, rateCards);
            }
            if (lmq is not null)
            {
                lastMileAmt = Round2(lmq.SellPrice * n);
                lastMileDays = lmq.EtaDays ?? 0;
            }
            else
            {
                lastMileAmt = Round2(Num(d?["fallbackPerParcel"]) * n);
                lastMileDays = 4;
            }
        }
        var total = Round2(pickup + consolidation + airFreight + customsFee + lastMileAmt);
        return new PublicFirstMile
        {
            Origin = origin,
            DestHub = destHub,
            FirstMile = Round2(pickup + consolidation + airFreight),
            CustomsFee = customsFee,
            LastMile = lastMileAmt,
            Total = total,
            EtaDays = (FirstMileDays.TryGetValue(origin, out var days) ? days : 7) + lastMileDays,
        };
    }
}

public record Package(double LengthIn, double WidthIn, double HeightIn, double WeightLb);

/// <summary>A sell price quote: no cost, markup, fuel or discount fields.</summary>
public class PublicQuote
{
    public string Key { get; init; } = "";
    public string CarrierCode { get; init; } = "";
    public string CarrierName { get; init; } = "";
    public string ServiceCode { get; init; } = "";
    public string ServiceName { get; init; } = "";
    public string Level { get; init; } = "standard";
    public string Hub { get; init; } = "";
    public int Zone { get; init; }
    public string ZoneGroup { get; init; } = "";
    public double ActualLb { get; init; }
    public int DimWeightLb { get; init; }
    public int BillableLb { get; init; }
    public double SellPrice { get; init; }
    public double Insurance { get; init; }
    public double Total { get; init; }
    public double? EtaDays { get; init; }
    public double? OnTimePct { get; init; }
    public string Source { get; init; } = "platform";
}

/// <summary>First mile sell prices for one parcel: first mile (pickup + consolidation + air), customs, last mile.</summary>
public class PublicFirstMile
{
    public string Origin { get; init; } = "";
    public string DestHub { get; init; } = "";
    public double FirstMile { get; init; }
    public double CustomsFee { get; init; }
    public double LastMile { get; init; }
    public double Total { get; init; }
    public double EtaDays { get; init; }
}
