using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SmartFileAI.Core.Models.Entities;

namespace SmartFileAI.Database;

public class SmartFileAIDbContext : DbContext
{
    public DbSet<FileItem> Files => Set<FileItem>();
    public DbSet<ScanHistory> ScanHistories => Set<ScanHistory>();
    public DbSet<OperationLog> OperationLogs => Set<OperationLog>();
    public DbSet<QuarantineItem> QuarantineItems => Set<QuarantineItem>();

    public string DbPath { get; }

    public SmartFileAIDbContext(DbContextOptions<SmartFileAIDbContext> options) : base(options)
    {
        DbPath = Database.GetDbConnection().DataSource;
    }

    public SmartFileAIDbContext(string? dbPath = null)
    {
        DbPath = string.IsNullOrWhiteSpace(dbPath) ? "smartfile.db" : dbPath;
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (optionsBuilder.IsConfigured) return;

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        };
        optionsBuilder.UseSqlite(csb.ToString());
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<FileItem>(entity =>
        {
            entity.ToTable("Files");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(260);
            entity.Property(e => e.FullPath).IsRequired().UseCollation("NOCASE");
            entity.Property(e => e.ParentPath).IsRequired().UseCollation("NOCASE");
            entity.Property(e => e.Extension).HasMaxLength(64).UseCollation("NOCASE");
            entity.Property(e => e.VolumeSerial).HasMaxLength(16);
            entity.Property(e => e.FileId).HasMaxLength(32);
            entity.HasIndex(e => e.FullPath).IsUnique().HasDatabaseName("IX_Files_FullPath");
            entity.HasIndex(e => e.Name).HasDatabaseName("IX_Files_Name");
            entity.HasIndex(e => e.Extension).HasDatabaseName("IX_Files_Extension");
            entity.HasIndex(e => e.ParentPath).HasDatabaseName("IX_Files_ParentPath");
            entity.HasIndex(e => e.Size).HasDatabaseName("IX_Files_Size");
        });

        modelBuilder.Entity<ScanHistory>(entity =>
        {
            entity.ToTable("ScanHistories");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Drive).IsRequired().HasMaxLength(1024);
        });

        modelBuilder.Entity<OperationLog>(entity =>
        {
            entity.ToTable("OperationLogs");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Path).IsRequired();
            entity.HasIndex(e => e.Time).HasDatabaseName("IX_OperationLogs_Time");
        });

        modelBuilder.Entity<QuarantineItem>(entity =>
        {
            entity.ToTable("QuarantineItems");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasMaxLength(64);
            entity.Property(e => e.SourcePath).IsRequired().UseCollation("NOCASE");
            entity.Property(e => e.QuarantinePath).IsRequired();
            entity.Property(e => e.VolumeRoot).IsRequired().HasMaxLength(16);
            entity.Property(e => e.FileName).IsRequired().HasMaxLength(260);
            entity.Property(e => e.Sha256).IsRequired().HasMaxLength(64);
            entity.Property(e => e.VolumeSerial).HasMaxLength(16);
            entity.Property(e => e.FileId).HasMaxLength(32);
            entity.Property(e => e.Message).HasMaxLength(2048);
            entity.HasIndex(e => e.SourcePath).HasDatabaseName("IX_QuarantineItems_SourcePath");
            entity.HasIndex(e => e.Status).HasDatabaseName("IX_QuarantineItems_Status");
        });
    }

    public async Task InitializeDatabaseAsync(CancellationToken cancellationToken = default)
    {
        await Database.EnsureCreatedAsync(cancellationToken);
        var fileColumns = await Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('Files')")
            .ToListAsync(cancellationToken);
        if (!fileColumns.Contains("VolumeSerial"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE Files ADD COLUMN VolumeSerial TEXT NULL;", cancellationToken);
        if (!fileColumns.Contains("FileId"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE Files ADD COLUMN FileId TEXT NULL;", cancellationToken);
        await Database.ExecuteSqlRawAsync(@"
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -64000;", cancellationToken);

        // EnsureCreated does not add tables to an existing database. Keep the 1R3 database
        // readable and add the quarantine table in place.
        await Database.ExecuteSqlRawAsync(@"
            CREATE TABLE IF NOT EXISTS QuarantineItems (
                Id TEXT NOT NULL CONSTRAINT PK_QuarantineItems PRIMARY KEY,
                SourcePath TEXT NOT NULL COLLATE NOCASE,
                QuarantinePath TEXT NOT NULL,
                VolumeRoot TEXT NOT NULL,
                FileName TEXT NOT NULL,
                Size INTEGER NOT NULL,
                Sha256 TEXT NOT NULL,
                VolumeSerial TEXT NULL,
                FileId TEXT NULL,
                IdentityProvenance INTEGER NOT NULL DEFAULT 0,
                Status INTEGER NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                Message TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_QuarantineItems_SourcePath ON QuarantineItems(SourcePath);
            CREATE INDEX IF NOT EXISTS IX_QuarantineItems_Status ON QuarantineItems(Status);", cancellationToken);

        // 1R4 databases already have QuarantineItems without the object identity columns. Add them in
        // place; the rows keep NULL there and are treated as records that predate object identity.
        var columns = await Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('QuarantineItems')")
            .ToListAsync(cancellationToken);
        if (!columns.Contains("VolumeSerial"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE QuarantineItems ADD COLUMN VolumeSerial TEXT NULL;", cancellationToken);
        if (!columns.Contains("FileId"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE QuarantineItems ADD COLUMN FileId TEXT NULL;", cancellationToken);
        // Existing pre-upgrade databases (including rows already backfilled before provenance existed)
        // default to 0 (Unknown) so they fail closed for permanent deletion while remaining restorable.
        if (!columns.Contains("IdentityProvenance"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE QuarantineItems ADD COLUMN IdentityProvenance INTEGER NOT NULL DEFAULT 0;", cancellationToken);
    }
}
