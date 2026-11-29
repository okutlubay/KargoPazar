using System.Text.Json;

namespace KargoPazar.Models.DTOs;

// ── Auth ────────────────────────────────────────────────────────────────────

/// <summary>identifier = username or e-mail.</summary>
public record LoginRequest(string? Identifier, string? Password);

public record ChangePasswordRequest(string? Current, string? Next);

public record VerifyPasswordRequest(string? Password);

/// <summary>Login result; UserJson is the composed `user` document (no password).</summary>
public record LoginResult(string Token, DateTime ExpiresAt, string UserJson);

// ── State ───────────────────────────────────────────────────────────────────

/// <summary>
/// One write. op: upsert | delete | setDoc | replaceCollection.
/// position (upsert of a new record only): first (default) | last.
/// </summary>
public record BatchOp(string? Op, string? Collection, string? Id, JsonElement Data, string? Position);

public record BatchRequest(List<BatchOp>? Ops);

public record BatchResult(int Applied);

// ── Public ──────────────────────────────────────────────────────────────────

public record LeadCreated(long Id);

public record ErrorResponse(string Code, string Message);

// ── Public quotes ───────────────────────────────────────────────────────────

public record QuotePackage(double LengthIn, double WidthIn, double HeightIn, double WeightLb);

/// <summary>
/// POST /api/public/quote. mode "domestic": rate shop from the given US hubs (NJ01 / LA01).
/// mode "firstMile": from an origin country (TR, GB, DE ...) to the ZIP via each US hub.
/// plan: starter (default) | professional | enterprise.
/// </summary>
public record QuoteRequest(string? Mode, string[]? Hubs, string? Origin, string? Zip, string? State, QuotePackage? Pkg, string? Plan);
