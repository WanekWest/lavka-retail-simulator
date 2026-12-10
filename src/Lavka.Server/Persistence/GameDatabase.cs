using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lavka.Server.Persistence;

public sealed class GameDatabase(DbContextOptions<GameDatabase> options) : DbContext(options)
{
    public DbSet<SaveRow> Saves => Set<SaveRow>();
    public DbSet<LedgerRow> Ledger => Set<LedgerRow>();
    public DbSet<ReceiptRow> Receipts => Set<ReceiptRow>();

    public DbSet<HistoryRow> History => Set<HistoryRow>();
    public DbSet<SettingsRow> Settings => Set<SettingsRow>();
    public DbSet<ScenarioRow> Scenarios => Set<ScenarioRow>();
    public DbSet<AdminReceipt> Admin => Set<AdminReceipt>();
    public DbSet<BackupRow> Backups => Set<BackupRow>();
    protected override void OnModelCreating(ModelBuilder model) => SchemaV2.Configure(model);
}

// The snapshot and migration target use this frozen v1 shape. Future changes go in
// OnModelCreating plus a new migration; do not edit an applied migration's shape.
internal static class SchemaV1
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<SaveRow>(b =>
        {
            b.ToTable("Saves");
            b.Property(x => x.Id).HasColumnType("INTEGER").ValueGeneratedNever();
            b.Property(x => x.World).HasColumnType("TEXT").IsRequired();
            b.Property(x => x.Clock).HasColumnType("TEXT").IsRequired();
            b.Property(x => x.EconomyHash).HasColumnType("TEXT").IsRequired();
            b.Property(x => x.Format).HasColumnType("INTEGER");
            b.HasKey(x => x.Id);
        });
        model.Entity<LedgerRow>(b =>
        {
            b.ToTable("Ledger");
            b.Property(x => x.Sequence).HasColumnType("INTEGER").ValueGeneratedNever();
            b.Property(x => x.TradingDay).HasColumnType("INTEGER");
            b.Property(x => x.Type).HasColumnType("TEXT").IsRequired();
            b.Property(x => x.ProductId).HasColumnType("TEXT").IsRequired(false);
            b.Property(x => x.CashDelta).HasColumnType("INTEGER");
            b.Property(x => x.RevenueDelta).HasColumnType("INTEGER");
            b.Property(x => x.ProfitDelta).HasColumnType("INTEGER");
            b.Property(x => x.Details).HasColumnType("TEXT").IsRequired();
            b.HasKey(x => x.Sequence);
            b.HasIndex(x => new { x.TradingDay, x.Sequence });
            b.HasIndex(x => new { x.ProductId, x.Sequence });
            b.HasIndex(x => new { x.Type, x.Sequence });
        });
        model.Entity<ReceiptRow>(b =>
        {
            b.ToTable("Receipts");
            b.Property(x => x.Epoch).HasColumnType("TEXT");
            b.Property(x => x.CommandId).HasColumnType("TEXT");
            b.Property(x => x.Payload).HasColumnType("TEXT").IsRequired();
            b.Property(x => x.Response).HasColumnType("TEXT").IsRequired();
            b.Property(x => x.Status).HasColumnType("INTEGER");
            b.HasKey(x => new { x.Epoch, x.CommandId });
        });
    }
}

[DbContext(typeof(GameDatabase))]
public sealed class GameDatabaseModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder model)
    {
        model.HasAnnotation("ProductVersion", "10.0.16");
        SchemaV2.Configure(model);
    }
}

public sealed class SaveRow
{
    public int Id { get; set; }
    public string World { get; set; } = "";
    public string Clock { get; set; } = "";
    public string EconomyHash { get; set; } = "";
    public int Format { get; set; }
}

public sealed class LedgerRow
{
    public long Sequence { get; set; }
    public int TradingDay { get; set; }
    public string Type { get; set; } = "";
    public string? ProductId { get; set; }
    public long CashDelta { get; set; }
    public long RevenueDelta { get; set; }
    public long ProfitDelta { get; set; }
    public string Details { get; set; } = "";
}

public sealed class ReceiptRow
{
    public Guid Epoch { get; set; }
    public Guid CommandId { get; set; }
    public string Payload { get; set; } = "";
    public int Status { get; set; }
    public string Response { get; set; } = "";
}

[DbContext(typeof(GameDatabase))]
[Migration("20261209000100_InitialGame")]
public sealed class InitialGame : Migration
{
    protected override void BuildTargetModel(ModelBuilder model)
    {
        model.HasAnnotation("ProductVersion", "10.0.16");
        SchemaV1.Configure(model);
    }

    protected override void Up(MigrationBuilder migration)
    {
        migration.Sql("""
            CREATE TABLE Saves (Id INTEGER NOT NULL PRIMARY KEY, World TEXT NOT NULL,
                Clock TEXT NOT NULL, EconomyHash TEXT NOT NULL, Format INTEGER NOT NULL);
            CREATE TABLE Ledger (Sequence INTEGER NOT NULL PRIMARY KEY, TradingDay INTEGER NOT NULL,
                Type TEXT NOT NULL, ProductId TEXT NULL, CashDelta INTEGER NOT NULL,
                RevenueDelta INTEGER NOT NULL, ProfitDelta INTEGER NOT NULL, Details TEXT NOT NULL);
            CREATE INDEX IX_Ledger_TradingDay_Sequence ON Ledger(TradingDay, Sequence);
            CREATE INDEX IX_Ledger_ProductId_Sequence ON Ledger(ProductId, Sequence);
            CREATE INDEX IX_Ledger_Type_Sequence ON Ledger(Type, Sequence);
            CREATE TABLE Receipts (Epoch TEXT NOT NULL, CommandId TEXT NOT NULL, Payload TEXT NOT NULL,
                Status INTEGER NOT NULL, Response TEXT NOT NULL, PRIMARY KEY(Epoch, CommandId));
            """);
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.DropTable("Receipts");
        migration.DropTable("Ledger");
        migration.DropTable("Saves");
    }
}
