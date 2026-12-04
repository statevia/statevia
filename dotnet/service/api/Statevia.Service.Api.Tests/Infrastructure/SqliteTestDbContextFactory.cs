using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Statevia.Infrastructure.Persistence;

namespace Statevia.Service.Api.Tests.Infrastructure;

internal sealed class SqliteTestDbContextFactory : IDbContextFactory<CoreDbContext>
{
    private readonly DbContextOptions<CoreDbContext> _options;
    private readonly SettableTenantContextAccessor _tenantAccessor;

    public SqliteTestDbContextFactory(
        DbContextOptions<CoreDbContext> options,
        SettableTenantContextAccessor tenantAccessor)
    {
        _options = options;
        _tenantAccessor = tenantAccessor;
    }

    public CoreDbContext CreateDbContext() =>
        new(_options, _tenantAccessor, DisabledTenantQueryFilterOptions.Instance);

    public Task<CoreDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(CreateDbContext());
}

internal sealed class SqliteTestDatabase : IDisposable
{
    public SqliteConnection Connection { get; }
    public SettableTenantContextAccessor TenantAccessor { get; }
    public IDbContextFactory<CoreDbContext> Factory { get; }
    public DbContextOptions<CoreDbContext> Options { get; }

    public SqliteTestDatabase()
    {
        Connection = new SqliteConnection("DataSource=:memory:");
        Connection.Open();

        TenantAccessor = new SettableTenantContextAccessor();

        Options = new DbContextOptionsBuilder<CoreDbContext>()
            .UseSqlite(Connection)
            .Options;

        Factory = new SqliteTestDbContextFactory(Options, TenantAccessor);

        using var db = Factory.CreateDbContext();
        db.Database.EnsureCreated();
        AddAuditRecordSeqTrigger(db);
        SeedDefaultTenant(db);
        TenantAccessor.Set(TestTenantIds.DefaultContext);
    }

    /// <summary>
    /// <c>audit_records.seq</c> は PostgreSQL の identity で採番するが、SQLite は主キー以外を採番しない。
    /// EF が 0 を入れた行に、挿入の直後に次の連番を振る。
    /// </summary>
    private static void AddAuditRecordSeqTrigger(CoreDbContext db) =>
        db.Database.ExecuteSqlRaw(
            """
            CREATE TRIGGER audit_records_seq_sqlite AFTER INSERT ON audit_records
            WHEN NEW.seq = 0
            BEGIN
                UPDATE audit_records
                SET seq = (SELECT COALESCE(MAX(seq), 0) + 1 FROM audit_records)
                WHERE audit_record_id = NEW.audit_record_id;
            END;
            """);

    private static void SeedDefaultTenant(CoreDbContext db)
    {
        if (db.Tenants.IgnoreQueryFilters().Any())
            return;

        var now = DateTime.UtcNow;
        db.Tenants.Add(new TenantRow
        {
            TenantId = TestTenantIds.DefaultTenantId,
            TenantKey = "default",
            DisplayName = "Default",
            Lifecycle = TenantLifecycle.Active,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.Tenants.Add(new TenantRow
        {
            TenantId = TestTenantIds.T1TenantId,
            TenantKey = "t1",
            DisplayName = "T1",
            Lifecycle = TenantLifecycle.Active,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.SaveChanges();
    }

    public void Dispose() => Connection.Dispose();
}
