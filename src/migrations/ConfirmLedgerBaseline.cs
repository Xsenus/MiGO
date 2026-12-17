using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiGO.Stand.Migrations;

// Только явная версия права и квитанции D4; базовая D3 не применяет эту миграцию.
internal sealed class ConfirmLedgerMigrationContext(DbContextOptions<ConfirmLedgerMigrationContext> options) : DbContext(options);

[DbContext(typeof(ConfirmLedgerMigrationContext))]
[Migration(Id)]
internal sealed class ConfirmLedgerBaseline : Migration
{
    internal const string Id = "20261217000200_ConfirmLedgerBaseline";
    internal const string History = "__ConfirmLedgerMigrationsHistory";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var sql = typeof(ConfirmLedgerBaseline).Assembly.GetManifestResourceStream("MiGO.ConfirmLedgerBaseline.sql")
            ?? throw new InvalidOperationException("SQL версии подтверждения D4 отсутствует.");
        using var reader = new StreamReader(sql);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Долговечная квитанция не удаляется автоматическим Down.");
}

[DbContext(typeof(ConfirmLedgerMigrationContext))]
internal sealed class ConfirmLedgerMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16");
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
