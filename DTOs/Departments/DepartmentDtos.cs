using System.ComponentModel.DataAnnotations;

namespace TicketManagement.DTOs.Departments;

public record CreateDepartmentRequest(
    [Required, MaxLength(100)] string Name,
    [Required, MaxLength(20)] string Code
);

public record UpdateDepartmentRequest(
    [Required, MaxLength(100)] string Name,
    [Required, MaxLength(20)] string Code,
    bool IsActive = true
);

public record UpdateDepartmentStatusRequest(
    [Required] bool IsActive
);

public record DepartmentResponse(
    int Id,
    string Name,
    string Code,
    bool IsActive,
    DateTime CreatedAt,
    DateTime? UpdatedAt
);