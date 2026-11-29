using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using TicketManagement.DTOs.Auth;
using TicketManagement.DTOs.Common;
using TicketManagement.DTOs.Exceptions;
using TicketManagement.Services;

namespace TicketManagement.Controllers
{
    [Route("api/auth")]
    [ApiController]
    public class AuthController(IAuthService authService) : ControllerBase
    {
        [HttpPost("login")]
        [AllowAnonymous]
        public async Task<ActionResult<ApiResponse<AuthResponse>>> Login([FromBody] LoginRequest request, CancellationToken ct)
        {
            var result = await authService.LoginAsync(request, ct);
            return Ok(ApiResponse<AuthResponse>.Ok(result, "Login successful"));
        }

        [HttpPost("refresh")]
        [AllowAnonymous]
        public async Task<ActionResult<ApiResponse<AuthResponse>>> Refresh(
        [FromBody] RefreshRequest request,
        CancellationToken ct)
        {
            var result = await authService.RefreshAsync(request, ct);
            return Ok(ApiResponse<AuthResponse>.Ok(result, "Token refreshed."));
        }

        [HttpPost("logout")]
        [Authorize]
        public async Task<ActionResult<ApiResponse<object?>>> Logout(
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] LogoutRequest request, CancellationToken ct
        )
        {
            var SubClaim = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
            if (!Guid.TryParse(SubClaim, out var userId))
            {
                throw new AppException("Invalid user token.", StatusCodes.Status401Unauthorized);
            }

            var jti = User.FindFirstValue(JwtRegisteredClaimNames.Jti);
            var expClaim = User.FindFirstValue(JwtRegisteredClaimNames.Exp);

            DateTime? accessExpUtc = long.TryParse(expClaim, out var expSeconds)
            ? DateTimeOffset.FromUnixTimeSeconds(expSeconds).UtcDateTime
            : null;

            await authService.LogoutAsync(userId, jti, accessExpUtc, request?.RefreshToken, ct);

            return Ok(ApiResponse.Ok("Logged out successfully"));
        }
    }

}
