using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using KargoPazar.Data;
using KargoPazar.Models.Domain;
using KargoPazar.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace KargoPazar.Services.Implementations;

/// <summary>
/// Loads the embedded seed (frontend/src/app/data/seed/*.json, linked into the assembly),
/// resolves relative dates against "now" like resolveDates() in the panel's db.js, and
/// (re)seeds the database in one transaction. The demo password is stored as a BCrypt hash.
/// </summary>
public class SeedService : ISeedService
{
    public const string DefaultSeedVersion = "2026.12.1";
    public const string DefaultPassword = "Demo123!";
    public const string DefaultTimeZone = "Europe/Istanbul";
    private const string ResourcePrefix = "KargoPazar.Seed.";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> RawSeed = new(LoadRaw);
    private static readonly SemaphoreSlim SeedLock = new(1, 1);

    private readonly AppDbContext _db;
    private readonly StateStore _store;
    private readonly ILogger<SeedService> _logger;
    private readonly TimeZoneInfo _tz;
    // Passwords of the accounts created at startup come only from configuration (App Runner env
    // Seed__AdminPassword / Seed__WorkspacePassword). Without one, that account is not created.
    private readonly string? _adminPassword;
    private readonly string? _workspacePassword;

    public SeedService(AppDbContext db, StateStore store, IConfiguration config, ILogger<SeedService> logger)
    {
        _db = db;
        _store = store;
        _logger = logger;
        SeedVersion = ConfiguredSeedVersion(config);
        _adminPassword = string.IsNullOrWhiteSpace(config["Seed:AdminPassword"]) ? null : config["Seed:AdminPassword"];
        _workspacePassword = string.IsNullOrWhiteSpace(config["Seed:WorkspacePassword"]) ? null : config["Seed:WorkspacePassword"];
        _tz = StateMapper.FindTimeZone(config["Seed:TimeZone"] ?? DefaultTimeZone);
    }

    public string SeedVersion { get; }

    public static string ConfiguredSeedVersion(IConfiguration config) =>
        string.IsNullOrWhiteSpace(config["Seed:Version"]) ? DefaultSeedVersion : config["Seed:Version"]!;

    /// <summary>Raw seed file text by collection name (file name without .json).</summary>
    public static IReadOnlyDictionary<string, string> Raw => RawSeed.Value;

    private static IReadOnlyDictionary<string, string> LoadRaw()
    {
        var asm = Assembly.GetExecutingAssembly();
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var res in asm.GetManifestResourceNames())
        {
            if (!res.StartsWith(ResourcePrefix, StringComparison.Ordinal) || !res.EndsWith(".json", StringComparison.Ordinal)) continue;
            var name = res[ResourcePrefix.Length..^".json".Length];
            using var s = asm.GetManifestResourceStream(res)!;
            using var r = new StreamReader(s);
            result[name] = r.ReadToEnd();
        }
        if (result.Count == 0) throw new InvalidOperationException("No embedded seed files found");
        return result;
    }

    public IReadOnlyDictionary<string, string> ResolvedSeed(DateTimeOffset now) => Resolve(now, _tz);

    public static IReadOnlyDictionary<string, string> Resolve(DateTimeOffset now, TimeZoneInfo tz)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, raw) in Raw)
        {
            var node = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false });
            result[name] = StateMapper.ToJson(StateMapper.ResolveDates(node, now, tz));
        }
        return result;
    }

    // Former built-in default passwords of the admin and workspace accounts. They are in the git
    // history, so an account still using one gets the configured password at startup.
    private static readonly string[] LeakedPasswords = { "Istanbul34$", "Fenece#26" };
    private static int _rotationDone;

    /// <summary>
    /// Once per process: the platform admin and workspace accounts whose password is still a former
    /// default get the configured Seed:AdminPassword / Seed:WorkspacePassword. Passwords changed in
    /// the panel are left alone.
    /// </summary>
    private async Task RotateLeakedPasswordsAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _rotationDone, 1) == 1) return;
        foreach (var (id, password) in new[] { (PlatformAdmin.UserId, _adminPassword), (WorkspaceAccount.UserId, _workspacePassword) })
        {
            if (password is null) continue;
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
            if (user?.PasswordHash is null) continue;
            if (!LeakedPasswords.Any(p => BCrypt.Net.BCrypt.Verify(p, user.PasswordHash))) continue;
            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(password, workFactor: 11);
            await _db.SaveChangesAsync(ct);
            _logger.LogWarning("Account {UserId} still used a former default password: replaced with the configured one", id);
        }
        _db.ChangeTracker.Clear();
    }

    public async Task EnsureSeededAsync(CancellationToken ct = default)
    {
        await RotateLeakedPasswordsAsync(ct);
        if (await DemoUserExistsAsync(ct) && (_adminPassword is null || await PlatformAdminExistsAsync(ct))
            && (_workspacePassword is null || await WorkspaceAccountExistsAsync(ct))
            && !await WorkspaceOriginPointsMissingAsync(ct) && !await WorkspaceProductsMissingAsync(ct) && !NeedsReseed(await StoredSeedVersionAsync(ct))
            && !await DemoDatesStaleAsync(ct)) return;
        await SeedLock.WaitAsync(ct);
        try
        {
            if (!await DemoUserExistsAsync(ct))
            {
                _logger.LogInformation("Database has no demo user: seeding demo data");
                await ReseedAsync(null, ct);
            }
            else
            {
                // A new seed version (e.g. after a deploy that changed the demo data) replaces the demo
                // data. ReplaceAllAsync keeps the platform admin user.
                var stored = await StoredSeedVersionAsync(ct);
                if (NeedsReseed(stored))
                {
                    _logger.LogInformation("Seed version changed ({Stored} -> {Version}): reseeding demo data", stored ?? "none", SeedVersion);
                    await ReseedAsync(null, ct);
                }
                else if (await DemoDatesStaleAsync(ct))
                {
                    // Seed dates are relative ("2 days ago"); loaded on an earlier day they drift into the
                    // past, so the shared demo data is reloaded against today once per local day.
                    _logger.LogInformation("Demo data was resolved on an earlier day: reseeding so its dates follow today");
                    await ReseedAsync(null, ct);
                }
            }
            if (_adminPassword is null && !await PlatformAdminExistsAsync(ct))
                _logger.LogWarning("Seed:AdminPassword is not configured: the platform administrator account is not created");
            else if (!await PlatformAdminExistsAsync(ct))
            {
                _logger.LogInformation("Creating the platform administrator account");
                _db.Users.Add(PlatformAdmin.CreateUser(_adminPassword!));
                await _db.SaveChangesAsync(ct);
                _db.ChangeTracker.Clear();
            }
            if (_workspacePassword is null && !await WorkspaceAccountExistsAsync(ct))
                _logger.LogWarning("Seed:WorkspacePassword is not configured: the workspace account is not created");
            else if (!await WorkspaceAccountExistsAsync(ct))
            {
                _logger.LogInformation("Creating the workspace account {Username}", WorkspaceAccount.Username);
                var now = DateTime.UtcNow;
                _db.Users.Add(WorkspaceAccount.CreateUser(_workspacePassword!, now));
                if (!await _db.Companies.AnyAsync(c => c.Id == WorkspaceAccount.CompanyId, ct)) _db.Companies.Add(WorkspaceAccount.CreateCompany(now));
                if (!await _db.Wallets.AnyAsync(w => w.Id == WorkspaceAccount.WalletId, ct)) _db.Wallets.Add(WorkspaceAccount.CreateWallet());
                var prefix = Workspace.Prefix(WorkspaceAccount.UserId);
                if (!await _db.AppDocuments.AnyAsync(d => d.Name.StartsWith(prefix), ct))
                {
                    var (records, documents) = WorkspaceAccount.InitialData(WorkspaceAccount.UserId, now);
                    _db.AppRecords.AddRange(records);
                    _db.AppDocuments.AddRange(documents);
                }
                await _db.SaveChangesAsync(ct);
                _db.ChangeTracker.Clear();
            }
            else
            {
                if (await WorkspaceOriginPointsMissingAsync(ct))
                {
                    // Workspaces created before origin points existed get the Türkiye starting points once.
                    int i = 0;
                    foreach (var p in WorkspaceAccount.OriginPoints(DateTime.UtcNow))
                        _db.AppRecords.Add(new AppRecord { Collection = OriginPointsStorage, Id = p["id"]!.GetValue<string>(), SortOrder = i++, Data = StateMapper.ToJson(p) });
                    await _db.SaveChangesAsync(ct);
                    _db.ChangeTracker.Clear();
                }
                if (await WorkspaceProductsMissingAsync(ct))
                {
                    // Workspaces created before the starter catalog get it once (an empty catalog only).
                    int i = 0;
                    foreach (var p in WorkspaceAccount.StarterProducts(DateTime.UtcNow))
                        _db.AppRecords.Add(new AppRecord { Collection = ProductsStorage, Id = p["sku"]!.GetValue<string>(), SortOrder = i++, Data = StateMapper.ToJson(p) });
                    await _db.SaveChangesAsync(ct);
                    _db.ChangeTracker.Clear();
                    _logger.LogInformation("Added the starter catalog to the workspace account");
                }
            }
        }
        finally
        {
            SeedLock.Release();
        }
    }

    /// <summary>
    /// True when the stored seed version differs from the configured one. A stored version that is
    /// newer than ours is left alone, so an old instance still running during a rolling deploy does
    /// not reseed back to its older data.
    /// </summary>
    private bool NeedsReseed(string? stored)
    {
        if (string.Equals(stored, SeedVersion, StringComparison.Ordinal)) return false;
        if (stored is not null && Version.TryParse(stored, out var s) && Version.TryParse(SeedVersion, out var c) && s > c) return false;
        return true;
    }

    // Local date (Seed:TimeZone) on which the stored demo data was last confirmed current, so the
    // per-request check reads the database at most once per day per process.
    private static DateOnly _datesFreshOn;

    /// <summary>
    /// True when the shared demo data was seeded on an earlier local day than today. Only when the
    /// stored seed is exactly this instance's version: an older instance still running during a
    /// rolling deploy must not reload its own older seed over the newer one.
    /// </summary>
    private async Task<bool> DemoDatesStaleAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _tz).DateTime);
        if (_datesFreshOn == today) return false;
        if (!string.Equals(await StoredSeedVersionAsync(ct), SeedVersion, StringComparison.Ordinal)) return false;
        var seededAt = await _db.AppMeta.AsNoTracking().Where(m => m.Name == StateStore.MetaSeededAt).Select(m => m.Value).FirstOrDefaultAsync(ct);
        if (seededAt is not null && DateTimeOffset.TryParse(seededAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, _tz).DateTime) >= today)
        {
            _datesFreshOn = today;
            return false;
        }
        return true;
    }

    private Task<string?> StoredSeedVersionAsync(CancellationToken ct) =>
        _db.AppMeta.AsNoTracking().Where(m => m.Name == StateStore.MetaSeedVersion).Select(m => m.Value).FirstOrDefaultAsync(ct);

    /// <summary>The shared demo account (any user that is neither the platform admin nor a workspace).</summary>
    private Task<bool> DemoUserExistsAsync(CancellationToken ct) =>
        _db.Users.AnyAsync(u => (u.Role == null || u.Role != PlatformAdmin.Role) && !u.Id.StartsWith(Workspace.UserIdPrefix), ct);

    private static readonly string OriginPointsStorage = Workspace.Prefix(WorkspaceAccount.UserId) + "origin_points";

    private static readonly string ProductsStorage = Workspace.Prefix(WorkspaceAccount.UserId) + "products";

    private async Task<bool> WorkspaceProductsMissingAsync(CancellationToken ct) =>
        await WorkspaceAccountExistsAsync(ct) && !await _db.AppRecords.AnyAsync(r => r.Collection == ProductsStorage, ct);

    private async Task<bool> WorkspaceOriginPointsMissingAsync(CancellationToken ct) =>
        await WorkspaceAccountExistsAsync(ct) && !await _db.AppRecords.AnyAsync(r => r.Collection == OriginPointsStorage, ct);

    private Task<bool> WorkspaceAccountExistsAsync(CancellationToken ct) =>
        _db.Users.AnyAsync(u => u.Id == WorkspaceAccount.UserId || u.Username == WorkspaceAccount.Username, ct);

    private Task<bool> PlatformAdminExistsAsync(CancellationToken ct) =>
        _db.Users.AnyAsync(u => u.Id == PlatformAdmin.UserId || u.Username == PlatformAdmin.Username, ct);

    public async Task ReseedAsync(DateTimeOffset? now = null, CancellationToken ct = default)
    {
        var resolved = ResolvedSeed(now ?? DateTimeOffset.UtcNow);
        var docs = new List<JsonDocument>();
        try
        {
            var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (name, json) in resolved)
            {
                var d = JsonDocument.Parse(json);
                docs.Add(d);
                data[name] = d.RootElement;
            }

            string userId = "USR-001";
            string password = DefaultPassword;
            if (data.TryGetValue(CollectionRegistry.UserDoc, out var user) && user.ValueKind == JsonValueKind.Object)
            {
                if (user.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) userId = id.GetString()!;
                if (user.TryGetProperty("password", out var pw) && pw.ValueKind == JsonValueKind.String && pw.GetString()!.Length > 0)
                    password = pw.GetString()!;
            }

            var hash = BCrypt.Net.BCrypt.HashPassword(password, workFactor: 11);
            await _store.ReplaceAllAsync(data, userId, hash, SeedVersion);
            _logger.LogInformation("Seeded {Count} collections (seed {Version})", data.Count, SeedVersion);
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }
    }
}

/// <summary>
/// The platform administrator: sees only the Yönetim (admin) module, has no company or wallet,
/// and survives demo resets (ReplaceAllAsync keeps users with this role and workspace accounts).
/// </summary>
public static class PlatformAdmin
{
    public const string Role = "platform_admin";
    public const string UserId = "USR-ADMIN";
    public const string Username = "admin";
    public const string Email = "admin@kargopazar.com";
    public const string Name = "Platform Yöneticisi";

    public static User CreateUser(string password)
    {
        var now = DateTime.UtcNow;
        var profile = new JsonObject
        {
            ["id"] = UserId,
            ["username"] = Username,
            ["name"] = Name,
            ["email"] = Email,
            ["role"] = Role,
            ["isPlatformAdmin"] = true,
            ["createdAt"] = StateMapper.FormatIso(now),
            ["preferences"] = new JsonObject { ["lang"] = "tr", ["units"] = "metric", ["currency"] = "TRY", ["dateFormat"] = "locale" }
        };
        return new User
        {
            Id = UserId,
            Username = Username,
            Email = Email,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(password, workFactor: 11),
            Name = Name,
            Role = Role,
            CompanyId = null,
            CreatedAt = now,
            Profile = StateMapper.ToJson(profile)
        };
    }
}

/// <summary>Seeds an empty database at startup without blocking or crashing the app when MySQL is unreachable.</summary>
public class SeedOnStartupService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SeedOnStartupService> _logger;

    public SeedOnStartupService(IServiceScopeFactory scopes, ILogger<SeedOnStartupService> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        for (int attempt = 1; attempt <= 10 && !stoppingToken.IsCancellationRequested; attempt++)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ISeedService>().EnsureSeededAsync(stoppingToken);
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Startup seed check failed (attempt {Attempt}/10)", attempt);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * attempt)), stoppingToken);
            }
        }
    }
}
