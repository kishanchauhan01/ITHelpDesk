using Microsoft.EntityFrameworkCore;
using TicketManagement.Models;
using TicketManagement.Models.Enums;

namespace TicketManagement.Data;

public class DbInitializer
{
    public static async Task SeedAsync(IServiceProvider service)
    {
        using var scope = service.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await context.Database.MigrateAsync();

        if (!await context.Departments.AnyAsync()) // It check that department table is empty or not to prevent duplicat rows
        {
            context.Departments.AddRange(
                new Department { Name = "Engineering", Code = "ENG" },
                new Department { Name = "IT Support", Code = "IT" },
                new Department { Name = "Human Resources", Code = "HR" },
                new Department { Name = "Finance", Code = "FIN" }
            );

            await context.SaveChangesAsync();
        }

        if (!await context.Users.AnyAsync(u => u.Role == UserRole.Admin))
        {
            var itDept = await context.Departments.FirstOrDefaultAsync(d => d.Code == "IT");

            context.Users.Add(new User
            {
                FullName = "System Admin",
                Email = "admin@company.com",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Admin@123"),
                Role = UserRole.Admin,
                DepartmentId = itDept?.Id,
                IsActive = true,
                IsAvailable = false
            });

            await context.SaveChangesAsync();
        }

        if (!await context.SystemConfigs.AnyAsync(c => c.Key == "MaxActiveTicketsPerAgent"))
        {
            context.SystemConfigs.Add(new SystemConfig
            {
                Key = "MaxActiveTicketsPerAgent",
                Value = "3",
                Description = "Maximum concurrent active tickets (Assigned + InProgress) allowed per Support member"
            });

            await context.SaveChangesAsync();
        }
    }

}
