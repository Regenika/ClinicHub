using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Modules.Integrations.Cards;

/// <summary>Схема cards. Переносимо (ADR-0009): явные длины, без сырого SQL.</summary>
public static class CardsModel
{
    public const string Schema = "cards";

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PatientCategory>(e =>
        {
            e.ToTable("PatientCategories", Schema);
            e.Property(c => c.Category).HasMaxLength(100);
            e.HasOne(c => c.Patient).WithMany().HasForeignKey(c => c.PatientId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(c => new { c.PatientId, c.Category }).IsUnique();
            e.HasIndex(c => c.Category);
        });
    }
}
