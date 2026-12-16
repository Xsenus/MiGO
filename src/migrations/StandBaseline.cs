using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiGO.Stand.Migrations;

internal sealed class StandMigrationContext(DbContextOptions<StandMigrationContext> options) : DbContext(options);

[DbContext(typeof(StandMigrationContext))]
[Migration(Id)]
internal sealed class StandBaseline : Migration
{
    internal const string Id = "20261216000100_StandBaseline";

    // Никакой продуктовой DDL: EF создаёт только свой служебный реестр версий.
    protected override void Up(MigrationBuilder migrationBuilder) { }

    protected override void Down(MigrationBuilder migrationBuilder) { }
}

[DbContext(typeof(StandMigrationContext))]
internal sealed class StandMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16")
                    .HasAnnotation("Relational:MaxIdentifierLength", 63);
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
