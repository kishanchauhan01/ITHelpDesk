using Microsoft.AspNetCore.Diagnostics;
using TicketManagement.DTOs.Exceptions;

namespace TicketManagement.DTOs.Common;

public class GlobalExceptionHandler(
    ILogger<GlobalExceptionHandler> logger,
    IHostEnvironment env) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        if (exception is AppException appEx) // if exception is wrapped up in our custom AppException
        {
            httpContext.Response.StatusCode = appEx.StatusCode;
            await httpContext.Response.WriteAsJsonAsync(
                ApiResponse.Fail(appEx.Message, appEx.Errors), cancellationToken
            );

            return true;
        }

        // unexpected server crash (if exception doesn't belongs to our AppException)

        logger.LogError(exception, "Unhandled exception occured");

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;

        var message = env.IsDevelopment() ? exception.Message : "An unexpected error occured.";

        await httpContext.Response.WriteAsJsonAsync(
            ApiResponse.Fail(message), cancellationToken
        );

        return true;
    }
}
