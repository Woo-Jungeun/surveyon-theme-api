using Microsoft.EntityFrameworkCore;
using CoreApi.Data.Entities;

namespace CoreApi.Data;

public class PostgresHoDbContext : DbContext
{
    public PostgresHoDbContext(DbContextOptions<PostgresHoDbContext> options) : base(options) { }

    public DbSet<ProErrorCode> ProErrorCodes => Set<ProErrorCode>();
    public DbSet<ProPermission> ProPermissions => Set<ProPermission>();
    public DbSet<ProjectEnter> ProjectEnters => Set<ProjectEnter>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<ProErrorCode>(entity =>
        {
            entity.ToTable("pro_error_code");
            entity.HasKey(e => e.ErrorCode);
            entity.Property(e => e.ErrorCode).HasColumnName("errorcode");
            entity.Property(e => e.ErrorText).HasColumnName("errortext");
        });

        modelBuilder.Entity<ProPermission>(entity =>
        {
            entity.ToTable("pro_permission", "public");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.ProjectNum).HasColumnName("projectnum");
            entity.Property(e => e.UserId).HasColumnName("userid");
            entity.Property(e => e.UserGroup).HasColumnName("usergroup");
            entity.Property(e => e.ExpiredDate).HasColumnName("expired_date");
        });

        modelBuilder.Entity<ProjectEnter>(entity =>
        {
            entity.ToTable("project_enter", "public");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.ProjectNum).HasColumnName("projectnum");
            entity.Property(e => e.RegisterUserId).HasColumnName("register_userid");
        });
    }
}
