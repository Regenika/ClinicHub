using ClinicHub.Core.Media;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Modules.Publishing;

/// <summary>Схема publishing. Переносимо (ADR-0009): явные длины, перечисления строками, без сырого SQL.</summary>
public static class PublishingModel
{
    public const string Schema = "publishing";

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Channel>(e =>
        {
            e.ToTable("Channels", Schema);
            e.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16);
            e.Property(c => c.Title).HasMaxLength(100);
            e.Property(c => c.Target).HasMaxLength(200);
            e.Property(c => c.SecretProtected).HasMaxLength(8000);
            e.Property(c => c.CheckMessage).HasMaxLength(500);
            e.Property(c => c.RemoteTitle).HasMaxLength(200);
            e.Property(c => c.Link).HasMaxLength(300);
        });

        modelBuilder.Entity<Post>(e =>
        {
            e.ToTable("Posts", Schema);
            e.Property(p => p.Text).HasMaxLength(PublishingRules.MaxTextLength);
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(p => p.CreatedBy).HasMaxLength(100);
            e.HasIndex(p => p.CreatedAt);
        });

        modelBuilder.Entity<PostMedia>(e =>
        {
            e.ToTable("PostMedia", Schema);
            e.Property(m => m.FileName).HasMaxLength(200);
            e.Property(m => m.ContentType).HasMaxLength(50);
            e.HasOne(m => m.Post).WithMany(p => p.Media).HasForeignKey(m => m.PostId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(m => new { m.PostId, m.Position });
        });

        modelBuilder.Entity<PostTarget>(e =>
        {
            e.ToTable("PostTargets", Schema);
            e.Property(t => t.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(t => t.ExternalId).HasMaxLength(100);
            e.Property(t => t.Url).HasMaxLength(300);
            e.Property(t => t.Error).HasMaxLength(1000);
            e.HasOne(t => t.Post).WithMany(p => p.Targets).HasForeignKey(t => t.PostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(t => t.Channel).WithMany().HasForeignKey(t => t.ChannelId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(t => new { t.PostId, t.ChannelId }).IsUnique();
            e.HasIndex(t => new { t.Status, t.NextAttemptAt });
        });

        modelBuilder.Entity<ChannelStat>(e =>
        {
            e.ToTable("ChannelStats", Schema);
            e.HasOne(s => s.Channel).WithMany().HasForeignKey(s => s.ChannelId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => new { s.ChannelId, s.Day }).IsUnique();
        });
    }
}
