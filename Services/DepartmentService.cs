using Microsoft.EntityFrameworkCore;
using TicketManagement.Data;
using TicketManagement.DTOs.Departments;
using TicketManagement.DTOs.Exceptions;
using TicketManagement.Models;

namespace TicketManagement.Services;

public interface IDepartmentService
{
    Task<List<DepartmentResponse>> GetAllAsync(bool includeInactive = false, CancellationToken ct = default);
    Task<DepartmentResponse> GetByIdAsync(int id, CancellationToken ct = default);
    Task<DepartmentResponse> CreateAsync(CreateDepartmentRequest request, CancellationToken ct = default);
    Task<DepartmentResponse> UpdateAsync(int id, UpdateDepartmentRequest request, CancellationToken ct = default);
    Task<DepartmentResponse> UpdateStatusAsync(int id, bool isActive, CancellationToken ct = default);
}

public class DepartmentService(AppDbContext db) : IDepartmentService
{
    public async Task<List<DepartmentResponse>> GetAllAsync(bool includeInactive = false, CancellationToken ct = default)
    {
        var query = db.Departments.AsNoTracking();// AsNoTracking makes the query faster as it skips the tracking overhead
        // Returned entities are read-only — changes you make aren't detected or saved

        if (!includeInactive)
        {
            query = query.Where(d => d.IsActive);
        }

        return await query
            .OrderBy(d => d.Name)
            .Select(d => ToResponse(d))
            .ToListAsync(ct);
    }
    public async Task<DepartmentResponse> CreateAsync(CreateDepartmentRequest request, CancellationToken ct = default)
    {
        var name = request.Name.Trim();
        var code = request.Code.Trim().ToUpperInvariant();

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code))
        {
            throw new AppException("Department name and code are required", StatusCodes.Status400BadRequest);
        }

        var exist = await db.Departments.AnyAsync(d => d.Name.ToLower() == name.ToLower() || d.Code == code, ct);

        if (exist)
        {
            throw new AppException("A department with the same name or code already exists.", StatusCodes.Status409Conflict);
        }

        var dept = new Department
        {
            Name = name,
            Code = code,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        db.Departments.Add(dept);
        await db.SaveChangesAsync(ct);

        return ToResponse(dept);
    }


    public async Task<DepartmentResponse> GetByIdAsync(int id, CancellationToken ct = default)
    {
        var dept = await db.Departments
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == id, ct)
            ?? throw new AppException("Department not found.", StatusCodes.Status404NotFound);

        return ToResponse(dept);
    }

    public async Task<DepartmentResponse> UpdateAsync(int id, UpdateDepartmentRequest request, CancellationToken ct = default)
    {
        var dept = await db.Departments.FirstOrDefaultAsync(d => d.Id == id, ct) ?? throw new AppException("Department not found");

        var name = request.Name.Trim();
        var code = request.Code.Trim().ToUpperInvariant();

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code))
        {
            throw new AppException("Department name and code are required.", StatusCodes.Status400BadRequest);
        }

        // Check if the updated value already exist. Basically check for duplication
        var duplicate = await db.Departments.AnyAsync(
            d => d.Id != id && (d.Name.ToLower() == name.ToLower() || d.Code == code), ct
        );

        if (duplicate)
        {
            throw new AppException("Another department with the same name or code already exists.", StatusCodes.Status409Conflict);
        }


        dept.Name = name;
        dept.Code = code;
        dept.IsActive = request.IsActive;
        dept.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return ToResponse(dept);
    }

    public async Task<DepartmentResponse> UpdateStatusAsync(int id, bool isActive, CancellationToken ct = default)
    {
        var dept = await db.Departments.FirstOrDefaultAsync(d => d.Id == id, ct)
            ?? throw new AppException("Department not found.", StatusCodes.Status404NotFound);

        dept.IsActive = isActive;
        dept.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return ToResponse(dept);
    }

    public static DepartmentResponse ToResponse(Department d) =>
        new(d.Id, d.Name, d.Code, d.IsActive, d.CreatedAt, d.UpdatedAt);
}
