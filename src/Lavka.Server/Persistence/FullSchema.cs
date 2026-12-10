using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lavka.Server.Persistence;

// Each scope is either the live world (Guid.Empty), a scenario, or its immutable starting history.
public sealed class HistoryRow
{
    public Guid Scope { get; set; }
    public string Stream { get; set; } = "";
    public long Seq { get; set; }
    public string Site { get; set; } = "";
    public string? Sku { get; set; }
    public int Day { get; set; }
    public long TimeMs { get; set; }
    public long CreatedMs { get; set; }
    public string Kind { get; set; } = "";
    public Guid? Related { get; set; }
    public long Cash { get; set; }
    public long Revenue { get; set; }
    public long Profit { get; set; }
    public string SearchText { get; set; } = "";
    public string Json { get; set; } = "";
}

public sealed class SettingsRow
{
    public int Id { get; set; }
    public string EconomyJson { get; set; } = "";
    public long DemandSince { get; set; }
}

public sealed class ScenarioRow
{
    public Guid Id { get; set; }
    public Guid InitialScope { get; set; }
    public string InitialWorld { get; set; } = "";
    public string World { get; set; } = "";
    public string Config { get; set; } = "";
    public long DemandSince { get; set; }
    public string Status { get; set; } = "";
    public string Meta { get; set; } = "";
}

public sealed class AdminReceipt
{
    public Guid Id { get; set; }
    public string Payload { get; set; } = "";
    public string Result { get; set; } = "";
}

public sealed class BackupRow
{
    public Guid Id { get; set; }
    public string Details { get; set; } = "";
}

internal static class SchemaV2
{
    internal static void Configure(ModelBuilder m)
    {
        SchemaV1.Configure(m);
        var h = m.Entity<HistoryRow>();
        h.ToTable("History");
        h.Property(x => x.Scope).HasColumnType("TEXT");
        h.Property(x => x.Stream).IsRequired().HasColumnType("TEXT");
        h.Property(x => x.Seq).HasColumnType("INTEGER");
        h.Property(x => x.Site).IsRequired().HasColumnType("TEXT");
        h.Property(x => x.Sku).IsRequired(false).HasColumnType("TEXT");
        h.Property(x => x.Day).HasColumnType("INTEGER");
        h.Property(x => x.TimeMs).HasColumnType("INTEGER");
        h.Property(x => x.CreatedMs).HasColumnType("INTEGER");
        h.Property(x => x.Kind).IsRequired().HasColumnType("TEXT");
        h.Property(x => x.Related).IsRequired(false).HasColumnType("TEXT");
        h.Property(x => x.Cash).HasColumnType("INTEGER");
        h.Property(x => x.Revenue).HasColumnType("INTEGER");
        h.Property(x => x.Profit).HasColumnType("INTEGER");
        h.Property(x => x.SearchText).IsRequired().HasColumnType("TEXT");
        h.Property(x => x.Json).IsRequired().HasColumnType("TEXT");
        h.HasKey(x => new { x.Scope, x.Stream, x.Seq });
        h.HasIndex(x => new { x.Scope, x.Stream, x.Site, x.Day, x.Seq });
        h.HasIndex(x => new { x.Scope, x.Stream, x.Sku, x.Seq });
        var cfg = m.Entity<SettingsRow>(); cfg.ToTable("GameSettings");
        cfg.Property(x => x.Id).ValueGeneratedNever().HasColumnType("INTEGER");
        cfg.Property(x => x.EconomyJson).IsRequired().HasColumnType("TEXT");
        cfg.Property(x => x.DemandSince).HasColumnType("INTEGER"); cfg.HasKey(x => x.Id);
        var run = m.Entity<ScenarioRow>(); run.ToTable("ScenarioRuns");
        run.Property(x => x.Id).ValueGeneratedNever().HasColumnType("TEXT");
        run.Property(x => x.InitialScope).HasColumnType("TEXT");
        run.Property(x => x.InitialWorld).IsRequired().HasColumnType("TEXT");
        run.Property(x => x.World).IsRequired().HasColumnType("TEXT");
        run.Property(x => x.Config).IsRequired().HasColumnType("TEXT");
        run.Property(x => x.DemandSince).HasColumnType("INTEGER");
        run.Property(x => x.Status).IsRequired().HasColumnType("TEXT");
        run.Property(x => x.Meta).IsRequired().HasColumnType("TEXT");
        run.HasKey(x => x.Id);
        var admin = m.Entity<AdminReceipt>(); admin.ToTable("AdminReceipts");
        admin.Property(x => x.Id).ValueGeneratedNever().HasColumnType("TEXT");
        admin.Property(x => x.Payload).IsRequired().HasColumnType("TEXT");
        admin.Property(x => x.Result).IsRequired().HasColumnType("TEXT"); admin.HasKey(x => x.Id);
        var backup = m.Entity<BackupRow>(); backup.ToTable("BackupCatalog");
        backup.Property(x => x.Id).ValueGeneratedNever().HasColumnType("TEXT");
        backup.Property(x => x.Details).IsRequired().HasColumnType("TEXT"); backup.HasKey(x => x.Id);
    }
}

[DbContext(typeof(GameDatabase))]
[Migration("20261209000200_FullWorld")]
public sealed class FullWorld : Migration
{
    protected override void BuildTargetModel(ModelBuilder model)
    {
        model.HasAnnotation("ProductVersion", "10.0.16");
        SchemaV2.Configure(model);
    }

    protected override void Up(MigrationBuilder m) => m.Sql("""
        CREATE TABLE History (Scope TEXT NOT NULL, Stream TEXT NOT NULL, Seq INTEGER NOT NULL,
            Site TEXT NOT NULL, Sku TEXT, Day INTEGER NOT NULL, TimeMs INTEGER NOT NULL, CreatedMs INTEGER NOT NULL,
            Kind TEXT NOT NULL, Related TEXT, Cash INTEGER NOT NULL, Revenue INTEGER NOT NULL, Profit INTEGER NOT NULL,
            SearchText TEXT NOT NULL, Json TEXT NOT NULL, PRIMARY KEY(Scope, Stream, Seq));
        CREATE INDEX IX_History_Scope_Stream_Site_Day_Seq ON History(Scope, Stream, Site, Day, Seq);
        CREATE INDEX IX_History_Scope_Stream_Sku_Seq ON History(Scope, Stream, Sku, Seq);
        CREATE TABLE GameSettings(Id INTEGER NOT NULL PRIMARY KEY, EconomyJson TEXT NOT NULL, DemandSince INTEGER NOT NULL);
        CREATE TABLE ScenarioRuns(Id TEXT NOT NULL PRIMARY KEY, InitialScope TEXT NOT NULL, InitialWorld TEXT NOT NULL,
            World TEXT NOT NULL, Config TEXT NOT NULL, DemandSince INTEGER NOT NULL, Status TEXT NOT NULL, Meta TEXT NOT NULL);
        CREATE TABLE AdminReceipts(Id TEXT NOT NULL PRIMARY KEY, Payload TEXT NOT NULL, Result TEXT NOT NULL);
        CREATE TABLE BackupCatalog(Id TEXT NOT NULL PRIMARY KEY, Details TEXT NOT NULL);
        """);

    protected override void Down(MigrationBuilder m)
    {
        m.DropTable("History"); m.DropTable("GameSettings"); m.DropTable("ScenarioRuns");
        m.DropTable("AdminReceipts"); m.DropTable("BackupCatalog");
    }
}
