using CVManagement.Abstractions;
using CVManagement.Entities;
using CVManagement.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CVManagement.Data;

internal class ApplicationDbContext : DbContext
{
    private readonly IEncryptor _encryptor;

    /// The instance the converters captured, which is what the model cache key has to follow.
    internal IEncryptor Encryptor => _encryptor;

    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options, IEncryptor encryptor)
        : base(options)
    {
        _encryptor = encryptor;
    }

    public DbSet<Candidate> Candidates => Set<Candidate>();

    public DbSet<Degree> Degrees => Set<Degree>();

    public DbSet<User> Users => Set<User>();

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<EmailVerificationToken> EmailVerificationTokens => Set<EmailVerificationToken>();

    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.Property(t => t.CreatedAtUtc).IsRequired();
        });

        modelBuilder.Entity<Candidate>(entity =>
        {
            entity.Property(c => c.FirstName).IsRequired().HasConversion(RequiredString("Candidate.FirstName"));
            entity.Property(c => c.LastName).IsRequired().HasConversion(RequiredString("Candidate.LastName"));
            entity.Property(c => c.Email).IsRequired().HasConversion(RequiredString("Candidate.Email"));
            entity.Property(c => c.Mobile).HasConversion(OptionalString("Candidate.Mobile"));
            entity.Property(c => c.CVFileName).HasConversion(OptionalString("Candidate.CVFileName"));
            entity.Property(c => c.CVFile).HasConversion(OptionalBytes("Candidate.CVFile"));

            // Derived from the name fields, so it is never stored.
            entity.Ignore(c => c.FullName);

            entity.HasOne(c => c.Degree)
                  .WithMany(d => d.Candidates)
                  .HasForeignKey(c => c.DegreeId)
                  .OnDelete(DeleteBehavior.SetNull);

            // Required tenant. Restrict: deleting a tenant with rows is refused, and the retention
            // fate of tenant-owned data is an explicit decision, not an EF default.
            entity.Property(c => c.TenantId).IsRequired();
            entity.HasOne<Tenant>()
                  .WithMany()
                  .HasForeignKey(c => c.TenantId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Degree>(entity =>
        {
            entity.Property(d => d.Name).IsRequired().HasMaxLength(100);

            // Unique per tenant, so two tenants may both hold "BSc". The composite also serves as
            // the TenantId index (left prefix), and the global name index is dropped with it.
            entity.HasIndex(d => new { d.TenantId, d.Name }).IsUnique();

            entity.Property(d => d.TenantId).IsRequired();
            entity.HasOne<Tenant>()
                  .WithMany()
                  .HasForeignKey(d => d.TenantId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<User>(entity =>
        {
            // The hash is already salted and slow, but encrypting it anyway means a stolen database
            // file without the key cannot be cracked offline at all.
            entity.Property(u => u.PasswordHash).IsRequired().HasConversion(RequiredString("User.PasswordHash"));

            // The account email is encrypted like every other personal value; it is required and
            // never indexed, because equality on randomized ciphertext cannot be a lookup.
            entity.Property(u => u.Email).IsRequired().HasConversion(RequiredString("User.Email"));

            // A keyed digest, never encrypted: it is the login lookup key, stored as plaintext
            // binary behind a unique index, the one place an index seek over the account email
            // can happen. Required alongside the address; both arrive from one seam Create call.
            entity.Property(u => u.EmailLookupHash).IsRequired().HasColumnType("varbinary(32)");

            entity.HasIndex(u => u.EmailLookupHash).IsUnique();

            entity.Property(u => u.IsActive).IsRequired();
            entity.Property(u => u.IsEmailVerified).IsRequired();

            entity.Property(u => u.TenantId).IsRequired();
            entity.HasOne<Tenant>()
                  .WithMany()
                  .HasForeignKey(u => u.TenantId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.Property(r => r.TokenHash).IsRequired().HasMaxLength(64);
            entity.HasIndex(r => r.TokenHash).IsUnique();
            entity.Property(r => r.ReplacedByTokenHash).HasMaxLength(64);

            entity.HasOne(r => r.User)
                  .WithMany()
                  .HasForeignKey(r => r.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // Both email credentials follow the refresh-token shape: the digest is the lookup key, so
        // it stays a plaintext column with a unique index and never receives a converter. Deleting
        // the account removes its unused credentials with it.
        modelBuilder.Entity<EmailVerificationToken>(entity =>
        {
            entity.Property(t => t.TokenHash).IsRequired().HasMaxLength(64);
            entity.HasIndex(t => t.TokenHash).IsUnique();
            entity.Property(t => t.CreatedAtUtc).IsRequired();
            entity.Property(t => t.ExpiresAtUtc).IsRequired();

            entity.HasOne<User>()
                  .WithMany()
                  .HasForeignKey(t => t.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PasswordResetToken>(entity =>
        {
            entity.Property(t => t.TokenHash).IsRequired().HasMaxLength(64);
            entity.HasIndex(t => t.TokenHash).IsUnique();
            entity.Property(t => t.CreatedAtUtc).IsRequired();
            entity.Property(t => t.ExpiresAtUtc).IsRequired();

            entity.HasOne<User>()
                  .WithMany()
                  .HasForeignKey(t => t.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
    }

    // EF never passes nulls to converters; the null checks below exist to satisfy the compiler.
    private ValueConverter<string, string> RequiredString(string column)
        => new(
            v => _encryptor.EncryptString(v, column),
            v => _encryptor.DecryptString(v, column));

    private ValueConverter<string?, string?> OptionalString(string column)
        => new(
            v => v == null ? v : _encryptor.EncryptString(v, column),
            v => v == null ? v : _encryptor.DecryptString(v, column));

    private ValueConverter<byte[]?, byte[]?> OptionalBytes(string column)
        => new(
            v => v == null ? v : _encryptor.EncryptBytes(v, column),
            v => v == null ? v : _encryptor.DecryptBytes(v, column));
}
