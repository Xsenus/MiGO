using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiGO.Stand.Migrations;

// D6B отдельной явной версией над объединёнными D4 и D6A.
internal sealed class BookingHoldPromotionMigrationContext(DbContextOptions<BookingHoldPromotionMigrationContext> options) : DbContext(options);

[DbContext(typeof(BookingHoldPromotionMigrationContext))]
[Migration(Id)]
internal sealed class BookingHoldPromotion : Migration
{
    internal const string Id = "20261217000500_BookingHoldPromotion";
    internal const string History = "__BookingHoldPromotionMigrationsHistory";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var sql = typeof(BookingHoldPromotion).Assembly.GetManifestResourceStream("MiGO.BookingHoldPromotion.sql")
            ?? throw new InvalidOperationException("SQL версии продвижения D6B отсутствует.");
        using var reader = new StreamReader(sql);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("История книги не удаляется автоматическим Down.");
}

[DbContext(typeof(BookingHoldPromotionMigrationContext))]
internal sealed class BookingHoldPromotionMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16");
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
