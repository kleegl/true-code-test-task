using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DataAccessLayer.Configurations;

public class EnrollmentConfiguration : IEntityTypeConfiguration<Enrollment>
{
    public void Configure(EntityTypeBuilder<Enrollment> builder)
    {
        builder.ToTable("enrollments");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.UserId).HasColumnName("user_id");
        builder.Property(x => x.ClassId).HasColumnName("class_id");
        builder.Property(x => x.Seats).HasColumnName("seats");
        builder.Property(x => x.Status).HasColumnName("status").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp with time zone");
        builder.Property(x => x.CancelledAt).HasColumnName("cancelled_at").HasColumnType("timestamp with time zone");
        builder.Property(x => x.RefundedVisits).HasColumnName("refunded_visits").HasDefaultValue(0);

        builder
            .HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId);

        builder
            .HasOne(x => x.Class)
            .WithMany(x => x.Enrollments)
            .HasForeignKey(x => x.ClassId);

        builder.HasIndex(x => x.ClassId, "IX_enrollments_class_id").HasDatabaseName("IX_enrollments_class_id");
        builder.HasIndex(x => x.UserId, "IX_enrollments_user_id").HasDatabaseName("IX_enrollments_user_id");
        builder.HasIndex(x => x.ClassId, "ix_enrollments_active_class").HasFilter("status = 'active'").HasDatabaseName("ix_enrollments_active_class");
        builder.HasIndex(x => new { x.UserId, x.ClassId }, "ix_enrollments_active_user_class").HasFilter("status = 'active'").HasDatabaseName("ix_enrollments_active_user_class");
    }
}
