
using Asclepius_Aide_Memoire.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Asclepius_Aide_Memoire
{
    // Inheriting from IdentityDbContext gives us User and Role tables for free!
    public class AppDbContext : IdentityDbContext<IdentityUser>
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
        {
        }
    
    public DbSet<ArchivedMedicine> ArchivedMedicines => Set<ArchivedMedicine>();
        public DbSet<CareLink> CareLinks => Set<CareLink>();
        public DbSet<PushedMedicine> PushedMedicines => Set<PushedMedicine>();
    }
}