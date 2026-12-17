using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiGO.Stand.Migrations;

// D6B2 отдельной явной версией над D1 и D6B1.
internal sealed class BookingHoldHolderMigrationContext(DbContextOptions<BookingHoldHolderMigrationContext> options) : DbContext(options);

[DbContext(typeof(BookingHoldHolderMigrationContext))]
[Migration(Id)]
internal sealed class BookingHoldHolder : Migration
{
    internal const string Id = "20261217000600_BookingHoldHolder";
    internal const string History = "__BookingHoldHolderMigrationsHistory";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var sql = typeof(BookingHoldHolder).Assembly.GetManifestResourceStream("MiGO.BookingHoldHolder.sql")
            ?? throw new InvalidOperationException("SQL версии держателя D6B2 отсутствует.");
        using var reader = new StreamReader(sql);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("История книги не удаляется автоматическим Down.");
}

[DbContext(typeof(BookingHoldHolderMigrationContext))]
internal sealed class BookingHoldHolderMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16");
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
