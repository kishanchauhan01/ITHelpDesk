using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using TicketManagement.Data;
using TicketManagement.DTOs.Auth;
using TicketManagement.DTOs.Exceptions;
using TicketManagement.Models;

namespace TicketManagement.Services;

public interface IAuthService
{
    Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken ct = default);
    Task<AuthResponse> RefreshAsync(RefreshRequest request, CancellationToken ct = default);
    Task LogoutAsync(
        Guid userId,
        string? jti,
        DateTime? accessExpUtc,
        string? refreshToken,
        CancellationToken ct = default
    );
}
public class AuthService(
    AppDbContext db,
    ITokenService tokenService,
    IConnectionMultiplexer redis) : IAuthService
{
    public async Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken ct = default)
    {
        var email = request.Email.Trim().ToLowerInvariant();

        var user = await db.Users
            .FirstOrDefaultAsync(u => u.Email.ToLower() == email, ct);

        if (user is null || !BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash))
        {
            throw new AppException("Invalid email or password.", StatusCodes.Status401Unauthorized);
        }

        if (!user.IsActive)
        {
            throw new AppException("Account is deactivated. Contact your administrator.", StatusCodes.Status403Forbidden);
        }

        var accessToken = tokenService.CreateAccessToken(user);
        var rawRefreshToken = tokenService.GenerateRefreshToken();
        var refreshTokenExpiresAt = DateTime.UtcNow.AddDays(tokenService.GetRefreshTokenDays());

        db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = tokenService.HashToken(rawRefreshToken),
            TokenFamilyId = Guid.NewGuid(),
            ExpiresAt = refreshTokenExpiresAt
        });

        await db.SaveChangesAsync(ct);

        return BuildAuthResponse(user, accessToken, rawRefreshToken, refreshTokenExpiresAt);
    }

    public async Task LogoutAsync(Guid userId, string? jti, DateTime? accessExpUtc, string? refreshToken, CancellationToken ct = default)
    {
        // Blacklist the current accesstoken in redis if provided
        if (!string.IsNullOrWhiteSpace(jti) && accessExpUtc.HasValue)
        {
            var ttl = accessExpUtc.Value - DateTime.UtcNow;
            if (ttl > TimeSpan.Zero)
            {
                var redisDb = redis.GetDatabase();
                await redisDb.StringSetAsync($"revoked:jti:{jti}", "1", ttl);
            }
        }

        // Revoke the refresh token from SQL server if provided
        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            var hash = tokenService.HashToken(refreshToken);
            var storedToken = await db.RefreshTokens
                .FirstOrDefaultAsync(
                    r => r.TokenHash == hash && r.UserId == userId && r.RevokedAt == null,
                    ct);

            if (storedToken is not null)
            {
                storedToken.RevokedAt = DateTime.UtcNow;
                storedToken.RevokedReason = "User logout";
                await db.SaveChangesAsync(ct);
            }
        }
    }

    public async Task<AuthResponse> RefreshAsync(RefreshRequest request, CancellationToken ct = default)
    {
        var incomingHash = tokenService.HashToken(request.RefreshToken);

        var storedToken = await db.RefreshTokens
            .Include(r => r.User)
            .FirstOrDefaultAsync(r => r.TokenHash == incomingHash, ct);

        if (storedToken is null)
        {
            throw new AppException("Invalid refresh token", StatusCodes.Status401Unauthorized);
        }

        // Resuse detection of refresh token
        if (storedToken.RevokedAt is not null)
        {
            var now = DateTime.UtcNow;
            await db.RefreshTokens
                .Where(r => r.TokenFamilyId == storedToken.TokenFamilyId && r.RevokedAt == null)
                .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.RevokedAt, now)
                .SetProperty(r => r.RevokedReason, "Token reuse detected"), ct);

            throw new AppException("Refresh token reuse detected. Please log in again.", StatusCodes.Status401Unauthorized);
        }

        // If token is expired
        if (storedToken.ExpiresAt <= DateTime.UtcNow)
        {
            storedToken.RevokedAt = DateTime.UtcNow;
            storedToken.RevokedReason = "Expired";

            await db.SaveChangesAsync(ct);

            throw new AppException(
                "Refresh token has expired. Please log in again.",
                StatusCodes.Status401Unauthorized);
        }

        // If user in not active
        if (!storedToken.User.IsActive)
        {
            throw new AppException("Account is deactivated. Contact your administrator.", StatusCodes.Status403Forbidden);
        }

        // Rotate refresh token
        var newAccessToken = tokenService.CreateAccessToken(storedToken.User);
        var newRefreshToken = tokenService.GenerateRefreshToken();
        var newHashedRefreshToken = tokenService.HashToken(newRefreshToken);
        var newRefreshTokenExpiresAt = DateTime.UtcNow.AddDays(tokenService.GetRefreshTokenDays());

        // Update values
        storedToken.RevokedAt = DateTime.UtcNow;
        storedToken.ReplacedByTokenHash = newHashedRefreshToken;
        storedToken.RevokedReason = "Rotated";

        db.RefreshTokens.Add(new RefreshToken
        {
            UserId = storedToken.UserId,
            TokenHash = newHashedRefreshToken,
            TokenFamilyId = storedToken.TokenFamilyId,
            ExpiresAt = newRefreshTokenExpiresAt
        });

        await db.SaveChangesAsync(ct);

        return BuildAuthResponse(storedToken.User, newAccessToken, newRefreshToken, newRefreshTokenExpiresAt);
    }

    public static AuthResponse BuildAuthResponse(
        User user,
        AccessTokenResult accessToken,
        string rawRefreshToken,
        DateTime refreshTokenExpiresAt) =>
        new(
             AccessToken: accessToken.Token,
            AccessTokenExpiresAt: accessToken.ExpiresAt,
            RefreshToken: rawRefreshToken,
            RefreshTokenExpiresAt: refreshTokenExpiresAt,
            User: new AuthUserDto(
                user.Id,
                user.FullName,
                user.Email,
                user.Role.ToString(),
                user.DepartmentId)
        );
}
