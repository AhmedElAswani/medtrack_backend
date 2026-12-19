using MediTrack.Api.Models;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TaskEntity = MediTrack.Api.Models.Task;

namespace MediTrack.Api.Data;

public class ApplicationDbContext : IdentityUserContext<ApplicationUser>
{
    public DbSet<Company> Companies => Set<Company>();

    public DbSet<Representative> Representatives => Set<Representative>();

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public DbSet<CompanyNotification> CompanyNotifications => Set<CompanyNotification>();

    public DbSet<CompanyPreference> CompanyPreferences => Set<CompanyPreference>();

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Medicine> Medicines => Set<Medicine>();

    public DbSet<RepresentativeMedicine> RepresentativeMedicines => Set<RepresentativeMedicine>();

    public DbSet<TaskEntity> Tasks => Set<TaskEntity>();

    public DbSet<TaskMedicine> TaskMedicines => Set<TaskMedicine>();

    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();

    public DbSet<Visit> Visits => Set<Visit>();

    public DbSet<VisitMedicine> VisitMedicines => Set<VisitMedicine>();

    public DbSet<VisitReport> VisitReports => Set<VisitReport>();

    public DbSet<Evaluation> Evaluations => Set<Evaluation>();

    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);

    }
}