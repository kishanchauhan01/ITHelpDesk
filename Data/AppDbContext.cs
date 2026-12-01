using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TicketManagement.Models;
using TicketManagement.Models.Enums;

namespace TicketManagement.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<SystemConfig> SystemConfigs => Set<SystemConfig>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Departments table
        modelBuilder.Entity<Department>(entity =>
        {
            entity.Property(d => d.Name).HasMaxLength(100).IsRequired();
            entity.Property(d => d.Code).HasMaxLength(20).IsUnicode(false).IsRequired();
            entity.Property(d => d.IsActive).HasDefaultValue(true);
            entity.Property(d => d.CreatedAt).HasDefaultValueSql("SYSUTCDATETIME()");

            entity.HasIndex(d => d.Name).IsUnique();
            entity.HasIndex(d => d.Code).IsUnique();
        });

        // Users table
        modelBuilder.Entity<User>(entity =>
        {
            entity.Property(u => u.Id).HasDefaultValueSql("NEWSEQUENTIALID()");
            entity.Property(u => u.FullName).HasMaxLength(100).IsRequired();
            entity.Property(u => u.Email).HasMaxLength(150).IsRequired();
            entity.Property(u => u.PasswordHash).HasMaxLength(255).IsRequired();
            entity.Property(u => u.Role).HasConversion<int>().HasDefaultValue(UserRole.Employee);
            entity.Property(u => u.IsActive).HasDefaultValue(true);
            entity.Property(u => u.IsAvailable).HasDefaultValue(true);
            entity.Property(u => u.CreatedAt).HasDefaultValueSql("SYSUTCDATETIME()");

            entity.HasIndex(u => u.Email).IsUnique();
            entity.HasIndex(u => new { u.Role, u.IsActive, u.IsAvailable });
            entity.HasIndex(u => new { u.DepartmentId, u.Role, u.IsActive });

            entity.HasOne(u => u.Department)
                    .WithMany(d => d.Users)
                    .HasForeignKey(u => u.DepartmentId)
                    .OnDelete(DeleteBehavior.Restrict);
        });

        // RefreshTokens table
        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.Property(r => r.Id).HasDefaultValueSql("NEWSEQUENTIALID()");
            entity.Property(r => r.TokenHash).HasMaxLength(64).IsUnicode(false).IsRequired();
            entity.Property(r => r.ReplacedByTokenHash).HasMaxLength(64).IsUnicode(false);
            entity.Property(r => r.RevokedReason).HasMaxLength(100);
            entity.Property(r => r.CreatedAt).HasDefaultValueSql("SYSUTCDATETIME()");

            entity.HasIndex(r => r.TokenHash).IsUnique();
            entity.HasIndex(r => r.UserId).HasFilter("[RevokedAt] IS NULL");

            entity.HasOne(r => r.User)
                .WithMany(u => u.RefreshTokens)
                .HasForeignKey(r => r.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // SystemConfigs table
        modelBuilder.Entity<SystemConfig>(entity =>
        {
            entity.HasKey(c => c.Key);
            entity.Property(c => c.Key).HasMaxLength(100).IsUnicode(false);
            entity.Property(c => c.Value).HasMaxLength(255).IsRequired();
            entity.Property(c => c.Description).HasMaxLength(300);
            entity.Property(c => c.UpdatedAt).HasDefaultValueSql("SYSUTCDATETIME()");

            entity.HasOne(c => c.UpdatedBy)
                .WithMany()
                .HasForeignKey(c => c.UpdatedById)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
