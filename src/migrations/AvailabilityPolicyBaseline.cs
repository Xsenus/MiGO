using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiGO.Stand.Migrations;

// Только явная D5 версия effective windows; прежние Up не поднимают этот источник.
internal sealed class AvailabilityPolicyMigrationContext(DbContextOptions<AvailabilityPolicyMigrationContext> options) : DbContext(options);

[DbContext(typeof(AvailabilityPolicyMigrationContext))]
[Migration(Id)]
internal sealed class AvailabilityPolicyBaseline : Migration
{
    internal const string Id = "20261217000300_AvailabilityPolicyBaseline";
    internal const string History = "__AvailabilityPolicyMigrationsHistory";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var sql = typeof(AvailabilityPolicyBaseline).Assembly.GetManifestResourceStream("MiGO.AvailabilityPolicyBaseline.sql")
            ?? throw new InvalidOperationException("SQL версии расписания D5 отсутствует.");
        using var reader = new StreamReader(sql);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Опубликованные effective windows не удаляются автоматическим Down.");
}

[DbContext(typeof(AvailabilityPolicyMigrationContext))]
internal sealed class AvailabilityPolicyMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16");
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
