using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Moda.Identity;

public sealed class ModaUser : IdentityUser
{
    public string DisplayName { get; set; } = "";
}

public sealed class Seller
{
    public string Id { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? City { get; set; }
    public string Status { get; set; } = SellerStatuses.Pending;
    public string? SuspensionReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SuspendedAt { get; set; }
}

public sealed class SellerApplication
{
    public Guid Id { get; set; }
    public string SellerId { get; set; } = "";
    public string ApplicantUserId { get; set; } = "";
    public string Status { get; set; } = SellerStatuses.Pending;
    public string? BusinessName { get; set; }
    public string? ContactPhone { get; set; }
    public DateTimeOffset SubmittedAt { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewedByUserId { get; set; }
    public string? DecisionReason { get; set; }
}

public sealed class SellerMembership
{
    public Guid Id { get; set; }
    public string SellerId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Role { get; set; } = "Owner";
    public string Status { get; set; } = SellerStatuses.Pending;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SessionTicket
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    public string? SellerId { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevocationReason { get; set; }
}

public sealed class SellerAuditEvent
{
    public Guid Id { get; set; }
    public string SellerId { get; set; } = "";
    public string ActorUserId { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public static class SellerStatuses
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
    public const string Suspended = "Suspended";
    public const string MembershipActive = "Active";
    public const string MembershipRemoved = "Removed";
}

public static class IdentityRoles
{
    public const string Admin = "Admin";
    public const string Customer = "Customer";
    public const string Seller = "Seller";
    public const string SellerApplicant = "SellerApplicant";
    public const string SellerSuspended = "SellerSuspended";
}

public sealed class ModaIdentityDbContext(DbContextOptions<ModaIdentityDbContext> options)
    : IdentityDbContext<ModaUser, IdentityRole, string>(options)
{
    public DbSet<Seller> Sellers => Set<Seller>();
    public DbSet<SellerApplication> SellerApplications => Set<SellerApplication>();
    public DbSet<SellerMembership> SellerMemberships => Set<SellerMembership>();
    public DbSet<SessionTicket> SessionTickets => Set<SessionTicket>();
    public DbSet<SellerAuditEvent> SellerAuditEvents => Set<SellerAuditEvent>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<ModaUser>().Property(x => x.DisplayName).HasMaxLength(160).IsRequired();

        builder.Entity<Seller>(entity =>
        {
            entity.ToTable("sellers");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasMaxLength(64);
            entity.Property(x => x.Slug).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Name).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1200);
            entity.Property(x => x.City).HasMaxLength(80);
            entity.Property(x => x.Status).HasMaxLength(16).IsRequired();
            entity.Property(x => x.SuspensionReason).HasMaxLength(500);
            entity.HasIndex(x => x.Slug).IsUnique();
            entity.HasIndex(x => new { x.Status, x.Name });
        });

        builder.Entity<SellerApplication>(entity =>
        {
            entity.ToTable("seller_applications");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SellerId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ApplicantUserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.Status).HasMaxLength(16).IsRequired();
            entity.Property(x => x.BusinessName).HasMaxLength(160);
            entity.Property(x => x.ContactPhone).HasMaxLength(40);
            entity.Property(x => x.ReviewedByUserId).HasMaxLength(450);
            entity.Property(x => x.DecisionReason).HasMaxLength(500);
            entity.HasIndex(x => x.SellerId).IsUnique();
            entity.HasIndex(x => new { x.Status, x.SubmittedAt });
            entity.HasIndex(x => x.ApplicantUserId);
            entity.HasOne<Seller>().WithMany().HasForeignKey(x => x.SellerId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.ApplicantUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.ReviewedByUserId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<SellerMembership>(entity =>
        {
            entity.ToTable("seller_members");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SellerId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.Role).HasMaxLength(24).IsRequired();
            entity.Property(x => x.Status).HasMaxLength(16).IsRequired();
            entity.HasIndex(x => new { x.SellerId, x.UserId }).IsUnique();
            entity.HasIndex(x => new { x.UserId, x.Status });
            entity.HasOne<Seller>().WithMany().HasForeignKey(x => x.SellerId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SessionTicket>(entity =>
        {
            entity.ToTable("session_tickets");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.SellerId).HasMaxLength(64);
            entity.Property(x => x.RevocationReason).HasMaxLength(160);
            entity.HasIndex(x => x.UserId);
            entity.HasIndex(x => new { x.SellerId, x.RevokedAt });
            entity.HasIndex(x => x.ExpiresAt);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Seller>().WithMany().HasForeignKey(x => x.SellerId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SellerAuditEvent>(entity =>
        {
            entity.ToTable("seller_audit_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SellerId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ActorUserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.Action).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Reason).HasMaxLength(500);
            entity.HasIndex(x => new { x.SellerId, x.CreatedAt });
            entity.HasOne<Seller>().WithMany().HasForeignKey(x => x.SellerId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
