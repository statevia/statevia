using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>定義の作成・版の公開・削除・復元が、監査記録（<c>audit_records</c>）を同じトランザクションで残すこと。</summary>
/// <remarks>成功時は EF InMemory で、ロールバックはトランザクションを持つ SQLite で確かめる。</remarks>
public sealed partial class DefinitionServiceTests
{
    private const string AuditYamlMarker = "audit-yaml-marker";

    /// <summary>作成は definition.created に版 1 と版 ID を残し、定義 YAML の本体を残さない。</summary>
    [Fact]
    public async Task CreateAsync_WritesAuditRecordWithoutYaml()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionId = Guid.NewGuid();
        var sut = CreateDefinitionService(
            inDb.Factory,
            new StubDisplayIdService { AllocateValue = "DEF-AUDIT" },
            new StubCompiler(compiledJson: "{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(definitionId));

        // Act
        await sut.CreateAsync(
            new CreateDefinitionRequest
            {
                Name = "audited-def",
                Yaml = $"workflow:\n  name: {AuditYamlMarker}\nstates: {{}}",
                ProjectId = projectId
            },
            CancellationToken.None);

        // Assert
        var record = Assert.Single(await AuditRecordTestDatabase.ReadAllAsync(inDb.Factory));
        Assert.Equal(AuditOperations.DefinitionCreated, record.Operation);
        Assert.Equal(AuditTargetKinds.Definition, record.TargetKind);
        Assert.Equal(definitionId.ToString("D"), record.TargetId);
        Assert.Equal(projectId, record.ProjectId);
        AuditRecordTestDatabase.AssertDefaultOrigin(record);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal(1, payload.RootElement.GetProperty("version").GetInt32());
        Assert.True(payload.RootElement.TryGetProperty("definitionVersionId", out _));
        Assert.DoesNotContain(AuditYamlMarker, record.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>更新は definition.version_published に新しい版番号と版 ID を残し、定義 YAML の本体を残さない。</summary>
    [Fact]
    public async Task UpdateAsync_WritesPublishedVersionWithoutYaml()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var definitionId = await SeedAuditDefinitionAsync(inDb, deletedAt: null);
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = definitionId;
        display.DisplayMap[("definition", "DEF-1")] = "DEF-1";
        var sut = CreateDefinitionService(
            inDb.Factory,
            display,
            new StubCompiler(compiledJson: "{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()));

        // Act
        await sut.UpdateAsync(
            "DEF-1",
            new UpdateDefinitionRequest { Name = "renamed", Yaml = $"workflow:\n  name: {AuditYamlMarker}" },
            CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(inDb.Factory, AuditOperations.DefinitionVersionPublished);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal(2, payload.RootElement.GetProperty("version").GetInt32());
        Assert.Equal("renamed", payload.RootElement.GetProperty("name").GetString());
        await using var verify = new CoreDbContext(inDb.Options);
        var latestVersionId = await verify.DefinitionVersions
            .Where(v => v.DefinitionId == definitionId && v.Version == 2)
            .Select(v => v.DefinitionVersionId)
            .SingleAsync();
        Assert.Equal(latestVersionId, payload.RootElement.GetProperty("definitionVersionId").GetGuid());
        Assert.DoesNotContain(AuditYamlMarker, record.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>削除は definition.deleted を 1 件だけ残す。既に削除済みの削除（冪等成功）は残さない。</summary>
    [Fact]
    public async Task DeleteAsync_WritesAuditRecord_OnlyWhenNewlyDeleted()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var definitionId = await SeedAuditDefinitionAsync(inDb, deletedAt: null);
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = definitionId;
        var sut = CreateDefinitionService(
            inDb.Factory,
            display,
            new StubCompiler(compiledJson: "{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()));

        // Act
        await sut.DeleteAsync("DEF-1", CancellationToken.None);
        await sut.DeleteAsync("DEF-1", CancellationToken.None);

        // Assert
        var deleted = (await AuditRecordTestDatabase.ReadAllAsync(inDb.Factory))
            .Where(r => r.Operation == AuditOperations.DefinitionDeleted)
            .ToList();
        var record = Assert.Single(deleted);
        Assert.Equal(definitionId.ToString("D"), record.TargetId);
        Assert.NotNull(record.ProjectId);
    }

    /// <summary>復元は definition.restored を残す。</summary>
    [Fact]
    public async Task RestoreAsync_WritesAuditRecord()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var definitionId = await SeedAuditDefinitionAsync(inDb, deletedAt: DateTime.UtcNow.AddHours(-1));
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = definitionId;
        display.DisplayMap[("definition", "DEF-1")] = "DEF-1";
        var sut = CreateDefinitionService(
            inDb.Factory,
            display,
            new StubCompiler(compiledJson: "{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()));

        // Act
        await sut.RestoreAsync("DEF-1", CancellationToken.None);

        // Assert
        var record = Assert.Single(await AuditRecordTestDatabase.ReadAllAsync(inDb.Factory));
        Assert.Equal(AuditOperations.DefinitionRestored, record.Operation);
        Assert.Equal(definitionId.ToString("D"), record.TargetId);
    }

    /// <summary>監査のテスト用に、既定の Project に版 1 の定義を作る。</summary>
    private static async Task<Guid> SeedAuditDefinitionAsync(InMemoryTestDatabase inDb, DateTime? deletedAt)
    {
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionId = Guid.NewGuid();
        await using var ctx = new CoreDbContext(inDb.Options);
        DefinitionTestData.AddDefinitionWithVersion(
            ctx,
            TestTenantIds.DefaultTenantId,
            definitionId,
            "audit-def",
            projectId,
            sourceYaml: "workflow:\n  name: audit-def");
        await ctx.SaveChangesAsync();
        if (deletedAt is { } value)
        {
            var definition = await ctx.Definitions.SingleAsync(d => d.DefinitionId == definitionId);
            definition.DeletedAt = value;
            await ctx.SaveChangesAsync();
        }

        return definitionId;
    }

    /// <summary>検証で弾いた作成（存在しない Project）は、監査記録を残さない。</summary>
    [Fact]
    public async Task CreateAsync_WritesNoAuditRecord_WhenValidationFails()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var sut = CreateDefinitionService(
            inDb.Factory,
            new StubDisplayIdService { AllocateValue = "DEF-NONE" },
            new StubCompiler(compiledJson: "{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()));

        // Act
        var act = () => sut.CreateAsync(
            new CreateDefinitionRequest { Name = "orphan", Yaml = "workflow:\n  name: x\nstates: {}", ProjectId = Guid.NewGuid() },
            CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<NotFoundException>(act);
        Assert.Empty(await AuditRecordTestDatabase.ReadAllAsync(inDb.Factory));
    }

    /// <summary>監査記録の INSERT が失敗すると、定義も版も残らない。</summary>
    [Fact]
    public async Task CreateAsync_RollsBack_WhenAuditInsertFails()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(database.Options);
        var definitionId = Guid.NewGuid();
        var sut = CreateDefinitionService(
            database.Factory,
            new StubDisplayIdService { AllocateValue = "DEF-ROLLBACK" },
            new StubCompiler(compiledJson: "{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(definitionId));
        AuditRecordTestDatabase.RejectInserts(database);

        // Act
        var act = () => sut.CreateAsync(
            new CreateDefinitionRequest { Name = "rolled-back", Yaml = "workflow:\n  name: x\nstates: {}", ProjectId = projectId },
            CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<DbUpdateException>(act);
        await using var verify = new CoreDbContext(database.Options);
        Assert.False(await verify.Definitions.IgnoreQueryFilters().AnyAsync(d => d.DefinitionId == definitionId));
        Assert.False(await verify.DefinitionVersions.AnyAsync(v => v.DefinitionId == definitionId));
    }
}
