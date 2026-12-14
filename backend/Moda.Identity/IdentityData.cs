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
    public int? MfaFactorVersion { get; set; }
}

public sealed class MfaFactor
{
    public string UserId { get; set; } = "";
    public string ProtectedSecret { get; set; } = "";
    public DateTimeOffset EnabledAt { get; set; }
    public long? LastUsedStep { get; set; }
    public int Version { get; set; } = 1;
}

public sealed class MfaRecoveryCode
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    public string CodeHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class MfaChallenge
{
    public Guid Id { get; set; }
    public string TokenHash { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Purpose { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public string? PendingSecretProtected { get; set; }
    public int? FactorVersion { get; set; }
}

public sealed class MfaAuditEvent
{
    public Guid Id { get; set; }
    public string ActorUserId { get; set; } = "";
    public string TargetUserId { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class MfaRecoveryRequest
{
    public Guid Id { get; set; }
    public string TargetUserId { get; set; } = "";
    public string RequestedByAdminUserId { get; set; } = "";
    public string CaseReference { get; set; } = "";
    public string Reason { get; set; } = "";
    public string VerificationMethod { get; set; } = "";
    public string VerificationReference { get; set; } = "";
    public string EmailChallengeHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class AdminGrant
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    public string Capability { get; set; } = "";
    public string ScopeType { get; set; } = "";
    public string ScopeId { get; set; } = "";
    public string? GrantedByUserId { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset GrantedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedByUserId { get; set; }
    public string? RevocationReason { get; set; }
}

public sealed class AdminAuditEvent
{
    public Guid Id { get; set; }
    public string? ActorUserId { get; set; }
    public string Permission { get; set; } = "";
    public string Action { get; set; } = "";
    public string TargetType { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string ScopeType { get; set; } = "";
    public string ScopeId { get; set; } = "";
    public string? Reason { get; set; }
    public string Outcome { get; set; } = "";
    public string CorrelationId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AdminBootstrapMarker
{
    public string PrincipalUserId { get; set; } = "";
    public string CapabilityVersion { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SellerAuditEvent
{
    public Guid Id { get; set; }
    public string SellerId { get; set; } = "";
    public string ActorUserId { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Reason { get; set; }
    public string? Permission { get; set; }
    public string? TargetType { get; set; }
    public string? TargetId { get; set; }
    public string? ScopeType { get; set; }
    public string? ScopeId { get; set; }
    public string? Outcome { get; set; }
    public string? CorrelationId { get; set; }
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
    public DbSet<MfaFactor> MfaFactors => Set<MfaFactor>();
    public DbSet<MfaRecoveryCode> MfaRecoveryCodes => Set<MfaRecoveryCode>();
    public DbSet<MfaChallenge> MfaChallenges => Set<MfaChallenge>();
    public DbSet<MfaAuditEvent> MfaAuditEvents => Set<MfaAuditEvent>();
    public DbSet<MfaRecoveryRequest> MfaRecoveryRequests => Set<MfaRecoveryRequest>();
    public DbSet<AdminGrant> AdminGrants => Set<AdminGrant>();
    public DbSet<AdminAuditEvent> AdminAuditEvents => Set<AdminAuditEvent>();
    public DbSet<AdminBootstrapMarker> AdminBootstrapMarkers => Set<AdminBootstrapMarker>();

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
            entity.Property(x => x.MfaFactorVersion);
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
            entity.Property(x => x.Permission).HasMaxLength(96);
            entity.Property(x => x.TargetType).HasMaxLength(32);
            entity.Property(x => x.TargetId).HasMaxLength(450);
            entity.Property(x => x.ScopeType).HasMaxLength(16);
            entity.Property(x => x.ScopeId).HasMaxLength(450);
            entity.Property(x => x.Outcome).HasMaxLength(16);
            entity.Property(x => x.CorrelationId).HasMaxLength(128);
            entity.HasIndex(x => new { x.SellerId, x.CreatedAt });
            entity.HasIndex(x => new { x.Permission, x.CreatedAt });
            entity.HasIndex(x => new { x.Outcome, x.CreatedAt });
            entity.HasIndex(x => x.CorrelationId);
            entity.HasOne<Seller>().WithMany().HasForeignKey(x => x.SellerId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<MfaFactor>(entity =>
        {
            entity.ToTable("mfa_factors");
            entity.HasKey(x => x.UserId);
            entity.Property(x => x.UserId).HasMaxLength(450);
            entity.Property(x => x.ProtectedSecret).IsRequired();
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MfaRecoveryCode>(entity =>
        {
            entity.ToTable("mfa_recovery_codes");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.CodeHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => new { x.UserId, x.CodeHash }).IsUnique();
            entity.HasIndex(x => new { x.UserId, x.ConsumedAt });
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MfaChallenge>(entity =>
        {
            entity.ToTable("mfa_challenges");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.Purpose).HasMaxLength(16).IsRequired();
            entity.Property(x => x.PendingSecretProtected);
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => new { x.UserId, x.ExpiresAt });
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MfaAuditEvent>(entity =>
        {
            entity.ToTable("mfa_audit_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ActorUserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.TargetUserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.Action).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Reason).HasMaxLength(500);
            entity.HasIndex(x => new { x.TargetUserId, x.CreatedAt });
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.ActorUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.TargetUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<MfaRecoveryRequest>(entity =>
        {
            entity.ToTable("mfa_recovery_requests");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.TargetUserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.RequestedByAdminUserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.CaseReference).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Reason).HasMaxLength(200).IsRequired();
            entity.Property(x => x.VerificationMethod).HasMaxLength(32).IsRequired();
            entity.Property(x => x.VerificationReference).HasMaxLength(96).IsRequired();
            entity.Property(x => x.EmailChallengeHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => x.EmailChallengeHash).IsUnique();
            entity.HasIndex(x => new { x.TargetUserId, x.ConsumedAt });
            entity.HasIndex(x => x.ExpiresAt);
            entity.HasIndex(x => x.TargetUserId).IsUnique().HasFilter("\"ConsumedAt\" IS NULL");
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.TargetUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.RequestedByAdminUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AdminGrant>(entity =>
        {
            entity.ToTable("admin_grants");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.UserId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.Capability).HasMaxLength(96).IsRequired();
            entity.Property(x => x.ScopeType).HasMaxLength(16).IsRequired();
            entity.Property(x => x.ScopeId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.GrantedByUserId).HasMaxLength(450);
            entity.Property(x => x.Reason).HasMaxLength(500);
            entity.Property(x => x.RevokedByUserId).HasMaxLength(450);
            entity.Property(x => x.RevocationReason).HasMaxLength(500);
            entity.HasIndex(x => new { x.UserId, x.RevokedAt });
            entity.HasIndex(x => new { x.Capability, x.ScopeType, x.ScopeId, x.RevokedAt });
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.GrantedByUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.RevokedByUserId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<AdminAuditEvent>(entity =>
        {
            entity.ToTable("admin_audit_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ActorUserId).HasMaxLength(450);
            entity.Property(x => x.Permission).HasMaxLength(96).IsRequired();
            entity.Property(x => x.Action).HasMaxLength(64).IsRequired();
            entity.Property(x => x.TargetType).HasMaxLength(32).IsRequired();
            entity.Property(x => x.TargetId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.ScopeType).HasMaxLength(16).IsRequired();
            entity.Property(x => x.ScopeId).HasMaxLength(450).IsRequired();
            entity.Property(x => x.Reason).HasMaxLength(500);
            entity.Property(x => x.Outcome).HasMaxLength(24).IsRequired();
            entity.Property(x => x.CorrelationId).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => new { x.CreatedAt, x.Id });
            entity.HasIndex(x => new { x.ActorUserId, x.CreatedAt });
            entity.HasIndex(x => new { x.TargetType, x.TargetId, x.CreatedAt });
            entity.HasIndex(x => new { x.Outcome, x.CreatedAt });
            entity.HasIndex(x => x.CorrelationId);
        });

        builder.Entity<AdminBootstrapMarker>(entity =>
        {
            entity.ToTable("admin_bootstrap_markers");
            entity.HasKey(x => x.PrincipalUserId);
            entity.Property(x => x.PrincipalUserId).HasMaxLength(450);
            entity.Property(x => x.CapabilityVersion).HasMaxLength(32).IsRequired();
            entity.HasOne<ModaUser>().WithMany().HasForeignKey(x => x.PrincipalUserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
