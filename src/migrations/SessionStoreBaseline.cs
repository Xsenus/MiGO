using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiGO.Stand.Migrations;

// Явная внутренняя репетиция со своей историей: Catalog Up не запускает этот SQL.
internal sealed class SessionStoreMigrationContext(DbContextOptions<SessionStoreMigrationContext> options) : DbContext(options);

[DbContext(typeof(SessionStoreMigrationContext))]
[Migration(Id)]
internal sealed class SessionStoreBaseline : Migration
{
    internal const string Id = "20261216000300_SessionStoreBaseline";
    internal const string History = "__SessionStoreMigrationsHistory";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var sql = typeof(SessionStoreBaseline).Assembly.GetManifestResourceStream("MiGO.SessionStoreBaseline.sql")
            ?? throw new InvalidOperationException("SQL внутреннего хранилища сессий отсутствует.");
        using var reader = new StreamReader(sql);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Устойчивые факты авторизации не удаляются автоматическим Down.");
}

[DbContext(typeof(SessionStoreMigrationContext))]
internal sealed class SessionStoreMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16");
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
