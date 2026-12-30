using CVManagement.Abstractions;
using CVManagement.Entities;
using CVManagement.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CVManagement.Data;

internal class ApplicationDbContext : DbContext
{
    private readonly IEncryptor _encryptor;
    private readonly ICurrentTenant _tenant;

    /// The instance the converters captured, which is what the model cache key has to follow.
    internal IEncryptor Encryptor => _encryptor;

    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options, IEncryptor encryptor, ICurrentTenant tenant)
        : base(options)
    {
        _encryptor = encryptor;
        _tenant = tenant;
    }

    /// The query filters read this. It has to stay a member of the context: EF Core then asks the
    /// context that runs the query, while any other value would be fixed in the cached model that all
    /// tenants share. It is read when a query runs, because checking the access token already uses a
    /// context before the tenant is known. Without a tenant the filters match no row.
    private int? TenantId => _tenant.Id;

    public DbSet<Candidate> Candidates => Set<Candidate>();

    public DbSet<Degree> Degrees => Set<Degree>();

    public DbSet<User> Users => Set<User>();

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<EmailVerificationToken> EmailVerificationTokens => Set<EmailVerificationToken>();

    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();

    /// Gives every protected value the tenant of its own row. Equal values count as unchanged, so this makes
    /// nothing modified. A save that goes another way is refused by the converters.
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        foreach (var entry in ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (entry.Entity is Candidate candidate)
            {
                candidate.FirstName = candidate.FirstName.For(candidate.TenantId);
                candidate.LastName = candidate.LastName.For(candidate.TenantId);
                candidate.Email = candidate.Email.For(candidate.TenantId);
                candidate.Mobile = candidate.Mobile?.For(candidate.TenantId);
                candidate.CVFileName = candidate.CVFileName?.For(candidate.TenantId);
                candidate.CVFile = candidate.CVFile?.For(candidate.TenantId);
            }
            else if (entry.Entity is User user)
            {
                user.Email = user.Email.For(user.TenantId);
                user.PasswordHash = user.PasswordHash.For(user.TenantId);
            }
        }

        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.Property(t => t.CreatedAtUtc).IsRequired();
        });

        modelBuilder.Entity<Candidate>(entity =>
        {
            entity.Property(c => c.FirstName).IsRequired().HasConversion(Text("Candidate.FirstName"));
            entity.Property(c => c.LastName).IsRequired().HasConversion(Text("Candidate.LastName"));
            entity.Property(c => c.Email).IsRequired().HasConversion(Text("Candidate.Email"));
            entity.Property(c => c.Mobile).HasConversion(Text("Candidate.Mobile"));
            entity.Property(c => c.CVFileName).HasConversion(Text("Candidate.CVFileName"));
            entity.Property(c => c.CVFile).HasConversion(Bytes("Candidate.CVFile"));

            // Derived from the name fields, so it is never stored.
            entity.Ignore(c => c.FullName);

            // The tenant is part of the reference, so the database itself refuses another tenant's
            // degree, and it refuses to delete a degree that a candidate still has.
            entity.HasOne(c => c.Degree)
                  .WithMany(d => d.Candidates)
                  .HasForeignKey(c => new { c.TenantId, c.DegreeId })
                  .HasPrincipalKey(d => new { d.TenantId, d.Id })
                  .OnDelete(DeleteBehavior.Restrict);

            // Required tenant. Restrict: deleting a tenant with rows is refused, and the retention
            // fate of tenant-owned data is an explicit decision, not an EF default.
            OwnedByTenant(entity.Property(c => c.TenantId));
            entity.HasQueryFilter(c => c.TenantId == TenantId);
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

            OwnedByTenant(entity.Property(d => d.TenantId));
            entity.HasQueryFilter(d => d.TenantId == TenantId);
            entity.HasOne<Tenant>()
                  .WithMany()
                  .HasForeignKey(d => d.TenantId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<User>(entity =>
        {
            // The hash is already salted and slow, but encrypting it anyway means a stolen database
            // file without the key cannot be cracked offline at all.
            entity.Property(u => u.PasswordHash).IsRequired().HasConversion(Text("User.PasswordHash"));

            // The account email is encrypted like every other personal value; it is required and
            // never indexed, because equality on randomized ciphertext cannot be a lookup.
            entity.Property(u => u.Email).IsRequired().HasConversion(Text("User.Email"));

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

        // Mapped as views, so they add nothing to the schema and cannot be written.
        modelBuilder.Entity<StoredCandidate>(entity =>
        {
            entity.HasNoKey().ToView("Candidates");
            entity.HasQueryFilter(c => c.TenantId == TenantId);
        });
        modelBuilder.Entity<StoredUser>(entity => entity.HasNoKey().ToView("Users"));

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

    /// Query filters do not reach the statements a save sends. As a concurrency token the tenant is in
    /// the WHERE of every such UPDATE and DELETE, next to the id. A row never changes its owner.
    private static void OwnedByTenant(PropertyBuilder<int> tenantId)
        => tenantId.IsRequired().IsConcurrencyToken().Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);

    /// Encrypts on the way in and refuses a value without a tenant. On the way out the value stays sealed,
    /// because a converter does not know which row it reads. EF Core never passes a null here.
    private ValueConverter Text(string column)
        => new ValueConverter<ProtectedText, string>(
            v => _encryptor.EncryptString(v.Value, v.TenantId, column),
            v => ProtectedText.Sealed(v, column));

    private ValueConverter Bytes(string column)
        => new ValueConverter<ProtectedBytes, byte[]>(
            v => _encryptor.EncryptBytes(v.Value, v.TenantId, column),
            v => ProtectedBytes.Sealed(v, column));
}
