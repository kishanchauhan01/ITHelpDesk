using System.ComponentModel.DataAnnotations;

namespace TicketManagement.DTOs.Auth;

public record LoginRequest
(
    [Required, EmailAddress] string Email,
    [Required] string Password
);

public record RefreshRequest
(
    [Required] string RefreshToken
);

public record LogoutRequest(
    string? RefreshToken = null
);

public record AuthUserDto(
    Guid Id,
    string FullName,
    string Email,
    string Role,
    int? DepartmentId
);

public record AuthResponse(
    string AccessToken,
    DateTime AccessTokenExpiresAt,
    string RefreshToken,
    DateTime RefreshTokenExpiresAt,
    AuthUserDto User
);