using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace District50.Silo.Auth;

public sealed class AuthOptions
{
    public const string DefaultDevSigningKey = "district50-dev-signing-key-change-in-production-min-32-chars!";

    public string Issuer { get; set; } = "district50";
    public string Audience { get; set; } = "district50-residents";
    public string SigningKey { get; set; } = DefaultDevSigningKey;
    public string? OidcAuthority { get; set; }
    public int TokenLifetimeHours { get; set; } = 72;
}

public sealed record AuthSessionResponseDto(
    string AccessToken,
    string UserId,
    string ResidentId,
    string ShardId,
    string DisplayName,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Issues and validates HMAC-SHA256 JWT tokens for verified human residents (P0 Security).
/// Production deployments can additionally configure OIDC Authority (Clerk / Auth0 / Entra) via Auth:OidcAuthority.
/// </summary>
public sealed class District50AuthService(AuthOptions options)
{
    public const string ResidentIdClaimType = "d50_resident_id";
    public const string ShardIdClaimType = "d50_shard_id";

    private readonly SymmetricSecurityKey _signingKey = new(Encoding.UTF8.GetBytes(
        options.SigningKey.Length >= 32
            ? options.SigningKey
            : options.SigningKey.PadRight(32, '0')));

    public SymmetricSecurityKey SigningKey => _signingKey;

    public AuthSessionResponseDto IssueToken(string userId, string residentId, string shardId, string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(residentId);

        var now = DateTimeOffset.UtcNow;
        var expires = now.AddHours(Math.Clamp(options.TokenLifetimeHours, 1, 720));

        Claim[] claims =
        [
            new(JwtRegisteredClaimNames.Sub, userId),
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, displayName),
            new(ResidentIdClaimType, residentId),
            new(ShardIdClaimType, shardId),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        ];

        var creds = new SigningCredentials(_signingKey, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: options.Issuer,
            audience: options.Audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: expires.UtcDateTime,
            signingCredentials: creds);

        var jwt = new JwtSecurityTokenHandler().WriteToken(token);
        return new AuthSessionResponseDto(jwt, userId, residentId, shardId, displayName, expires);
    }

    public static string? GetVerifiedUserId(ClaimsPrincipal? principal) =>
        principal?.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? principal?.FindFirstValue(JwtRegisteredClaimNames.Sub);

    public static string? GetVerifiedResidentId(ClaimsPrincipal? principal) =>
        principal?.FindFirstValue(ResidentIdClaimType);

    public TokenValidationParameters CreateValidationParameters() => new()
    {
        ValidateIssuer = true,
        ValidIssuer = options.Issuer,
        ValidateAudience = true,
        ValidAudience = options.Audience,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = _signingKey,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromMinutes(2)
    };
}
