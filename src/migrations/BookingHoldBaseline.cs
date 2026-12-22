using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiGO.Stand.Migrations;

// D6A отдельной явной версией над D3; базовый профиль книги остаётся неизменным.
internal sealed class BookingHoldMigrationContext(DbContextOptions<BookingHoldMigrationContext> options) : DbContext(options);

[DbContext(typeof(BookingHoldMigrationContext))]
[Migration(Id)]
internal sealed class BookingHoldBaseline : Migration
{
    internal const string Id = "20261217000400_BookingHoldBaseline";
    internal const string History = "__BookingHoldMigrationsHistory";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var sql = typeof(BookingHoldBaseline).Assembly.GetManifestResourceStream("MiGO.BookingHoldBaseline.sql")
            ?? throw new InvalidOperationException("SQL версии удержания D6A отсутствует.");
        using var reader = new StreamReader(sql);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("История книги не удаляется автоматическим Down.");
}

[DbContext(typeof(BookingHoldMigrationContext))]
internal sealed class BookingHoldMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16");
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
