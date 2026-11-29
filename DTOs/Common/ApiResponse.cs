namespace TicketManagement.DTOs.Common;

public class ApiResponse<T>
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public T? Data { get; init; }
    public object? Errors { get; init; }

    public static ApiResponse<T> Ok(T data, string message = "Success")
    {
        return new ApiResponse<T>
        {
            Success = true,
            Message = message,
            Data = data
        };
    }

    // also use arrow fn
    public static ApiResponse<T> Fail(string message, object? errors = null) =>
        new() { Success = false, Message = message, Errors = errors };
}

public class ApiResponse
{
    public static ApiResponse<object?> Ok(string message = "Success") =>
        new() { Success = true, Message = message, Data = null };

    public static ApiResponse<object?> Fail(string message, object? errors = null) =>
        new() { Success = false, Message = message, Errors = errors };
}