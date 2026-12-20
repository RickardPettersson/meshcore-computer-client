using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace MeshCore.Data;

public sealed class MeshDbContext(DbContextOptions<MeshDbContext> options) : DbContext(options)
{
    public DbSet<ContactEntity> Contacts => Set<ContactEntity>();

    public DbSet<ChannelEntity> Channels => Set<ChannelEntity>();

    public DbSet<MessageEntity> Messages => Set<MessageEntity>();

    public DbSet<ReadMarkerEntity> ReadMarkers => Set<ReadMarkerEntity>();

    public DbSet<BatteryReadingEntity> BatteryReadings => Set<BatteryReadingEntity>();

    public DbSet<HeardNodeEntity> HeardNodes => Set<HeardNodeEntity>();

    public DbSet<MessageRouteEntity> MessageRoutes => Set<MessageRouteEntity>();

    public DbSet<UserEntity> Users => Set<UserEntity>();

    public DbSet<AuthValueEntity> AuthValues => Set<AuthValueEntity>();

    public DbSet<KeyRingEntity> KeyRings => Set<KeyRingEntity>();

    public DbSet<PlatformSettingEntity> PlatformSettings => Set<PlatformSettingEntity>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // SQLite can't compare or sort DateTimeOffset; store as Unix milliseconds (UTC) so it can.
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UnixMillisecondsConverter>();
        configurationBuilder.Properties<DateTimeOffset?>().HaveConversion<UnixMillisecondsConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ContactEntity>(e =>
        {
            e.ToTable("Contacts");
            e.HasKey(c => c.PublicKey);
            e.Property(c => c.PublicKey).HasMaxLength(64);
            e.Property(c => c.KeyPrefix).HasMaxLength(12);
            e.Property(c => c.Name).HasMaxLength(32);
            e.HasIndex(c => c.KeyPrefix);
        });

        modelBuilder.Entity<MessageRouteEntity>(e =>
        {
            e.ToTable("MessageRoutes");
            e.Property(r => r.Path).HasMaxLength(64);
            e.HasOne<MessageEntity>().WithMany().HasForeignKey(r => r.MessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(r => new { r.MessageId, r.CopyNumber }).IsUnique();
            e.HasIndex(r => r.ReceivedAt);
        });

        modelBuilder.Entity<HeardNodeEntity>(e =>
        {
            e.ToTable("HeardNodes");
            e.HasKey(h => h.PublicKey);
            e.Property(h => h.PublicKey).HasMaxLength(64);
            e.Property(h => h.Name).HasMaxLength(32);
            e.HasIndex(h => h.LastHeard);
        });

        modelBuilder.Entity<ChannelEntity>(e =>
        {
            e.ToTable("Channels");
            e.HasKey(c => c.Index);
            e.Property(c => c.Index).ValueGeneratedNever();
            e.Property(c => c.Name).HasMaxLength(32);
        });

        modelBuilder.Entity<MessageEntity>(e =>
        {
            e.ToTable("Messages");
            e.Property(m => m.ContactKeyPrefix).HasMaxLength(12);
            e.Property(m => m.SenderName).HasMaxLength(64);
            e.Property(m => m.SignerPrefix).HasMaxLength(16);
            e.Property(m => m.Text).HasMaxLength(512);
            e.Property(m => m.SentByUserId).HasMaxLength(64);
            e.Property(m => m.Error).HasMaxLength(256);
            e.HasIndex(m => new { m.Kind, m.ContactKeyPrefix, m.ReceivedAt });
            e.HasIndex(m => new { m.Kind, m.ChannelIndex, m.ReceivedAt });
            e.HasIndex(m => m.ExpectedAck);
        });

        modelBuilder.Entity<BatteryReadingEntity>(e =>
        {
            e.ToTable("BatteryReadings");
            e.Property(b => b.Node).HasMaxLength(64);
            e.Property(b => b.Note).HasMaxLength(64);
            e.HasIndex(b => new { b.Node, b.At });
            e.HasIndex(b => b.At);
        });

        modelBuilder.Entity<UserEntity>(e =>
        {
            e.ToTable("Users");
            e.HasKey(u => u.Id);
            e.Property(u => u.Id).HasMaxLength(64);
            e.Property(u => u.Username).HasMaxLength(64);
            e.Property(u => u.NormalizedUsername).HasMaxLength(64);
            e.Property(u => u.PasswordHash).HasMaxLength(512);
            e.Property(u => u.SecurityStamp).HasMaxLength(64);
            e.HasIndex(u => u.NormalizedUsername).IsUnique();
        });

        modelBuilder.Entity<AuthValueEntity>(e =>
        {
            e.ToTable("AuthValues");
            e.HasKey(v => v.Name);
            e.Property(v => v.Name).HasMaxLength(64);
            e.Property(v => v.Value).HasMaxLength(4096);
        });

        modelBuilder.Entity<PlatformSettingEntity>(e =>
        {
            e.ToTable("PlatformSettings");
            e.HasKey(s => s.Name);
            e.Property(s => s.Name).HasMaxLength(64);
            e.Property(s => s.Value).HasMaxLength(1024);
        });

        modelBuilder.Entity<KeyRingEntity>(e =>
        {
            e.ToTable("KeyRings");
            e.HasKey(k => new { k.Ring, k.Name });
            e.Property(k => k.Ring).HasMaxLength(16);
            e.Property(k => k.Name).HasMaxLength(128);
            e.Property(k => k.Xml); // text: no fixed length (a MySQL row holds at most 64 KB); KeyRingTables checks it
        });

        modelBuilder.Entity<ReadMarkerEntity>(e =>
        {
            e.ToTable("ReadMarkers");
            e.HasKey(r => new { r.UserId, r.ConversationKey });
            e.Property(r => r.UserId).HasMaxLength(64);
            e.Property(r => r.ConversationKey).HasMaxLength(16);
        });
    }

    private sealed class UnixMillisecondsConverter() : ValueConverter<DateTimeOffset, long>(
        v => v.ToUnixTimeMilliseconds(),
        v => DateTimeOffset.FromUnixTimeMilliseconds(v));
}
