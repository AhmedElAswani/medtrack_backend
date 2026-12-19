using MediTrack.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MediTrack.Api.Data.Configurations;

public sealed class CompanyNotificationConfiguration
    : IEntityTypeConfiguration<CompanyNotification>
{
    public void Configure(EntityTypeBuilder<CompanyNotification> builder)
    {
        builder.ToTable("CompanyNotifications", table =>
            table.HasCheckConstraint(
                "CK_CompanyNotifications_Category",
                "\"Category\" IN ('system', 'tasks')"));
        builder.HasKey(entity => entity.Id);
        builder.Property(entity => entity.UserId).HasMaxLength(450).IsRequired();
        builder.Property(entity => entity.Title).HasMaxLength(200).IsRequired();
        builder.Property(entity => entity.Message).HasMaxLength(1000).IsRequired();
        builder.Property(entity => entity.Category).HasMaxLength(20).IsRequired();
        builder.Property(entity => entity.IsRead).IsRequired();
        builder.Property(entity => entity.CreatedAtUtc).IsRequired();

        builder.HasOne<Company>()
            .WithMany()
            .HasForeignKey(entity => entity.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(entity => entity.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(entity => new
            {
                entity.CompanyId,
                entity.UserId,
                entity.CreatedAtUtc
            })
            .IsDescending(false, false, true);

        builder.HasIndex(entity => new
        {
            entity.CompanyId,
            entity.UserId,
            entity.IsRead
        });
    }
}
