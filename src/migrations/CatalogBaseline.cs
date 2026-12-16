using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiGO.Stand.Migrations;

// Отдельный журнал EF для SQL-миграций каталога. Mapping прикладных агрегатов здесь пока нет.
internal sealed class CatalogMigrationContext(DbContextOptions<CatalogMigrationContext> options) : DbContext(options);

[DbContext(typeof(CatalogMigrationContext))]
[Migration(Id)]
internal sealed class CatalogBaseline : Migration
{
    internal const string Id = "20261216000200_CatalogBaseline";
    internal const string History = "__CatalogMigrationsHistory";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var sql = typeof(CatalogBaseline).Assembly.GetManifestResourceStream("MiGO.CatalogBaseline.sql")
            ?? throw new InvalidOperationException("SQL каталога отсутствует в артефакте мигратора.");
        using var reader = new StreamReader(sql);
        // DDL, ACL, политики и запись журнала EF применяются транзакционно.
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    // Откат неудачного Up проверяется на отдельном кластере. Не удаляем живой каталог через Down.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Снятие применённого каталога требует отдельного плана восстановления.");
}

[DbContext(typeof(CatalogMigrationContext))]
internal sealed class CatalogMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16")
                    .HasAnnotation("Relational:MaxIdentifierLength", 63);
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
