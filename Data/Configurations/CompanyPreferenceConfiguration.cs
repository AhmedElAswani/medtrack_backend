using MediTrack.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MediTrack.Api.Data.Configurations;

public sealed class CompanyPreferenceConfiguration
    : IEntityTypeConfiguration<CompanyPreference>
{
    public void Configure(EntityTypeBuilder<CompanyPreference> builder)
    {
        builder.ToTable("CompanyPreferences", table =>
        {
            table.HasCheckConstraint(
                "CK_CompanyPreferences_Language",
                "\"Language\" IN ('English', 'Arabic', 'French')");
            table.HasCheckConstraint(
                "CK_CompanyPreferences_ReportFormat",
                "\"ReportFormat\" IN ('PDF', 'CSV', 'Excel')");
        });
        builder.HasKey(entity => entity.Id);
        builder.Property(entity => entity.UserId).HasMaxLength(450).IsRequired();
        builder.Property(entity => entity.Language).HasMaxLength(20).IsRequired();
        builder.Property(entity => entity.ReportFormat).HasMaxLength(20).IsRequired();
        builder.Property(entity => entity.EmailNotifications).IsRequired();
        builder.Property(entity => entity.TaskNotifications).IsRequired();
        builder.Property(entity => entity.CreatedAtUtc).IsRequired();
        builder.Property(entity => entity.UpdatedAtUtc).IsRequired();

        builder.HasOne<Company>()
            .WithMany()
            .HasForeignKey(entity => entity.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(entity => entity.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(entity => new { entity.CompanyId, entity.UserId })
            .IsUnique();
    }
}
