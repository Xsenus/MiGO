using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiGO.Stand.Migrations;

// Только явная миграция D3. Старые technical/catalog/session Up не запускают книгу.
internal sealed class BookingLedgerMigrationContext(DbContextOptions<BookingLedgerMigrationContext> options) : DbContext(options);

[DbContext(typeof(BookingLedgerMigrationContext))]
[Migration(Id)]
internal sealed class BookingLedgerBaseline : Migration
{
    internal const string Id = "20261217000100_BookingLedgerBaseline";
    internal const string History = "__BookingLedgerMigrationsHistory";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var sql = typeof(BookingLedgerBaseline).Assembly.GetManifestResourceStream("MiGO.BookingLedgerBaseline.sql")
            ?? throw new InvalidOperationException("SQL версии книги D3 отсутствует.");
        using var reader = new StreamReader(sql);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("История книги не удаляется автоматическим Down.");
}

[DbContext(typeof(BookingLedgerMigrationContext))]
internal sealed class BookingLedgerMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16");
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
